using NzbDrone.Core.Plugins.Crescendarr;

// Guarded manual Add-only: the pure rules. The multi-recording case uses SYNTHETIC decisions: no practical stock fixture
// makes Lidarr map one file to several tracks (documented limitation in docs/release-gates/addonly-beta.md).
internal static class AddOnlyRulesSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("Add-only: a multi-recording or zero-track candidate, or a track that already has a file, is refused (synthetic decisions)", Candidates),
        ("Add-only approval codes: ambiguous, stale, colliding and consumed codes approve nothing; only the shown plan is approved", Codes),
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
}
