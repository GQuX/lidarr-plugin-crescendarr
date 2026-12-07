using System.Collections.Immutable;
using Crescendarr.Core.Identity;

internal static class IdentitySpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("AQ01 untagged file corroborated by embedded title/number/length and unique: qualified", Untagged),
        ("AQ02 a stock per-track specification rejects: excluded (typed, no rejection text is interpreted)", Unapproved),
        ("AQ03 swapped IDs: title and number contradict the target: excluded and contested", Swapped),
        ("AQ04 duplicated recording on the release: never resolved, excluded", DuplicateRecording),
        ("AQ05 two files for one track: both excluded", DuplicateFile),
        ("AQ06 an excluded file contests every track it plausibly is; unknown plausible set contests all", Contested),
        ("AQ07 sibling IDs only by exact catalog relationship", Sibling),
        ("AQ08 album and artist tag doubts exclude the whole download", AlbumLevel),
        ("AQ09 uniqueness: both measures required, exact target track, margin", Uniqueness),
        ("AQ10 qualified target that already has a file: NotMissing, never an addition", NotMissing),
    };

    private const string Rel = "aaaaaaaa-0000-4000-8000-000000000001";
    private const string Sib = "aaaaaaaa-0000-4000-8000-000000000002";
    private const string Art = "aaaaaaaa-0000-4000-8000-000000000003";
    private static string Rec(int i) => $"bbbbbbbb-0000-4000-8000-{i:000000000000}";
    private static string Trk(int i) => $"cccccccc-0000-4000-8000-{i:000000000000}";
    private static string SibTrk(int i) => $"dddddddd-0000-4000-8000-{i:000000000000}";
    private static readonly string[] Titles = { "Amber Signal", "Copper Hollow", "Northern Static", "Glass Meridian", "Paper Lanterns" };

    private static TrackFact T(int i, bool hasFile = false, string? recording = null, string? title = null) =>
        new(100 + i, recording ?? Rec(i), ImmutableArray<string>.Empty, Trk(i), ImmutableArray<string>.Empty, title ?? Titles[i - 1], 1, i, 60_000 + i * 1000, hasFile);

    private static ReleaseFact R(params TrackFact[] tracks) => new(Rel, "Album", "Album", Art, "Artist", 1, tracks.ToImmutableArray(), Sib, "Album (Deluxe)",
        Enumerable.Range(1, 5).Select(i => (SibTrk(i), Rec(i))).ToImmutableArray());

    private static UniquenessFact U(int target, double best = 0.0, double? second = 0.6, params int[] plausible) => new(100 + target, best, second, plausible.Length == 0 ? ImmutableArray.Create(100 + target) : plausible.Select(p => 100 + p).ToImmutableArray());

    private static FileFact F(int i, int? target = null, string? title = null, int number = -1, bool approved = true, string? album = "Album", string? artist = "Artist",
        string? recording = null, string? releaseTrack = null, string? release = null, UniquenessFact? with = null, UniquenessFact? without = null, bool noUniqueness = false) =>
        new($"{i:00}.flac", approved, target == 0 ? null : 100 + (target ?? i), title ?? Titles[i - 1], number < 0 ? i : number, 1, 60_000 + i * 1000, album, artist,
            recording, releaseTrack, release, null, noUniqueness ? null : with ?? U(target ?? i), noUniqueness ? null : without ?? U(target ?? i));

    private static IdentityVerdict E(ReleaseFact r, params FileFact[] f) => AddOnlyIdentity.Evaluate(r, f.ToImmutableArray());
    private static FileVerdict V(IdentityVerdict v, int i) => v.Files.Single(x => x.Key == $"{i:00}.flac");
    private static void Expect(bool condition, string why) { if (!condition) throw new Exception(why); }

    private static void Untagged()
    {
        var v = E(R(T(1, true), T(2)), F(1), F(2));
        Expect(V(v, 2).Outcome == IdentityOutcome.Qualified && !V(v, 2).StrictIds, string.Join(",", V(v, 2).Reasons));
    }

    private static void Unapproved()
    {
        var v = E(R(T(1), T(2)), F(1), F(2, approved: false));
        Expect(V(v, 2).Outcome == IdentityOutcome.Excluded && V(v, 2).Reasons.Contains("STOCK_TRACK_SPECIFICATION_REJECTED"), "positive approval required");
    }

    private static void Swapped()
    {
        // File 1 ("Amber Signal", number 1) carries track 2's IDs; stock mapped it to track 2.
        var v = E(R(T(1), T(2)), F(1, target: 2, recording: Rec(2), releaseTrack: Trk(2), release: Rel), F(2, target: 1, recording: Rec(1), releaseTrack: Trk(1), release: Rel));
        Expect(V(v, 1).Outcome == IdentityOutcome.Excluded && V(v, 1).Reasons.Contains("TITLE_MISMATCH") && V(v, 1).Reasons.Contains("TRACK_NUMBER_MISMATCH"), "swap detected");
        Expect(v.Qualified.IsEmpty, "both swapped slots contested");
    }

    private static void DuplicateRecording()
    {
        var v = E(R(T(1), T(2), T(3, recording: Rec(2))), F(1), F(2), F(3));
        Expect(V(v, 2).Reasons.Contains("AMBIGUOUS_RECORDING") && V(v, 3).Reasons.Contains("AMBIGUOUS_RECORDING"), "duplicated recording never resolved");
        Expect(V(v, 1).Outcome == IdentityOutcome.Qualified, "an unrelated track still qualifies");
    }

    private static void DuplicateFile()
    {
        var v = E(R(T(1), T(2)), F(1), F(2), F(3, target: 2, title: "Copper Hollow", number: 2) with { Key = "02b.flac" });
        Expect(V(v, 2).Reasons.Contains("DUPLICATE_FILE_FOR_TRACK") && v.Files.Single(x => x.Key == "02b.flac").Reasons.Contains("DUPLICATE_FILE_FOR_TRACK"), "both copies excluded");
    }

    private static void Contested()
    {
        // File 4 has no track number (excluded) and plausibly is track 3 OR 4: track 3's good file is contested too.
        var v = E(R(T(1), T(2), T(3), T(4)), F(1), F(2), F(3, with: U(3, 0.0, 0.05, 3, 4), without: U(3, 0.0, 0.05, 3, 4)),
            F(4, number: 0, with: U(4, 0.0, 0.05, 3, 4), without: U(4, 0.0, 0.05, 3, 4)));
        Expect(V(v, 3).Outcome == IdentityOutcome.Excluded && v.Contested.Contains(103) && v.Contested.Contains(104), "plausible tracks contested");
        Expect(V(v, 1).Outcome == IdentityOutcome.Qualified, "unrelated tracks unaffected");
        var unknown = E(R(T(1), T(2)), F(1), F(2, number: 0, with: new UniquenessFact(102, 0.0, 0.2, null)));
        Expect(unknown.Qualified.IsEmpty, "an unknown plausible set contests every track");
    }

    private static void Sibling()
    {
        var exact = E(R(T(1), T(2)), F(1), F(2, recording: Rec(2), releaseTrack: SibTrk(2), release: Sib, album: "Album (Deluxe)"));
        Expect(V(exact, 2).Outcome == IdentityOutcome.Qualified, "exact sibling relationship: " + string.Join(",", V(exact, 2).Reasons));
        var wrong = E(R(T(1), T(2)), F(1), F(2, recording: Rec(2), releaseTrack: SibTrk(1), release: Sib));
        Expect(V(wrong, 2).Reasons.Contains("IDENTITY_CONFLICT_RELEASE_TRACK"), "a sibling track of ANOTHER recording is a conflict");
        var arbitrary = E(R(T(1), T(2)), F(1), F(2, release: "eeeeeeee-0000-4000-8000-000000000009"));
        Expect(V(arbitrary, 2).Reasons.Contains("IDENTITY_CONFLICT_RELEASE"), "an arbitrary release ID is a conflict");
    }

    private static void AlbumLevel()
    {
        var album = E(R(T(1), T(2)), F(1, album: "Something Else"), F(2, album: "Something Else"));
        Expect(album.Qualified.IsEmpty && album.AlbumDoubts.Contains("ALBUM_TAG_MISMATCH"), "album tag mismatch");
        var collab = E(R(T(1), T(2)), F(1, artist: "Artist & Friend"), F(2, artist: "Artist & Friend"));
        Expect(collab.AlbumDoubts.Contains("COLLABORATIVE_ARTIST_CREDIT") && collab.Qualified.IsEmpty, "joint credit never treated as the artist");
    }

    private static void Uniqueness()
    {
        Expect(V(E(R(T(1), T(2)), F(1), F(2, noUniqueness: true)), 2).Reasons.Any(r => r.StartsWith("UNIQUENESS_EVIDENCE_MISSING", StringComparison.Ordinal)), "fails closed");
        Expect(V(E(R(T(1), T(2)), F(1), F(2, without: U(2, 0.0, 0.05))), 2).Reasons.Contains("NOT_UNIQUE_ON_MONITORED_RELEASE:WITHOUT_IDS"), "ID-free margin below 0.10");
        Expect(V(E(R(T(1), T(2)), F(1), F(2, with: U(1))), 2).Reasons.Contains("NOT_UNIQUE_ON_MONITORED_RELEASE:WITH_IDS"), "best is another TRACK id");
    }

    private static void NotMissing()
    {
        var v = E(R(T(1, true), T(2)), F(1), F(2));
        Expect(V(v, 1).Outcome == IdentityOutcome.NotMissing && V(v, 2).Outcome == IdentityOutcome.Qualified, "owned target is not an addition");
    }
}
