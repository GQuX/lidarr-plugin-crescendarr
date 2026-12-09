using System.Text.Json;
using NzbDrone.Core.Plugins.Crescendarr;

// Guarded manual Add-only: the pure rules. The multi-recording case uses SYNTHETIC decisions: no practical stock fixture
// makes Lidarr map one file to several tracks (documented limitation in docs/release-gates/addonly-beta.md).
internal static class AddOnlyRulesSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("Add-only: a multi-recording or zero-track candidate, or a track that already has a file, is refused (synthetic decisions)", Candidates),
        ("Add-only approval codes: ambiguous, stale, colliding and consumed codes approve nothing; only the shown plan is approved", Codes),
        ("Add-only approval lifecycle: every typed code ends in one explicit verdict; a refusal is sticky (never accepted later on its own) until the field is cleared", Lifecycle),
        ("Add-only recovery codes: the same sticky lifecycle; a stale recovery code never becomes actionable later; a code shared by a proposal and a recovery is ambiguous", Recovery),
        ("Add-only approval state: missing, empty, malformed, unknown-valued, inconsistent and unreadable records fail closed (refuse any code until cleared)", VerdictRecords),
        ("Add-only approval state lifecycle: a first installation needs no files; once history exists, a lost or unreadable status or used-code list fails closed across restarts until an explicit owner action", StateLifecycle),
        ("Add-only approval outcomes: an accepted code whose import was refused before any change is used up and never acts again; the plan is offered a NEW code that must be shown and typed; lost outcome records fall back to the used code", Outcomes),
        ("Add-only approval outcome messages claim only what each outcome proves (Unknown never says nothing changed; only RefusedBeforeChange promises a new code)", OutcomeMessages),
        ("Add-only approval outcome retention: refused-before-change records are never pruned, so an old refused plan never falls back to its used code", OutcomeRetention),
        ("Add-only revocation: a cleared, changed or disabled approval never authorizes a queued import or a cycle decision taken on stale settings", Revocation),
        ("Add-only concurrent refresh: a stock metadata refresh covering the album that overlaps the add window is detected from the command list, not from final release equality", RefreshOverlap),
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Candidates()
    {
        Check(AddOnlyRules.CandidateProblem(new AddCandidate("03.mp3", 1, 3, 0)) == null, "one track without a file: allowed");
        Check(AddOnlyRules.CandidateProblem(new AddCandidate("medley.mp3", 2, 1, 0))?.Contains("multi-recording", StringComparison.Ordinal) == true, "one file mapped to two tracks: refused for review");
        Check(AddOnlyRules.CandidateProblem(new AddCandidate("x.mp3", 0, 0, 0)) != null, "a candidate mapped to no track: refused");
        Check(AddOnlyRules.CandidateProblem(new AddCandidate("01.mp3", 1, 1, 42))?.Contains("already has a file", StringComparison.Ordinal) == true, "a track that has a file: refused (Add-only never replaces)");
    }

    private static void Codes()
    {
        var a = new ShownCode("ABC123", "plan-a");
        var b = new ShownCode("DEF456", "plan-b");
        var none = Array.Empty<string>();
        Check(AddOnlyRules.Approve("abc123", new[] { a, b }, new[] { a, b }, none, out _) == "plan-a", "a shown, current, unused code approves exactly its plan (case-insensitive)");
        Check(AddOnlyRules.Approve("", new[] { a }, new[] { a }, none, out _) == null, "no code approves nothing");
        Check(AddOnlyRules.Approve("ABC123", new[] { a }, new[] { a }, new[] { "ABC123" }, out var used) == null && used.Contains("already used", StringComparison.Ordinal), "a consumed code approves nothing");
        Check(AddOnlyRules.Approve("ABC123", new[] { a }, new[] { b }, none, out _) == null, "a code no current proposal has approves nothing (stale)");
        var collision = new ShownCode("ABC123", "plan-c");
        Check(AddOnlyRules.Approve("ABC123", new[] { a }, new[] { collision }, none, out var collided) == null && collided.Contains("not shown for this exact proposal", StringComparison.Ordinal),
            "a code shown for plan A never approves a different plan C that now has the same code (collision / stale)");
        Check(AddOnlyRules.Approve("ABC123", new[] { a, collision }, new[] { a, collision }, none, out var ambiguous) == null && ambiguous.Contains("ambiguous", StringComparison.Ordinal),
            "a code matching two current proposals approves nothing (ambiguous)");
        Check(AddOnlyRules.Approve("ABC123", Array.Empty<ShownCode>(), new[] { a }, none, out _) == null, "a code never shown before approves nothing");
        Check(AddOnlyRules.Code("plan-a") == AddOnlyRules.Code("plan-a") && AddOnlyRules.Code("plan-a").Length == 6, "codes are deterministic, 6 characters");
    }

    // The reported production shape: a Ready proposal is shown, the operator types its code, the next cycle
    // finds the download Blocked, and later cycles find the SAME proposal Ready again.
    private static void Lifecycle()
    {
        var a = new ShownCode("ABC123", "plan:plan-a");
        var none = Array.Empty<ShownCode>();
        var unused = Array.Empty<string>();

        // Cycle 2 (the proposal vanished): an explicit, recorded refusal.
        var (plan, refused, sticky) = AddOnlyRules.Settle("abc123", null, new[] { a }, none, unused);
        Check(plan == null && refused.Verdict == AddOnlyRules.VerdictRefused && refused.Code == "ABC123" && !sticky && refused.Reason.Contains("no current proposal", StringComparison.Ordinal),
            "a code whose proposal changed before the next cycle is refused explicitly");

        // Cycle 3 (Ready again, but not shown in cycle 2) and cycle 4 (shown in 3 and current in 4): the old code would have
        // been ACCEPTED in cycle 4. The refusal is sticky instead: the operator never sees a code silently come back to life.
        var (plan3, again3, sticky3) = AddOnlyRules.Settle("ABC123", refused, none, new[] { a }, unused);
        Check(plan3 == null && sticky3 && again3 == refused, "the returning proposal does not revive a refused code (cycle 3)");
        var (plan4, again4, sticky4) = AddOnlyRules.Settle("ABC123", again3, new[] { a }, new[] { a }, unused);
        Check(plan4 == null && sticky4 && again4.Verdict == AddOnlyRules.VerdictRefused, "shown and current again, a refused code is still not accepted (cycle 4)");
        Check(AddOnlyRules.Approve("ABC123", new[] { a }, new[] { a }, unused, out _) == "plan:plan-a", "control: without the sticky refusal the same inputs would approve");

        // Clearing the field ends the refusal; typing the shown code then approves exactly that plan, once.
        var (planClear, cleared, _) = AddOnlyRules.Settle("  ", again4, new[] { a }, new[] { a }, unused);
        Check(planClear == null && cleared.Verdict == AddOnlyRules.VerdictNone, "a cleared field records no verdict and approves nothing");
        var (planNew, accepted, _) = AddOnlyRules.Settle("ABC123", cleared, new[] { a }, new[] { a }, unused);
        Check(planNew == "plan:plan-a" && accepted.Verdict == AddOnlyRules.VerdictAccepted && accepted.Target == "plan:plan-a", "after clearing, the current shown code approves exactly its plan");
        var (planReplay, used, _) = AddOnlyRules.Settle("ABC123", accepted, new[] { a }, new[] { a }, new[] { "ABC123" });
        Check(planReplay == null && used.Verdict == AddOnlyRules.VerdictAlreadyUsed, "an accepted code is consumed: the next cycle reports it as already used");

        // A DIFFERENT code is evaluated on its own merits (a typo, then the right code).
        var (typo, typoVerdict, _) = AddOnlyRules.Settle("ZZZ999", null, new[] { a }, new[] { a }, unused);
        Check(typo == null && typoVerdict.Verdict == AddOnlyRules.VerdictRefused, "a code no proposal has is refused");
        Check(AddOnlyRules.Settle("ABC123", typoVerdict, new[] { a }, new[] { a }, unused).Target == "plan:plan-a", "a refusal of one code never blocks a different, current code");

        // Every verdict Settle writes is a valid record (it round-trips through the strict reader).
        foreach (var v in new[] { refused, cleared, accepted, used, typoVerdict })
            Check(AddOnlyRules.ParseVerdict(true, System.Text.Json.JsonSerializer.Serialize(v)) == v, $"a written {v.Verdict} verdict reads back unchanged");

        // An unreadable earlier verdict ("*") refuses whatever is typed until the field is cleared.
        var unreadable = new ApprovalVerdict("*", AddOnlyRules.VerdictRefused, "the previous approval status could not be read", null);
        var (planBad, _, stickyBad) = AddOnlyRules.Settle("ABC123", unreadable, new[] { a }, new[] { a }, unused);
        Check(planBad == null && stickyBad, "an unreadable approval status never lets a code through");
    }

    private static void Recovery()
    {
        var unused = Array.Empty<string>();
        var recovery = new ShownCode("REC123", AddOnlyRules.RecoveryTarget + "op-1");
        var none = Array.Empty<ShownCode>();

        // A recovery code typed while the recovery is shown, but the operation is resolved or changed before the next cycle.
        var (t1, refused, _) = AddOnlyRules.Settle("REC123", null, new[] { recovery }, none, unused);
        Check(t1 == null && refused.Verdict == AddOnlyRules.VerdictRefused, "a recovery code whose recovery vanished is refused explicitly");
        var (t2, _, sticky2) = AddOnlyRules.Settle("REC123", refused, none, new[] { recovery }, unused);
        var (t3, _, sticky3) = AddOnlyRules.Settle("REC123", refused, new[] { recovery }, new[] { recovery }, unused);
        Check(t2 == null && t3 == null && sticky2 && sticky3, "the same recovery reappearing never makes the refused code actionable later");

        var (t4, accepted, _) = AddOnlyRules.Settle("REC123", null, new[] { recovery }, new[] { recovery }, unused);
        Check(t4 == AddOnlyRules.RecoveryTarget + "op-1" && accepted.Verdict == AddOnlyRules.VerdictAccepted, "a shown, current recovery code approves exactly that recovery");
        Check(AddOnlyRules.Settle("REC123", accepted, new[] { recovery }, new[] { recovery }, new[] { "REC123" }).Verdict.Verdict == AddOnlyRules.VerdictAlreadyUsed, "a recovery code works once");

        var proposal = new ShownCode("REC123", AddOnlyRules.PlanTarget + "plan-x");
        var (t5, ambiguous, _) = AddOnlyRules.Settle("REC123", null, new[] { recovery, proposal }, new[] { recovery, proposal }, unused);
        Check(t5 == null && ambiguous.Reason.Contains("ambiguous", StringComparison.Ordinal), "a code shared by a proposal and a recovery approves nothing");
    }

    private static void VerdictRecords()
    {
        bool RefusesAny(ApprovalVerdict? v) => v is { Verdict: AddOnlyRules.VerdictRefused, Code: AddOnlyRules.AnyCode } &&
            AddOnlyRules.Settle("ABC123", v, new[] { new ShownCode("ABC123", "plan:p") }, new[] { new ShownCode("ABC123", "plan:p") }, Array.Empty<string>()).Target == null;

        Check(AddOnlyRules.ParseVerdict(false, null) == null, "no status file: no previous verdict");
        var bad = new (string Json, string Why)[]
        {
            ("", "empty file"),
            ("{", "truncated JSON"),
            ("null", "JSON null"),
            ("[]", "an array"),
            ("{}", "missing fields"),
            ("{\"Code\":\"ABC123\",\"Verdict\":\"Approved\",\"Reason\":\"\",\"Target\":\"plan:p\"}", "unknown verdict value"),
            ("{\"Code\":\"ABC123\",\"Verdict\":\"accepted\",\"Reason\":\"\",\"Target\":\"plan:p\"}", "wrong-case verdict value"),
            ("{\"Code\":\"ABC123\",\"Verdict\":\"Accepted\",\"Reason\":\"\",\"Target\":null}", "Accepted without a target"),
            ("{\"Code\":\"ABC123\",\"Verdict\":\"Accepted\",\"Reason\":\"\",\"Target\":\"p\"}", "Accepted with an untyped target"),
            ("{\"Code\":\"*\",\"Verdict\":\"Accepted\",\"Reason\":\"\",\"Target\":\"plan:p\"}", "Accepted wildcard"),
            ("{\"Code\":\"abc123\",\"Verdict\":\"Accepted\",\"Reason\":\"\",\"Target\":\"plan:p\"}", "non-normalized code"),
            ("{\"Code\":\"ABC123\",\"Verdict\":\"Refused\",\"Reason\":\"\",\"Target\":null}", "Refused without a reason"),
            ("{\"Code\":\"ABC123\",\"Verdict\":\"Refused\",\"Reason\":\"x\",\"Target\":\"plan:p\"}", "Refused with a target"),
            ("{\"Code\":\"ABC123\",\"Verdict\":\"None\",\"Reason\":\"\",\"Target\":null}", "None with a code"),
            ("{\"Code\":\"\",\"Verdict\":\"Refused\",\"Reason\":\"x\",\"Target\":null}", "Refused with an empty code"),
            ("{\"Code\":\"ABC123\",\"Verdict\":\"AlreadyUsed\",\"Reason\":\"\",\"Target\":null}", "AlreadyUsed without a reason"),
            ("{\"Code\":\"ABC123\",\"Verdict\":\"Accepted\",\"Reason\":\"\",\"Target\":\"plan:p\",\"Extra\":1}", "an unknown field"),
            ("{\"Code\":7,\"Verdict\":\"Refused\",\"Reason\":\"x\",\"Target\":null}", "a wrong field type"),
        };
        foreach (var (json, why) in bad)
            Check(RefusesAny(AddOnlyRules.ParseVerdict(true, json)), $"{why}: fails closed (any code refused until the field is cleared)");
        Check(RefusesAny(AddOnlyRules.ParseVerdict(true, null, "IOException")), "an unreadable file fails closed");

        var invalid = AddOnlyRules.ParseVerdict(true, "{");
        Check(AddOnlyRules.Settle("", invalid, Array.Empty<ShownCode>(), Array.Empty<ShownCode>(), Array.Empty<string>()).Verdict.Verdict == AddOnlyRules.VerdictNone,
            "clearing the field replaces an invalid record with a valid None");
        var good = new ApprovalVerdict("ABC123", AddOnlyRules.VerdictRefused, "stale", null);
        Check(AddOnlyRules.ParseVerdict(true, System.Text.Json.JsonSerializer.Serialize(good)) == good, "a valid refusal reads back exactly");
    }

    /// <summary>The approval files as the host keeps them; every cycle loads them afresh (a cycle after a restart is identical).</summary>
    private sealed class Store
    {
        public string? LedgerAppData, LedgerRoot, Status, Consumed;
        public bool StatusUnreadable, ConsumedUnreadable;

        public AddOnlyRules.ApprovalState Load() => AddOnlyRules.LoadState(LedgerAppData != null || LedgerRoot != null,
            Status == null ? new AddOnlyRules.StateFile(false) : StatusUnreadable ? new AddOnlyRules.StateFile(true, null, "IOException") : new AddOnlyRules.StateFile(true, Status),
            Consumed == null ? new AddOnlyRules.StateFile(false) : ConsumedUnreadable ? new AddOnlyRules.StateFile(true, null, "IOException") : new AddOnlyRules.StateFile(true, Consumed));

        /// <summary>One cycle, applied in the host's order: ledger (both copies), status, used codes.</summary>
        public AddOnlyRules.ApprovalStep Cycle(string code, ShownCode[] shown)
        {
            var step = AddOnlyRules.Step(code, Load(), shown, shown);
            if (step.WriteLedger) { LedgerAppData ??= "{}"; LedgerRoot ??= "{}"; }
            if (step.WriteStatus) { Status = JsonSerializer.Serialize(step.Verdict); StatusUnreadable = false; }
            if (step.WriteConsumed != null) { Consumed = JsonSerializer.Serialize(step.WriteConsumed); ConsumedUnreadable = false; }
            return step;
        }

        public bool Empty => LedgerAppData == null && LedgerRoot == null && Status == null && Consumed == null;
    }

    private static void StateLifecycle()
    {
        var a = new ShownCode("ABC123", "plan:plan-a");
        var shown = new[] { a };
        var none = Array.Empty<ShownCode>();

        // First installation, approval field empty: no manual files; the first cycle establishes the state automatically.
        var fresh = new Store();
        Check(fresh.Empty && !fresh.Load().Established && fresh.Load().ConsumedProblem == null && fresh.Load().Previous == null, "a clean installation has no files and is not 'established'");
        for (var i = 0; i < 3; i++) Check(fresh.Cycle("", shown).Target == null, "first installation, empty field: nothing approved");
        Check(fresh.LedgerAppData != null && fresh.LedgerRoot != null && fresh.Consumed == "[]" && fresh.Load().Previous!.Verdict == AddOnlyRules.VerdictNone,
            "the first empty-field cycle established the state (both ledger copies, None, an empty used-code list)");

        // A code already in the field before Crescendarr ever saw it empty (left over from beta 1, which kept no approval state)
        // is never acted on, across restarts, even when its proposal is shown and current in consecutive cycles.
        var leftover = new Store();
        for (var i = 0; i < 3; i++)
        {
            var step = leftover.Cycle("ABC123", shown);
            Check(step.Target == null && step.Verdict!.Verdict == AddOnlyRules.VerdictRefused, $"cycle {i}: a leftover code is refused");
        }

        Check(leftover.Load().Previous!.Reason.Contains("before Crescendarr first saw the approval field empty", StringComparison.Ordinal), "the refusal names why");
        Check(leftover.Cycle("", shown).Verdict!.Verdict == AddOnlyRules.VerdictNone && leftover.Cycle("ABC123", shown).Target == "plan:plan-a",
            "fresh owner action (clear, one cycle, type the shown code) approves");

        // First installation, normal flow: the field is empty first, then the shown code is accepted.
        var s = new Store();
        s.Cycle("", shown);
        var first = s.Cycle("abc123", shown);
        Check(first.Target == "plan:plan-a" && s.LedgerAppData != null && s.LedgerRoot != null && s.Consumed!.Contains("ABC123"), "after an empty-field cycle, the first code is accepted");

        // Missing used-code list after a successful approval: the consumed code must not become usable again, across restarts.
        s.Consumed = null;
        for (var i = 0; i < 3; i++)
        {
            var again = s.Cycle("ABC123", shown);
            Check(again.Target == null && again.Verdict!.Verdict == AddOnlyRules.VerdictRefused && again.Verdict.Reason.Contains("missing", StringComparison.Ordinal),
                $"restart {i}: a lost used-code list never makes the consumed code actionable");
        }

        Check(s.Cycle("DEF456", new[] { new ShownCode("DEF456", "plan:plan-b") }).Target == null, "with the list lost, every other code is refused too");
        Check(!s.Cycle(AddOnlyRules.ResetUsedCodes, shown).Reset, "the reset phrase typed WITHOUT an observed empty field does nothing (a value left in the field can never reset)");
        Check(s.Cycle("", shown).Verdict!.Verdict == AddOnlyRules.VerdictNone, "clearing the field is observed");
        Check(s.Cycle("ABC123", shown).Target == null, "clearing alone does not restore the lost list: the consumed code is still refused");
        s.Cycle("", shown);
        var reset = s.Cycle(AddOnlyRules.ResetUsedCodes, shown);
        Check(reset.Reset && reset.Target == null && s.Consumed != null, "explicit owner action: clear, one cycle, type the reset phrase: the list is re-established");
        Check(s.Cycle(AddOnlyRules.ResetUsedCodes, shown).Target == null && !s.Cycle(AddOnlyRules.ResetUsedCodes, shown).Reset, "the reset is one-shot while the phrase stays in the field");
        s.Consumed = null;
        Check(!s.Cycle(AddOnlyRules.ResetUsedCodes, shown).Reset, "losing the list again with the phrase still typed never resets it again on its own");

        // Missing status after a sticky refusal: the refused code must not become actionable when its proposal returns.
        var r = new Store();
        var refused = r.Cycle("ABC123", none);   // typed, but the proposal is gone
        Check(refused.Verdict!.Verdict == AddOnlyRules.VerdictRefused && r.LedgerRoot != null, "a refusal is recorded and the ledger is established");
        Check(r.Load().ConsumedProblem == null && r.Consumed == "[]", "establishing the ledger creates the empty used-code list: no spurious 'missing' state after a refusal alone");
        r.Status = null;
        for (var i = 0; i < 3; i++)
            Check(r.Cycle("ABC123", shown).Target == null && r.Load().Previous!.Code == AddOnlyRules.AnyCode, $"restart {i}: a lost status after a refusal refuses ANY code (the proposal is back, still nothing)");
        Check(r.Cycle("", shown).Verdict!.Verdict == AddOnlyRules.VerdictNone && r.Cycle("ABC123", shown).Target == "plan:plan-a",
            "only clearing the field (explicit owner action) and typing the shown code approves");

        // Unreadable state during restarts.
        var u = new Store();
        u.Cycle("", shown);
        u.Cycle("ABC123", shown);
        u.ConsumedUnreadable = true;
        Check(u.Cycle("ABC123", shown).Target == null && u.Load().ConsumedProblem!.Contains("could not be read", StringComparison.Ordinal), "an unreadable used-code list refuses every code");
        u.ConsumedUnreadable = false;
        u.StatusUnreadable = true;
        Check(u.Cycle("XYZ789", new[] { new ShownCode("XYZ789", "plan:plan-x") }).Target == null, "an unreadable status refuses any code");

        // Losing the whole AppData approval folder (status, list and its ledger copy): the data-root ledger copy still says
        // history exists, so nothing is treated as a first installation; the AppData copy is restored on the next cycle.
        var l = new Store();
        l.Cycle("", shown);
        Check(l.Cycle("ABC123", shown).Target != null, "accepted");
        l.LedgerAppData = null; l.Status = null; l.Consumed = null;
        Check(l.Load().Established && l.Load().ConsumedProblem != null, "one surviving ledger copy keeps the state established");
        Check(l.Cycle("ABC123", shown).Target == null && l.LedgerAppData != null, "the consumed code stays refused; the missing ledger copy is mirrored back");
        var m = new Store();
        m.Cycle("", shown);
        Check(m.Cycle("ABC123", shown).Target != null, "accepted");
        m.LedgerRoot = null; m.Consumed = null;
        Check(m.Cycle("ABC123", shown).Target == null && m.LedgerRoot != null, "the same with the data-root copy lost (e.g. a replaced data root)");
    }

    private static void Outcomes()
    {
        const string plan = "5ca1ab1e0000000000000000000000000000000000000000000000000000beef";
        var consumed = new List<string>();
        var original = ApprovalOutcomes.ProposalCode(plan, 0, consumed);
        Check(original == AddOnlyRules.Code(plan), "with no recorded refusal the code is the original one (unchanged for existing proposals)");

        Check(ApprovalOutcomes.Classify("Completed", true, false) == ApprovalOutcomes.Completed, "completed");
        Check(ApprovalOutcomes.Classify("Refused", false, false) == ApprovalOutcomes.RefusedBeforeChange, "refused before this command could write anything: refused before any change");
        Check(ApprovalOutcomes.Classify(null, false, false) == ApprovalOutcomes.RefusedBeforeChange, "an exception before the operation point is too");
        Check(ApprovalOutcomes.Classify("RequiresReview", true, false) == ApprovalOutcomes.OperationCreated, "past the operation point: the journal owns it (no new code)");
        Check(ApprovalOutcomes.Classify(null, true, false) == ApprovalOutcomes.OperationCreated, "an exception after the operation point is never 'before any change'");
        Check(ApprovalOutcomes.Classify("Refused", false, true) == ApprovalOutcomes.OperationExists, "refused because the plan's own operation exists: no new code");
        Check(ApprovalOutcomes.Classify("Completed", false, false, known: false) == ApprovalOutcomes.Unknown, "an unclassifiable end is Unknown");

        // The production sequence: accepted, import refused before any change (edition preflight), code left in the field.
        var store = new Store();
        store.Cycle("", Array.Empty<ShownCode>());
        var shown0 = new[] { new ShownCode(original, AddOnlyRules.PlanTarget + plan) };
        Check(store.Cycle(original, shown0).Target == AddOnlyRules.PlanTarget + plan, "the shown code is accepted (one import queued)");
        var outcomes = new List<ApprovalOutcome> { new ApprovalOutcome(original, plan, ApprovalOutcomes.Classify("Refused", false, false), "Edition preflight refused", DateTime.UtcNow) };
        var used = store.Load().Consumed;
        Check(used.Contains(original), "the accepted code is used up");

        // Re-enabling, restarting or the album becoming eligible never acts on it: the same code in the field approves nothing.
        var next = ApprovalOutcomes.ProposalCode(plan, ApprovalOutcomes.RefusedAttempts(outcomes, plan), used);
        Check(next != original && !used.Contains(next), "the plan is offered a NEW code after a proven pre-change refusal");
        var shown1 = new[] { new ShownCode(next, AddOnlyRules.PlanTarget + plan) };
        for (var i = 0; i < 3; i++)
            Check(store.Cycle(original, shown1).Target == null, "the used code left in the field never acts again (eligible album, restart or re-enable)");
        Check(store.Load().Previous!.Verdict == AddOnlyRules.VerdictAlreadyUsed, "recorded as already used");

        // Only an explicit act approves the plan again: clear, one cycle, type the NEW code that was shown.
        Check(store.Cycle("", shown1).Target == null, "cleared: nothing approved");
        Check(store.Cycle(next, shown1).Target == AddOnlyRules.PlanTarget + plan, "the new, shown code approves the plan once");
        Check(store.Cycle(next, shown1).Target == null, "and only once");

        // Never a used code: the attempt code skips any code already consumed.
        var attempt1 = ApprovalOutcomes.ProposalCode(plan, 1, Array.Empty<string>());
        var skipped = ApprovalOutcomes.ProposalCode(plan, 1, new[] { attempt1 });
        Check(skipped != attempt1 && skipped == ApprovalOutcomes.ProposalCode(plan, 2, Array.Empty<string>()), "a consumed attempt code is skipped");

        // A lost or unreadable outcome record: attempts read as zero, so the plan shows its ORIGINAL (used) code: refused.
        Check(ApprovalOutcomes.RefusedAttempts(new List<ApprovalOutcome>(), plan) == 0 && ApprovalOutcomes.ProposalCode(plan, 0, used) == original,
            "a lost outcome record falls back to the used code (fail closed, never a revived code)");
        Check(ApprovalOutcomes.Parse("not json") == null && ApprovalOutcomes.Parse("[{\"Code\":null}]") == null && ApprovalOutcomes.Parse("null") == null,
            "malformed outcome records are unreadable");
        var roundTrip = ApprovalOutcomes.Parse(JsonSerializer.Serialize(outcomes));
        Check(roundTrip != null && roundTrip.Single().Outcome == ApprovalOutcomes.RefusedBeforeChange, "a written record reads back");
        Check(ApprovalOutcomes.RefusedAttempts(new[] { outcomes[0] with { Outcome = ApprovalOutcomes.OperationCreated } }, plan) == 0 &&
              ApprovalOutcomes.RefusedAttempts(new[] { outcomes[0] with { Outcome = ApprovalOutcomes.Unknown } }, plan) == 0,
            "only a PROVEN pre-change refusal earns a new code");
    }

    private static ApprovalOutcome Outcome(string kind, string code = "C0DE01", string reason = "why") => new ApprovalOutcome(code, "plan-x", kind, reason, DateTime.UtcNow);

    private static void OutcomeMessages()
    {
        Check(ApprovalOutcomes.StatusMessage(Outcome(ApprovalOutcomes.Completed)) == null, "Completed: nothing to report");
        var refused = ApprovalOutcomes.StatusMessage(Outcome(ApprovalOutcomes.RefusedBeforeChange))!;
        Check(refused.Contains("changed nothing", StringComparison.Ordinal) && refused.Contains("shown with a new code", StringComparison.Ordinal), "RefusedBeforeChange: no change, a new code later");
        foreach (var kind in new[] { ApprovalOutcomes.Unknown, ApprovalOutcomes.OperationCreated, ApprovalOutcomes.OperationExists })
        {
            var text = ApprovalOutcomes.StatusMessage(Outcome(kind))!;
            Check(!text.Contains("changed nothing", StringComparison.Ordinal) && !text.Contains("Nothing was imported", StringComparison.Ordinal),
                kind + ": never claims that nothing changed");
            Check(!text.Contains("shown with a new code", StringComparison.Ordinal) && text.Contains("no new code is offered", StringComparison.Ordinal),
                kind + ": never promises a new code");
            Check(text.Contains("System > Status", StringComparison.Ordinal), kind + ": names where to review or recover");
        }

        Check(ApprovalOutcomes.StatusMessage(Outcome(ApprovalOutcomes.Unknown))!.Contains("could not be verified", StringComparison.Ordinal) &&
              ApprovalOutcomes.StatusMessage(Outcome(ApprovalOutcomes.Unknown))!.Contains("Do not assume nothing changed", StringComparison.Ordinal), "Unknown: says the result is unverified");
        Check(ApprovalOutcomes.StatusMessage(Outcome("SomethingNew"))!.Contains("could not be verified", StringComparison.Ordinal), "an unrecognized outcome reads as Unknown");
    }

    private static void OutcomeRetention()
    {
        var old = new ApprovalOutcome("OLD001", "plan-old", ApprovalOutcomes.RefusedBeforeChange, "refused", DateTime.UtcNow.AddYears(-1));
        var list = new List<ApprovalOutcome> { old };
        for (var i = 0; i < 500; i++) list.Add(new ApprovalOutcome($"C{i:D5}", "plan-" + i, ApprovalOutcomes.Completed, string.Empty, DateTime.UtcNow));
        var kept = ApprovalOutcomes.Retain(list);
        Check(kept.Contains(old) && kept.Count == 201, "the refusal survives 500 later outcomes; other outcomes are bounded to the latest 200");
        Check(ApprovalOutcomes.RefusedAttempts(kept, "plan-old") == 1 &&
              ApprovalOutcomes.ProposalCode("plan-old", ApprovalOutcomes.RefusedAttempts(kept, "plan-old"), new[] { AddOnlyRules.Code("plan-old") }) != AddOnlyRules.Code("plan-old"),
            "the old refused plan still gets its new code (never falls back to the used one)");
        Check(kept.Last().Code == "C00499" && kept[1].Code == "C00300", "the latest 200 others are the ones kept, in order");
    }

    private static void Revocation()
    {
        // Command admission (fresh settings immediately before an approved import starts).
        Check(ApprovalOutcomes.AdmissionProblem(true, true, true, "ABC123", "ABC123") == null, "the approving code still in the field: admitted");
        Check(ApprovalOutcomes.AdmissionProblem(true, true, true, " abc123 ", "ABC123") == null, "normalized like the cycle");
        Check(ApprovalOutcomes.AdmissionProblem(true, true, true, "", "ABC123")!.Contains("revoked", StringComparison.Ordinal), "field cleared before execution: revoked");
        Check(ApprovalOutcomes.AdmissionProblem(true, true, true, "XYZ789", "ABC123") != null, "field changed before execution: revoked");
        Check(ApprovalOutcomes.AdmissionProblem(true, true, false, "ABC123", "ABC123") != null, "Add-only disabled before execution: revoked");
        Check(ApprovalOutcomes.AdmissionProblem(true, false, true, "ABC123", "ABC123") != null, "Crescendarr disabled before execution: revoked");
        Check(ApprovalOutcomes.AdmissionProblem(false, false, false, null, "ABC123") != null, "Crescendarr removed or misconfigured: revoked");
        Check(ApprovalOutcomes.AdmissionProblem(true, true, true, "", "") == null, "a direct (API) command carries no approval: not governed by the field");
        Check(ApprovalOutcomes.Classify("Refused", false, false) == ApprovalOutcomes.RefusedBeforeChange, "a revoked import changed nothing (and the plan is offered a new code)");

        // The cycle's decision uses settings captured at its start: re-read immediately before acting.
        Check(ApprovalOutcomes.CycleProblem(true, true, true, "ABC123", "ABC123").Problem == null, "unchanged: the cycle decides");
        var cleared = ApprovalOutcomes.CycleProblem(true, true, true, "", "ABC123");
        Check(cleared.Problem != null && !cleared.RefuseCaptured, "cleared during the cycle: nothing decided; the next cycle sees the empty field");
        var addOnlyOff = ApprovalOutcomes.CycleProblem(true, true, false, "ABC123", "ABC123");
        Check(addOnlyOff.Problem != null && addOnlyOff.RefuseCaptured, "Add-only disabled during the cycle: the captured code is refused (sticky)");
        var off = ApprovalOutcomes.CycleProblem(true, false, true, "ABC123", "ABC123");
        Check(off.Problem != null && off.RefuseCaptured, "Crescendarr disabled during the cycle: refused (sticky)");
        Check(!ApprovalOutcomes.CycleProblem(true, false, true, "", "").RefuseCaptured, "nothing typed: nothing to refuse");

        // The sticky refusal written for a disabled cycle keeps the code inert after re-enabling until the field is cleared.
        var verdict = new ApprovalVerdict("ABC123", AddOnlyRules.VerdictRefused, addOnlyOff.Problem!, null);
        Check(AddOnlyRules.IsValid(verdict), "the deferred refusal is a valid status record");
        var shown = new[] { new ShownCode("ABC123", AddOnlyRules.PlanTarget + "plan-a") };
        var step = AddOnlyRules.Step("ABC123", new AddOnlyRules.ApprovalState(true, verdict, new List<string>(), null), shown, shown);
        Check(step.Target == null && step.Sticky, "re-enabled with the code still in the field: never accepted on its own");
    }

    private static void RefreshOverlap()
    {
        var t0 = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        var t1 = t0.AddSeconds(3);
        CommandWindow W(string name, int? album, int[] artists, double startOffset, double? endOffset) =>
            new CommandWindow(name, album, artists, t0.AddSeconds(startOffset), endOffset is { } e ? t0.AddSeconds(e) : null);

        Check(ConcurrentRefresh.Overlap(new[] { W("RefreshAlbum", 7, Array.Empty<int>(), 1, 2) }, 3, 7, t0, t1) != null, "a refresh of this album inside the window");
        Check(ConcurrentRefresh.Overlap(new[] { W("RefreshAlbum", null, Array.Empty<int>(), -10, 1) }, 3, 7, t0, t1) != null, "a refresh of all albums spanning the window start");
        Check(ConcurrentRefresh.Overlap(new[] { W("RefreshArtist", null, new[] { 3 }, 2, null) }, 3, 7, t0, t1) != null, "a refresh of this artist still running");
        Check(ConcurrentRefresh.Overlap(new[] { W("RefreshArtist", null, Array.Empty<int>(), -60, 10) }, 3, 7, t0, t1) != null, "a refresh of ALL artists (scheduled) covering the window");
        Check(ConcurrentRefresh.Overlap(new[] { W("BulkRefreshArtist", null, new[] { 1, 3 }, 0, 1) }, 3, 7, t0, t1) != null, "a bulk refresh including this artist");
        Check(ConcurrentRefresh.Overlap(new[] { W("RefreshAlbum", 8, Array.Empty<int>(), 1, 2) }, 3, 7, t0, t1) == null, "another album: no");
        Check(ConcurrentRefresh.Overlap(new[] { W("RefreshArtist", null, new[] { 4 }, 1, 2) }, 3, 7, t0, t1) == null, "another artist: no");
        Check(ConcurrentRefresh.Overlap(new[] { W("RefreshAlbum", 7, Array.Empty<int>(), -20, -1) }, 3, 7, t0, t1) == null, "ended before the window: no");
        Check(ConcurrentRefresh.Overlap(new[] { W("RefreshAlbum", 7, Array.Empty<int>(), 5, 6) }, 3, 7, t0, t1) == null, "started after the window: no");
        Check(ConcurrentRefresh.Overlap(new[] { new CommandWindow("RefreshAlbum", 7, Array.Empty<int>(), null, null) }, 3, 7, t0, t1) == null,
            "queued, not started: no overlap yet (the post-add check sees it if it starts inside the window)");
        Check(ConcurrentRefresh.Overlap(new[] { W("RescanFolders", null, Array.Empty<int>(), 1, 2) }, 3, 7, t0, t1) == null, "not a metadata refresh: no");
    }
}
