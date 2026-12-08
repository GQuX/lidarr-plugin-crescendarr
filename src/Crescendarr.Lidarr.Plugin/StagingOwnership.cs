// Stranded staging copies (follow-up to PR #115). RunImport copies the approved download files into
// <root>/crescendarr/staging/<operationId> BEFORE any operation folder or journal exists. A failure in that window (the
// staged re-observation no longer reproducing the plan, the edition preflight, a lyric-binding check, a crash) used to
// leave the copies behind with nothing owning them, and every later import of that plan was refused ("operation already
// exists") while recovery could not see it (no operation folder).
//
// Ownership is now PROVABLE: before the first copy, a durable claim (<staging>.staging.json, a sibling of the folder) records
// the operation, plan, download and the exact name -> SHA-256 of every file that will be copied. Staging copies are released
// only when ALL of the following hold, checked before anything is removed:
//   - no operation folder exists for this operation, and the journal store is readable and does not list it (once an
//     operation exists, the journal and recovery own its staging copies; this code never touches them);
//   - the claim is present, well formed and names exactly this operation;
//   - the staging folder is a real directory under the data root with no link in its chain;
//   - every entry in it is a regular file (no link, no folder) that the claim lists, with exactly the claimed SHA-256.
// Anything else is refused with the reason and left exactly as it is (an operator decides): no blind deletion. A folder
// without a claim (left by an earlier version or created by something else) is never removed. Release is idempotent: an
// interrupted release is completed by the next one (already-removed files are simply absent; the claim goes last).
// Nothing outside <root>/crescendarr/staging is ever touched: not the library, not the download, not the journal.
using System.Text.Json;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public static class StagingOwnership
    {
        public const int Schema = 1;
        public const string ClaimSuffix = ".staging.json";

        public sealed record Claim(int Schema, string OperationId, string PlanId, string DownloadId, Dictionary<string, string> Files);

        public enum ReleaseOutcome
        {
            /// <summary>Neither staging copies nor a claim exist.</summary>
            NothingToRelease = 0,

            /// <summary>Every claimed copy was verified and removed, then the folder and the claim.</summary>
            Released = 1,

            /// <summary>Ownership or state could not be proven: nothing was removed.</summary>
            Refused = 2,
        }

        public static string ClaimPath(string staging) => staging.TrimEnd('/') + ClaimSuffix;

        /// <summary>Records ownership BEFORE the first copy. Never replaces an existing claim.</summary>
        public static void Write(string root, string staging, Claim claim)
        {
            Disk.RequireConfined(root, staging, "staging folder");
            Disk.WriteDurable(Disk.RequireConfined(root, ClaimPath(staging), "staging claim"), JsonSerializer.Serialize(claim), replace: false);
        }

        /// <summary>
        /// Once the operation is published, its journal owns the staging copies; the claim is retired. Best effort: a claim
        /// left behind (crash) is inert, because Release refuses whenever the operation folder exists.
        /// </summary>
        public static void Retire(string root, string staging)
        {
            var claimPath = Disk.RequireConfined(root, ClaimPath(staging), "staging claim");
            if (!Disk.IsLink(claimPath) && Disk.Probe(claimPath) == Disk.PathState.File) File.Delete(claimPath);
        }

        /// <summary>
        /// Releases the staging copies of <paramref name="operationId"/> when, and only when, ownership and state are proven
        /// (see the file header). <paramref name="journaledOperations"/>: operation IDs the journal store lists, or null when
        /// the journal store could not be read (then nothing is released).
        /// </summary>
        public static (ReleaseOutcome Outcome, string Detail) Release(string root, string opRoot, string staging, string operationId,
            IReadOnlyCollection<string>? journaledOperations)
        {
            string claimPath;
            try
            {
                Disk.RequireConfined(root, staging, "staging folder");
                claimPath = Disk.RequireConfined(root, ClaimPath(staging), "staging claim");
            }
            catch (CrescendarrGuardException error)
            {
                return Refuse(error.Message);
            }

            var stagingState = Disk.IsLink(staging) ? Disk.PathState.Error : Disk.Probe(staging);
            var claimState = Disk.IsLink(claimPath) ? Disk.PathState.Error : Disk.Probe(claimPath);
            if (stagingState == Disk.PathState.Absent && claimState == Disk.PathState.Absent) return (ReleaseOutcome.NothingToRelease, "no staging copies");
            if (Disk.Occupied(opRoot)) return Refuse("an operation folder exists: the journal and recovery own these staging copies");
            if (journaledOperations == null) return Refuse("the journal store could not be read, so an operation owning these copies cannot be ruled out");
            if (journaledOperations.Contains(operationId, StringComparer.Ordinal)) return Refuse("the journal store lists this operation");
            if (stagingState is not (Disk.PathState.Absent or Disk.PathState.Directory)) return Refuse($"the staging path is not a plain folder ({stagingState})");
            if (claimState == Disk.PathState.Absent) return Refuse("no ownership claim: these copies cannot be proven to belong to a failed import");
            if (claimState != Disk.PathState.File) return Refuse($"the ownership claim is not a plain file ({claimState})");

            Claim claim;
            try
            {
                claim = JsonSerializer.Deserialize<Claim>(File.ReadAllText(claimPath), new JsonSerializerOptions
                {
                    UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
                });
            }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
            {
                return Refuse("the ownership claim could not be read: " + error.GetType().Name);
            }

            if (claim is null || claim.Schema != Schema || claim.OperationId != operationId || string.IsNullOrEmpty(claim.PlanId) || claim.Files is null ||
                claim.Files.Count == 0 || claim.Files.Any(f => !IsPlainName(f.Key) || f.Value is null || f.Value.Length != 64))
                return Refuse("the ownership claim is invalid or names another operation");

            // Verify EVERYTHING before removing anything.
            var entries = new List<string>();
            if (stagingState == Disk.PathState.Directory)
            {
                try
                {
                    entries = Directory.EnumerateFileSystemEntries(staging).ToList();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return Refuse("the staging folder could not be listed: " + error.GetType().Name);
                }

                foreach (var entry in entries)
                {
                    var name = Path.GetFileName(entry);
                    if (Disk.IsLink(entry) || Disk.Probe(entry) != Disk.PathState.File) return Refuse($"{name} is not a regular file");
                    if (!claim.Files.TryGetValue(name, out var expected)) return Refuse($"{name} is not one of the claimed copies");
                    string actual;
                    try
                    {
                        actual = Disk.Sha(entry);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        return Refuse($"{name} could not be read: {error.GetType().Name}");
                    }

                    if (!string.Equals(actual, expected, StringComparison.Ordinal)) return Refuse($"{name} differs from the claimed copy (it may be partial or replaced)");
                }
            }

            try
            {
                foreach (var entry in entries) File.Delete(entry);
                if (stagingState == Disk.PathState.Directory) Directory.Delete(staging, recursive: false);
                File.Delete(claimPath);   // last: until it is gone, a repeated release can finish the job
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return Refuse("removal stopped part-way (" + error.GetType().Name + "); the claim is kept, so the next release can complete it");
            }

            return (ReleaseOutcome.Released, $"released {entries.Count} verified staging cop{(entries.Count == 1 ? "y" : "ies")} of plan {claim.PlanId[..Math.Min(12, claim.PlanId.Length)]}");
        }

        private static bool IsPlainName(string name) =>
            !string.IsNullOrEmpty(name) && name != "." && name != ".." && name.IndexOfAny(new[] { '/', '\\', '\0' }) < 0;

        private static (ReleaseOutcome, string) Refuse(string why) => (ReleaseOutcome.Refused, why);
    }
}
