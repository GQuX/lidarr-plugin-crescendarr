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
}
