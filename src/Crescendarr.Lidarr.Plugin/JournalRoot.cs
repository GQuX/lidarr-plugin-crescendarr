// W1 (writer milestone, design docs/architecture/writer-w1-journal-root-and-72-plan.md). Writer prototype only:
// write-enabled stays NO-GO and nothing here is in the audit-only build.
//
// The journal root (<root>/crescendarr/ops) used to be read with Directory.Exists/GetDirectories: a missing, unmounted or
// unreadable folder looked exactly like "no operations", so recovery reported nothing to recover, album blocks were lifted
// and health showed nothing. Now the journal store has a DURABLE IDENTITY, following the #81 persistent-store lifecycle:
//   - INITIALIZE (first use only): create the journal folder, write its identity ops/store.json {StoreId} into it, then
//     record the same id in a MARKER in Lidarr's AppData (crescendarr-writer/journal-store.json {Root, StoreId}). The
//     marker lives in a different place from the journal root on purpose: it outlives a vanished journal volume.
//   - REOPEN (every later use): the folder, its identity and the marker must exist and AGREE. Nothing is created.
//   - Read is TYPED:
//       NeverUsed   no marker and no folder: a healthy new installation (it may be initialized);
//       Present     the folder and its identity agree with the marker (its operations are listed);
//       Lost        the marker exists, but the folder is gone (a vanished, unmounted or replaced volume);
//       Unreadable  any I/O or permission error; a corrupt marker or identity; a marker naming another root; a folder
//                   WITHOUT the identity the marker expects (an empty replacement); a DIFFERENT identity (a substituted
//                   journal); a file where the folder should be.
//     Lost and Unreadable block every writer action (recovery, imports, cycles; health shows an error). They are never
//     "nothing to do", and an established journal can never silently become a new empty one.
//   - Partial initialization (crash between the identity and the marker): the folder has an identity but there is no
//     marker. It reads Present (no information was lost) and the next MarkInUse completes the marker from the folder's id.
//   - Stores created before W1 (a folder without identity, no marker) read Present and are migrated on the next use.
//   - OPERATION INDEX (append-only, in the marker): every operation id is recorded right after its write-ahead journal is
//     published and before its first destructive step. Operation folders are never deleted by the writer, so an indexed
//     operation whose folder or journal.json is gone is LOST (selective deletion of one operation, which the store id
//     alone cannot detect). A crash between publication and indexing leaves an unindexed but present operation, which
//     recovery handles as before.
// Operator re-initialization after a loss is explicit and documented (design part A); this code never does it.
using System.Text;
using System.Text.Json;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public enum JournalRootStatus { Present, NeverUsed, Lost, Unreadable }

    public sealed record JournalRootRead(JournalRootStatus Status, IReadOnlyList<string> Operations, string Why, string? StoreId = null)
    {
        /// <summary>True when no writer action may proceed: the journal store cannot be trusted to show every operation.</summary>
        public bool Blocks => Status is JournalRootStatus.Lost or JournalRootStatus.Unreadable;
    }

    public static class JournalRoot
    {
        public const string MarkerFolder = "crescendarr-writer";
        public const string MarkerName = "journal-store.json";
        public const string IdentityName = "store.json";

        private sealed class Marker
        {
            public int Schema { get; set; }
            public string Root { get; set; } = string.Empty;
            public string StoreId { get; set; } = string.Empty;
            public DateTime CreatedUtc { get; set; }
            public List<string> Operations { get; set; } = new List<string>();
        }

        private sealed class Identity
        {
            public int Schema { get; set; }
            public string StoreId { get; set; } = string.Empty;
        }

        public static string OpsFolder(string root) => Path.Combine(root, "crescendarr", "ops");

        public static string MarkerPath(string appData) => Path.Combine(appData, MarkerFolder, MarkerName);

        public static string IdentityPath(string root) => Path.Combine(OpsFolder(root), IdentityName);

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
            if (folder == Disk.PathState.File) return Blocked(JournalRootStatus.Unreadable, "the journal store path is a file");

            Marker? marked = null;
            if (marker == Disk.PathState.File)
            {
                if (!TryReadJson(markerPath, out marked, out var why) || marked == null)
                    return Blocked(JournalRootStatus.Unreadable, "the journal store marker is unreadable: " + why);
                if (!string.Equals(marked.Root, Path.GetFullPath(root), StringComparison.Ordinal))
                    return Blocked(JournalRootStatus.Unreadable, $"the journal store marker names another root ({marked.Root}): the configured root changed or was substituted");
                if (folder == Disk.PathState.Absent)
                    return Blocked(JournalRootStatus.Lost, "the journal store was in use but its folder is gone (a vanished, unmounted or replaced volume): interrupted operations may exist");
            }

            if (folder == Disk.PathState.Absent)
                return new JournalRootRead(JournalRootStatus.NeverUsed, Array.Empty<string>(), "no operation has ever been started for this root");

            // The folder exists. Its identity must agree with the marker (when either exists).
            Identity? identity = null;
            switch (Disk.Probe(IdentityPath(root)))
            {
                case Disk.PathState.File:
                    if (!TryReadJson(IdentityPath(root), out identity, out var why) || identity == null || identity.StoreId.Length == 0)
                        return Blocked(JournalRootStatus.Unreadable, "the journal store identity is unreadable: " + why);
                    break;
                case Disk.PathState.Absent:
                    break;
                default:
                    return Blocked(JournalRootStatus.Unreadable, "the journal store identity cannot be examined");
            }

            if (marked != null && marked.StoreId.Length > 0)
            {
                if (identity == null)
                    return Blocked(JournalRootStatus.Unreadable, "the journal folder has no identity although one was recorded: it was replaced (for example an empty folder on a remounted volume)");
                if (!string.Equals(identity.StoreId, marked.StoreId, StringComparison.Ordinal))
                    return Blocked(JournalRootStatus.Unreadable, $"the journal folder belongs to another journal store ({identity.StoreId}, expected {marked.StoreId}): it was substituted");
            }

            foreach (var indexed in marked?.Operations ?? new List<string>())
            {
                var opRoot = Path.Combine(ops, indexed);
                var folderState = Disk.Probe(opRoot);
                var journalState = folderState == Disk.PathState.Directory ? Disk.Probe(Path.Combine(opRoot, "journal.json")) : Disk.PathState.Absent;
                if (folderState == Disk.PathState.Error || journalState == Disk.PathState.Error)
                    return Blocked(JournalRootStatus.Unreadable, $"operation {indexed} cannot be examined (I/O error, stale mount or permission)");
                if (folderState != Disk.PathState.Directory || journalState != Disk.PathState.File)
                    return Blocked(JournalRootStatus.Lost, $"operation {indexed} was recorded but its {(folderState != Disk.PathState.Directory ? "folder" : "journal")} is gone: its album may be in an interrupted state");
            }

            try
            {
                var operations = Directory.GetDirectories(ops).OrderBy(d => d, StringComparer.Ordinal).ToList();
                var state = marked != null && identity != null ? "journal store present"
                    : identity != null ? "journal store present (marker missing: initialization did not finish; completed on next use)"
                    : "journal store present (created before W1: migrated on next use)";
                return new JournalRootRead(JournalRootStatus.Present, operations, state, identity?.StoreId);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return Blocked(JournalRootStatus.Unreadable, "the journal store cannot be listed: " + error.GetType().Name);
            }
        }

        /// <summary>
        /// Initialize (first use) or reopen the journal store of <paramref name="root"/> BEFORE an operation folder can be
        /// created. Initialization order: folder, identity, marker. Returns false (start no operation) when the store is lost
        /// or unreadable, or when anything cannot be recorded.
        /// </summary>
        public static bool MarkInUse(string root, string appData)
        {
            var current = Read(root, appData);
            if (current.Blocks) return false;
            try
            {
                if (current.Status == JournalRootStatus.NeverUsed && Disk.Probe(OpsFolder(root)) == Disk.PathState.Absent)
                    Directory.CreateDirectory(OpsFolder(root));
                var storeId = current.StoreId;
                if (storeId == null)
                {
                    storeId = Guid.NewGuid().ToString("N");
                    Disk.WriteDurable(IdentityPath(root), Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Identity { Schema = 1, StoreId = storeId })), replace: false);
                }

                if (Disk.Probe(MarkerPath(appData)) == Disk.PathState.Absent)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath(appData))!);
                    var marker = new Marker { Schema = 1, Root = Path.GetFullPath(root), StoreId = storeId, CreatedUtc = DateTime.UtcNow };
                    Disk.WriteDurable(MarkerPath(appData), Encoding.UTF8.GetBytes(JsonSerializer.Serialize(marker)), replace: false);
                }
                else if (current.StoreId == null || ReadMarker(appData) is { StoreId.Length: 0 })
                {
                    // A marker from the first W1 slice (root only, no id) is completed with the folder's identity.
                    var marker = ReadMarker(appData) ?? new Marker { Schema = 1, Root = Path.GetFullPath(root), CreatedUtc = DateTime.UtcNow };
                    marker.StoreId = storeId;
                    Disk.WriteDurable(MarkerPath(appData), Encoding.UTF8.GetBytes(JsonSerializer.Serialize(marker)), replace: true);
                }

                return Read(root, appData).Status == JournalRootStatus.Present;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>
        /// Append <paramref name="operationId"/> to the operation index. Called after the operation's journal is published and
        /// before its first destructive step; false (do not proceed) when the store is not Present or the index cannot be written.
        /// </summary>
        public static bool RecordOperation(string root, string appData, string operationId)
        {
            if (Read(root, appData).Status != JournalRootStatus.Present) return false;
            try
            {
                var marker = ReadMarker(appData);
                if (marker == null || marker.StoreId.Length == 0) return false;
                if (!marker.Operations.Contains(operationId, StringComparer.Ordinal)) marker.Operations.Add(operationId);
                Disk.WriteDurable(MarkerPath(appData), Encoding.UTF8.GetBytes(JsonSerializer.Serialize(marker)), replace: true);
                return ReadMarker(appData)?.Operations.Contains(operationId, StringComparer.Ordinal) == true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static Marker? ReadMarker(string appData) =>
            Disk.Probe(MarkerPath(appData)) == Disk.PathState.File && TryReadJson<Marker>(MarkerPath(appData), out var marker, out _) ? marker : null;

        private static bool TryReadJson<T>(string path, out T? value, out string why) where T : class
        {
            try
            {
                value = JsonSerializer.Deserialize<T>(File.ReadAllText(path));
                why = value == null ? "empty" : string.Empty;
                return value != null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                value = null;
                why = error.GetType().Name;
                return false;
            }
        }

        private static JournalRootRead Blocked(JournalRootStatus status, string why) => new JournalRootRead(status, Array.Empty<string>(), why);
    }
}
