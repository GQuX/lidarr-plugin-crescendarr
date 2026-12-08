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

        /// <summary>Targets an approval code can name: a shown proposal's plan, or a shown recovery's operation.</summary>
        public const string PlanTarget = "plan:";
        public const string RecoveryTarget = "recover:";

        /// <summary>Wildcard code of the fail-closed record that stands in for a missing, malformed or invalid status file.</summary>
        public const string AnyCode = "*";

        /// <summary>
        /// One cycle's handling of the code typed in the settings, for proposals AND recoveries alike (the shown and current
        /// lists hold both, their targets prefixed <see cref="PlanTarget"/> / <see cref="RecoveryTarget"/>), with the durable
        /// verdict of the previous cycle. Every non-empty code ends in exactly one explicit verdict. A code is evaluated ONCE: a
        /// refusal is STICKY for that typed value, so a code typed for a proposal or recovery that changed (or vanished) before
        /// the next cycle is never acted on later when it returns. To retry, the operator clears the field (a cycle then
        /// records <see cref="VerdictNone"/>) and types the code currently shown. A proposal and a recovery sharing a code is
        /// ambiguous: nothing is approved.
        /// </summary>
        public static (string? Target, ApprovalVerdict Verdict, bool Sticky) Settle(string code, ApprovalVerdict? previous, IReadOnlyCollection<ShownCode> shownBefore,
            IReadOnlyCollection<ShownCode> current, IReadOnlyCollection<string> consumed)
        {
            code = (code ?? string.Empty).Trim().ToUpperInvariant();
            if (code.Length == 0) return (null, new ApprovalVerdict(string.Empty, VerdictNone, string.Empty, null), false);
            if (previous is { Verdict: VerdictRefused } && (previous.Code == code || previous.Code == AnyCode))
                return (null, previous, true);

            var target = Approve(code, shownBefore, current, consumed, out var why);
            if (target != null) return (target, new ApprovalVerdict(code, VerdictAccepted, string.Empty, target), false);
            if (consumed.Contains(code)) return (null, new ApprovalVerdict(code, VerdictAlreadyUsed, why, previous?.Code == code ? previous.Target : null), false);
            return (null, new ApprovalVerdict(code, VerdictRefused, why, null), false);
        }

        /// <summary>A recorded verdict is usable only when its value and its fields form a valid combination.</summary>
        public static bool IsValid(ApprovalVerdict? v)
        {
            if (v is null || v.Code is null || v.Verdict is null || v.Reason is null) return false;
            static bool Typed(string c) => c.Length is > 0 and <= 64 && c == c.Trim().ToUpperInvariant() && !c.Any(char.IsControl) && c != AnyCode;
            static bool Targeted(string? t) => t is not null && (t.StartsWith(PlanTarget, StringComparison.Ordinal) && t.Length > PlanTarget.Length ||
                t.StartsWith(RecoveryTarget, StringComparison.Ordinal) && t.Length > RecoveryTarget.Length);
            return v.Verdict switch
            {
                VerdictNone => v.Code.Length == 0 && v.Reason.Length == 0 && v.Target is null,
                VerdictAccepted => Typed(v.Code) && v.Reason.Length == 0 && Targeted(v.Target),
                VerdictRefused => (Typed(v.Code) || v.Code == AnyCode) && v.Reason.Length > 0 && v.Target is null,
                VerdictAlreadyUsed => Typed(v.Code) && v.Reason.Length > 0 && (v.Target is null || Targeted(v.Target)),
                _ => false,
            };
        }

        /// <summary>
        /// The previous verdict from the status file's text: null when there is no file; otherwise the record when it is
        /// well formed and valid, else a STICKY refusal of any typed code (only clearing the field ends it). Missing, empty,
        /// truncated, malformed, unknown-valued, inconsistent and unreadable records all fail closed.
        /// </summary>
        public static ApprovalVerdict? ParseVerdict(bool exists, string? json, string? readError = null)
        {
            if (!exists) return null;
            if (readError != null) return Invalid("the approval status could not be read: " + readError);
            try
            {
                var options = new System.Text.Json.JsonSerializerOptions { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
                var v = System.Text.Json.JsonSerializer.Deserialize<ApprovalVerdict>(json ?? string.Empty, options);
                return IsValid(v) ? v : Invalid("the approval status record is invalid");
            }
            catch (System.Text.Json.JsonException)
            {
                return Invalid("the approval status record is malformed");
            }
        }

        private static ApprovalVerdict Invalid(string reason) => new ApprovalVerdict(AnyCode, VerdictRefused, reason, null);

        // ---------------------------------------------------------------- approval state lifecycle (first use vs. established)

        /// <summary>The explicit owner action that re-establishes a missing or unreadable list of used codes.</summary>
        public const string ResetUsedCodes = "RESET-USED-CODES";

        /// <summary>One approval-state file as read from disk: absent, present (text), or present but unreadable (error).</summary>
        public readonly record struct StateFile(bool Exists, string? Text = null, string? Error = null);

        /// <summary>
        /// The approval state a cycle starts from. ESTABLISHED once approval history exists: the durable ledger marker (kept in
        /// two places: AppData and the data root), the status file or the used-code list. Only a state with NONE of them is a
        /// first installation, where a missing status means "no previous verdict" and a missing list means "nothing used".
        /// Once established, a missing status reads as a refusal of any code, and a missing used-code list refuses every code
        /// until the owner re-establishes it; neither ever silently makes an old refused or used code actionable again.
        /// </summary>
        public sealed record ApprovalState(bool Established, ApprovalVerdict? Previous, List<string> Consumed, string? ConsumedProblem);

        public static ApprovalState LoadState(bool ledger, StateFile status, StateFile consumed)
        {
            var established = ledger || status.Exists || consumed.Exists;
            var previous = status.Exists ? ParseVerdict(true, status.Text, status.Error)
                : established ? Invalid("the approval status is missing although approval history exists") : null;
            if (!consumed.Exists)
                return new ApprovalState(established, previous, new List<string>(),
                    established ? "the list of used approval codes is missing although approval history exists" : null);
            if (consumed.Error == null)
            {
                try
                {
                    if (System.Text.Json.JsonSerializer.Deserialize<List<string>>(consumed.Text ?? string.Empty) is { } list && list.All(c => c != null))
                        return new ApprovalState(true, previous, list, null);
                }
                catch (System.Text.Json.JsonException)
                {
                }
            }

            return new ApprovalState(true, previous, new List<string>(), "the list of used approval codes could not be read");
        }

        /// <summary>What one cycle does with the typed code; the host applies it in order (ledger, status, used codes, then the action).</summary>
        public sealed record ApprovalStep(string? Target, ApprovalVerdict? Verdict, bool WriteStatus, List<string>? WriteConsumed, bool WriteLedger, bool Sticky, bool Reset);

        /// <summary>
        /// One cycle. Empty field: establishes the state on a first installation (automatically, no manual files); otherwise an
        /// earlier refusal (or a lost status) is replaced by None. A code present before the field was ever seen empty is refused. A missing or unreadable used-code list refuses every
        /// code; it is re-established only by <see cref="ResetUsedCodes"/> typed into a field a cycle observed EMPTY (status
        /// None), so a value left in the field can never reset it again later. Otherwise <see cref="Settle"/> decides.
        /// </summary>
        public static ApprovalStep Step(string code, ApprovalState state, IReadOnlyCollection<ShownCode> shownBefore, IReadOnlyCollection<ShownCode> current)
        {
            code = (code ?? string.Empty).Trim().ToUpperInvariant();
            if (code.Length == 0)
            {
                // The first cycle that sees the field EMPTY establishes the approval state automatically (ledger, None, empty
                // used-code list): from then on, any code in the field was typed after Crescendarr saw it empty.
                var none = new ApprovalVerdict(string.Empty, VerdictNone, string.Empty, null);
                return new ApprovalStep(null, none, state.Previous != none, state.Established ? null : new List<string>(), true, false, false);
            }

            if (!state.Established)
            {
                // A code already in the field before Crescendarr ever saw it empty (e.g. left over from a version that kept no
                // approval state) is never acted on: refused, sticky, until the owner clears the field and types a code afresh.
                var leftover = new ApprovalVerdict(code, VerdictRefused, "this code was already in the field before Crescendarr first saw the approval field empty " +
                    "(it may be left over from an earlier version); clear the field, wait for the next cycle, then type the code currently shown", null);
                return new ApprovalStep(null, leftover, true, new List<string>(), true, false, false);
            }

            if (state.ConsumedProblem != null)
            {
                if (code == ResetUsedCodes && state.Previous is { Verdict: VerdictNone })
                {
                    var reset = new ApprovalVerdict(code, VerdictAlreadyUsed, "the owner re-established the list of used approval codes", null);
                    return new ApprovalStep(null, reset, true, new List<string> { ResetUsedCodes }, true, false, true);
                }

                var refused = new ApprovalVerdict(code, VerdictRefused, state.ConsumedProblem + "; no code is accepted. To re-establish it: clear the field, wait for the next cycle, then type " + ResetUsedCodes, null);
                return new ApprovalStep(null, refused, refused != state.Previous, null, true, false, false);
            }

            var (target, verdict, sticky) = Settle(code, state.Previous, shownBefore, current, state.Consumed);
            return new ApprovalStep(target, verdict, verdict != state.Previous, target == null ? null : state.Consumed.Append(code).ToList(), true, sticky, false);
        }
    }

    /// <summary>The durable verdict on the code currently typed in the settings (shown in System &gt; Status when refused).</summary>
    public sealed record ApprovalVerdict(string Code, string Verdict, string Reason, string? Target);

    /// <summary>
    /// What became of ONE accepted approval: the import command it queued ran and ended Completed, was refused before any
    /// change (no operation was ever created: nothing in the library, Lidarr's database or the download was touched), created
    /// an operation that the journal and recovery now own, or ended in a way that could not be classified.
    /// </summary>
    public sealed record ApprovalOutcome(string Code, string PlanId, string Outcome, string Reason, DateTime Utc);

    public static class ApprovalOutcomes
    {
        public const string Completed = "Completed";
        public const string RefusedBeforeChange = "RefusedBeforeChange";
        public const string OperationCreated = "OperationCreated";
        public const string Unknown = "Unknown";

        /// <summary>RefusedBeforeChange only when it is PROVEN that no operation exists for the plan; otherwise never.</summary>
        public static string Classify(string? importOutcome, bool? operationExists) =>
            importOutcome == "Completed" ? Completed
            : operationExists == true ? OperationCreated
            : operationExists == false ? RefusedBeforeChange
            : Unknown;

        public static int RefusedAttempts(IEnumerable<ApprovalOutcome> outcomes, string planId) =>
            outcomes.Count(o => o.PlanId == planId && o.Outcome == RefusedBeforeChange);

        /// <summary>
        /// The code shown for a plan. A code works once (replay protection), so a plan whose approved import was refused before
        /// any change would otherwise be unapprovable forever (the same plan always derives the same, used, code). Each such
        /// proven refusal gives the plan its NEXT code, never one already used; the operator must still see it shown and type
        /// it. With no recorded refusal the code is the original one, so a lost or unreadable outcome record only falls back
        /// to the used code (refused as already used): it can never revive a code.
        /// </summary>
        public static string ProposalCode(string planId, int refusedAttempts, IReadOnlyCollection<string> consumed)
        {
            if (refusedAttempts <= 0) return AddOnlyRules.Code(planId);
            for (var attempt = refusedAttempts; ; attempt++)
            {
                var code = AddOnlyRules.Code(planId + "\nattempt:" + attempt.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (!consumed.Contains(code)) return code;
            }
        }

        /// <summary>The outcome list from its text: null when unreadable (the caller keeps it aside and starts afresh).</summary>
        public static List<ApprovalOutcome>? Parse(string? json)
        {
            try
            {
                var list = System.Text.Json.JsonSerializer.Deserialize<List<ApprovalOutcome>>(json ?? string.Empty);
                return list != null && list.All(o => o != null && o.Code != null && o.PlanId != null && o.Outcome != null && o.Reason != null) ? list : null;
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
        }
    }
}
