// W1 review B (writer prototype only; write-enabled stays NO-GO). Strict readers for an operation's own records. A
// record that exists but is malformed, truncated, oversized, names another operation or misses a required field is
// INVALID, which blocks: mere file existence never releases an album block or proves an operation finished.
using System.Text.Json;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public enum RecordState { Absent, Valid, Invalid }

    public static class OperationRecords
    {
        public const long MaxRecordBytes = 4 * 1024 * 1024;
        private static readonly string[] Terminal = { "Completed", "RequiresReview", "Abandoned" };
        private static readonly string[] ReviewStatuses = { "RequiresReview", "OperatorApprovalRequired", "StorageUnavailable" };

        /// <summary>operation.json: {operationId == folder, albumId > 0, planId}.</summary>
        public static RecordState Operation(string opRoot, out int albumId, out string why)
        {
            albumId = 0;
            var state = Load(opRoot, "operation.json", out var root, out why);
            if (state != RecordState.Valid) return state;
            if (!OwnId(root, opRoot, out why)) return RecordState.Invalid;
            if (!root.TryGetProperty("albumId", out var album) || album.ValueKind != JsonValueKind.Number || !album.TryGetInt32(out albumId) || albumId <= 0)
                return Invalid("albumId is missing or not a positive integer", out why);
            if (!root.TryGetProperty("planId", out var plan) || plan.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(plan.GetString()))
                return Invalid("planId is missing", out why);
            return RecordState.Valid;
        }

        /// <summary>outcome.json: {operationId == folder, outcome terminal, operationComplete == (outcome == Completed), downloadSettled false, utc}.</summary>
        public static RecordState Outcome(string opRoot, out string? outcome, out string why)
        {
            outcome = null;
            var state = Load(opRoot, "outcome.json", out var root, out why);
            if (state != RecordState.Valid) return state;
            if (!OwnId(root, opRoot, out why)) return RecordState.Invalid;
            if (!root.TryGetProperty("outcome", out var o) || o.ValueKind != JsonValueKind.String || !Terminal.Contains(o.GetString()))
                return Invalid("outcome is missing or not a terminal outcome", out why);
            if (!root.TryGetProperty("operationComplete", out var complete) || complete.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                complete.GetBoolean() != (o.GetString() == "Completed"))
                return Invalid("operationComplete is missing or contradicts the outcome", out why);
            if (!root.TryGetProperty("downloadSettled", out var settled) || settled.ValueKind != JsonValueKind.False)
                return Invalid("downloadSettled must be false", out why);
            if (!root.TryGetProperty("utc", out var utc) || utc.ValueKind != JsonValueKind.String || !utc.TryGetDateTime(out _))
                return Invalid("utc is missing", out why);
            outcome = o.GetString();
            return RecordState.Valid;
        }

        /// <summary>resolution.json: {operationId == folder, resolvedBy operator, journalGeneration, snapshotDigest, importCompleted false, downloadSettled false}.</summary>
        public static RecordState Resolution(string opRoot, out string why)
        {
            var state = Load(opRoot, "resolution.json", out var root, out why);
            if (state != RecordState.Valid) return state;
            if (!OwnId(root, opRoot, out why)) return RecordState.Invalid;
            if (!root.TryGetProperty("resolvedBy", out var by) || by.ValueKind != JsonValueKind.String || by.GetString() != "operator")
                return Invalid("resolvedBy must be operator", out why);
            if (!root.TryGetProperty("journalGeneration", out var gen) || gen.ValueKind != JsonValueKind.Number || !gen.TryGetInt64(out _))
                return Invalid("journalGeneration is missing", out why);
            if (!root.TryGetProperty("snapshotDigest", out var digest) || digest.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(digest.GetString()))
                return Invalid("snapshotDigest is missing", out why);
            if (!root.TryGetProperty("importCompleted", out var imported) || imported.ValueKind != JsonValueKind.False ||
                !root.TryGetProperty("downloadSettled", out var settled) || settled.ValueKind != JsonValueKind.False)
                return Invalid("importCompleted and downloadSettled must be false", out why);
            return RecordState.Valid;
        }

        public const string ReverifiedFile = "reverified.json";

        /// <summary>
        /// M32 reverified.json: {operationId == folder, verifiedBy operator, action reverify, journalGeneration, snapshotDigest,
        /// previousOutcome RequiresReview, importCompleted true, downloadSettled false, utc}. Written only after the journal was saved
        /// Completed by an approved re-verification; it supersedes the earlier review outcome (which is kept).
        /// </summary>
        public static RecordState Reverified(string opRoot, out string why)
        {
            var state = Load(opRoot, ReverifiedFile, out var root, out why);
            if (state != RecordState.Valid) return state;
            if (!OwnId(root, opRoot, out why)) return RecordState.Invalid;
            bool Text(string name, string value) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String && p.GetString() == value;
            if (!Text("verifiedBy", "operator") || !Text("action", "reverify") || !Text("previousOutcome", "RequiresReview"))
                return Invalid("verifiedBy, action or previousOutcome is missing or wrong", out why);
            if (!root.TryGetProperty("journalGeneration", out var gen) || gen.ValueKind != JsonValueKind.Number || !gen.TryGetInt64(out var generation) || generation < 2)
                return Invalid("journalGeneration is missing", out why);
            if (!root.TryGetProperty("snapshotDigest", out var digest) || digest.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(digest.GetString()))
                return Invalid("snapshotDigest is missing", out why);
            if (!root.TryGetProperty("importCompleted", out var imported) || imported.ValueKind != JsonValueKind.True ||
                !root.TryGetProperty("downloadSettled", out var settled) || settled.ValueKind != JsonValueKind.False)
                return Invalid("importCompleted must be true and downloadSettled false", out why);
            if (!root.TryGetProperty("utc", out var utc) || utc.ValueKind != JsonValueKind.String || !utc.TryGetDateTime(out _))
                return Invalid("utc is missing", out why);
            return RecordState.Valid;
        }

        /// <summary>outcome.json's detail (the review reason the executor reported), or null.</summary>
        public static string? OutcomeDetail(string opRoot)
        {
            if (Load(opRoot, "outcome.json", out var root, out _) != RecordState.Valid || !OwnId(root, opRoot, out _)) return null;
            return root.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        }

        /// <summary>review.json: {status in the review statuses}.</summary>
        public static RecordState Review(string opRoot, out string? status, out string why)
        {
            status = null;
            var state = Load(opRoot, "review.json", out var root, out why);
            if (state != RecordState.Valid) return state;
            if (!root.TryGetProperty("status", out var s) || s.ValueKind != JsonValueKind.String || !ReviewStatuses.Contains(s.GetString()))
                return Invalid("status is missing or unknown", out why);
            status = s.GetString();
            return RecordState.Valid;
        }

        private static bool OwnId(JsonElement root, string opRoot, out string why)
        {
            if (root.TryGetProperty("operationId", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == Path.GetFileName(opRoot))
            {
                why = string.Empty;
                return true;
            }

            why = "operationId is missing or names another operation";
            return false;
        }

        private static RecordState Load(string opRoot, string name, out JsonElement root, out string why)
        {
            root = default;
            var path = Path.Combine(opRoot, name);
            switch (Disk.Probe(path))
            {
                case Disk.PathState.Absent:
                    why = string.Empty;
                    return RecordState.Absent;
                case Disk.PathState.File:
                    break;
                default:
                    why = name + " cannot be examined";
                    return RecordState.Invalid;
            }

            if (!JournalRoot.TryReadBounded(path, MaxRecordBytes, out var text, out why)) return Invalid(name + ": " + why, out why);
            try
            {
                using var document = JsonDocument.Parse(text!, new JsonDocumentOptions { MaxDepth = 16 });
                if (document.RootElement.ValueKind != JsonValueKind.Object) return Invalid(name + " is not a JSON object", out why);
                root = document.RootElement.Clone();
                why = string.Empty;
                return RecordState.Valid;
            }
            catch (JsonException)
            {
                return Invalid(name + " is malformed or truncated", out why);
            }
        }

        private static RecordState Invalid(string reason, out string why)
        {
            why = reason;
            return RecordState.Invalid;
        }
    }
}
