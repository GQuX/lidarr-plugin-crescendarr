using Crescendarr.Core.Domain;
using static Crescendarr.Core.Domain.IdentityCorroboration;

internal static class CorroborationSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("I3 swapped IDs: the file's own title and number contradict the ID-matched track", Swapped),
        ("I3 an agreeing file passes (case, accents, punctuation folded)", Agreeing),
        ("I3 missing embedded title or track number cannot corroborate", Missing),
        ("I3 multi-disc: per-disc or absolute numbering, disc tag must not contradict", Multidisc),
        ("I3 only a flagrant length difference fails (beyond 10 s and 10 %)", Duration),
    };

    private static void Expect(bool condition, string why) { if (!condition) throw new Exception(why); }
    private static Matched Track(string title, int position, int durationMs = 240_000, int medium = 1, int total = 0) => new(title, position, total == 0 ? position : total, medium, durationMs);

    private static void Swapped()
    {
        // File "06 - Quiet Engine" carries track 7's IDs: the host matched it to track 7 "Silver Thread".
        var p = Problems(new Embedded("Quiet Engine", 6, 1, 42_000), Track("Silver Thread", 7, 45_000));
        Expect(p.Contains(TitleMismatch) && p.Contains(TrackNumberMismatch), string.Join(",", p));
    }

    private static void Agreeing()
    {
        Expect(Problems(new Embedded("Chop Suey!", 6, 1, 210_500), Track("Chop suey", 6, 210_000)).IsEmpty, "punctuation/case folded");
        Expect(Problems(new Embedded("Café & Rhum", 2, 0, 0), Track("Cafe and Rhum", 2)).IsEmpty, "accents and & folded; unknown lengths not judged");
    }

    private static void Missing()
    {
        Expect(Problems(new Embedded(null, 6, 1, 240_000), Track("Silver Thread", 6)).Contains(TitleMissing), "no embedded title");
        Expect(Problems(new Embedded("Silver Thread", 0, 1, 240_000), Track("Silver Thread", 6)).Contains(TrackNumberMissing), "no embedded number");
    }

    private static void Multidisc()
    {
        var disc2Track1 = Track("Second Dawn", 1, medium: 2, total: 5);
        Expect(Problems(new Embedded("Second Dawn", 1, 2, 240_000), disc2Track1).IsEmpty, "per-disc numbering");
        Expect(Problems(new Embedded("Second Dawn", 5, 0, 240_000), disc2Track1).IsEmpty, "absolute numbering with no disc tag (IDs present)");
        Expect(Problems(new Embedded("Second Dawn", 1, 1, 240_000), disc2Track1).Contains(DiscNumberMismatch), "contradicting disc tag");
        // A catalog that stores positions counted across all media (disc 2's first track is 12): per-disc tags still corroborate
        // through the rank within the medium, and a swap within the disc still fails.
        var absoluteCatalog = new Matched("Second Dawn", 12, 23, 2, 240_000, MediumPosition: 1);
        Expect(Problems(new Embedded("Second Dawn", 1, 2, 240_000), absoluteCatalog).IsEmpty, "per-disc tag against an absolute catalog position");
        Expect(Problems(new Embedded("Second Dawn", 2, 2, 240_000), absoluteCatalog).Contains(TrackNumberMismatch), "a different per-disc number still fails");
    }

    private static void Duration()
    {
        Expect(Problems(new Embedded("A", 1, 1, 249_000), Track("A", 1, 240_000)).IsEmpty, "9 s on 4 min: not flagrant");
        Expect(Problems(new Embedded("A", 1, 1, 280_000), Track("A", 1, 240_000)).Contains(DurationMismatch), "40 s on 4 min: flagrant");
        Expect(Problems(new Embedded("A", 1, 1, 625_000), Track("A", 1, 600_000)).IsEmpty, "25 s on 10 min is within 10 %");
    }
}
