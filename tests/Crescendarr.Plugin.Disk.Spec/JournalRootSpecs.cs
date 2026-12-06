using NzbDrone.Core.Plugins.Crescendarr;

// W1 first slice: the writer's journal root is read TYPED. Lost and unreadable stores block everything; only a store that
// was never used may mean "nothing to recover". Writer prototype only (write-enabled stays NO-GO).
internal static class JournalRootSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("W1 journal root: never used is the only 'nothing to recover'; a used store whose folder vanished is LOST and blocks", NeverUsedVersusLost),
        ("W1 journal root: unreadable (permission, corrupt or foreign marker, file in place) blocks; legacy unmarked stores still list their operations", Unreadable),
        ("W1 journal identity: an empty replacement or a substituted journal blocks; partial initialization and older stores complete safely", Identity),
        ("W1 operation index: deleting ONE operation (folder or journal) is Lost; recording needs a present store; migration keeps the index", OperationIndex),
        ("W1 crash states: every point of the initialization sequence reopens safely; an interrupted index write keeps the old index", CrashStates),
        ("W1 independent processes: initialize, index and loss are seen identically by separate restarted processes", IndependentProcesses),
        ("W1 operator re-initialization: exact phrase and attestation; only on a blocked store; conservative refusals; archives, never deletes", Reinitialization),
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class Box : IDisposable
    {
        public Box()
        {
            Base = Path.Combine(Path.GetTempPath(), "crescendarr-w1-" + Guid.NewGuid().ToString("N"));
            Root = Path.Combine(Base, "root");
            AppData = Path.Combine(Base, "appdata");
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(AppData);
        }

        public string Base { get; }
        public string Root { get; }
        public string AppData { get; }
        public string Ops => JournalRoot.OpsFolder(Root);

        public void Dispose()
        {
            try
            {
                if (!OperatingSystem.IsWindows())
                    foreach (var d in Directory.EnumerateDirectories(Base, "*", SearchOption.AllDirectories).Prepend(Base))
                        File.SetUnixFileMode(d, (UnixFileMode)Convert.ToInt32("755", 8));
                Directory.Delete(Base, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void NeverUsedVersusLost()
    {
        using var box = new Box();
        var fresh = JournalRoot.Read(box.Root, box.AppData);
        Check(fresh.Status == JournalRootStatus.NeverUsed && !fresh.Blocks && fresh.Operations.Count == 0, "a never-used store: nothing to recover, nothing blocked");
        Check(JournalRoot.MarkInUse(box.Root, box.AppData) && File.Exists(JournalRoot.MarkerPath(box.AppData)), "the marker is recorded before the first operation");
        var refusedBeforeAnyOperation = JournalRoot.Read(box.Root, box.AppData);
        Check(refusedBeforeAnyOperation.Status == JournalRootStatus.Present && !refusedBeforeAnyOperation.Blocks && refusedBeforeAnyOperation.Operations.Count == 0,
            "marked, but the import was refused before any operation folder existed: present and empty, never lost (M18 three-guards regression)");
        Directory.CreateDirectory(Path.Combine(box.Ops, "op-b"));
        Directory.CreateDirectory(Path.Combine(box.Ops, "op-a"));
        var present = JournalRoot.Read(box.Root, box.AppData);
        Check(present.Status == JournalRootStatus.Present && present.Operations.Select(Path.GetFileName).SequenceEqual(new[] { "op-a", "op-b" }), "a used store lists its operations in order");
        Check(JournalRoot.MarkInUse(box.Root, box.AppData), "marking again is harmless");

        Directory.Delete(Path.Combine(box.Root, "crescendarr"), recursive: true);   // the journal volume vanished
        var lost = JournalRoot.Read(box.Root, box.AppData);
        Check(lost.Status == JournalRootStatus.Lost && lost.Blocks && lost.Operations.Count == 0, "the folder is gone after use: LOST, blocking, never 'no operations'");
        Check(!JournalRoot.MarkInUse(box.Root, box.AppData), "a lost store is never silently re-marked: no new operation can start");
        Check(JournalRoot.Read(box.Root, box.AppData).Status == JournalRootStatus.Lost, "a fresh read (a restarted process) still sees it lost");
    }

    private static void Identity()
    {
        // An established journal on a remounted volume that now holds an EMPTY folder: never a new empty journal.
        using (var box = new Box())
        {
            Check(JournalRoot.MarkInUse(box.Root, box.AppData), "initialize");
            var id = JournalRoot.Read(box.Root, box.AppData).StoreId;
            Check(id != null && File.Exists(JournalRoot.IdentityPath(box.Root)), "the journal folder carries its identity");
            Directory.Delete(box.Ops, recursive: true);
            Directory.CreateDirectory(box.Ops);   // the replacement
            var replaced = JournalRoot.Read(box.Root, box.AppData);
            Check(replaced.Status == JournalRootStatus.Unreadable && replaced.Blocks && replaced.Why.Contains("replaced", StringComparison.Ordinal),
                "an empty replacement folder is never a new empty journal: " + replaced.Why);
            Check(!JournalRoot.MarkInUse(box.Root, box.AppData) && !File.Exists(JournalRoot.IdentityPath(box.Root)), "and it is never silently initialized");
        }

        // A different journal store substituted at the same path.
        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            File.WriteAllText(JournalRoot.IdentityPath(box.Root), "{\"Schema\":1,\"StoreId\":\"" + new string('9', 32) + "\"}");
            var substituted = JournalRoot.Read(box.Root, box.AppData);
            Check(substituted.Status == JournalRootStatus.Unreadable && substituted.Why.Contains("substituted", StringComparison.Ordinal), "a substituted journal blocks: " + substituted.Why);
            File.WriteAllText(JournalRoot.IdentityPath(box.Root), "{ corrupt");
            Check(JournalRoot.Read(box.Root, box.AppData).Status == JournalRootStatus.Unreadable, "a corrupt identity blocks");
        }

        // Partial initialization: the identity was written, the process died before the marker.
        using (var box = new Box())
        {
            Directory.CreateDirectory(box.Ops);
            File.WriteAllText(JournalRoot.IdentityPath(box.Root), "{\"Schema\":1,\"StoreId\":\"" + new string('a', 32) + "\"}");
            Directory.CreateDirectory(Path.Combine(box.Ops, "op-1"));
            var partial = JournalRoot.Read(box.Root, box.AppData);
            Check(partial.Status == JournalRootStatus.Present && partial.Operations.Count == 1, "partial initialization loses nothing: its operations stay listed");
            Check(JournalRoot.MarkInUse(box.Root, box.AppData) && JournalRoot.Read(box.Root, box.AppData).StoreId == new string('a', 32), "the next use completes the marker with the folder's own id");
            Directory.Delete(box.Ops, recursive: true);
            Check(JournalRoot.Read(box.Root, box.AppData).Status == JournalRootStatus.Lost, "once completed, losing the folder is detected");
        }

        // A store created before W1, and a marker from the first W1 slice (root only), are migrated on the next use.
        using (var box = new Box())
        {
            Directory.CreateDirectory(Path.Combine(box.Ops, "op-old"));
            Directory.CreateDirectory(Path.GetDirectoryName(JournalRoot.MarkerPath(box.AppData))!);
            File.WriteAllText(JournalRoot.MarkerPath(box.AppData), "{\"Schema\":1,\"Root\":" + System.Text.Json.JsonSerializer.Serialize(Path.GetFullPath(box.Root)) + "}");
            Check(JournalRoot.Read(box.Root, box.AppData).Status == JournalRootStatus.Present, "an older marker without an id still reads the store");
            Check(JournalRoot.MarkInUse(box.Root, box.AppData), "the next use migrates it");
            var migrated = JournalRoot.Read(box.Root, box.AppData);
            Check(migrated.Status == JournalRootStatus.Present && migrated.StoreId != null && migrated.Operations.Count == 1, "migrated: identity recorded, operations kept");
            Directory.Delete(box.Ops, recursive: true);
            Directory.CreateDirectory(box.Ops);
            Check(JournalRoot.Read(box.Root, box.AppData).Status == JournalRootStatus.Unreadable, "after migration an empty replacement is detected too");
        }
    }

    private static void Publish(Box box, string id)
    {
        Directory.CreateDirectory(Path.Combine(box.Ops, id));
        File.WriteAllText(Path.Combine(box.Ops, id, "journal.json"), "{}");
    }

    private static void OperationIndex()
    {
        using var box = new Box();
        Check(!JournalRoot.RecordOperation(box.Root, box.AppData, "op-x"), "nothing is recorded before the store is initialized");
        Check(JournalRoot.MarkInUse(box.Root, box.AppData), "initialize");
        Publish(box, "op-1");
        Publish(box, "op-2");
        Check(JournalRoot.RecordOperation(box.Root, box.AppData, "op-1") && JournalRoot.RecordOperation(box.Root, box.AppData, "op-2"), "record two operations");
        Check(JournalRoot.RecordOperation(box.Root, box.AppData, "op-1"), "recording twice is idempotent");
        var present = JournalRoot.Read(box.Root, box.AppData);
        Check(present.Status == JournalRootStatus.Present && present.Operations.Count == 2, "both listed");

        File.Delete(Path.Combine(box.Ops, "op-2", "journal.json"));
        var noJournal = JournalRoot.Read(box.Root, box.AppData);
        Check(noJournal.Status == JournalRootStatus.Lost && noJournal.Blocks && noJournal.Why.Contains("op-2", StringComparison.Ordinal) && noJournal.Operations.Count == 0,
            "an indexed operation without its journal is LOST (never Unpublished): " + noJournal.Why);
        Directory.Delete(Path.Combine(box.Ops, "op-2"), recursive: true);
        var gone = JournalRoot.Read(box.Root, box.AppData);
        Check(gone.Status == JournalRootStatus.Lost && gone.Why.Contains("op-2", StringComparison.Ordinal), "an indexed operation whose folder was deleted is LOST: " + gone.Why);
        Check(!JournalRoot.MarkInUse(box.Root, box.AppData) && !JournalRoot.RecordOperation(box.Root, box.AppData, "op-3"), "no new operation while one is lost");

        // A first-slice marker (root only) with operations on disk: migration records the identity and keeps any index.
        using var old = new Box();
        Publish(old, "op-a");
        Directory.CreateDirectory(Path.GetDirectoryName(JournalRoot.MarkerPath(old.AppData))!);
        File.WriteAllText(JournalRoot.MarkerPath(old.AppData), "{\"Schema\":1,\"Root\":" + System.Text.Json.JsonSerializer.Serialize(Path.GetFullPath(old.Root)) + ",\"Operations\":[\"op-a\"]}");
        Check(JournalRoot.MarkInUse(old.Root, old.AppData), "migrate");
        Directory.Delete(Path.Combine(old.Ops, "op-a"), recursive: true);
        Check(JournalRoot.Read(old.Root, old.AppData).Status == JournalRootStatus.Lost, "the migrated marker kept its index");
    }

    private static void CrashStates()
    {
        // Crash after the folder, before the identity: no marker, folder without identity (reads like a pre-W1 store).
        using (var box = new Box())
        {
            Directory.CreateDirectory(box.Ops);
            Check(JournalRoot.Read(box.Root, box.AppData).Status == JournalRootStatus.Present, "folder-only reopens");
            Check(JournalRoot.MarkInUse(box.Root, box.AppData) && JournalRoot.Read(box.Root, box.AppData).StoreId != null, "and completes");
        }

        // Crash leaving a temporary file from an interrupted durable write of the marker: the old marker stays authoritative.
        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            Publish(box, "op-1");
            JournalRoot.RecordOperation(box.Root, box.AppData, "op-1");
            var before = File.ReadAllText(JournalRoot.MarkerPath(box.AppData));
            File.WriteAllText(JournalRoot.MarkerPath(box.AppData) + ".tmp-crash", "{ torn");
            Check(File.ReadAllText(JournalRoot.MarkerPath(box.AppData)) == before && JournalRoot.Read(box.Root, box.AppData).Status == JournalRootStatus.Present,
                "a leftover partial write does not change the marker");
            Directory.Delete(Path.Combine(box.Ops, "op-1"), recursive: true);
            Check(JournalRoot.Read(box.Root, box.AppData).Status == JournalRootStatus.Lost, "and the recorded index still protects the operation");
        }

        // A torn marker itself (should a durable write ever be bypassed): unreadable, blocking, never re-initialized.
        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            File.WriteAllText(JournalRoot.MarkerPath(box.AppData), "{\"Schema\":1,\"Ro");
            Check(JournalRoot.Read(box.Root, box.AppData).Status == JournalRootStatus.Unreadable && !JournalRoot.MarkInUse(box.Root, box.AppData), "a torn marker blocks and is never overwritten");
        }
    }

    private static string Child(string action, Box box, string arg = "")
    {
        var host = Environment.ProcessPath!;
        var info = new System.Diagnostics.ProcessStartInfo(host) { RedirectStandardOutput = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(typeof(JournalRootSpecs).Assembly.Location);
        foreach (var a in new[] { "--w1-child", action, box.Root, box.AppData, arg }) info.ArgumentList.Add(a);
        using var process = System.Diagnostics.Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return output;
    }

    /// <summary>Child-process entry: one W1 action in a fresh process; prints the result.</summary>
    public static int ChildMain(string[] args)
    {
        var (action, root, appData, arg) = (args[1], args[2], args[3], args.Length > 4 ? args[4] : "");
        Console.WriteLine(action switch
        {
            "read" => JournalRoot.Read(root, appData).Status.ToString(),
            "mark" => JournalRoot.MarkInUse(root, appData).ToString(),
            "record" => JournalRoot.RecordOperation(root, appData, arg).ToString(),
            _ => "unknown",
        });
        return 0;
    }

    private static void IndependentProcesses()
    {
        using var box = new Box();
        Check(Child("read", box) == "NeverUsed", "fresh process: never used");
        Check(Child("mark", box) == "True", "process A initializes");
        Publish(box, "op-1");
        Check(Child("record", box, "op-1") == "True", "process B records an operation");
        Check(Child("read", box) == "Present", "process C reopens it");
        Directory.Delete(Path.Combine(box.Ops, "op-1"), recursive: true);
        Check(Child("read", box) == "Lost" && Child("mark", box) == "False", "process D sees the deleted operation as lost and starts nothing");
        Directory.Delete(box.Ops, recursive: true);
        Directory.CreateDirectory(box.Ops);
        Check(Child("read", box) == "Unreadable" && Child("mark", box) == "False", "process E sees an empty replacement and never initializes it");
    }

    private static void Reinitialization()
    {
        const string Attest = "operator verified every album of the library on 2026-12-06";
        // Refusals: wrong phrase, short attestation, a healthy store.
        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            var phrase = JournalRoot.ReinitializePhrase(box.Root);
            Check(!JournalRoot.Reinitialize(box.Root, box.AppData, phrase, Attest).Done, "a Present store is never re-initialized");
            Directory.Delete(box.Ops, recursive: true);
            Check(!JournalRoot.Reinitialize(box.Root, box.AppData, "REINITIALIZE JOURNAL", Attest).Done, "the phrase must name the root exactly");
            Check(!JournalRoot.Reinitialize(box.Root, box.AppData, phrase, "ok").Done, "an attestation is required");
            Check(JournalRoot.Read(box.Root, box.AppData).Status == JournalRootStatus.Lost, "refusals change nothing");

            // Lost folder: re-initialized with a NEW identity; the old marker is archived with the attestation.
            var (done, why) = JournalRoot.Reinitialize(box.Root, box.AppData, phrase, Attest);
            var after = JournalRoot.Read(box.Root, box.AppData);
            var archives = Directory.GetFiles(Path.GetDirectoryName(JournalRoot.MarkerPath(box.AppData))!, "journal-store.reinitialized-*.json");
            Check(done && after.Status == JournalRootStatus.Present && archives.Length == 1 && File.ReadAllText(archives[0]).Contains("verified every album", StringComparison.Ordinal),
                "a lost store is re-initialized and the attestation archived: " + why);
            Check(!JournalRoot.Reinitialize(box.Root, box.AppData, phrase, Attest).Done, "and a second attempt is refused (store is Present again)");
        }

        // One lost operation: identity kept, the surviving operation stays indexed, the lost id is acknowledged.
        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            var id = JournalRoot.Read(box.Root, box.AppData).StoreId;
            Publish(box, "op-1");
            Publish(box, "op-2");
            JournalRoot.RecordOperation(box.Root, box.AppData, "op-1");
            JournalRoot.RecordOperation(box.Root, box.AppData, "op-2");
            Directory.Delete(Path.Combine(box.Ops, "op-2"), recursive: true);
            var (done, why) = JournalRoot.Reinitialize(box.Root, box.AppData, JournalRoot.ReinitializePhrase(box.Root), Attest);
            Check(done && why.Contains("[op-2]", StringComparison.Ordinal) && JournalRoot.Read(box.Root, box.AppData).StoreId == id, "identity kept; op-2 acknowledged: " + why);
            Directory.Delete(Path.Combine(box.Ops, "op-1"), recursive: true);
            Check(JournalRoot.Read(box.Root, box.AppData).Status == JournalRootStatus.Lost, "the surviving operation is still protected by the index");
        }

        // Conservative refusals: a substituted journal, and an unidentified folder that is not empty, must be moved aside.
        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            File.WriteAllText(JournalRoot.IdentityPath(box.Root), "{\"Schema\":1,\"StoreId\":\"" + new string('7', 32) + "\"}");
            Check(!JournalRoot.Reinitialize(box.Root, box.AppData, JournalRoot.ReinitializePhrase(box.Root), Attest).Done && File.Exists(JournalRoot.IdentityPath(box.Root)),
                "a substituted journal is refused and left in place");
            File.Delete(JournalRoot.IdentityPath(box.Root));
            Directory.CreateDirectory(Path.Combine(box.Ops, "op-unknown"));
            Check(!JournalRoot.Reinitialize(box.Root, box.AppData, JournalRoot.ReinitializePhrase(box.Root), Attest).Done && Directory.Exists(Path.Combine(box.Ops, "op-unknown")),
                "an unidentified, non-empty journal folder is refused and nothing is deleted");
            Directory.Delete(Path.Combine(box.Ops, "op-unknown"));
            Check(JournalRoot.Reinitialize(box.Root, box.AppData, JournalRoot.ReinitializePhrase(box.Root), Attest).Done, "an EMPTY replacement folder can be re-initialized explicitly");
        }
    }

    private static void Unreadable()
    {
        using (var box = new Box())
        {
            JournalRoot.MarkInUse(Path.Combine(box.Base, "another-root"), box.AppData);
            Directory.CreateDirectory(box.Ops);
            var foreign = JournalRoot.Read(box.Root, box.AppData);
            Check(foreign.Status == JournalRootStatus.Unreadable && foreign.Blocks, "a marker naming another root blocks (root changed or substituted): " + foreign.Why);
        }

        using (var box = new Box())
        {
            Directory.CreateDirectory(Path.GetDirectoryName(JournalRoot.MarkerPath(box.AppData))!);
            File.WriteAllText(JournalRoot.MarkerPath(box.AppData), "{ corrupt");
            Check(JournalRoot.Read(box.Root, box.AppData).Status == JournalRootStatus.Unreadable, "a corrupt marker blocks");
        }

        using (var box = new Box())
        {
            Directory.CreateDirectory(Path.Combine(box.Root, "crescendarr"));
            File.WriteAllText(box.Ops, "not a folder");
            Check(JournalRoot.Read(box.Root, box.AppData).Status == JournalRootStatus.Unreadable, "a file where the journal folder should be blocks");
        }

        using (var box = new Box())
        {
            Directory.CreateDirectory(Path.Combine(box.Ops, "op-legacy"));
            var legacy = JournalRoot.Read(box.Root, box.AppData);
            Check(legacy.Status == JournalRootStatus.Present && legacy.Operations.Count == 1, "a store created before W1 (no marker) still lists its operations");
        }

        if (OperatingSystem.IsLinux() && Environment.UserName != "root")
        {
            using var box = new Box();
            JournalRoot.MarkInUse(box.Root, box.AppData);
            Directory.CreateDirectory(Path.Combine(box.Ops, "op-1"));
            File.SetUnixFileMode(Path.Combine(box.Root, "crescendarr"), UnixFileMode.None);
            var denied = JournalRoot.Read(box.Root, box.AppData);
            Check(denied.Status == JournalRootStatus.Unreadable && denied.Blocks, "a permission error is UNREADABLE (blocking), never 'no operations': " + denied.Why);
        }
        else
        {
            Console.WriteLine("  (permission case: Linux CI only)");
        }
    }
}
