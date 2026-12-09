using System.Text.Json;
using NzbDrone.Core.Plugins.Crescendarr;

// W1: the writer's journal store is read TYPED and STRICTLY. Lost and unreadable stores block everything; only a store
// that was never used may mean "nothing to recover". Writer prototype only (write-enabled stays NO-GO).
internal static class JournalRootSpecs
{
    private const string A = "a1111111-1111-4111-8111-11111111111a";
    private const string B = "b2222222-2222-4222-8222-22222222222b";
    private const string C = "c3333333-3333-4333-8333-33333333333c";

    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("W1 journal root: never used is the only 'nothing to recover'; a used store whose folder vanished is LOST and blocks", NeverUsedVersusLost),
        ("W1 journal identity: replacement, substitution, partial initialization, LOST MARKER with operations, legacy stores", Identity),
        ("W1 strict records: missing/null fields, bad ids, unsupported schema, unknown fields, duplicates, truncation, size bounds", StrictRecords),
        ("W1 operation index: deleting ONE operation (folder, operation record or journal) is Lost; ids must be UUIDs", OperationIndex),
        ("W1 operation records: outcome, resolution, operation and review records must VALIDATE; existence proves nothing", Records),
        ("W1 crash states: every point of the initialization sequence reopens safely; a torn marker blocks", CrashStates),
        ("W1 independent processes: initialize, index and loss are seen identically by separate restarted processes", IndependentProcesses),
        ("W1 operator re-initialization: bound to the INSPECTED state; attested; conservative; archives, never deletes", Reinitialization),
        ("W1 concurrency: simultaneous index updates in one process are all recorded exactly once", ConcurrentIndex),
        ("release: a corrupt or unreadable AppData marker reports UNKNOWN (never 'nothing to warn about')", RecordedRootStates),
        ("W1 instances: one Lidarr instance owns a journal; simultaneous first initialization by two instances never yields two owners", Instances),
        ("W1 journal root: unreadable (permission, corrupt or foreign marker, file in place) blocks", Unreadable),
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
        public string Marker => JournalRoot.MarkerPath(AppData);

        public JournalRootStatus Status => JournalRoot.Read(Root, AppData).Status;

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

    /// <summary>A PUBLISHED operation: folder, a valid operation.json and the journal (as the executor writes them).</summary>
    private static string Publish(Box box, string id, int albumId = 1)
    {
        var op = Path.Combine(box.Ops, id);
        Directory.CreateDirectory(op);
        File.WriteAllText(Path.Combine(op, "operation.json"), JsonSerializer.Serialize(new { operationId = id, planId = "plan-" + id, albumId }));
        File.WriteAllText(Path.Combine(op, "journal.json"), "{}");
        return op;
    }

