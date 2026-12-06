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
