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
        ("M31b-2b.1 store: refuses symlinked paths, non-local or unknown filesystems, and disabled .NET file locking", Refusals),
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

        public FileSlotStore Open()
        {
            var (store, refusal) = FileSlotStore.Open(Path_);
            Check(store != null, "the store should open here: " + refusal);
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
        var (store, refusal) = FileSlotStore.Open(folder);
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
        foreach (var identity in new[] { "cifs|//nas/music|/mnt/nas", "smb3|//nas/x|/mnt", "nfs4|nas:/x|/mnt", "fuse.sshfs|host:|/mnt", "9p|x|/mnt", null })
        {
            var (store, refusal) = FileSlotStore.Open(folder.Path_, _ => identity);
            Check(store == null && refusal!.Contains("trusted local filesystem", StringComparison.Ordinal), $"{identity ?? "unknown mount"}: refused ({refusal})");
        }

        Check(FileSlotStore.Open(folder.Path_, _ => "ext4|/dev/sda1|/").Store != null, "ext4 is accepted");
        var linked = Path.Combine(folder.Root, "linked");
        Directory.CreateSymbolicLink(linked, folder.Root);
        var (viaLink, why) = FileSlotStore.Open(Path.Combine(linked, "fingerprint"));
        Check(viaLink == null && why!.Contains("symbolic link", StringComparison.Ordinal), "a path through a symlink is refused: " + why);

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

    private sealed class FixedView : IProcView
    {
        public string Boot { get; set; } = "6f1b2c3d-1111-4222-8333-444455556666";
        public string Ns { get; set; } = "pid:[4026531836]";
        public Dictionary<int, long> Alive { get; } = new();
        public ProcRead<string> BootId() => ProcRead<string>.Present(Boot);
        public ProcRead<string> PidNamespace() => ProcRead<string>.Present(Ns);
        public ProcRead<int> SelfPid() => ProcRead<int>.Present(1);
        public ProcRead<ProcStat> Stat(int pid) => Alive.TryGetValue(pid, out var t) ? ProcRead<ProcStat>.Present(new ProcStat('S', t)) : ProcRead<ProcStat>.Absent("gone");
        public ProcRead<string> Exe(int pid) => ProcRead<string>.Unverifiable("n/a");
        public ProcRead<IReadOnlyList<int>> Children(int pid) => ProcRead<IReadOnlyList<int>>.Present(Array.Empty<int>());
        public ProcRead<ProcVisibility> Visibility() => ProcRead<ProcVisibility>.Present(new ProcVisibility(false, 1000, "rw"));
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
        Check(inspection.Status == StoreReadStatus.Present && inspection.Version == created.Version && inspection.Token == "tok-Running" && inspection.RequiresHostEvidence,
            "inspection reports the exact token, version and that host evidence is needed");
        Check(inspection.Identities.Select(i => i.Role).SequenceEqual(new[] { "owner", "fpcalc" }), "inspection lists every recorded identity");
        Check(store.Read().Version == created.Version, "inspection is read-only");
        var phrase = inspection.ConfirmationPhrase!;
        var evidence = "host rebooted at 03:12 and ps shows no fpcalc or old Lidarr";
        Check(!SlotRecovery.RecoverOffline(store, view, "tok-other", created.Version!, phrase, evidence).Cleared, "a wrong token is refused");
        Check(!SlotRecovery.RecoverOffline(store, view, "tok-Running", new string('0', 32), phrase, evidence).Cleared, "a wrong version is refused");
        Check(!SlotRecovery.RecoverOffline(store, view, "tok-Running", created.Version!, phrase + "x", evidence).Cleared, "a wrong confirmation phrase is refused");
        Check(!SlotRecovery.RecoverOffline(store, view, "tok-Running", created.Version!, phrase, null).Cleared, "no host evidence for an interrupted lifecycle: refused");
        view.Alive[20] = 200;
        var alive = SlotRecovery.RecoverOffline(store, view, "tok-Running", created.Version!, phrase, evidence);
        Check(!alive.Cleared && alive.Why.Contains("still running", StringComparison.Ordinal), "a recorded process still alive: refused");
        view.Alive.Clear();

        // A stale confirmation must never clear a newer reservation.
        var newer = store.TryReplace(created.Version!, FingerprintSlot.Serialize(Rec("Running")));
        var stale = SlotRecovery.RecoverOffline(store, view, "tok-Running", created.Version!, phrase, evidence);
        Check(!stale.Cleared && stale.Why.Contains("stale confirmation", StringComparison.Ordinal) && store.Read().Version == newer.Version, "a stale confirmation leaves the newer reservation intact");

        var fresh = SlotRecovery.Inspect(store, view);
        var done = SlotRecovery.RecoverOffline(store, view, fresh.Token!, fresh.Version!, fresh.ConfirmationPhrase!, evidence);
        Check(done.Cleared && store.Read().Status == StoreReadStatus.Empty, "the exact token, version, phrase and evidence clear it");
        Check(File.Exists(staging) && File.ReadAllText(staging) == "retained staging file", "recovery never touches staging files");

        // A finalized lifecycle whose processes are confirmed gone clears without operator evidence (still version-bound).
        var finalized = store.TryCreate(FingerprintSlot.Serialize(Rec("Unresolved")));
        var gone = SlotRecovery.Inspect(store, view);
        Check(gone.Assessment == Liveness.Gone && !gone.RequiresHostEvidence, "a finalized, confirmed-gone record needs no host evidence");
        Check(SlotRecovery.RecoverOffline(store, view, "tok-Unresolved", finalized.Version!, "", null).Cleared, "and recovers when bound to its token and version");

        // An unpublished launch, a corrupt record, and an unreadable store.
        var launching = store.TryCreate(FingerprintSlot.Serialize(Rec("Launching", withFpcalc: false)));
        var unpublished = SlotRecovery.Inspect(store, view);
        Check(unpublished.RequiresHostEvidence, "an unpublished launch requires host evidence");
        Check(SlotRecovery.RecoverOffline(store, view, "tok-Launching", launching.Version!, unpublished.ConfirmationPhrase!, evidence).Cleared, "and is recovered only with it");
        File.WriteAllText(folder.Record, "{ corrupt");
        var broken = SlotRecovery.RecoverOffline(store, view, "unreadable", "x", "x", evidence);
        Check(!broken.Cleared && File.ReadAllText(folder.Record) == "{ corrupt", "an unreadable store is never cleared by recovery");
    }
}
