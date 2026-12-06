// W1 (writer milestone, design docs/architecture/writer-w1-journal-root-and-72-plan.md). Writer prototype only:
// write-enabled stays NO-GO and nothing here is in the audit-only build.
//
// The journal store (<root>/crescendarr/ops) has a DURABLE IDENTITY, following the #81 persistent-store lifecycle:
//   - INITIALIZE (first use only): create the journal folder, write its identity ops/store.json {Schema, StoreId}, then
//     record the same id in a MARKER in Lidarr's AppData (crescendarr-writer/journal-store.json {Schema, Root, StoreId,
//     CreatedUtc, Operations}). The marker lives in a different place from the journal root on purpose: it outlives a
//     vanished journal volume, and the journal outlives a lost AppData.
//   - REOPEN (every later use): the folder, its identity and the marker must exist and AGREE. Nothing is created.
//   - Records are parsed STRICTLY (W1 review A): exact schema version, required non-null fields, a 32-hex store id,
//     canonical lowercase UUID operation ids, no duplicates, no unknown fields, bounded record sizes. Anything else is
//     Unreadable. Operation folders must be UUID-named real directories (no links) inside the journal folder.
//   - Read is TYPED:
//       NeverUsed   no marker, and no journal folder (or an empty one: initialization never got past the folder);
//       Present     identity and marker agree, every indexed operation still has its folder, operation.json and journal;
//                   or initialization stopped after the identity (marker absent) BEFORE any operation existed;
//       Lost        the marker exists but the journal folder is gone, or an indexed operation (folder, operation.json or
//                   journal.json) is gone;
//       Unreadable  I/O or permission errors; corrupt, foreign or unsupported records; a marker naming another root; a
//                   folder WITHOUT the identity the marker expects (an empty replacement); a DIFFERENT identity (a
//                   substituted journal); an identity WITH operations but no marker (AppData lost, restored from an older
//                   backup, or another Lidarr instance: the index cannot be trusted, W1 review D); operations but neither
//                   identity nor marker (a pre-W1 store: migrated only by the explicit operator re-initialization).
//     Lost and Unreadable block every writer action. They are never "nothing to do", and an established journal or index
//     is never silently rebuilt as new or empty.
//   - OPERATION INDEX (append-only, in the marker): every operation id is recorded right after its write-ahead journal is
//     published and before any destructive step; every journal run (import, recovery, operator approval) re-ensures it.
//     Operation folders are never deleted by the writer. Marker updates are serialized in this process; cross-process
//     exclusion is the job of the writer reservation (docs/architecture/writer-ownership.md).
//   - Operator re-initialization (explicit, attested, bound to the inspected state): see Reinitialize.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public enum JournalRootStatus { Present, NeverUsed, Lost, Unreadable }

    public sealed record JournalRootRead(JournalRootStatus Status, IReadOnlyList<string> Operations, string Why, string? StoreId = null)
    {
        /// <summary>True when no writer action may proceed: the journal store cannot be trusted to show every operation.</summary>
        public bool Blocks => Status is JournalRootStatus.Lost or JournalRootStatus.Unreadable;

        /// <summary>Operation ids recorded in the index (a subset of, or equal to, the listed operation folders).</summary>
        public IReadOnlySet<string> Indexed { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    }

    public static class JournalRoot
    {
        public const string MarkerFolder = "crescendarr-writer";
        public const string MarkerName = "journal-store.json";
        public const string IdentityName = "store.json";
        public const int Schema = 1;
        public const long MaxIdentityBytes = 4 * 1024;
        public const long MaxMarkerBytes = 8 * 1024 * 1024;
        public const int MaxOperations = 100_000;

        private static readonly object MarkerSync = new object();

        private sealed record Marker(string Root, string StoreId, DateTime CreatedUtc, List<string> Operations);

        public static string OpsFolder(string root) => Path.Combine(root, "crescendarr", "ops");

        public static string MarkerPath(string appData) => Path.Combine(appData, MarkerFolder, MarkerName);

        public static string IdentityPath(string root) => Path.Combine(OpsFolder(root), IdentityName);

        /// <summary>
        /// This Lidarr instance's identity (local AppData). The journal identity records the instance that created it; only
        /// that instance may complete an unfinished initialization or reopen the store. A second instance (another host, a
        /// lost AppData) is refused, including when two instances initialize the same empty journal simultaneously.
        /// </summary>
        public static string InstancePath(string appData) => Path.Combine(appData, MarkerFolder, "instance.json");

        public static bool IsStoreId(string? value) => value is { Length: 32 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

        public static bool IsOperationId(string? value) =>
            value is { Length: 36 } && Guid.TryParseExact(value, "D", out var parsed) && parsed.ToString("D") == value;

        /// <summary>The library root recorded in this instance's marker (for warnings while the plugin is disabled), or null.</summary>
        public static string? RecordedRoot(string appData) => RecordedRoot(appData, out _);

        /// <summary>
        /// The recorded root, or null. <paramref name="unknown"/> is true when a marker exists but cannot be examined, read or
        /// parsed: the writer state is then UNKNOWN and must be treated as possibly unresolved (never as "nothing to warn").
        /// </summary>
        public static string? RecordedRoot(string appData, out bool unknown)
        {
            var path = MarkerPath(appData);
            var state = Disk.Probe(path);
            unknown = state is not Disk.PathState.Absent;
            if (state != Disk.PathState.File || !TryReadBounded(path, MaxMarkerBytes, out var text, out _) || !TryParseMarker(text!, out var marker, out _)) return null;
            unknown = false;
            return marker!.Root;
        }

        /// <summary>The journal root's state for <paramref name="root"/>, judged against the marker in <paramref name="appData"/>.</summary>
        public static JournalRootRead Read(string root, string appData) => Inspect(root, appData).Read;

        private sealed record Inspection(JournalRootRead Read, Marker? Marker, string? IdentityId, string? RawMarker, string? RawIdentity, IReadOnlyList<string> Folders);

        private static Inspection Inspect(string root, string appData)
        {
            var ops = OpsFolder(root);
            var markerPath = MarkerPath(appData);
            var markerState = Disk.Probe(markerPath);
            var folder = Disk.Probe(ops);
            Inspection Fail(JournalRootStatus status, string why, Marker? m = null, string? id = null, string? rawM = null, string? rawI = null, IReadOnlyList<string>? folders = null) =>
                new Inspection(Blocked(status, why), m, id, rawM, rawI, folders ?? Array.Empty<string>());

            if (markerState == Disk.PathState.Error || folder == Disk.PathState.Error)
                return Fail(JournalRootStatus.Unreadable, "the journal store or its marker cannot be examined (I/O error, stale mount or permission)");
            if (markerState == Disk.PathState.Directory) return Fail(JournalRootStatus.Unreadable, "the journal store marker is a folder");
            if (folder == Disk.PathState.File) return Fail(JournalRootStatus.Unreadable, "the journal store path is a file");

            Marker? marker = null;
            string? rawMarker = null;
            if (markerState == Disk.PathState.File)
            {
                if (!TryReadBounded(markerPath, MaxMarkerBytes, out rawMarker, out var why) || !TryParseMarker(rawMarker!, out marker, out why))
                    return Fail(JournalRootStatus.Unreadable, "the journal store marker is unreadable or invalid: " + why, rawM: rawMarker);
                if (!string.Equals(marker!.Root, Path.GetFullPath(root), StringComparison.Ordinal))
                    return Fail(JournalRootStatus.Unreadable, $"the journal store marker names another root ({marker.Root}): the configured root changed or was substituted", marker, rawM: rawMarker);
                if (folder == Disk.PathState.Absent)
                    return Fail(JournalRootStatus.Lost, "the journal store was in use but its folder is gone (a vanished, unmounted or replaced volume): interrupted operations may exist", marker, rawM: rawMarker);
            }

            if (folder == Disk.PathState.Absent)
                return new Inspection(new JournalRootRead(JournalRootStatus.NeverUsed, Array.Empty<string>(), "no operation has ever been started for this root"), null, null, null, null, Array.Empty<string>());

            if (Disk.HasLinkInChain(ops, root)) return Fail(JournalRootStatus.Unreadable, "the journal folder is reached through a link", marker, rawM: rawMarker);

            // Operation folders: UUID-named real directories only.
            List<string> folders;
            try
            {
                folders = Directory.GetDirectories(ops).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToList()!;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return Fail(JournalRootStatus.Unreadable, "the journal store cannot be listed: " + error.GetType().Name, marker, rawM: rawMarker);
            }

            foreach (var name in folders)
            {
                if (!IsOperationId(name)) return Fail(JournalRootStatus.Unreadable, $"the journal folder holds a foreign entry '{name}' (operation folders are UUIDs)", marker, rawM: rawMarker, folders: folders);
                if (Disk.HasLinkInChain(Path.Combine(ops, name), root)) return Fail(JournalRootStatus.Unreadable, $"operation folder {name} is a link", marker, rawM: rawMarker, folders: folders);
            }

            string? identityId = null;
            string? rawIdentity = null;
            switch (Disk.Probe(IdentityPath(root)))
            {
                case Disk.PathState.File:
                    if (!TryReadBounded(IdentityPath(root), MaxIdentityBytes, out rawIdentity, out var why) || !TryParseIdentity(rawIdentity!, out identityId, out var owner, out why))
                        return Fail(JournalRootStatus.Unreadable, "the journal store identity is unreadable or invalid: " + why, marker, rawM: rawMarker, rawI: rawIdentity, folders: folders);
                    if (!TryReadInstance(appData, out var local, out why))
                        return Fail(JournalRootStatus.Unreadable, "this instance's identity record is invalid: " + why, marker, identityId, rawMarker, rawIdentity, folders);
                    if (!string.Equals(owner, local, StringComparison.Ordinal))
                        return Fail(JournalRootStatus.Unreadable, $"the journal store belongs to another Lidarr instance ({owner}; this instance is {local ?? "not yet identified"}): one Lidarr host manages a library; a second instance, a simultaneous first initialization or a lost AppData is refused",
                            marker, identityId, rawMarker, rawIdentity, folders);
                    break;
                case Disk.PathState.Absent:
                    break;
                default:
                    return Fail(JournalRootStatus.Unreadable, "the journal store identity cannot be examined", marker, rawM: rawMarker, folders: folders);
            }

            if (marker != null)
            {
                if (identityId == null)
                    return Fail(JournalRootStatus.Unreadable, "the journal folder has no identity although one was recorded: it was replaced (for example an empty folder on a remounted volume)", marker, null, rawMarker, null, folders);
                if (!string.Equals(identityId, marker.StoreId, StringComparison.Ordinal))
                    return Fail(JournalRootStatus.Unreadable, $"the journal folder belongs to another journal store ({identityId}, expected {marker.StoreId}): it was substituted", marker, identityId, rawMarker, rawIdentity, folders);
            }
            else if (identityId != null && folders.Count > 0)
            {
                return Fail(JournalRootStatus.Unreadable, "the journal holds operations but the AppData marker with its operation index is missing (AppData lost, restored from an older backup, or another Lidarr instance): the index cannot be trusted", null, identityId, null, rawIdentity, folders);
            }
            else if (identityId == null && folders.Count > 0)
            {
                return Fail(JournalRootStatus.Unreadable, "the journal holds operations but has neither identity nor marker (a store from before W1, or an identity that was removed): migrate it explicitly with the operator re-initialization", null, null, null, null, folders);
            }
            else if (identityId == null)
            {
                // An empty folder without identity or marker: initialization never got past creating the folder.
                return new Inspection(new JournalRootRead(JournalRootStatus.NeverUsed, Array.Empty<string>(), "the journal folder is empty and was never initialized"), null, null, null, null, folders);
            }

            var indexed = new HashSet<string>(marker?.Operations ?? new List<string>(), StringComparer.Ordinal);
            foreach (var id in indexed.OrderBy(i => i, StringComparer.Ordinal))
            {
                var opRoot = Path.Combine(ops, id);
                var folderState = Disk.Probe(opRoot);
                var operationState = folderState == Disk.PathState.Directory ? Disk.Probe(Path.Combine(opRoot, "operation.json")) : Disk.PathState.Absent;
                var journalState = folderState == Disk.PathState.Directory ? Disk.Probe(Path.Combine(opRoot, "journal.json")) : Disk.PathState.Absent;
                if (folderState == Disk.PathState.Error || operationState == Disk.PathState.Error || journalState == Disk.PathState.Error)
                    return Fail(JournalRootStatus.Unreadable, $"operation {id} cannot be examined (I/O error, stale mount or permission)", marker, identityId, rawMarker, rawIdentity, folders);
                if (folderState != Disk.PathState.Directory || operationState != Disk.PathState.File || journalState != Disk.PathState.File)
                {
                    var what = folderState != Disk.PathState.Directory ? "folder" : operationState != Disk.PathState.File ? "operation record" : "journal";
                    return Fail(JournalRootStatus.Lost, $"operation {id} was recorded but its {what} is gone: its album may be in an interrupted state", marker, identityId, rawMarker, rawIdentity, folders);
                }
            }

            var state = marker != null ? "journal store present" : "journal store present (marker missing before any operation: initialization did not finish; completed on next use)";
            var read = new JournalRootRead(JournalRootStatus.Present, folders.Select(n => Path.Combine(ops, n)).ToList(), state, identityId) { Indexed = indexed };
            return new Inspection(read, marker, identityId, rawMarker, rawIdentity, folders);
        }

        /// <summary>
        /// Initialize (first use) or reopen the journal store of <paramref name="root"/> BEFORE an operation folder can be
        /// created. Initialization order: folder, identity, marker. Returns false (start no operation) when the store is lost
        /// or unreadable, or when anything cannot be recorded.
        /// </summary>
        public static bool MarkInUse(string root, string appData)
        {
            lock (MarkerSync)
            {
                var current = Inspect(root, appData);
                if (current.Read.Blocks) return false;
                try
                {
                    if (Disk.Probe(OpsFolder(root)) == Disk.PathState.Absent) Directory.CreateDirectory(OpsFolder(root));
                    var storeId = current.IdentityId;
                    if (storeId == null)
                    {
                        storeId = Guid.NewGuid().ToString("N");
                        // Atomic create, never overwritten: of two instances initializing simultaneously only one succeeds,
                        // and the other then reads an identity owned by another instance (Unreadable).
                        Disk.WriteDurable(IdentityPath(root), Encoding.UTF8.GetBytes(IdentityJson(storeId, EnsureInstance(appData))), replace: false);
                    }

                    if (current.Marker == null)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath(appData))!);
                        Disk.WriteDurable(MarkerPath(appData), Encoding.UTF8.GetBytes(MarkerJson(new Marker(Path.GetFullPath(root), storeId, DateTime.UtcNow, new List<string>()))), replace: false);
                    }

                    return Read(root, appData).Status == JournalRootStatus.Present;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// Append <paramref name="operationId"/> to the operation index (idempotent). Called after the operation's journal is
        /// published and before ANY destructive step, and again at the start of every journal run; false (do not proceed)
        /// when the store is not Present, the id is invalid, or the index cannot be written.
        /// </summary>
        public static bool RecordOperation(string root, string appData, string operationId)
        {
            if (!IsOperationId(operationId)) return false;
            lock (MarkerSync)
            {
                var current = Inspect(root, appData);
                if (current.Read.Status != JournalRootStatus.Present || current.Marker == null) return false;
                if (current.Marker.Operations.Contains(operationId, StringComparer.Ordinal)) return true;
                if (current.Marker.Operations.Count >= MaxOperations) return false;
                try
                {
                    var next = current.Marker with { Operations = current.Marker.Operations.Append(operationId).ToList() };
                    Disk.WriteDurable(MarkerPath(appData), Encoding.UTF8.GetBytes(MarkerJson(next)), replace: true);
                    return Inspect(root, appData).Marker?.Operations.Contains(operationId, StringComparer.Ordinal) == true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// The confirmation an operator must type to re-initialize THIS blocked store. It names the root and a token derived
        /// from the exact inspected state (status, reason, raw marker and identity bytes, operation folders): if anything
        /// changes between inspection and approval, the token no longer matches and nothing is done. Null when not blocked.
        /// </summary>
        public static string? ReinitializeConfirmation(string root, string appData)
        {
            var inspected = Inspect(root, appData);
            return inspected.Read.Blocks ? $"REINITIALIZE JOURNAL {Path.GetFullPath(root)} {StateToken(inspected)}" : null;
        }

        private static string StateToken(Inspection i)
        {
            var text = new StringBuilder();
            text.Append(i.Read.Status).Append('\n').Append(i.Read.Why).Append('\n')
                .Append(i.RawMarker ?? "<no marker>").Append('\n').Append(i.RawIdentity ?? "<no identity>").Append('\n')
                .Append(string.Join(",", i.Folders));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant()[..16];
        }

        /// <summary>
        /// EXPLICIT operator recovery after a Lost or Unreadable journal store (docs/operator-guide.md, "Journal store lost").
        /// Requires the exact confirmation from <see cref="ReinitializeConfirmation"/> (bound to the inspected state) and a
        /// written attestation, recorded as the operator's statement, not as proof. Conservative: refuses while storage cannot
        /// be examined, and refuses a journal folder holding a foreign identity (move it aside first). Never deletes anything:
        /// the old marker is archived with the attestation and the lost or unverifiable operation ids. The caller must ensure
        /// no writer execution can still exist (in-process: Lidarr's disk-access command queue; cross-process: the writer
        /// reservation).
        /// </summary>
        public static (bool Done, string Why) Reinitialize(string root, string appData, string confirmation, string attestation)
        {
            lock (MarkerSync)
            {
                var inspected = Inspect(root, appData);
                if (!inspected.Read.Blocks) return (false, $"the journal store is {inspected.Read.Status}: there is nothing to re-initialize");
                var expected = $"REINITIALIZE JOURNAL {Path.GetFullPath(root)} {StateToken(inspected)}";
                if (!string.Equals(confirmation, expected, StringComparison.Ordinal))
                    return (false, "the confirmation does not match the CURRENT inspected state of this journal store (read it again from the operator status)");
                if (string.IsNullOrWhiteSpace(attestation) || attestation.Trim().Length < 20)
                    return (false, "an attestation of at least 20 characters is required (what was verified in the library, by whom)");

                var ops = OpsFolder(root);
                var markerPath = MarkerPath(appData);
                var markerState = Disk.Probe(markerPath);
                var folder = Disk.Probe(ops);
                if (markerState is Disk.PathState.Error or Disk.PathState.Directory || folder is Disk.PathState.Error or Disk.PathState.File)
                    return (false, "the journal storage still cannot be examined (I/O error, permission, or a file or folder in the wrong place): fix access first");
                if (folder == Disk.PathState.Directory && Disk.HasLinkInChain(ops, root)) return (false, "the journal folder is reached through a link: fix it first");

                var identityState = folder == Disk.PathState.Directory ? Disk.Probe(IdentityPath(root)) : Disk.PathState.Absent;
                string? identityId = null;
                if (identityState == Disk.PathState.File &&
                    (!TryReadBounded(IdentityPath(root), MaxIdentityBytes, out var rawIdentity, out _) || !TryParseIdentity(rawIdentity!, out identityId, out _)))
                    return (false, "the journal folder holds an unreadable identity: move the folder aside, then retry");
                if (identityState is not (Disk.PathState.Absent or Disk.PathState.File)) return (false, "the journal store identity cannot be examined: fix access first");

                List<string> folders;
                try
                {
                    folders = folder == Disk.PathState.Directory ? Directory.GetDirectories(ops).Select(Path.GetFileName).ToList()! : new List<string>();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return (false, "the journal folder cannot be listed: " + error.GetType().Name);
                }

                if (folders.Any(n => !IsOperationId(n) || Disk.HasLinkInChain(Path.Combine(ops, n), root)))
                    return (false, "the journal folder holds foreign entries or links: move them aside, then retry");
                var marker = inspected.Marker;
                if (identityId != null && marker != null && !string.Equals(identityId, marker.StoreId, StringComparison.Ordinal))
                    return (false, $"the journal folder belongs to another journal store ({identityId}): move it aside, then retry");

                // Operations still provable (folder, operation record and journal present) stay indexed; the rest are lost.
                var keep = folders.Where(n => File.Exists(Path.Combine(ops, n, "operation.json")) && File.Exists(Path.Combine(ops, n, "journal.json")))
                    .OrderBy(n => n, StringComparer.Ordinal).ToList();
                var lost = (marker?.Operations ?? new List<string>()).Where(id => !keep.Contains(id, StringComparer.Ordinal)).ToList();
                var unpublished = folders.Except(keep, StringComparer.Ordinal).ToList();
                var storeId = identityId ?? Guid.NewGuid().ToString("N");
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(markerPath)!);
                    var archive = Path.Combine(Path.GetDirectoryName(markerPath)!, $"journal-store.reinitialized-{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}.json");
                    Disk.WriteDurable(archive, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        utc = DateTime.UtcNow, root = Path.GetFullPath(root), previousStatus = inspected.Read.Status.ToString(), previousWhy = inspected.Read.Why,
                        previousMarker = inspected.RawMarker, previousIdentity = inspected.RawIdentity, confirmation,
                        lostOperations = lost, keptOperations = keep, unpublishedFolders = unpublished,
                        indexKnown = marker != null, newStoreId = storeId, identityKept = identityId != null,
                        attestation = attestation.Trim(), note = "operator statement, not proof" + (marker == null ? "; the previous index was missing, so operations lost before this cannot be known" : string.Empty),
                    })), replace: false);

                    if (folder == Disk.PathState.Absent) Directory.CreateDirectory(ops);
                    var instance = EnsureInstance(appData);
                    if (identityId == null) Disk.WriteDurable(IdentityPath(root), Encoding.UTF8.GetBytes(IdentityJson(storeId, instance)), replace: false);
                    else Disk.WriteDurable(IdentityPath(root), Encoding.UTF8.GetBytes(IdentityJson(storeId, instance)), replace: true);   // explicit, attested adoption by this instance
                    var fresh = new Marker(Path.GetFullPath(root), storeId, DateTime.UtcNow, keep);
                    Disk.WriteDurable(markerPath, Encoding.UTF8.GetBytes(MarkerJson(fresh)), replace: markerState == Disk.PathState.File);
                    var after = Read(root, appData);
                    return after.Status == JournalRootStatus.Present
                        ? (true, $"journal store re-initialized (id {storeId}); lost operations acknowledged: [{string.Join(",", lost)}]; record archived: {archive}")
                        : (false, "re-initialization did not produce a present store: " + after.Why);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return (false, "re-initialization failed: " + error.GetType().Name);
                }
            }
        }

        // ------------------------------------------------------------------ strict records

        private static string IdentityJson(string storeId, string instanceId) => JsonSerializer.Serialize(new { Schema, StoreId = storeId, InstanceId = instanceId });

        /// <summary>This instance's id, or null when none was recorded yet; false when the record is invalid.</summary>
        private static bool TryReadInstance(string appData, out string? instanceId, out string why)
        {
            instanceId = null;
            why = string.Empty;
            switch (Disk.Probe(InstancePath(appData)))
            {
                case Disk.PathState.Absent:
                    return true;
                case Disk.PathState.File:
                    if (!TryReadBounded(InstancePath(appData), MaxIdentityBytes, out var text, out why) || !TryParseObject(text!, new[] { "Schema", "InstanceId" }, out var root, out why)) return false;
                    if (!SchemaOk(root, out why)) return false;
                    var id = root.GetProperty("InstanceId");
                    if (id.ValueKind != JsonValueKind.String || !IsStoreId(id.GetString())) { why = "InstanceId is missing or not 32 lowercase hex characters"; return false; }
                    instanceId = id.GetString();
                    return true;
                default:
                    why = "the instance record cannot be examined";
                    return false;
            }
        }

        /// <summary>This instance's id, created (atomically, never overwritten) on first use.</summary>
        private static string EnsureInstance(string appData)
        {
            if (!TryReadInstance(appData, out var existing, out var why)) throw new IOException("invalid instance record: " + why);
            if (existing != null) return existing;
            Directory.CreateDirectory(Path.GetDirectoryName(InstancePath(appData))!);
            try
            {
                Disk.WriteDurable(InstancePath(appData), Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { Schema, InstanceId = Guid.NewGuid().ToString("N") })), replace: false);
            }
            catch (IOException) when (Disk.Probe(InstancePath(appData)) == Disk.PathState.File)
            {
                // Created concurrently in this AppData: use the one that won.
            }

            if (!TryReadInstance(appData, out var created, out why) || created == null) throw new IOException("instance record not readable after creation: " + why);
            return created;
        }

        private static string MarkerJson(Marker m) =>
            JsonSerializer.Serialize(new { Schema, m.Root, m.StoreId, CreatedUtc = m.CreatedUtc.ToUniversalTime().ToString("O"), m.Operations });

        internal static bool TryReadBounded(string path, long max, out string? text, out string why)
        {
            text = null;
            try
            {
                var length = new FileInfo(path).Length;
                if (length == 0) { why = "empty record"; return false; }
                if (length > max) { why = $"record too large ({length} bytes, limit {max})"; return false; }
                text = File.ReadAllText(path, Encoding.UTF8);
                why = string.Empty;
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                why = error.GetType().Name;
                return false;
            }
        }

        private static bool TryParseIdentity(string text, out string? storeId, out string why) => TryParseIdentity(text, out storeId, out _, out why);

        private static bool TryParseIdentity(string text, out string? storeId, out string? instanceId, out string why)
        {
            storeId = null;
            instanceId = null;
            if (!TryParseObject(text, new[] { "Schema", "StoreId", "InstanceId" }, out var root, out why)) return false;
            if (!SchemaOk(root, out why)) return false;
            var id = root.GetProperty("StoreId");
            if (id.ValueKind != JsonValueKind.String || !IsStoreId(id.GetString())) { why = "StoreId is missing or not 32 lowercase hex characters"; return false; }
            var owner = root.GetProperty("InstanceId");
            if (owner.ValueKind != JsonValueKind.String || !IsStoreId(owner.GetString())) { why = "InstanceId is missing or not 32 lowercase hex characters"; return false; }
            storeId = id.GetString();
            instanceId = owner.GetString();
            return true;
        }

        private static bool TryParseMarker(string text, out Marker? marker, out string why)
        {
            marker = null;
            if (!TryParseObject(text, new[] { "Schema", "Root", "StoreId", "CreatedUtc", "Operations" }, out var root, out why)) return false;
            if (!SchemaOk(root, out why)) return false;
            var r = root.GetProperty("Root");
            if (r.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(r.GetString()) || !Path.IsPathFullyQualified(r.GetString()!)) { why = "Root is missing or not an absolute path"; return false; }
            var id = root.GetProperty("StoreId");
            if (id.ValueKind != JsonValueKind.String || !IsStoreId(id.GetString())) { why = "StoreId is missing or not 32 lowercase hex characters"; return false; }
            var created = root.GetProperty("CreatedUtc");
            if (created.ValueKind != JsonValueKind.String || !created.TryGetDateTime(out var createdUtc)) { why = "CreatedUtc is missing or not a timestamp"; return false; }
            var ops = root.GetProperty("Operations");
            if (ops.ValueKind != JsonValueKind.Array) { why = "Operations is missing or not an array"; return false; }
            var list = new List<string>();
            foreach (var item in ops.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || !IsOperationId(item.GetString())) { why = "the operation index holds an invalid operation id"; return false; }
                list.Add(item.GetString()!);
            }

            if (list.Count > MaxOperations) { why = "the operation index is too large"; return false; }
            if (list.Distinct(StringComparer.Ordinal).Count() != list.Count) { why = "the operation index holds duplicate ids"; return false; }
            marker = new Marker(r.GetString()!, id.GetString()!, createdUtc.ToUniversalTime(), list);
            return true;
        }

        private static bool SchemaOk(JsonElement root, out string why)
        {
            var s = root.GetProperty("Schema");
            if (s.ValueKind != JsonValueKind.Number || !s.TryGetInt32(out var v) || v != Schema) { why = "unsupported or missing Schema (expected 1)"; return false; }
            why = string.Empty;
            return true;
        }

        /// <summary>A JSON object holding EXACTLY <paramref name="required"/> (all present, none null, nothing else).</summary>
        internal static bool TryParseObject(string text, IReadOnlyCollection<string> required, out JsonElement root, out string why)
        {
            root = default;
            try
            {
                using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 8 });
                if (document.RootElement.ValueKind != JsonValueKind.Object) { why = "not a JSON object"; return false; }
                var names = document.RootElement.EnumerateObject().Select(p => p.Name).ToList();
                if (names.Distinct(StringComparer.Ordinal).Count() != names.Count) { why = "duplicate fields"; return false; }
                var missing = required.Where(r => !names.Contains(r, StringComparer.Ordinal)).ToList();
                if (missing.Count > 0) { why = "missing fields: " + string.Join(",", missing); return false; }
                var unknown = names.Where(n => !required.Contains(n, StringComparer.Ordinal)).ToList();
                if (unknown.Count > 0) { why = "unknown fields: " + string.Join(",", unknown); return false; }
                if (document.RootElement.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.Null)) { why = "null fields"; return false; }
                root = document.RootElement.Clone();
                why = string.Empty;
                return true;
            }
            catch (JsonException error)
            {
                why = "malformed JSON (" + error.GetType().Name + ")";
                return false;
            }
        }

        private static JournalRootRead Blocked(JournalRootStatus status, string why) => new JournalRootRead(status, Array.Empty<string>(), why);
    }
}
