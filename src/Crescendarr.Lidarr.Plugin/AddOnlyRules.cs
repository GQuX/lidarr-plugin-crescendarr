// Guarded manual Add-only: pure decision rules (no Lidarr types) so they are exercised directly by specs.
// Writer prototype only; write-enabled stays NO-GO.
using System.Security.Cryptography;
using System.Text;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    /// <summary>One shown proposal: a 6-character code bound to exactly one plan (and its download).</summary>
    public sealed record ShownCode(string Code, string PlanId);

    /// <summary>A candidate as the Add-only pre-flight sees it.</summary>
    public sealed record AddCandidate(string Key, int TrackCount, int TrackId, int TrackFileId);

    public static class AddOnlyRules
    {
        public static string Code(string seed) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed)))[..6];

        /// <summary>
        /// A candidate may be added only when it maps to exactly ONE track that has NO file. A multi-recording file (one file,
        /// several tracks) is refused for review: Add-only never decides how a medley or a gapless file is split.
        /// </summary>
        public static string CandidateProblem(AddCandidate c) =>
            c.TrackCount != 1 ? $"candidate {c.Key} maps to {c.TrackCount} tracks (multi-recording file): review"
            : c.TrackFileId != 0 ? $"candidate {c.Key}: track {c.TrackId} already has a file (not missing)"
            : null;

        /// <summary>
        /// The plan an operator code approves, or null with the reason. A code approves a plan only when:
        /// it matches exactly ONE current proposal (ambiguity is refused); that same code was SHOWN for that same plan in the
        /// previous cycle (a code never authorizes a proposal the operator was not shown, so a stale code cannot approve a
        /// different proposal, including a collision); and the code was never consumed before (each code works once, even if a
        /// different plan later produces it).
        /// </summary>
        public static string? Approve(string code, IReadOnlyCollection<ShownCode> shownBefore, IReadOnlyCollection<ShownCode> current,
            IReadOnlyCollection<string> consumed, out string why)
        {
            code = (code ?? string.Empty).Trim().ToUpperInvariant();
            if (code.Length == 0) { why = "no code"; return null; }
            if (consumed.Contains(code)) { why = "the code was already used (each code works once)"; return null; }
            var now = current.Where(c => c.Code == code).ToList();
            if (now.Count == 0) { why = "no current proposal has this code (the library or download changed)"; return null; }
            if (now.Count > 1) { why = "the code matches more than one current proposal (ambiguous): nothing approved"; return null; }
            var shown = shownBefore.Where(c => c.Code == code).ToList();
            if (shown.Count != 1 || shown[0].PlanId != now[0].PlanId)
            {
                why = "the code was not shown for this exact proposal in the previous cycle (stale or colliding code): nothing approved";
                return null;
            }

            why = string.Empty;
            return now[0].PlanId;
        }

        public const string VerdictNone = "None";
        public const string VerdictAccepted = "Accepted";
        public const string VerdictRefused = "Refused";
        public const string VerdictAlreadyUsed = "AlreadyUsed";

        /// <summary>
        /// One cycle's handling of the code typed in the settings, with the durable verdict of the previous cycle. Every
        /// non-empty code ends in exactly one explicit verdict. A code is evaluated ONCE: a refusal is STICKY for that typed
        /// value, so a code typed for a proposal that changed (or vanished) before the next cycle is never accepted later on
        /// its own when the same proposal returns. To retry, the operator clears the field (a cycle then records
        /// <see cref="VerdictNone"/>) and types the code currently shown.
        /// </summary>
        public static (string? PlanId, ApprovalVerdict Verdict, bool Sticky) Settle(string code, ApprovalVerdict? previous, IReadOnlyCollection<ShownCode> shownBefore,
            IReadOnlyCollection<ShownCode> current, IReadOnlyCollection<string> consumed)
        {
            code = (code ?? string.Empty).Trim().ToUpperInvariant();
            if (code.Length == 0) return (null, new ApprovalVerdict(string.Empty, VerdictNone, string.Empty, null), false);
            // "*": an unreadable earlier verdict refuses whatever is typed until the field is cleared.
            if (previous is { Verdict: VerdictRefused } && (previous.Code == code || previous.Code == "*"))
                return (null, previous, true);

            var planId = Approve(code, shownBefore, current, consumed, out var why);
            if (planId != null) return (planId, new ApprovalVerdict(code, VerdictAccepted, string.Empty, planId), false);
            if (consumed.Contains(code)) return (null, new ApprovalVerdict(code, VerdictAlreadyUsed, why, previous?.Code == code ? previous.PlanId : null), false);
            return (null, new ApprovalVerdict(code, VerdictRefused, why, null), false);
        }
    }

    /// <summary>The durable verdict on the code currently typed in the settings (shown in System &gt; Status when refused).</summary>
    public sealed record ApprovalVerdict(string Code, string Verdict, string Reason, string? PlanId);
}
