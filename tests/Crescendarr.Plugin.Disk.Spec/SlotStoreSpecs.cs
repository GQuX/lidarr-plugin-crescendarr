using System.Diagnostics;
using System.Text.Json;
using NzbDrone.Core.Plugins.Crescendarr;

// M31b-2b.1: the persistent cross-process slot store and two-phase recovery. Exclusion is tested with INDEPENDENT
// PROCESSES (this spec program re-launched in "slot-store-helper" mode), not only objects in one process. Only the test
// harness launches processes; the audit plugin gains no process site. Linux only; disposable folders only.
internal static class SlotStoreSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("M31b-2b.1 store: refuses symlinked paths, non-persistent, non-local or unknown filesystems, separate mounts and disabled .NET file locking", Refusals),
        ("M31b-2b.1 store: first-time initialization and reopening are distinct; a lost or substituted store is never re-initialized by a new instance", Lifecycle),
        ("M31b-2b.1 store: a mount replaced or a marker changed under an open instance stops every operation", StorageReplaced),
        ("M31b-2b.1 store: read-only inspection never creates, locks or changes anything", ReadOnly),
        ("M31b-2b.1 recovery: identities are probed only in their own boot, PID namespace and visibility context; unverifiable ownership needs an attestation", RecoveryContexts),
        ("M31b-2b.1 store: create-if-absent, compare-and-swap, stale versions and ABA, distinct absent/present/unreadable", Semantics),
        ("M31b-2b.1 store: corrupt, truncated, oversized, checksum-mismatched and symlinked records are unreadable, never absent", BadRecords),
        ("M31b-2b.1 store: permission failures and a vanished store are failures, never 'no reservation'", Unavailability),
        ("M31b-2b.1 store: 12 independent processes racing create-if-absent produce exactly one reservation", ProcessCreateRace),
        ("M31b-2b.1 store: concurrent compare-and-swap across 6 processes loses no update and never reuses a version", ProcessCasRace),
        ("M31b-2b.1 store: 16 threads on 16 store instances in one process produce exactly one reservation", ThreadRace),
        ("M31b-2b.1 store: a process SIGKILLed while holding the lock releases it; meanwhile nobody else proceeds", KilledLockHolder),
        ("M31b-2b.1 store: a crash at every persistence transition leaves exactly the old or the new record", CrashTransitions),
        ("M31b-2b.1 store: a lock file replaced while held aborts the operation", LockReplaced),
        ("M31b-2b.1 recovery: inspection is read-only; offline recovery is bound to token, version and identities", Recovery),
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static bool Linux(string why)
    {
        if (OperatingSystem.IsLinux()) return true;
        Console.WriteLine($"  ({why}: Linux CI only)");
        return false;
    }

    private sealed class Folder : IDisposable
    {
        public Folder()
        {
            Root = Path.Combine(Path.GetTempPath(), "crescendarr-store-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Path_ = Path.Combine(Root, "fingerprint");
        }

        public string Root { get; }
        public string Path_ { get; }
        public string Record => Path.Combine(Path_, FileSlotStore.RecordName);

        /// <summary>The store id recorded at initialization (what the plugin keeps in its own configuration).</summary>
        public string? Id { get; private set; }

        /// <summary>First call initializes; later calls reopen the established store by its recorded id.</summary>
        public FileSlotStore Open()
        {
            var (store, refusal) = Id == null ? FileSlotStore.Initialize(Path_) : FileSlotStore.Open(Path_, Id);
            Check(store != null, "the store should open here: " + refusal);
            Id ??= store!.StoreId;
            return store!;
        }

        public void Dispose()
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(Root, "*", SearchOption.AllDirectories).Prepend(Root))
                    File.SetUnixFileMode(dir, (UnixFileMode)Convert.ToInt32("755", 8));
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // ---- helper process mode -------------------------------------------------------------------------------------

    /// <summary>Entry point when this program is re-launched as an independent helper process.</summary>
    public static int Helper(string[] args)
    {
        var op = args[1];
        var folder = args[2];
        // An independent process REOPENS the established store (as a restarted Lidarr would); it never initializes one.
        var (store, refusal) = FileSlotStore.Open(folder, expectedStoreId: null);
        if (store == null)
        {
            Console.WriteLine("REFUSED " + refusal);
            return 3;
        }

        void WaitGo(string go)
        {
            var clock = Stopwatch.StartNew();
            while (!File.Exists(go) && clock.Elapsed < TimeSpan.FromSeconds(20)) Thread.Sleep(1);
        }

        switch (op)
        {
            case "create":
                WaitGo(args[3]);
                var created = store.TryCreate(args[4]);
                Console.WriteLine($"CREATE {created.Outcome} {created.Version}");
                return 0;
            case "increment":
            {
                WaitGo(args[3]);
                var count = int.Parse(args[4]);
                var versions = new List<string>();
                var done = 0;
                var clock = Stopwatch.StartNew();
                while (done < count && clock.Elapsed < TimeSpan.FromSeconds(60))
                {
                    var read = store.Read();
                    if (read.Status != StoreReadStatus.Present) continue;
                    var next = (int.Parse(read.Text!) + 1).ToString();
                    var written = store.TryReplace(read.Version!, next);
                    if (written.Outcome == StoreOutcome.Ok)
                    {
                        versions.Add(written.Version!);
                        done++;
                    }
                }

                File.WriteAllLines(args[5], versions);
                Console.WriteLine($"INCREMENTED {done}");
                return 0;
            }
            case "hold":
                store.CrashPointForTests = point =>
                {
                    if (point != "lock-acquired") return;
                    File.WriteAllText(args[3], "locked");
                    Thread.Sleep(Timeout.Infinite);
                };
                store.TryCreate("held");
                return 0;
            case "crash":
            {
                var point = args[3];
                store.CrashPointForTests = p =>
                {
                    if (p == point) Environment.FailFast("M31b-2b.1 crash test at " + point);
                };
                var action = args[4];
                var outcome = action switch
                {
                    "create" => store.TryCreate(args[5]).Outcome.ToString(),
                    "replace" => store.TryReplace(args[5], args[6]).Outcome.ToString(),
                    "delete" => store.TryDelete(args[5]).ToString(),
                    _ => "unknown",
                };
                Console.WriteLine("NOT CRASHED " + outcome);
                return 0;
            }
            default:
                return 2;
        }
    }

    private static Process StartHelper(params string[] args) => StartHelper(null, args);

    private static Process StartHelper(Dictionary<string, string>? env, params string[] args)
    {
        var host = Environment.ProcessPath!;
        var info = new ProcessStartInfo(host) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(host) == "dotnet") info.ArgumentList.Add(typeof(SlotStoreSpecs).Assembly.Location);
        info.ArgumentList.Add("slot-store-helper");
        foreach (var a in args) info.ArgumentList.Add(a);
        if (env != null) foreach (var (k, v) in env) info.Environment[k] = v;
        return Process.Start(info)!;
    }

    private static string Finish(Process p, int seconds = 60)
    {
        var output = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(seconds * 1000))
        {
            p.Kill(true);
            throw new InvalidOperationException("helper did not finish");
        }

        return output.Result.Trim();
    }

    // ---- specs ---------------------------------------------------------------------------------------------------

    private static void Refusals()
    {
        if (!Linux("store refusals")) return;
        using var folder = new Folder();
        foreach (var identity in new[]
                 {
                     "cifs|//nas/music|/mnt/nas|40|0:50", "smb3|//nas/x|/mnt|40|0:50", "nfs4|nas:/x|/mnt|40|0:50", "fuse.sshfs|host:|/mnt|40|0:50", "9p|x|/mnt|40|0:50",
                     "tmpfs|tmpfs|/config|40|0:50", "overlay|overlay|/|40|0:50", null,
                 })
        {
            var (store, refusal) = FileSlotStore.Initialize(folder.Path_, _ => identity);
            Check(store == null && refusal!.Contains("trusted persistent local filesystem", StringComparison.Ordinal), $"{identity ?? "unknown mount"}: refused ({refusal})");
            Check(!Directory.Exists(folder.Path_), $"{identity ?? "unknown mount"}: and nothing was created");
        }

        // A separate mount AT the store folder (it could vanish on its own and leave an empty directory behind).
        Directory.CreateDirectory(folder.Path_);   // the mountpoint directory
        var (separate, apart) = FileSlotStore.Initialize(folder.Path_, p => p.EndsWith("/fingerprint", StringComparison.Ordinal) ? "ext4|/dev/sdb1|" + p + "|41|8:17" : "ext4|/dev/sda1|/|40|8:1");
        Check(separate == null && apart!.Contains("separate mount", StringComparison.Ordinal), "a separate mount at the store folder is refused: " + apart);
        Check(!Directory.EnumerateFileSystemEntries(folder.Path_).Any(), "and nothing was created in it");
        Directory.Delete(folder.Path_);

        Check(FileSlotStore.Initialize(folder.Path_, _ => "ext4|/dev/sda1|/|40|8:1").Store != null, "ext4 is accepted");
        var linked = Path.Combine(folder.Root, "linked");
        Directory.CreateSymbolicLink(linked, folder.Root);
        var (viaLink, why) = FileSlotStore.Open(Path.Combine(linked, "fingerprint"), null);
        Check(viaLink == null && why!.Contains("symbolic link", StringComparison.Ordinal), "a path through a symlink is refused: " + why);
        var (initLink, whyInit) = FileSlotStore.Initialize(Path.Combine(linked, "other"));
        Check(initLink == null && whyInit!.Contains("symbolic link", StringComparison.Ordinal), "initialization through a symlink is refused: " + whyInit);

        var disabled = StartHelper(new Dictionary<string, string> { ["DOTNET_SYSTEM_IO_DISABLEFILELOCKING"] = "1" }, "create", folder.Path_, "/nonexistent-go", "x");
        var said = Finish(disabled);
        Check(said.StartsWith("REFUSED", StringComparison.Ordinal) && said.Contains("file locking is disabled", StringComparison.Ordinal),
            "a process with .NET file locking disabled refuses to open the store: " + said);
    }

    private static void Semantics()
    {
        if (!Linux("store semantics")) return;
        using var folder = new Folder();
        var store = folder.Open();
        Check(store.Read().Status == StoreReadStatus.Empty, "a new store is empty");
        var v1 = store.TryCreate("one");
        Check(v1.Outcome == StoreOutcome.Ok && v1.Version!.Length == 32, "create");
        Check(store.TryCreate("again").Outcome == StoreOutcome.Conflict, "create-if-absent conflicts when present");
        var read = store.Read();
        Check(read.Status == StoreReadStatus.Present && read.Text == "one" && read.Version == v1.Version, "read returns payload and version");
        var v2 = store.TryReplace(v1.Version!, "two");
        Check(v2.Outcome == StoreOutcome.Ok && v2.Version != v1.Version, "compare-and-swap replaces with a new version");
        Check(store.TryReplace(v1.Version!, "stale").Outcome == StoreOutcome.Conflict && store.Read().Text == "two", "a stale version is rejected");
        Check(store.TryDelete(v1.Version!) == StoreOutcome.Conflict, "a stale delete is rejected");
        Check(store.TryDelete(v2.Version!) == StoreOutcome.Ok && store.Read().Status == StoreReadStatus.Empty, "compare-and-swap delete");
        var v3 = store.TryCreate("two");
        Check(v3.Outcome == StoreOutcome.Ok && v3.Version != v2.Version && v3.Version != v1.Version, "ABA: the same payload recreated gets a new, never-reused version");
        Check(store.TryReplace(v2.Version!, "aba").Outcome == StoreOutcome.Conflict, "ABA: a version from before deletion never matches again");
        Check(store.TryReplace("not-a-version", "x").Outcome == StoreOutcome.Conflict, "garbage versions never match");
        Check(store.TryCreate(new string('x', FileSlotStore.MaxRecordBytes)).Outcome is StoreOutcome.Failed or StoreOutcome.Conflict, "oversized payloads are refused");
        var versions = new HashSet<string>();
        var current = store.Read().Version!;
        for (var i = 0; i < 200; i++)
        {
            var w = store.TryReplace(current, i.ToString());
            Check(w.Outcome == StoreOutcome.Ok && versions.Add(w.Version!), "every write yields a fresh version");
            current = w.Version!;
        }

        Check(File.Exists(Path.Combine(folder.Path_, FileSlotStore.LockName)) && !Directory.EnumerateFiles(folder.Path_, "*.partial-*").Any(), "the lock file stays; no temp files remain");
    }

    private static void BadRecords()
    {
        if (!Linux("bad records")) return;
        using var folder = new Folder();
        var store = folder.Open();
        var good = store.TryCreate("payload");
        var original = File.ReadAllBytes(folder.Record);
        foreach (var (bytes, why) in new (byte[], string)[]
                 {
                     (System.Text.Encoding.UTF8.GetBytes("{ corrupt"), "corrupt JSON"),
                     (original[..(original.Length / 2)], "truncated"),
                     (Array.Empty<byte>(), "empty file"),
                     (new byte[FileSlotStore.MaxRecordBytes + 10], "oversized"),
                     (System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(original).Replace("payload", "tampered", StringComparison.Ordinal)), "checksum mismatch"),
                     (System.Text.Encoding.UTF8.GetBytes("{\"Schema\":9,\"Version\":\"x\",\"PayloadSha256\":\"\",\"Payload\":\"\"}"), "unknown schema"),
                 })
        {
            File.WriteAllBytes(folder.Record, bytes);
            Check(store.Read().Status == StoreReadStatus.Unreadable, $"{why}: unreadable, never absent");
            Check(store.TryCreate("x").Outcome == StoreOutcome.Failed && store.TryDelete(good.Version!) == StoreOutcome.Failed, $"{why}: no write proceeds over it");
        }

        File.Delete(folder.Record);
        var elsewhere = Path.Combine(folder.Root, "elsewhere.json");
        File.WriteAllBytes(elsewhere, original);
        File.CreateSymbolicLink(folder.Record, elsewhere);
        Check(store.Read().Status == StoreReadStatus.Unreadable, "a symlinked record is unreadable");
    }

    private static void Unavailability()
    {
        if (!Linux("unavailability")) return;
        using var folder = new Folder();
        var store = folder.Open();
        var v = store.TryCreate("x");
        if (Environment.UserName != "root")
        {
            File.SetUnixFileMode(folder.Record, UnixFileMode.None);
            Check(store.Read().Status == StoreReadStatus.Unreadable, "an unreadable record (permission) is unreadable, never absent");
            File.SetUnixFileMode(folder.Record, (UnixFileMode)Convert.ToInt32("600", 8));
            File.SetUnixFileMode(folder.Path_, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Check(store.TryReplace(v.Version!, "y").Outcome == StoreOutcome.Failed && store.Read().Text == "x", "a read-only store folder: the write fails, the record is unchanged");
            File.SetUnixFileMode(folder.Path_, (UnixFileMode)Convert.ToInt32("755", 8));
        }

        Directory.Delete(folder.Path_, recursive: true);   // the storage vanishes
        Check(store.Read().Status == StoreReadStatus.Unreadable, "a vanished store is unreadable, never 'no reservation'");
        Check(store.TryCreate("z").Outcome == StoreOutcome.Failed && !Directory.Exists(folder.Path_), "and it is NOT silently recreated");
    }

    private static void ProcessCreateRace()
    {
        if (!Linux("process race")) return;
        using var folder = new Folder();
        folder.Open();
        for (var round = 0; round < 3; round++)
        {
            var go = Path.Combine(folder.Root, "go-" + round);
            var helpers = Enumerable.Range(0, 12).Select(i => StartHelper("create", folder.Path_, go, $"from-{round}-{i}")).ToList();
            Thread.Sleep(1500);
            File.WriteAllText(go, "go");
            var results = helpers.Select(h => Finish(h)).ToList();
            var winners = results.Count(r => r.StartsWith("CREATE Ok", StringComparison.Ordinal));
            Check(winners == 1, $"round {round}: exactly one process created the reservation (got {winners}: {string.Join(" | ", results)})");
            Check(results.All(r => r.StartsWith("CREATE Ok", StringComparison.Ordinal) || r.StartsWith("CREATE Conflict", StringComparison.Ordinal)), "every other process saw a conflict");
            var store = folder.Open();
            var read = store.Read();
            Check(read.Status == StoreReadStatus.Present && results.Single(r => r.StartsWith("CREATE Ok", StringComparison.Ordinal)).EndsWith(read.Version!, StringComparison.Ordinal),
                "the stored version is the winner's");
            store.TryDelete(read.Version!);
        }
    }

    private static void ProcessCasRace()
    {
        if (!Linux("CAS race")) return;
        using var folder = new Folder();
        var store = folder.Open();
        var initial = store.TryCreate("0");
        var go = Path.Combine(folder.Root, "go");
        var logs = Enumerable.Range(0, 6).Select(i => Path.Combine(folder.Root, $"versions-{i}.txt")).ToList();
        var helpers = logs.Select(log => StartHelper("increment", folder.Path_, go, "30", log)).ToList();
        Thread.Sleep(1500);
        File.WriteAllText(go, "go");
        var results = helpers.Select(h => Finish(h, 120)).ToList();
        Check(results.All(r => r == "INCREMENTED 30"), "every process completed its increments: " + string.Join(" | ", results));
        var final = store.Read();
        Check(final.Text == "180", $"no lost update across processes (counter {final.Text}, expected 180)");
        var all = logs.SelectMany(File.ReadAllLines).Append(initial.Version!).ToList();
        Check(all.Count == 181 && all.Distinct().Count() == 181, "every successful write produced a unique version");
    }

    private static void ThreadRace()
    {
        if (!Linux("thread race")) return;
        using var folder = new Folder();
        var stores = Enumerable.Range(0, 16).Select(_ => folder.Open()).ToList();
        var winners = 0;
        using var start = new ManualResetEventSlim(false);
        var threads = stores.Select((s, i) => new Thread(() =>
        {
            start.Wait();
            if (s.TryCreate("thread-" + i).Outcome == StoreOutcome.Ok) Interlocked.Increment(ref winners);
        })).ToList();
        threads.ForEach(t => t.Start());
        start.Set();
        threads.ForEach(t => t.Join());
        Check(winners == 1, $"exactly one thread created the reservation (got {winners})");
    }

    private static void KilledLockHolder()
    {
        if (!Linux("killed lock holder")) return;
        using var folder = new Folder();
        var store = folder.Open();
        var ready = Path.Combine(folder.Root, "locked");
        var holder = StartHelper("hold", folder.Path_, ready);
        var clock = Stopwatch.StartNew();
        while (!File.Exists(ready) && clock.Elapsed < TimeSpan.FromSeconds(20)) Thread.Sleep(10);
        Check(File.Exists(ready), "the helper holds the lock");
        clock.Restart();
        var blocked = store.TryCreate("meanwhile");
        Check(blocked.Outcome == StoreOutcome.Failed && clock.Elapsed < FileSlotStore.LockWait + TimeSpan.FromSeconds(2),
            $"while another process holds the lock nobody proceeds; the wait is bounded ({clock.ElapsedMilliseconds} ms)");
        Check(store.Read().Status == StoreReadStatus.Unreadable, "and a read under someone else's lock is not reported as empty");
        holder.Kill();   // SIGKILL
        holder.WaitForExit();
        var after = store.TryCreate("after");
        Check(after.Outcome == StoreOutcome.Ok, "the kernel released the dead holder's lock: the next operation proceeds");
    }

    private static void CrashTransitions()
    {
        if (!Linux("crash transitions")) return;
        foreach (var (point, action, expectNew) in new[]
                 {
                     ("lock-acquired", "create", false), ("temp-written", "create", false), ("renamed", "create", true),
                     ("temp-written", "replace", false), ("renamed", "replace", true),
                     ("before-delete", "delete", false), ("deleted", "delete", true),
                 })
        {
            using var folder = new Folder();
            var store = folder.Open();
            string? version = null;
            if (action != "create") version = store.TryCreate("old").Version;
            var args = action switch
            {
                "create" => new[] { "crash", folder.Path_, point, "create", "new" },
                "replace" => new[] { "crash", folder.Path_, point, "replace", version!, "new" },
                _ => new[] { "crash", folder.Path_, point, "delete", version! },
            };
            var helper = StartHelper(args);
            var said = Finish(helper);
            Check(helper.ExitCode != 0 && !said.Contains("NOT CRASHED", StringComparison.Ordinal), $"{action}@{point}: the helper crashed there (exit {helper.ExitCode})");
            var read = store.Read();
            Check(read.Status != StoreReadStatus.Unreadable, $"{action}@{point}: the record is never left unreadable ({read.Why})");
            var expected = (action, expectNew) switch
            {
                ("create", false) => (StoreReadStatus.Empty, (string?)null),
                ("create", true) => (StoreReadStatus.Present, "new"),
                ("replace", false) => (StoreReadStatus.Present, "old"),
                ("replace", true) => (StoreReadStatus.Present, "new"),
                ("delete", false) => (StoreReadStatus.Present, "old"),
                _ => (StoreReadStatus.Empty, (string?)null),
            };
            Check(read.Status == expected.Item1 && read.Text == expected.Item2, $"{action}@{point}: exactly the {(expectNew ? "new" : "old")} state ({read.Status} '{read.Text}')");
            var next = read.Status == StoreReadStatus.Present ? store.TryReplace(read.Version!, "next").Outcome : store.TryCreate("next").Outcome;
            Check(next == StoreOutcome.Ok, $"{action}@{point}: the dead writer's lock is released and the store keeps working");
            Check(!Directory.EnumerateFiles(folder.Path_, "*.partial-*").Any(), $"{action}@{point}: abandoned temp files are removed by the next locked operation");
        }
    }

    private static void LockReplaced()
    {
        if (!Linux("lock replaced")) return;
        using var folder = new Folder();
        var store = folder.Open();
        var lockPath = Path.Combine(folder.Path_, FileSlotStore.LockName);
        store.CrashPointForTests = point =>
        {
            if (point != "lock-acquired") return;
            var impostor = lockPath + ".impostor";
            File.WriteAllText(impostor, "");
            File.Move(impostor, lockPath, overwrite: true);   // someone replaces the lock file's inode while we hold the old one
        };
        Check(store.TryCreate("x").Outcome == StoreOutcome.Failed && store.Read().Status != StoreReadStatus.Present,
            "an operation whose locked inode is no longer the lock path aborts without writing");
    }

    private static string[] Listing(string folder) =>
        Directory.EnumerateFileSystemEntries(folder).Select(p => $"{Path.GetFileName(p)}:{File.GetLastWriteTimeUtc(p).Ticks}:{(File.Exists(p) ? new FileInfo(p).Length : -1)}").OrderBy(s => s, StringComparer.Ordinal).ToArray();

    private static void Lifecycle()
    {
        if (!Linux("store lifecycle")) return;
        using var folder = new Folder();

        // Reopening something that was never initialized creates nothing (a new Lidarr instance on an empty AppData).
        var (none, noneWhy) = FileSlotStore.Open(folder.Path_, null);
        Check(none == null && noneWhy!.Contains("no established slot store", StringComparison.Ordinal) && !Directory.Exists(folder.Path_),
            "reopening a missing store is refused and creates nothing: " + noneWhy);
        var missingParent = Path.Combine(folder.Root, "appdata-gone", "fingerprint");
        var (orphan, orphanWhy) = FileSlotStore.Initialize(missingParent);
        Check(orphan == null && orphanWhy!.Contains("parent folder does not exist", StringComparison.Ordinal) && !Directory.Exists(Path.GetDirectoryName(missingParent)),
            "initialization never recreates a missing AppData chain: " + orphanWhy);

        var store = folder.Open();
        var id = folder.Id!;
        Check(id.Length == 32 && File.Exists(Path.Combine(folder.Path_, FileSlotStore.MarkerName)), "initialization writes a marker with a fresh store id");
        var (again, againWhy) = FileSlotStore.Initialize(folder.Path_);
        Check(again == null && againWhy!.Contains("already initialized", StringComparison.Ordinal), "an established store is never re-initialized: " + againWhy);
        var v = store.TryCreate("reserved");
        Check(FileSlotStore.Open(folder.Path_, id).Store!.Read().Version == v.Version, "a new instance with the recorded id sees the reservation");
        var (wrong, wrongWhy) = FileSlotStore.Open(folder.Path_, new string('0', 32));
        Check(wrong == null && wrongWhy!.Contains("different slot store", StringComparison.Ordinal), "a different expected id is refused: " + wrongWhy);

        // The storage is lost between instances: the AppData mount vanishes and leaves an empty directory (or nothing).
        Directory.Delete(folder.Path_, recursive: true);
        Directory.CreateDirectory(folder.Path_);
        var (empty, emptyWhy) = FileSlotStore.Open(folder.Path_, id);
        Check(empty == null && emptyWhy!.Contains("no lock file", StringComparison.Ordinal) && !Directory.EnumerateFileSystemEntries(folder.Path_).Any(),
            "a new instance on an empty replacement folder refuses and creates nothing: " + emptyWhy);
        Directory.Delete(folder.Path_);
        var helper = StartHelper("create", folder.Path_, "/nonexistent-go", "x");
        var said = Finish(helper);
        Check(said.StartsWith("REFUSED", StringComparison.Ordinal) && !Directory.Exists(folder.Path_),
            "an independent new process (a restarted Lidarr) refuses a vanished store and does not recreate it: " + said);

        // Someone (or a bug) initializes a fresh store in its place: the recorded id no longer matches, so the lost
        // reservation is never silently replaced by an empty store.
        var (substitute, _) = FileSlotStore.Initialize(folder.Path_);
        Check(substitute != null && substitute.StoreId != id, "a substitute store gets a different id");
        var (bound, boundWhy) = FileSlotStore.Open(folder.Path_, id);
        Check(bound == null && boundWhy!.Contains("lost or replaced", StringComparison.Ordinal), "the instance bound to the lost store refuses the substitute: " + boundWhy);

        // An initialization that died after creating the lock but before the marker can be completed; anything else cannot.
        using var other = new Folder();
        Directory.CreateDirectory(other.Path_);
        File.WriteAllText(Path.Combine(other.Path_, FileSlotStore.LockName), "");
        Check(FileSlotStore.Open(other.Path_, null).Store == null, "a folder without a marker is not an established store");
        Check(FileSlotStore.Initialize(other.Path_).Store != null, "an unfinished initialization (lock only) can be completed");
        using var stray = new Folder();
        Directory.CreateDirectory(stray.Path_);
        File.WriteAllText(Path.Combine(stray.Path_, FileSlotStore.RecordName), "{}");
        var (strayStore, strayWhy) = FileSlotStore.Initialize(stray.Path_);
        Check(strayStore == null && strayWhy!.Contains("something other than an unfinished initialization", StringComparison.Ordinal),
            "a folder holding a record but no marker is never initialized over: " + strayWhy);
    }

    private static void StorageReplaced()
    {
        if (!Linux("storage replaced")) return;
        using var folder = new Folder();
        var mountId = "40";
        string? Mount(string _) => $"ext4|/dev/sda1|/|{mountId}|8:1";
        var (store, why) = FileSlotStore.Initialize(folder.Path_, Mount);
        Check(store != null, "initializes: " + why);
        var v = store!.TryCreate("reserved");
        Check(v.Outcome == StoreOutcome.Ok, "writes while the mount is the one opened");

        mountId = "77";   // unmounted and mounted again at the same place, same source
        Check(store.Read().Status == StoreReadStatus.Unreadable, "a replaced mount (new mount ID) is unreadable, never 'no reservation'");
        Check(store.TryReplace(v.Version!, "x").Outcome == StoreOutcome.Failed && store.TryDelete(v.Version!) == StoreOutcome.Failed, "and nothing is written to it");
        mountId = "40";
        Check(store.Read().Version == v.Version, "the original mount answers again");

        // The marker changes under the open instance (the folder's contents were swapped for another store's).
        var marker = Path.Combine(folder.Path_, FileSlotStore.MarkerName);
        var original = File.ReadAllText(marker);
        File.WriteAllText(marker, original.Replace(store.StoreId, new string('1', 32), StringComparison.Ordinal));
        Check(store.Read().Status == StoreReadStatus.Unreadable && store.TryDelete(v.Version!) == StoreOutcome.Failed, "a changed marker stops every operation");
        File.WriteAllText(marker, original);
        Check(store.TryDelete(v.Version!) == StoreOutcome.Ok, "and the restored marker is accepted again");
    }

    private static void ReadOnly()
    {
        if (!Linux("read-only inspection")) return;
        using var folder = new Folder();
        var (missing, missingWhy) = FileSlotStore.OpenReadOnly(folder.Path_);
        Check(missing == null && !Directory.Exists(folder.Path_), "inspecting a missing store refuses and creates nothing: " + missingWhy);
        Directory.CreateDirectory(folder.Path_);
        Check(FileSlotStore.OpenReadOnly(folder.Path_).Store == null && !Directory.EnumerateFileSystemEntries(folder.Path_).Any(),
            "inspecting an empty folder creates no lock file or marker");
        Directory.Delete(folder.Path_);

        var store = folder.Open();
        var v = store.TryCreate("reserved");
        File.WriteAllText(Path.Combine(folder.Path_, FileSlotStore.RecordName + ".partial-" + new string('a', 32)), "abandoned");
        var before = Listing(folder.Path_);

        // Another process holds the lock: read-only inspection must neither wait for it nor take it.
        var ready = Path.Combine(folder.Root, "locked");
        var holder = StartHelper("hold", folder.Path_, ready);
        var clock = Stopwatch.StartNew();
        while (!File.Exists(ready) && clock.Elapsed < TimeSpan.FromSeconds(20)) Thread.Sleep(10);
        Check(File.Exists(ready), "the helper holds the lock");
        var (reader, readerWhy) = FileSlotStore.OpenReadOnly(folder.Path_);
        Check(reader != null && reader.IsReadOnly && reader.StoreId == folder.Id, "an established store opens read-only: " + readerWhy);
        clock.Restart();
        var read = reader!.Read();
        Check(read.Status == StoreReadStatus.Present && read.Version == v.Version && clock.Elapsed < TimeSpan.FromSeconds(1), "it reads the record without the lock");
        var inspection = SlotRecovery.Inspect(reader, new FixedView());
        Check(inspection.Status == StoreReadStatus.Present, "recovery inspection works on the read-only store");
        Check(reader.TryCreate("x").Outcome == StoreOutcome.Failed && reader.TryReplace(v.Version!, "x").Outcome == StoreOutcome.Failed && reader.TryDelete(v.Version!) == StoreOutcome.Failed,
            "every mutation through it fails");
        holder.Kill();
        holder.WaitForExit();
        Check(Listing(folder.Path_).SequenceEqual(before), "nothing in the store folder changed (not even the abandoned temp file was removed)");
    }

    private static void RecoveryContexts()
    {
        if (!Linux("recovery contexts")) return;
        using var folder = new Folder();
        var store = folder.Open();
        const string attestation = "host checked with ps on the host: no fpcalc, old Lidarr container removed";

        // Another PID namespace: the recorded PIDs are NOT probed (PID 20 here is an unrelated live process).
        var view = new FixedView { Ns = "pid:[4026532999]" };
        view.Alive[20] = 200;
        view.Alive[10] = 100;
        var finalized = store.TryCreate(FingerprintSlot.Serialize(Rec("Unresolved")));
        var foreign = SlotRecovery.Inspect(store, view);
        Check(foreign.Assessment == Liveness.Unverifiable && foreign.RequiresHostAttestation, "a finalized record from another namespace is unverifiable and needs an attestation");
        Check(foreign.Identities.All(i => i.Liveness == Liveness.Unverifiable && i.Why.Contains("not probed", StringComparison.Ordinal)),
            "no identity is probed across namespaces: " + string.Join(" | ", foreign.Identities.Select(i => i.Why)));
        view.Alive.Clear();   // even if nothing with those PIDs is visible here
        foreign = SlotRecovery.Inspect(store, view);
        Check(foreign.Identities.All(i => i.Liveness == Liveness.Unverifiable), "absence in this namespace proves nothing about another one");
        Check(!SlotRecovery.RecoverOffline(store, view, "tok-Unresolved", finalized.Version!, foreign.ConfirmationPhrase!, null, true).Cleared,
            "nothing visibly alive is NOT enough: a finalized but unverifiable reservation is kept without an attestation");
        Check(!SlotRecovery.RecoverOffline(store, view, "tok-Unresolved", finalized.Version!, foreign.ConfirmationPhrase!, "too short", true).Cleared, "a token attestation is refused");
        Check(SlotRecovery.RecoverOffline(store, view, "tok-Unresolved", finalized.Version!, foreign.ConfirmationPhrase!, attestation, true).Cleared,
            "with the phrase and a written attestation it clears");

        // Restricted procfs (hidepid): an absence cannot be trusted.
        view = new FixedView { Restricted = true };
        finalized = store.TryCreate(FingerprintSlot.Serialize(Rec("Unresolved")));
        var hidden = SlotRecovery.Inspect(store, view);
        Check(hidden.Assessment == Liveness.Unverifiable && hidden.RequiresHostAttestation && hidden.Identities.All(i => i.Liveness == Liveness.Unverifiable),
            "under hidepid absent identities are unverifiable and need an attestation");
        Check(!SlotRecovery.RecoverOffline(store, view, "tok-Unresolved", finalized.Version!, hidden.ConfirmationPhrase!, null, true).Cleared, "and are kept without one");
        view.Alive[20] = 200;
        hidden = SlotRecovery.Inspect(store, view);
        Check(hidden.Identities.Single(i => i.Role == "fpcalc").Liveness == Liveness.Alive, "a visible live process is still reported alive under hidepid");
        Check(!SlotRecovery.RecoverOffline(store, view, "tok-Unresolved", finalized.Version!, hidden.ConfirmationPhrase!, attestation, true).Cleared,
            "and no attestation overrides a live recorded process");
        Check(SlotRecovery.RecoverOffline(store, new FixedView { Restricted = true }, "tok-Unresolved", finalized.Version!, SlotRecovery.Inspect(store, new FixedView { Restricted = true }).ConfirmationPhrase!, attestation, true).Cleared,
            "once it is gone, the attested recovery clears it");

        // An active owner: the run may still be in progress, whatever is attested.
        view = new FixedView();
        view.Alive[10] = 100;
        var running = store.TryCreate(FingerprintSlot.Serialize(Rec("Running")));
        var active = SlotRecovery.Inspect(store, view);
        Check(active.Assessment == Liveness.Alive, "an active owner makes the reservation alive");
        var kept = SlotRecovery.RecoverOffline(store, view, "tok-Running", running.Version!, active.ConfirmationPhrase!, attestation, true);
        Check(!kept.Cleared && kept.Why.Contains("still running", StringComparison.Ordinal), "an active owner is never cleared: " + kept.Why);

        // A PID reused by another process (different start time) is gone, not alive.
        view.Alive[10] = 999;
        var reused = SlotRecovery.Inspect(store, view);
        Check(reused.Identities.Single(i => i.Role == "owner").Liveness == Liveness.Gone, "a reused owner PID is reported gone");

        // A stale confirmation: the phrase from before the reservation changed (same token) is refused.
        var stalePhrase = reused.ConfirmationPhrase!;
        var newer = store.TryReplace(running.Version!, FingerprintSlot.Serialize(Rec("Running")));
        var stale = SlotRecovery.RecoverOffline(store, view, "tok-Running", newer.Version!, stalePhrase, attestation, true);
        Check(!stale.Cleared && stale.Why.Contains("confirmation phrase", StringComparison.Ordinal) && store.Read().Version == newer.Version,
            "a phrase inspected against an older version cannot clear the newer one: " + stale.Why);

        // A different boot: every recorded process is proven gone without probing a PID; no attestation is needed.
        view = new FixedView { Boot = "0a0b0c0d-1111-4222-8333-444455556666" };
        view.Alive[10] = 100;
        view.Alive[20] = 200;
        var rebooted = SlotRecovery.Inspect(store, view);
        Check(rebooted.Assessment == Liveness.Gone && !rebooted.RequiresHostAttestation && rebooted.Identities.All(i => i.Liveness == Liveness.Gone),
            "after a reboot the identities are gone (their PIDs are not probed in the new boot)");
        Check(SlotRecovery.RecoverOffline(store, view, "tok-Running", newer.Version!, rebooted.ConfirmationPhrase!, null, true).Cleared, "and recovery needs no attestation");

        // An unknown boot or namespace (unreadable /proc) is unverifiable.
        var unknown = store.TryCreate(FingerprintSlot.Serialize(Rec("Unresolved")));
        var blind = SlotRecovery.Inspect(store, new FixedView { Boot = "" });
        Check(blind.Assessment == Liveness.Unverifiable && blind.RequiresHostAttestation && blind.Identities.All(i => i.Liveness == Liveness.Unverifiable),
            "an unknown current boot makes every identity unverifiable");
        Check(store.Read().Version == unknown.Version, "and inspection changed nothing");
    }

    private sealed class FixedView : IProcView
    {
        public string Boot { get; set; } = "6f1b2c3d-1111-4222-8333-444455556666";
        public string Ns { get; set; } = "pid:[4026531836]";
        public bool Restricted { get; set; }
        public Dictionary<int, long> Alive { get; } = new();
        public ProcRead<string> BootId() => Boot.Length > 0 ? ProcRead<string>.Present(Boot) : ProcRead<string>.Unverifiable("boot id unreadable");
        public ProcRead<string> PidNamespace() => ProcRead<string>.Present(Ns);
        public ProcRead<int> SelfPid() => ProcRead<int>.Present(1);
        public ProcRead<ProcStat> Stat(int pid) => Alive.TryGetValue(pid, out var t) ? ProcRead<ProcStat>.Present(new ProcStat('S', t)) : ProcRead<ProcStat>.Absent("gone");
        public ProcRead<string> Exe(int pid) => ProcRead<string>.Unverifiable("n/a");
        public ProcRead<IReadOnlyList<int>> Children(int pid) => ProcRead<IReadOnlyList<int>>.Present(Array.Empty<int>());
        public ProcRead<ProcVisibility> Visibility() => ProcRead<ProcVisibility>.Present(new ProcVisibility(Restricted, 1000, Restricted ? "rw,hidepid=invisible" : "rw"));
    }

    private static SlotRecord Rec(string state, bool withFpcalc = true) => new()
    {
        State = state, BootId = "6f1b2c3d-1111-4222-8333-444455556666", PidNamespace = "pid:[4026531836]", Uid = 1000,
        Owner = new ProcessId { Pid = 10, StartTicks = 100 }, Fpcalc = withFpcalc ? new ProcessId { Pid = 20, StartTicks = 200 } : null,
        ExecutablePath = "/opt/lidarr/fpcalc", ExecutableSha256 = new string('a', 64), Reservation = "tok-" + state, SinceUtc = DateTime.UtcNow,
    };

    private static void Recovery()
    {
        if (!Linux("recovery")) return;
        using var folder = new Folder();
        var store = folder.Open();
        var view = new FixedView();
        var staging = Path.Combine(folder.Root, "staging-file.flac");
        File.WriteAllText(staging, "retained staging file");

        // Interrupted lifecycle (Running, owner gone): needs exact binding, the phrase and host evidence.
        var created = store.TryCreate(FingerprintSlot.Serialize(Rec("Running")));
        var inspection = SlotRecovery.Inspect(store, view);
        Check(inspection.Status == StoreReadStatus.Present && inspection.Version == created.Version && inspection.Token == "tok-Running" && inspection.RequiresHostAttestation,
            "inspection reports the exact token, version and that host evidence is needed");
        Check(inspection.Identities.Select(i => i.Role).SequenceEqual(new[] { "owner", "fpcalc" }), "inspection lists every recorded identity");
        Check(store.Read().Version == created.Version, "inspection is read-only");
        var phrase = inspection.ConfirmationPhrase!;
        var evidence = "host rebooted at 03:12 and ps shows no fpcalc or old Lidarr";
        Check(!SlotRecovery.RecoverOffline(store, view, "tok-other", created.Version!, phrase, evidence, true).Cleared, "a wrong token is refused");
        Check(!SlotRecovery.RecoverOffline(store, view, "tok-Running", new string('0', 32), phrase, evidence, true).Cleared, "a wrong version is refused");
        Check(!SlotRecovery.RecoverOffline(store, view, "tok-Running", created.Version!, phrase + "x", evidence, true).Cleared, "a wrong confirmation phrase is refused");
        Check(!SlotRecovery.RecoverOffline(store, view, "tok-Running", created.Version!, phrase, null, true).Cleared, "no host evidence for an interrupted lifecycle: refused");
        view.Alive[20] = 200;
        var alive = SlotRecovery.RecoverOffline(store, view, "tok-Running", created.Version!, phrase, evidence, true);
        Check(!alive.Cleared && alive.Why.Contains("still running", StringComparison.Ordinal), "a recorded process still alive: refused");
        view.Alive.Clear();

        // A stale confirmation must never clear a newer reservation.
        var newer = store.TryReplace(created.Version!, FingerprintSlot.Serialize(Rec("Running")));
        var stale = SlotRecovery.RecoverOffline(store, view, "tok-Running", created.Version!, phrase, evidence, true);
        Check(!stale.Cleared && stale.Why.Contains("stale confirmation", StringComparison.Ordinal) && store.Read().Version == newer.Version, "a stale confirmation leaves the newer reservation intact");

        var fresh = SlotRecovery.Inspect(store, view);
        var done = SlotRecovery.RecoverOffline(store, view, fresh.Token!, fresh.Version!, fresh.ConfirmationPhrase!, evidence, true);
        Check(done.Cleared && store.Read().Status == StoreReadStatus.Empty, "the exact token, version, phrase and evidence clear it");
        Check(File.Exists(staging) && File.ReadAllText(staging) == "retained staging file", "recovery never touches staging files");

        // A finalized lifecycle whose processes are confirmed gone clears without operator evidence (still version-bound).
        var finalized = store.TryCreate(FingerprintSlot.Serialize(Rec("Unresolved")));
        var gone = SlotRecovery.Inspect(store, view);
        Check(gone.Assessment == Liveness.Gone && !gone.RequiresHostAttestation, "a finalized, confirmed-gone record needs no host evidence");
        Check(!SlotRecovery.RecoverOffline(store, view, "tok-Unresolved", finalized.Version!, "", null, true).Cleared, "but even then the exact confirmation phrase is required");
        Check(!SlotRecovery.RecoverOffline(store, view, "tok-Unresolved", finalized.Version!, gone.ConfirmationPhrase!, null, false).Cleared, "and the operator must attest that Lidarr is stopped");
        Check(SlotRecovery.RecoverOffline(store, view, "tok-Unresolved", finalized.Version!, gone.ConfirmationPhrase!, null, true).Cleared, "then it recovers, bound to its token and version");

        // An unpublished launch, a corrupt record, and an unreadable store.
        var launching = store.TryCreate(FingerprintSlot.Serialize(Rec("Launching", withFpcalc: false)));
        var unpublished = SlotRecovery.Inspect(store, view);
        Check(unpublished.RequiresHostAttestation, "an unpublished launch requires host evidence");
        Check(SlotRecovery.RecoverOffline(store, view, "tok-Launching", launching.Version!, unpublished.ConfirmationPhrase!, evidence, true).Cleared, "and is recovered only with it");
        File.WriteAllText(folder.Record, "{ corrupt");
        var broken = SlotRecovery.RecoverOffline(store, view, "unreadable", "x", "x", evidence, true);
        Check(!broken.Cleared && File.ReadAllText(folder.Record) == "{ corrupt", "an unreadable store is never cleared by recovery");
    }
}
