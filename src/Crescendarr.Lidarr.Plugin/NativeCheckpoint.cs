// M32 review: the post-move boundary checkpoint (boundary-<track>.json, written by CrescendarrImportBoundary on the importing
// thread after stock's move and tag write, before the row insert), read with THREE outcomes. Only a genuinely ABSENT checkpoint
// (the supported crash window between the tag write and the record) lets an addition be verified by its audio payload alone.
// A checkpoint that exists but cannot be examined, read or parsed, or that contradicts the addition it is named for, is INVALID:
// the addition is then never verified by payload and the operation stops for review.
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public enum CheckpointState
    {
        Absent,
        Valid,
        Invalid,
    }

    public static class NativeCheckpoint
    {
        public const long MaxBytes = 64 * 1024;
        private static readonly Regex Hex64 = new Regex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

        public static string PathFor(string opRoot, int trackId) => Path.Combine(opRoot, $"boundary-{trackId}.json");

        /// <summary>
        /// Valid: <paramref name="sha"/> is the whole-file SHA-256 the native import left at <paramref name="destinationPath"/>.
        /// Absent: no checkpoint exists. Invalid: <paramref name="why"/> says why the existing checkpoint cannot be relied on.
        /// </summary>
        public static CheckpointState Read(string opRoot, int trackId, string destinationPath, out string sha, out string why)
        {
            sha = null;
            var path = PathFor(opRoot, trackId);
            switch (Disk.Probe(path))
            {
                case Disk.PathState.Absent:
                    why = string.Empty;
                    return CheckpointState.Absent;
                case Disk.PathState.File:
                    break;
                default:
                    why = "the native checkpoint exists but cannot be examined as a regular file";
                    return CheckpointState.Invalid;
            }

            if (!JournalRoot.TryReadBounded(path, MaxBytes, out var text, out var unreadable))
            {
                why = "the native checkpoint is unreadable: " + unreadable;
                return CheckpointState.Invalid;
            }

            try
            {
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return Bad("is not a JSON object", out why);
                bool Is(string name, string value) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String && p.GetString() == value;
                if (!Is("kind", "add")) return Bad("is not an addition checkpoint", out why);
                if (!root.TryGetProperty("trackId", out var track) || track.ValueKind != JsonValueKind.Number || !track.TryGetInt32(out var id) || id != trackId)
                    return Bad("names another track", out why);
                if (!Is("path", destinationPath)) return Bad("names another destination", out why);
                if (!root.TryGetProperty("placed", out var placed) || placed.ValueKind != JsonValueKind.True)
                    return Bad("records no placed file", out why);
                if (!root.TryGetProperty("placedSha", out var hash) || hash.ValueKind != JsonValueKind.String || !Hex64.IsMatch(hash.GetString() ?? string.Empty))
                    return Bad("has no valid placed SHA-256", out why);
                sha = hash.GetString();
                why = string.Empty;
                return CheckpointState.Valid;
            }
            catch (JsonException)
            {
                return Bad("is malformed or truncated", out why);
            }
        }

        private static CheckpointState Bad(string reason, out string why)
        {
            why = "the native checkpoint " + reason;
            return CheckpointState.Invalid;
        }
    }
}