    private static void WriteMarker(Box box, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(box.Marker)!);
        File.WriteAllText(box.Marker, json);
    }

    private static string RootJson(Box box) => JsonSerializer.Serialize(Path.GetFullPath(box.Root));

    /// <summary>This box's instance id (created as the plugin would, if absent).</summary>
    private static string Instance(Box box)
    {
        var path = JournalRoot.InstancePath(box.AppData);
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{\"Schema\":1,\"InstanceId\":\"" + Guid.NewGuid().ToString("N") + "\"}");
        }

        return JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("InstanceId").GetString()!;
    }

    private static string IdentityJson(Box box, string storeId, string extra = "") =>
        "{\"Schema\":1,\"StoreId\":\"" + storeId + "\",\"InstanceId\":\"" + Instance(box) + "\"" + extra + "}";

    private static void NeverUsedVersusLost()
    {
        using var box = new Box();
        var fresh = JournalRoot.Read(box.Root, box.AppData);
        Check(fresh.Status == JournalRootStatus.NeverUsed && !fresh.Blocks && fresh.Operations.Count == 0, "a never-used store: nothing to recover, nothing blocked");
        Check(JournalRoot.MarkInUse(box.Root, box.AppData) && File.Exists(box.Marker), "the marker is recorded before the first operation");
        var empty = JournalRoot.Read(box.Root, box.AppData);
        Check(empty.Status == JournalRootStatus.Present && empty.Operations.Count == 0, "marked, refused before any operation: present and empty, never lost (M18 three-guards regression)");
        Publish(box, B);
        Publish(box, A);
        var present = JournalRoot.Read(box.Root, box.AppData);
        Check(present.Status == JournalRootStatus.Present && present.Operations.Select(Path.GetFileName).SequenceEqual(new[] { A, B }), "a used store lists its operations in order");
        Check(JournalRoot.MarkInUse(box.Root, box.AppData), "marking again is harmless");

        Directory.Delete(Path.Combine(box.Root, "crescendarr"), recursive: true);   // the journal volume vanished
        var lost = JournalRoot.Read(box.Root, box.AppData);
        Check(lost.Status == JournalRootStatus.Lost && lost.Blocks && lost.Operations.Count == 0, "the folder is gone after use: LOST, blocking, never 'no operations'");
        Check(!JournalRoot.MarkInUse(box.Root, box.AppData), "a lost store is never silently re-marked: no new operation can start");
    }

    private static void Identity()
    {
        using (var box = new Box())
        {
            Check(JournalRoot.MarkInUse(box.Root, box.AppData), "initialize");
            Check(JournalRoot.Read(box.Root, box.AppData).StoreId is { } id && JournalRoot.IsStoreId(id), "the journal folder carries a 32-hex identity");
            Directory.Delete(box.Ops, recursive: true);
            Directory.CreateDirectory(box.Ops);   // an empty replacement
            var replaced = JournalRoot.Read(box.Root, box.AppData);
            Check(replaced.Status == JournalRootStatus.Unreadable && replaced.Why.Contains("replaced", StringComparison.Ordinal), "an empty replacement is never a new journal: " + replaced.Why);
            Check(!JournalRoot.MarkInUse(box.Root, box.AppData) && !File.Exists(JournalRoot.IdentityPath(box.Root)), "and it is never silently initialized");
        }

        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            File.WriteAllText(JournalRoot.IdentityPath(box.Root), IdentityJson(box, new string('9', 32)));
            var substituted = JournalRoot.Read(box.Root, box.AppData);
            Check(substituted.Status == JournalRootStatus.Unreadable && substituted.Why.Contains("substituted", StringComparison.Ordinal), "a substituted journal blocks: " + substituted.Why);
        }

        // Partial initialization BEFORE any operation: identity written, process died before the marker.
        using (var box = new Box())
        {
            Directory.CreateDirectory(box.Ops);
            File.WriteAllText(JournalRoot.IdentityPath(box.Root), IdentityJson(box, new string('a', 32)));
            Check(box.Status == JournalRootStatus.Present, "identity without marker and WITHOUT operations is incomplete initialization");
            Check(JournalRoot.MarkInUse(box.Root, box.AppData) && JournalRoot.Read(box.Root, box.AppData).StoreId == new string('a', 32), "the next use completes the marker from the folder's id");
        }

        // W1 review D: the AppData marker of an ESTABLISHED journal is lost (AppData lost or restored from an older backup,
        // or another Lidarr instance). The operation index must never be rebuilt as empty.
        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            Publish(box, A);
            JournalRoot.RecordOperation(box.Root, box.AppData, A);
            File.Delete(box.Marker);
            var lostMarker = JournalRoot.Read(box.Root, box.AppData);
            Check(lostMarker.Status == JournalRootStatus.Unreadable && lostMarker.Why.Contains("index cannot be trusted", StringComparison.Ordinal), "a lost marker with operations blocks: " + lostMarker.Why);
            Check(!JournalRoot.MarkInUse(box.Root, box.AppData) && !File.Exists(box.Marker), "MarkInUse never recreates an empty index for it");
            Check(!JournalRoot.RecordOperation(box.Root, box.AppData, B), "and nothing can be indexed");
        }

        // A pre-W1 store (operations, neither identity nor marker): never migrated implicitly.
        using (var box = new Box())
        {
            Publish(box, A);
            var legacy = JournalRoot.Read(box.Root, box.AppData);
            Check(legacy.Status == JournalRootStatus.Unreadable && legacy.Why.Contains("before W1", StringComparison.Ordinal), "a legacy store blocks until migrated explicitly: " + legacy.Why);
            Check(!JournalRoot.MarkInUse(box.Root, box.AppData), "no implicit migration");
        }

        // An EMPTY folder without identity or marker: initialization never got past the folder.
        using (var box = new Box())
        {
            Directory.CreateDirectory(box.Ops);
            Check(box.Status == JournalRootStatus.NeverUsed && JournalRoot.MarkInUse(box.Root, box.AppData), "an empty uninitialized folder initializes normally");
        }
    }

    private static void StrictRecords()
    {
        void MarkerCase(string label, Func<Box, string> json)
        {
            using var box = new Box();
            JournalRoot.MarkInUse(box.Root, box.AppData);
            File.WriteAllText(box.Marker, json(box));
            var read = JournalRoot.Read(box.Root, box.AppData);
            Check(read.Status == JournalRootStatus.Unreadable && read.Blocks, $"marker {label}: blocks ({read.Status}: {read.Why})");
            Check(!JournalRoot.MarkInUse(box.Root, box.AppData) && !JournalRoot.RecordOperation(box.Root, box.AppData, A), $"marker {label}: no operation can start or be indexed");
        }

        string Id(Box b) => JournalRoot.Read(b.Root, b.AppData).StoreId ?? new string('0', 32);
        string Valid(Box b, string ops = "[]", string schema = "1", string extra = "") =>
            "{\"Schema\":" + schema + ",\"Root\":" + RootJson(b) + ",\"StoreId\":\"" + Id(b) + "\",\"CreatedUtc\":\"2026-12-06T00:00:00Z\",\"Operations\":" + ops + extra + "}";

        // Control: a hand-written valid marker reads Present.
        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            File.WriteAllText(box.Marker, Valid(box));
            Check(box.Status == JournalRootStatus.Present, "control: a valid hand-written marker is accepted");
        }

        MarkerCase("missing StoreId", b => "{\"Schema\":1,\"Root\":" + RootJson(b) + ",\"CreatedUtc\":\"2026-12-06T00:00:00Z\",\"Operations\":[]}");
        MarkerCase("null StoreId", b => "{\"Schema\":1,\"Root\":" + RootJson(b) + ",\"StoreId\":null,\"CreatedUtc\":\"2026-12-06T00:00:00Z\",\"Operations\":[]}");
        MarkerCase("uppercase StoreId", b => Valid(b).Replace(Id(b), Id(b).ToUpperInvariant()));
        MarkerCase("missing Operations", b => "{\"Schema\":1,\"Root\":" + RootJson(b) + ",\"StoreId\":\"" + Id(b) + "\",\"CreatedUtc\":\"2026-12-06T00:00:00Z\"}");
        MarkerCase("null Operations", b => Valid(b, "null"));
        MarkerCase("unsupported schema 2", b => Valid(b, schema: "2"));
        MarkerCase("schema as string", b => Valid(b, schema: "\"1\""));
        MarkerCase("unknown field", b => Valid(b, extra: ",\"Owner\":\"someone\""));
        MarkerCase("non-UUID operation id", b => Valid(b, "[\"op-1\"]"));
        MarkerCase("path-escaping operation id", b => Valid(b, "[\"../a1111111-1111-4111-8111-11111111111a\"]"));
        MarkerCase("uppercase UUID", b => Valid(b, "[\"" + A.ToUpperInvariant() + "\"]"));
        MarkerCase("duplicate ids", b => Valid(b, "[\"" + A + "\",\"" + A + "\"]"));
        MarkerCase("relative Root", b => Valid(b).Replace(RootJson(b), "\"root\""));
        MarkerCase("truncated", b => Valid(b)[..40]);
        MarkerCase("empty file", _ => string.Empty);
        MarkerCase("array instead of object", _ => "[]");
        MarkerCase("oversized (above 8 MiB)", b => Valid(b, extra: ",\"Pad\":\"" + new string('x', 8 * 1024 * 1024) + "\""));

        void IdentityCase(string label, Func<Box, string> json)
        {
            using var box = new Box();
            JournalRoot.MarkInUse(box.Root, box.AppData);
            var id = JournalRoot.Read(box.Root, box.AppData).StoreId!;
            File.WriteAllText(JournalRoot.IdentityPath(box.Root), IdentityJson(box, id));
            Check(box.Status == JournalRootStatus.Present, $"identity {label}: control is Present");
            File.WriteAllText(JournalRoot.IdentityPath(box.Root), json(box).Replace("ID", id, StringComparison.Ordinal));
            Check(box.Status == JournalRootStatus.Unreadable, $"identity {label}: blocks");
        }

        IdentityCase("missing StoreId", b => "{\"Schema\":1,\"InstanceId\":\"" + Instance(b) + "\"}");
        IdentityCase("missing InstanceId", _ => "{\"Schema\":1,\"StoreId\":\"ID\"}");
        IdentityCase("another instance", _ => "{\"Schema\":1,\"StoreId\":\"ID\",\"InstanceId\":\"" + new string('e', 32) + "\"}");
        IdentityCase("schema 0", b => IdentityJson(b, "ID").Replace("\"Schema\":1", "\"Schema\":0", StringComparison.Ordinal));
        IdentityCase("short StoreId", b => IdentityJson(b, "abc"));
        IdentityCase("unknown field", b => IdentityJson(b, "ID", ",\"X\":1"));
        IdentityCase("oversized", b => IdentityJson(b, "ID", ",\"Pad\":\"" + new string('x', 5000) + "\""));

        // Foreign entries in the journal folder (confinement of operation ids).
        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            Directory.CreateDirectory(Path.Combine(box.Ops, "not-an-operation"));
            Check(box.Status == JournalRootStatus.Unreadable, "a non-UUID folder in the journal blocks");
        }
    }

    private static void OperationIndex()
    {
        using var box = new Box();
        Check(!JournalRoot.RecordOperation(box.Root, box.AppData, A), "nothing is recorded before the store is initialized");
        JournalRoot.MarkInUse(box.Root, box.AppData);
        Check(!JournalRoot.RecordOperation(box.Root, box.AppData, "op-1") && !JournalRoot.RecordOperation(box.Root, box.AppData, A.ToUpperInvariant()), "only canonical UUIDs are indexed");
        var a = Publish(box, A);
        var b = Publish(box, B);
        var c = Publish(box, C);
        Check(JournalRoot.RecordOperation(box.Root, box.AppData, A) && JournalRoot.RecordOperation(box.Root, box.AppData, B) && JournalRoot.RecordOperation(box.Root, box.AppData, C), "record");
        Check(JournalRoot.RecordOperation(box.Root, box.AppData, A), "recording twice is idempotent");
        var present = JournalRoot.Read(box.Root, box.AppData);
        Check(present.Status == JournalRootStatus.Present && present.Indexed.SetEquals(new[] { A, B, C }), "all three indexed");

        File.Delete(Path.Combine(c, "operation.json"));
        var noMeta = JournalRoot.Read(box.Root, box.AppData);
        Check(noMeta.Status == JournalRootStatus.Lost && noMeta.Why.Contains(C, StringComparison.Ordinal) && noMeta.Why.Contains("operation record", StringComparison.Ordinal), "an indexed operation without its operation record is LOST: " + noMeta.Why);
        File.WriteAllText(Path.Combine(c, "operation.json"), JsonSerializer.Serialize(new { operationId = C, planId = "p", albumId = 1 }));
        File.Delete(Path.Combine(b, "journal.json"));
        Check(box.Status == JournalRootStatus.Lost, "an indexed operation without its journal is LOST (never Unpublished)");
        Directory.Delete(b, recursive: true);
        Check(box.Status == JournalRootStatus.Lost, "an indexed operation whose folder was deleted is LOST");
        Check(!JournalRoot.MarkInUse(box.Root, box.AppData) && !JournalRoot.RecordOperation(box.Root, box.AppData, Guid.NewGuid().ToString("D")), "no new operation while one is lost");
    }

    private static void Records()
    {
        using var box = new Box();
        JournalRoot.MarkInUse(box.Root, box.AppData);
        var op = Publish(box, A, albumId: 7);
        Check(OperationRecords.Operation(op, out var album, out _) == RecordState.Valid && album == 7, "a valid operation record names its album");
        Check(OperationRecords.Outcome(op, out _, out _) == RecordState.Absent && OperationRecords.Resolution(op, out _) == RecordState.Absent, "absent records are Absent");

        RecordState Outcome(object value)
        {
            File.WriteAllText(Path.Combine(op, "outcome.json"), JsonSerializer.Serialize(value));
            return OperationRecords.Outcome(op, out _, out _);
        }

        Check(Outcome(new { operationId = A, outcome = "Completed", operationComplete = true, downloadSettled = false, utc = "2026-12-06T00:00:00Z" }) == RecordState.Valid, "control: a valid outcome");
        Check(Outcome(new { outcome = "Completed", operationComplete = true, downloadSettled = false, utc = "2026-12-06T00:00:00Z" }) == RecordState.Invalid, "an outcome without operationId is invalid");
        Check(Outcome(new { operationId = B, outcome = "Completed", operationComplete = true, downloadSettled = false, utc = "2026-12-06T00:00:00Z" }) == RecordState.Invalid, "an outcome naming another operation is invalid");
        Check(Outcome(new { operationId = A, outcome = (string?)null, operationComplete = true, downloadSettled = false, utc = "2026-12-06T00:00:00Z" }) == RecordState.Invalid, "a null outcome is invalid");
        Check(Outcome(new { operationId = A, outcome = "Completed", operationComplete = false, downloadSettled = false, utc = "2026-12-06T00:00:00Z" }) == RecordState.Invalid, "operationComplete contradicting the outcome is invalid");
        Check(Outcome(new { operationId = A, outcome = "Done", operationComplete = false, downloadSettled = false, utc = "2026-12-06T00:00:00Z" }) == RecordState.Invalid, "an unknown outcome is invalid");
        Check(Outcome(new { operationId = A, outcome = "Completed", operationComplete = true, downloadSettled = true, utc = "2026-12-06T00:00:00Z" }) == RecordState.Invalid, "a settlement claim is invalid");
        File.WriteAllText(Path.Combine(op, "outcome.json"), "{\"operationId\":\"" + A + "\",\"outco");
        Check(OperationRecords.Outcome(op, out _, out _) == RecordState.Invalid, "a truncated outcome is invalid");
        File.Delete(Path.Combine(op, "outcome.json"));

        RecordState Resolution(object value)
        {
            File.WriteAllText(Path.Combine(op, "resolution.json"), JsonSerializer.Serialize(value));
            return OperationRecords.Resolution(op, out _);
        }

        Check(Resolution(new { resolvedBy = "operator", operationId = A, journalGeneration = 4, snapshotDigest = "d", importCompleted = false, downloadSettled = false }) == RecordState.Valid, "control: a valid resolution");
        Check(Resolution(new { }) == RecordState.Invalid, "an empty resolution never releases the album block");
        Check(Resolution(new { resolvedBy = "operator", operationId = B, journalGeneration = 4, snapshotDigest = "d", importCompleted = false, downloadSettled = false }) == RecordState.Invalid, "a resolution naming another operation is invalid");
        Check(Resolution(new { resolvedBy = "operator", operationId = A, journalGeneration = 4, snapshotDigest = "", importCompleted = false, downloadSettled = false }) == RecordState.Invalid, "a resolution without digest is invalid");
        File.Delete(Path.Combine(op, "resolution.json"));

        // M32: an operator re-verification record supersedes the review outcome only when it validates strictly.
        RecordState Reverified(object value)
        {
            File.WriteAllText(Path.Combine(op, OperationRecords.ReverifiedFile), JsonSerializer.Serialize(value));
            return OperationRecords.Reverified(op, out _);
        }

        Check(OperationRecords.Reverified(op, out _) == RecordState.Absent, "an absent re-verification is Absent");
        object Good(string? id = null, string action = "reverify", bool imported = true, bool settled = false, long generation = 4, string previous = "RequiresReview", string? utc = "2026-12-09T00:00:00Z") =>
            new { operationId = id ?? A, verifiedBy = "operator", action, journalGeneration = generation, snapshotDigest = "d", previousOutcome = previous, importCompleted = imported, downloadSettled = settled, utc };
        Check(Reverified(Good()) == RecordState.Valid, "control: a valid re-verification");
        Check(Reverified(new { }) == RecordState.Invalid, "an empty re-verification never completes an operation");
        Check(Reverified(Good(id: B)) == RecordState.Invalid, "a re-verification naming another operation is invalid");
        Check(Reverified(Good(action: "resolve")) == RecordState.Invalid, "another action is invalid");
        Check(Reverified(Good(imported: false)) == RecordState.Invalid, "a re-verification that does not claim the import is invalid");
        Check(Reverified(Good(settled: true)) == RecordState.Invalid, "a settlement claim is invalid");
        Check(Reverified(Good(generation: 1)) == RecordState.Invalid, "a first-generation journal was never reviewed");
        Check(Reverified(Good(previous: "Completed")) == RecordState.Invalid, "only a reviewed operation is re-verified");
        Check(Reverified(Good(utc: null)) == RecordState.Invalid, "a re-verification without time is invalid");
        File.WriteAllText(Path.Combine(op, OperationRecords.ReverifiedFile), "{\"operationId\":\"" + A + "\",\"verif");
        Check(OperationRecords.Reverified(op, out _) == RecordState.Invalid, "a truncated re-verification is invalid");
        File.Delete(Path.Combine(op, OperationRecords.ReverifiedFile));
        File.WriteAllText(Path.Combine(op, "outcome.json"), JsonSerializer.Serialize(new { operationId = A, outcome = "RequiresReview", operationComplete = false, downloadSettled = false, detail = "why", utc = "2026-12-06T00:00:00Z" }));
        Check(OperationRecords.OutcomeDetail(op) == "why", "the outcome's detail is read for the re-verification gate");
        File.Delete(Path.Combine(op, "outcome.json"));
        Check(OperationRecords.OutcomeDetail(op) == null, "no outcome, no detail");

        File.WriteAllText(Path.Combine(op, "operation.json"), JsonSerializer.Serialize(new { operationId = A, planId = "p", albumId = (int?)null }));
        Check(OperationRecords.Operation(op, out _, out _) == RecordState.Invalid, "an operation record with a null album is invalid");
        File.WriteAllText(Path.Combine(op, "operation.json"), JsonSerializer.Serialize(new { operationId = B, planId = "p", albumId = 7 }));
        Check(OperationRecords.Operation(op, out _, out _) == RecordState.Invalid, "an operation record naming another operation is invalid");
        File.WriteAllText(Path.Combine(op, "review.json"), "{\"status\":\"Whatever\"}");
        Check(OperationRecords.Review(op, out _, out _) == RecordState.Invalid, "an unknown review status is invalid");
    }

    private static void CrashStates()
    {
        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            Publish(box, A);
            JournalRoot.RecordOperation(box.Root, box.AppData, A);
            var before = File.ReadAllText(box.Marker);
            File.WriteAllText(box.Marker + ".tmp-crash", "{ torn");
            Check(File.ReadAllText(box.Marker) == before && box.Status == JournalRootStatus.Present, "a leftover partial write does not change the marker");
            Directory.Delete(Path.Combine(box.Ops, A), recursive: true);
            Check(box.Status == JournalRootStatus.Lost, "and the recorded index still protects the operation");
        }

        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            File.WriteAllText(box.Marker, "{\"Schema\":1,\"Ro");
            Check(box.Status == JournalRootStatus.Unreadable && !JournalRoot.MarkInUse(box.Root, box.AppData), "a torn marker blocks and is never overwritten");
        }

        // Published but not yet indexed (crash between publication and indexing): present, and indexable on the next run.
        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            Publish(box, A);
            var read = JournalRoot.Read(box.Root, box.AppData);
            Check(read.Status == JournalRootStatus.Present && !read.Indexed.Contains(A) && read.Operations.Count == 1, "an unindexed published operation is still listed");
            Check(JournalRoot.RecordOperation(box.Root, box.AppData, A) && JournalRoot.Read(box.Root, box.AppData).Indexed.Contains(A), "the next journal run indexes it before any destructive step");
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
        Publish(box, A);
        Check(Child("record", box, A) == "True", "process B records an operation");
        Check(Child("read", box) == "Present", "process C reopens it");
        Directory.Delete(Path.Combine(box.Ops, A), recursive: true);
        Check(Child("read", box) == "Lost" && Child("mark", box) == "False", "process D sees the deleted operation as lost and starts nothing");
        File.Delete(box.Marker);
        Publish(box, B);
        Check(Child("read", box) == "Unreadable" && Child("mark", box) == "False", "process E sees operations without a marker and never rebuilds an empty index");
    }

    private static void Reinitialization()
    {
        const string Attest = "operator verified every album of the library on 2026-12-06";

        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            Check(JournalRoot.ReinitializeConfirmation(box.Root, box.AppData) == null, "a healthy store offers no re-initialization");
            Check(!JournalRoot.Reinitialize(box.Root, box.AppData, "REINITIALIZE JOURNAL " + Path.GetFullPath(box.Root), Attest).Done, "a Present store is never re-initialized");
            Directory.Delete(box.Ops, recursive: true);
            var phrase = JournalRoot.ReinitializeConfirmation(box.Root, box.AppData)!;
            Check(phrase.StartsWith("REINITIALIZE JOURNAL " + Path.GetFullPath(box.Root) + " ", StringComparison.Ordinal), "the confirmation names the root and a state token");
            Check(!JournalRoot.Reinitialize(box.Root, box.AppData, "REINITIALIZE JOURNAL " + Path.GetFullPath(box.Root), Attest).Done, "a root-only phrase is refused (not bound to the state)");
            Check(!JournalRoot.Reinitialize(box.Root, box.AppData, phrase, "ok").Done, "an attestation is required");

            // The state changes between inspection and approval: the old confirmation no longer applies.
            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(box.Marker))!;
            node["Operations"] = new System.Text.Json.Nodes.JsonArray(A);
            File.WriteAllText(box.Marker, node.ToJsonString());
            Check(!JournalRoot.Reinitialize(box.Root, box.AppData, phrase, Attest).Done, "a confirmation for an earlier inspected state is refused");
            Check(box.Status == JournalRootStatus.Lost, "refusals change nothing");

            var fresh = JournalRoot.ReinitializeConfirmation(box.Root, box.AppData)!;
            var (done, why) = JournalRoot.Reinitialize(box.Root, box.AppData, fresh, Attest);
            var archives = Directory.GetFiles(Path.GetDirectoryName(box.Marker)!, "journal-store.reinitialized-*.json");
            Check(done && box.Status == JournalRootStatus.Present && archives.Length == 1 && File.ReadAllText(archives[0]).Contains("verified every album", StringComparison.Ordinal),
                "a lost store is re-initialized with the CURRENT confirmation, attestation archived: " + why);
        }

        // One lost operation: identity kept, the surviving operation stays indexed, the lost id is acknowledged.
        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            var id = JournalRoot.Read(box.Root, box.AppData).StoreId;
            Publish(box, A);
            Publish(box, B);
            JournalRoot.RecordOperation(box.Root, box.AppData, A);
            JournalRoot.RecordOperation(box.Root, box.AppData, B);
            Directory.Delete(Path.Combine(box.Ops, B), recursive: true);
            var (done, why) = JournalRoot.Reinitialize(box.Root, box.AppData, JournalRoot.ReinitializeConfirmation(box.Root, box.AppData)!, Attest);
            Check(done && why.Contains($"[{B}]", StringComparison.Ordinal) && JournalRoot.Read(box.Root, box.AppData).StoreId == id, "identity kept; the lost operation acknowledged: " + why);
            Directory.Delete(Path.Combine(box.Ops, A), recursive: true);
            Check(box.Status == JournalRootStatus.Lost, "the surviving operation is still protected by the index");
        }

        // A lost marker with operations: re-initialization keeps the identity and indexes every PROVABLE operation.
        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            var id = JournalRoot.Read(box.Root, box.AppData).StoreId;
            Publish(box, A);
            Directory.CreateDirectory(Path.Combine(box.Ops, B));   // unpublished (no records)
            File.Delete(box.Marker);
            var (done, why) = JournalRoot.Reinitialize(box.Root, box.AppData, JournalRoot.ReinitializeConfirmation(box.Root, box.AppData)!, Attest);
            var after = JournalRoot.Read(box.Root, box.AppData);
            Check(done && after.StoreId == id && after.Indexed.SetEquals(new[] { A }), "lost marker: identity kept, provable operations re-indexed: " + why);
            var archive = File.ReadAllText(Directory.GetFiles(Path.GetDirectoryName(box.Marker)!, "journal-store.reinitialized-*.json").Single());
            Check(archive.Contains("cannot be known", StringComparison.Ordinal), "the archive states that earlier losses cannot be known");
        }

        // Legacy store: explicit migration indexes its provable operations.
        using (var box = new Box())
        {
            Publish(box, A);
            Check(JournalRoot.Reinitialize(box.Root, box.AppData, JournalRoot.ReinitializeConfirmation(box.Root, box.AppData)!, Attest).Done &&
                  JournalRoot.Read(box.Root, box.AppData).Indexed.SetEquals(new[] { A }), "a legacy store is migrated only explicitly, indexing its operations");
        }

        // Conservative refusals: a substituted journal and foreign entries are never overwritten or deleted.
        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            File.WriteAllText(JournalRoot.IdentityPath(box.Root), IdentityJson(box, new string('7', 32)));
            Check(!JournalRoot.Reinitialize(box.Root, box.AppData, JournalRoot.ReinitializeConfirmation(box.Root, box.AppData)!, Attest).Done && File.Exists(JournalRoot.IdentityPath(box.Root)),
                "a substituted journal is refused and left in place");
        }

        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            Directory.CreateDirectory(Path.Combine(box.Ops, "unknown-thing"));
            Check(!JournalRoot.Reinitialize(box.Root, box.AppData, JournalRoot.ReinitializeConfirmation(box.Root, box.AppData)!, Attest).Done && Directory.Exists(Path.Combine(box.Ops, "unknown-thing")),
                "foreign entries are refused and nothing is deleted");
        }
    }

    private static void Instances()
    {
        // Simultaneous first initialization: two AppData folders (two instances) race for one EMPTY journal root.
        for (var round = 0; round < 25; round++)
        {
            using var box = new Box();
            var other = Path.Combine(box.Base, "appdata-2");
            Directory.CreateDirectory(other);
            var results = new bool[2];
            var start = new Barrier(2);
            var threads = new[] { box.AppData, other }.Select((appData, i) => new Thread(() =>
            {
                start.SignalAndWait();
                results[i] = JournalRoot.MarkInUse(box.Root, appData);
            })).ToList();
            threads.ForEach(x => x.Start());
            threads.ForEach(x => x.Join());
            var a = JournalRoot.Read(box.Root, box.AppData).Status;
            var b = JournalRoot.Read(box.Root, other).Status;
            Check(!(a == JournalRootStatus.Present && b == JournalRootStatus.Present), $"round {round}: never two owners (A={a}, B={b})");
            Check((a == JournalRootStatus.Present) ^ (b == JournalRootStatus.Present), $"round {round}: exactly one instance owns the journal (A={a}, B={b})");
            var loser = a == JournalRootStatus.Present ? other : box.AppData;
            Check(JournalRoot.Read(box.Root, loser).Why.Contains("another Lidarr instance", StringComparison.Ordinal) && !JournalRoot.MarkInUse(box.Root, loser), $"round {round}: the other instance is refused and cannot initialize");
        }

        // The same race between two separate PROCESSES.
        for (var round = 0; round < 5; round++)
        {
            using var box = new Box();
            var other = Path.Combine(box.Base, "appdata-2");
            Directory.CreateDirectory(other);
            var outcomes = new[] { box.AppData, other }.AsParallel().Select(appData => ChildIn("mark", box.Root, appData)).ToList();
            var owners = new[] { box.AppData, other }.Count(appData => JournalRoot.Read(box.Root, appData).Status == JournalRootStatus.Present);
            Check(owners == 1, $"process round {round}: exactly one owner ({string.Join(",", outcomes)})");
        }

        // A lost AppData (new instance identity): the established journal is refused, never adopted silently.
        using (var box = new Box())
        {
            JournalRoot.MarkInUse(box.Root, box.AppData);
            Publish(box, A);
            JournalRoot.RecordOperation(box.Root, box.AppData, A);
            Directory.Delete(box.AppData, recursive: true);
            Directory.CreateDirectory(box.AppData);
            Check(box.Status == JournalRootStatus.Unreadable && !JournalRoot.MarkInUse(box.Root, box.AppData), "a lost AppData cannot reopen or re-initialize implicitly");
            var (done, why) = JournalRoot.Reinitialize(box.Root, box.AppData, JournalRoot.ReinitializeConfirmation(box.Root, box.AppData)!, "operator verified every album of the library on 2026-12-06");
            Check(done && box.Status == JournalRootStatus.Present && JournalRoot.Read(box.Root, box.AppData).Indexed.Contains(A), "explicit attested re-initialization adopts it for this instance: " + why);
        }
    }

    private static string ChildIn(string action, string root, string appData)
    {
        var host = Environment.ProcessPath!;
        var info = new System.Diagnostics.ProcessStartInfo(host) { RedirectStandardOutput = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(typeof(JournalRootSpecs).Assembly.Location);
        foreach (var a in new[] { "--w1-child", action, root, appData, "" }) info.ArgumentList.Add(a);
        using var process = System.Diagnostics.Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return output;
    }

    private static void RecordedRootStates()
    {
        using var box = new Box();
        Check(JournalRoot.RecordedRoot(box.AppData, out var none) == null && !none, "no marker: nothing recorded, nothing unknown");
        JournalRoot.MarkInUse(box.Root, box.AppData);
        Check(JournalRoot.RecordedRoot(box.AppData, out var known) == Path.GetFullPath(box.Root) && !known, "a valid marker yields its root");
        File.WriteAllText(box.Marker, "{ corrupt");
        Check(JournalRoot.RecordedRoot(box.AppData, out var corrupt) == null && corrupt, "a corrupt marker is UNKNOWN (the warning must stay)");
        File.Delete(box.Marker);
        Directory.CreateDirectory(box.Marker);
        Check(JournalRoot.RecordedRoot(box.AppData, out var folder) == null && folder, "a marker that is a folder is UNKNOWN");
    }

    private static void ConcurrentIndex()
    {
        using var box = new Box();
        JournalRoot.MarkInUse(box.Root, box.AppData);
        var ids = Enumerable.Range(0, 24).Select(_ => Guid.NewGuid().ToString("D")).ToList();
        foreach (var id in ids) Publish(box, id);
        var results = new bool[ids.Count];
        Parallel.For(0, ids.Count, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => results[i] = JournalRoot.RecordOperation(box.Root, box.AppData, ids[i]));
        var read = JournalRoot.Read(box.Root, box.AppData);
        Check(results.All(r => r) && read.Indexed.SetEquals(ids), $"all {ids.Count} concurrent index updates recorded (got {read.Indexed.Count})");
        var marker = JsonDocument.Parse(File.ReadAllText(box.Marker)).RootElement.GetProperty("Operations");
        Check(marker.GetArrayLength() == ids.Count, "each exactly once");
    }

    private static void Unreadable()
    {
        using (var box = new Box())
        {
            JournalRoot.MarkInUse(Path.Combine(box.Base, "another-root"), box.AppData);
            Directory.CreateDirectory(box.Ops);
            Check(box.Status == JournalRootStatus.Unreadable, "a marker naming another root blocks (root changed or substituted)");
        }

        using (var box = new Box())
        {
            Directory.CreateDirectory(Path.Combine(box.Root, "crescendarr"));
            File.WriteAllText(box.Ops, "not a folder");
            Check(box.Status == JournalRootStatus.Unreadable, "a file where the journal folder should be blocks");
        }

        if (OperatingSystem.IsLinux() && Environment.UserName != "root")
        {
            using var box = new Box();
            JournalRoot.MarkInUse(box.Root, box.AppData);
            Publish(box, A);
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
