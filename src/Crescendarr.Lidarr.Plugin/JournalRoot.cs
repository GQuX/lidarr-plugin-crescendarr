// W1 (writer milestone, design docs/architecture/writer-w1-journal-root-and-72-plan.md), FIRST SLICE. Writer prototype only:
// write-enabled stays NO-GO and nothing here is in the audit-only build.
//
// The journal root (<root>/crescendarr/ops) used to be read with Directory.Exists/GetDirectories: a missing, unmounted or
// unreadable folder looked exactly like "no operations", so recovery reported nothing to recover, album blocks were lifted
// and health showed nothing. Now:
//   - a MARKER in Lidarr's AppData (crescendarr-writer/journal-store.json), a different place from the journal root, says
//     the journal store has been used for this root. It is written before the first operation folder is ever created;
//   - the journal root is read TYPED: Present (with its operations), NeverUsed (no marker, no folder), Lost (marker, but the
//     folder is gone: a vanished or replaced volume), Unreadable (any I/O or permission error, a marker naming another root,
//     or a file where the folder should be). Lost and Unreadable block every album and every recovery; they are never
//     "nothing to do".
// Later W1 slices (after #81 merges): the shared initialize/reopen store primitive, a store id bound to configuration, a
// mount-instance check and the per-operation index (a deleted operation folder that is still listed is "lost").
using System.Text;
using System.Text.Json;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public enum JournalRootStatus { Present, NeverUsed, Lost, Unreadable }

    public sealed record JournalRootRead(JournalRootStatus Status, IReadOnlyList<string> Operations, string Why)
    {
        /// <summary>True when no writer action may proceed: the journal store cannot be trusted to show every operation.</summary>
        public bool Blocks => Status is JournalRootStatus.Lost or JournalRootStatus.Unreadable;
    }

    public static class JournalRoot
    {
        public const string MarkerFolder = "crescendarr-writer";
        public const string MarkerName = "journal-store.json";

        private sealed class Marker
        {
            public int Schema { get; set; }
            public string Root { get; set; } = string.Empty;
            public DateTime CreatedUtc { get; set; }
        }

        public static string OpsFolder(string root) => Path.Combine(root, "crescendarr", "ops");

        public static string MarkerPath(string appData) => Path.Combine(appData, MarkerFolder, MarkerName);

        /// <summary>The journal root's state for <paramref name="root"/>, judged against the marker in <paramref name="appData"/>.</summary>
        public static JournalRootRead Read(string root, string appData)
        {
            var ops = OpsFolder(root);
            var markerPath = MarkerPath(appData);
            var marker = Disk.Probe(markerPath);
            var folder = Disk.Probe(ops);
            if (marker == Disk.PathState.Error || folder == Disk.PathState.Error)
                return Blocked(JournalRootStatus.Unreadable, "the journal store or its marker cannot be examined (I/O error, stale mount or permission)");
            if (marker == Disk.PathState.Directory) return Blocked(JournalRootStatus.Unreadable, "the journal store marker is a folder");
            if (marker == Disk.PathState.File)
            {
                string? markedRoot;
                try { markedRoot = JsonSerializer.Deserialize<Marker>(File.ReadAllText(markerPath))?.Root; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
                {
                    return Blocked(JournalRootStatus.Unreadable, "the journal store marker is unreadable: " + error.GetType().Name);
                }

                if (!string.Equals(markedRoot, Path.GetFullPath(root), StringComparison.Ordinal))
                    return Blocked(JournalRootStatus.Unreadable, $"the journal store marker names another root ({markedRoot}): the configured root changed or was substituted");
                if (folder == Disk.PathState.Absent)
                    return Blocked(JournalRootStatus.Lost, "the journal store was in use but its folder is gone (a vanished, unmounted or replaced volume): interrupted operations may exist");
            }

            switch (folder)
            {
                case Disk.PathState.Absent:
                    return new JournalRootRead(JournalRootStatus.NeverUsed, Array.Empty<string>(), "no operation has ever been started for this root");
                case Disk.PathState.File:
                    return Blocked(JournalRootStatus.Unreadable, "the journal store path is a file");
            }

            try
            {
                var operations = Directory.GetDirectories(ops).OrderBy(d => d, StringComparer.Ordinal).ToList();
                return new JournalRootRead(JournalRootStatus.Present, operations,
                    marker == Disk.PathState.File ? "journal store present" : "journal store present (unmarked: created before W1)");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return Blocked(JournalRootStatus.Unreadable, "the journal store cannot be listed: " + error.GetType().Name);
            }
        }

        /// <summary>
        /// Record (once) that the journal store of <paramref name="root"/> is in use, BEFORE the first operation folder is
        /// created. Returns false when it cannot be recorded; the caller then must not start an operation.
        /// </summary>
        public static bool MarkInUse(string root, string appData)
        {
            var path = MarkerPath(appData);
            try
            {
                switch (Disk.Probe(path))
                {
                    case Disk.PathState.File: return Read(root, appData).Status is JournalRootStatus.Present or JournalRootStatus.NeverUsed;
                    case Disk.PathState.Absent: break;
                    default: return false;
                }

                // The journal folder FIRST (empty is fine), then the marker: a marked store always has its folder, so an import
                // refused before its first operation folder exists leaves "present, empty", never "lost" (M18 three-guards).
                // A crash between the two leaves an unmarked folder, which reads as present.
                if (Disk.Probe(OpsFolder(root)) == Disk.PathState.Absent) Directory.CreateDirectory(OpsFolder(root));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var text = JsonSerializer.Serialize(new Marker { Schema = 1, Root = Path.GetFullPath(root), CreatedUtc = DateTime.UtcNow });
                Disk.WriteDurable(path, Encoding.UTF8.GetBytes(text), replace: false);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static JournalRootRead Blocked(JournalRootStatus status, string why) => new JournalRootRead(status, Array.Empty<string>(), why);
    }
}
