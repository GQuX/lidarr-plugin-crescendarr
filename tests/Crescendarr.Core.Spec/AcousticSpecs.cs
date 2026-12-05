using System.Collections.Immutable;
using System.Text.Json;
using Crescendarr.Core.Policies;
using Crescendarr.Core.Recordings;

// M31b-2c: pure acoustic comparison against a COMMITTED synthetic corpus fingerprinted by the pinned x64 fpcalc
// (tools/experiments/fingerprint_corpus.py; Fixtures/acoustic-corpus-x64.json). Deterministic: no fpcalc at test time.
// Thresholds are EXPERIMENTAL; these specs assert the safety properties and record (print) the full verdict matrix,
// including misclassifications, instead of tuning thresholds to the corpus.
internal static class AcousticSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("X01 calibration: the item-count formula matches the pinned binary on every corpus variant (full, 90 s, 20 s)", Calibration),
        ("X02 corpus matrix: no different recording or song is ever Supported; clean encodes never Challenged; edits never Supported", Matrix),
        ("X03 NotCompared: different recording IDs, uncalibrated binaries, wrong policy, empty/insufficient/short/low-information input", NotCompared),
        ("X04 numerical boundaries: identical, inverted, shifted, ambiguous and tiny-overlap fingerprints", Boundaries),
        ("X05 evidence policy: Supports changes nothing; Challenges only sends to review; action-eligible stays zero", Policy),
    };

    private const string Rec = "00000001-0000-4000-8000-000000000001";

    private static void Expect(bool condition, string why) { if (!condition) throw new Exception(why); }

    private sealed record Variant(string Name, string Relation, long CatalogMs, uint[] Items);

    private static Dictionary<string, Variant>? corpus;

    private static Dictionary<string, Variant> Corpus()
    {
        if (corpus != null) return corpus;
        // CRESCENDARR_ACOUSTIC_CORPUS: a corpus REGENERATED in CI (m31b2c-acoustic-corpus.yml) instead of the committed one,
        // to show the safety properties are not an artefact of one fixture file.
        var path = Environment.GetEnvironmentVariable("CRESCENDARR_ACOUSTIC_CORPUS") is { Length: > 0 } regenerated
            ? regenerated : Path.Combine(AppContext.BaseDirectory, "Fixtures", "acoustic-corpus-x64.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        Expect(doc.RootElement.GetProperty("sha256").GetString() == AcousticCalibration.CalibratedSha256, "the corpus was produced by the calibrated binary");
        corpus = doc.RootElement.GetProperty("variants").EnumerateObject().ToDictionary(v => v.Name, v =>
        {
            var raw = Convert.FromBase64String(v.Value.GetProperty("raw").GetString()!);
            var items = new uint[raw.Length / 4];
            Buffer.BlockCopy(raw, 0, items, 0, raw.Length);
            return new Variant(v.Name, v.Value.GetProperty("relation").GetString()!, v.Value.GetProperty("catalogMs").GetInt64(), items);
        });
        return corpus;
    }

    private static AcousticSample Sample(Variant v, int fileId, string recording = Rec) =>
        new(fileId, recording, v.CatalogMs, v.Items, AcousticCalibration.CalibratedSha256, AcousticCalibration.Policy, AcousticCalibration.Algorithm, AcousticCalibration.WindowSeconds);

    private static void Calibration()
    {
        foreach (var v in Corpus().Values)
        {
            var expected = AcousticCalibration.ExpectedItems(v.CatalogMs);
            Expect(Math.Abs(v.Items.Length - expected) <= 1, $"{v.Name}: {v.Items.Length} items, formula {expected}");
            Expect(AcousticCalibration.Sufficient(v.Items.Length, v.CatalogMs), $"{v.Name}: a complete fingerprint passes the acceptance rule");
        }

        Expect(AcousticCalibration.ExpectedItems(240_000) == 948 && AcousticCalibration.ExpectedItems(20_000) == 140, "948 for the full window, 140 for 20 s");
        Expect(!AcousticCalibration.Sufficient(907, 240_000), "115 s of a 240 s track (907 items) is insufficient");
    }

    private static void Matrix()
    {
        var c = Corpus();
        var reference = Sample(c["reference-flac"], 1);
        var rows = new List<string>();
        var counts = new Dictionary<string, int>();
        foreach (var v in c.Values.Where(v => v.Name != "reference-flac" && !v.Relation.Contains("short", StringComparison.Ordinal) && !v.Relation.StartsWith("repetitive", StringComparison.Ordinal)))
        {
            var r = AcousticComparer.Compare(reference, Sample(v, 2));
            rows.Add($"  {v.Name,-22} {v.Relation,-26} {r.Verdict,-12} sim={r.Similarity?.ToString("0.000") ?? "-",-6} {r.Reason}");
            var key = $"{v.Relation}:{r.Verdict}";
            counts[key] = counts.GetValueOrDefault(key) + 1;
            if (v.Relation is "different-recording" or "different-song" or "different-edit" or "same-master-truncated")
                Expect(r.Verdict != AcousticVerdict.Supports, $"FALSE SUPPORT: {v.Name} ({v.Relation}) was supported ({r.Reason})");
            if (v.Relation is "same-master-encode" or "same-master-gain" or "same-master-offset" or "same-master-damaged" or "remaster")
                Expect(r.Verdict != AcousticVerdict.Challenges, $"FALSE CHALLENGE: {v.Name} ({v.Relation}) was challenged ({r.Reason}, {r.Similarity:0.000})");
            if (v.Relation == "low-information") Expect(r.Verdict == AcousticVerdict.NotCompared, $"{v.Name}: low-information audio is not compared");
            // Localised damage: never a challenge (asserted above); 2 s inside a 120 s window may still score as Supports,
            // which is correct (same recording) and advisory. Recorded in the matrix, not forced.
        }

        var shortRef = Sample(c["short-20s"], 3);
        var shortMp3 = AcousticComparer.Compare(shortRef, Sample(c["short-20s-mp3"], 4));
        rows.Add($"  short-20s vs mp3       same-master-encode-short   {shortMp3.Verdict,-12} sim={shortMp3.Similarity:0.000} {shortMp3.Reason}");
        Expect(shortMp3.Verdict != AcousticVerdict.Challenges, "a short track's encode is never challenged");
        var loop = AcousticComparer.Compare(Sample(c["repeated-loop"], 5), Sample(c["repeated-loop-offset"], 6));
        rows.Add($"  repeated-loop offset   repetitive-same-master     {loop.Verdict,-12} sim={loop.Similarity:0.000} {loop.Reason}");
        Expect(loop.Verdict != AcousticVerdict.Challenges, "repeated passages are never challenged");
        var differentSongs = AcousticComparer.Compare(Sample(c["different-song"], 7), Sample(c["different-song-b"], 8));
        rows.Add($"  two different songs    different-song             {differentSongs.Verdict,-12} sim={differentSongs.Similarity:0.000} {differentSongs.Reason}");
        Expect(differentSongs.Verdict != AcousticVerdict.Supports, "two different songs are never supported");

        Console.WriteLine("  -- acoustic verdict matrix vs reference (EXPERIMENTAL bands 0.95 / 0.80) --");
        rows.ForEach(Console.WriteLine);
        Console.WriteLine("  -- tally: " + string.Join(", ", counts.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}")));
    }

    private static void NotCompared()
    {
        var c = Corpus();
        var a = Sample(c["reference-flac"], 1);
        var b = Sample(c["mp3-320"], 2);
        Expect(AcousticComparer.Compare(a, b).Verdict == AcousticVerdict.Supports, "baseline: the same master is supported");
        Expect(AcousticComparer.Compare(a, b with { RecordingId = "00000001-0000-4000-8000-000000000002" }).Verdict == AcousticVerdict.NotCompared, "different recording IDs are never compared");
        Expect(AcousticComparer.Compare(a, b with { FpcalcSha256 = "bfcdd59a9b78a3cb99cff5b32e95b7423f6c3e1dba92984702a0626e0af38ed6" }).Verdict == AcousticVerdict.NotCompared, "an uncalibrated (arm64) binary supplies no evidence");
        Expect(AcousticComparer.Compare(a, b with { CalibrationPolicy = "other" }).Verdict == AcousticVerdict.NotCompared, "a different calibration policy");
        Expect(AcousticComparer.Compare(a, b with { Algorithm = 1 }).Verdict == AcousticVerdict.NotCompared, "a different algorithm");
        Expect(AcousticComparer.Compare(a, b with { WindowSeconds = 0 }).Verdict == AcousticVerdict.NotCompared, "a different window");
        Expect(AcousticComparer.Compare(a, b with { Items = Array.Empty<uint>() }).Verdict == AcousticVerdict.NotCompared, "an empty fingerprint");
        Expect(AcousticComparer.Compare(a, b with { Items = null }).Verdict == AcousticVerdict.NotCompared, "a missing fingerprint");
        Expect(AcousticComparer.Compare(a, b with { Items = b.Items![..907] }).Verdict == AcousticVerdict.NotCompared, "insufficient decoded audio is NotCompared, never Challenges");
        Expect(AcousticComparer.Compare(a, b with { CatalogDurationMs = 8_000 }).Verdict == AcousticVerdict.NotCompared, "a track under 10 s");
        Expect(AcousticComparer.Compare(a, a).Verdict == AcousticVerdict.NotCompared, "a copy is never compared with itself");
        Expect(AcousticComparer.Compare(null, b).Verdict == AcousticVerdict.NotCompared, "a missing sample");
    }

    private static AcousticSample Raw(uint[] items, int file, long ms = 240_000) =>
        new(file, Rec, ms, items, AcousticCalibration.CalibratedSha256, AcousticCalibration.Policy, AcousticCalibration.Algorithm, AcousticCalibration.WindowSeconds);

    private static void Boundaries()
    {
        var rng = new Random(42);
        var items = Enumerable.Range(0, 948).Select(_ => (uint)rng.NextInt64(0, uint.MaxValue)).ToArray();
        var same = AcousticComparer.Compare(Raw(items, 1), Raw(items, 2));
        Expect(same.Verdict == AcousticVerdict.Supports && same.Similarity == 1.0 && same.Offset == 0, "identical fingerprints: 1.0 at offset 0");
        var inverted = AcousticComparer.Compare(Raw(items, 1), Raw(items.Select(x => ~x).ToArray(), 2));
        Expect(inverted.Verdict == AcousticVerdict.Challenges, $"uniformly different audio under one ID: Challenges ({inverted.Similarity:0.000})");
        var shifted = AcousticComparer.Compare(Raw(items, 1), Raw(items.Skip(40).Concat(items.Take(40)).ToArray(), 2));
        Expect(shifted.Verdict == AcousticVerdict.Supports && shifted.Offset == 40, $"a 40-item offset is found ({shifted.Offset})");
        var damaged = (uint[])items.Clone();
        for (var i = 400; i < 480; i++) damaged[i] = ~damaged[i];
        var local = AcousticComparer.Compare(Raw(items, 1), Raw(damaged, 2));
        Expect(local.Verdict is AcousticVerdict.Supports or AcousticVerdict.Inconclusive && local.Verdict != AcousticVerdict.Challenges, $"one damaged segment is never a challenge ({local.Verdict})");
        var heavy = (uint[])items.Clone();
        for (var i = 0; i < 948; i++) if (i % 3 == 0) heavy[i] = ~heavy[i];
        var spread = AcousticComparer.Compare(Raw(items, 1), Raw(heavy, 2));
        Expect(spread.Verdict != AcousticVerdict.Supports, $"a third of the items inverted everywhere is never supported ({spread.Verdict}, {spread.Similarity:0.000})");
        // A 96-item motif: enough distinct items not to be low-information, period inside the ±100-item search.
        var motif = Enumerable.Range(0, 96).Select(_ => (uint)rng.NextInt64(0, uint.MaxValue)).ToArray();
        var periodic = Enumerable.Range(0, 948).Select(i => motif[i % 96]).ToArray();
        var ambiguous = AcousticComparer.Compare(Raw(periodic, 1), Raw(periodic.Skip(7).Concat(periodic.Take(7)).ToArray(), 2));
        Expect(ambiguous.AmbiguousAlignment && ambiguous.Verdict == AcousticVerdict.Inconclusive, "a periodic fingerprint aligns ambiguously: inconclusive, never a verdict");
        var constant = Enumerable.Repeat(0x5555AAAAu, 948).ToArray();
        Expect(AcousticComparer.Compare(Raw(constant, 1), Raw(constant, 2)).Verdict == AcousticVerdict.NotCompared, "a constant fingerprint is low-information");
        var bigOffset = AcousticComparer.Compare(Raw(items, 1), Raw(items.Skip(600).ToArray(), 2, 240_000));
        Expect(bigOffset.Verdict == AcousticVerdict.NotCompared, "a fingerprint too short for its catalog length is NotCompared");
    }

    private sealed class Ranks : IRecordingQualityComparer
    {
        public IncomingQuality Compare(string profileKey, string a, string b)
        {
            var r = new Dictionary<string, int> { ["MP3"] = 1, ["FLAC"] = 2 };
            return r[a] > r[b] ? IncomingQuality.StrictlyPreferred : r[a] == r[b] ? IncomingQuality.Equal : IncomingQuality.Inferior;
        }
    }

    private static InventoryInput Library()
    {
        var copies = new[] { (File: 1, Album: 1, Type: "Album", Q: "FLAC"), (File: 2, Album: 2, Type: "Single", Q: "MP3") };
        var albums = copies.Select(c => new CatalogAlbum(c.Album, 1, "Band", "A" + c.Album, "x", c.Type, ImmutableArray<string>.Empty, true, c.Album * 10, null, "p",
            "00000000-0000-4000-8000-0000000000aa")).ToImmutableArray();
        var tracks = copies.Select((c, i) => new CatalogTrack(i + 1, c.Album, c.Album * 10, true, Rec, ImmutableArray<string>.Empty, "Song", 1, 1, 200_000, c.File)).ToImmutableArray();
        var files = copies.Select(c => new CatalogFile(c.File, c.Album, $"/m/{c.File}", 100, c.Q, c.Q, new DateTime(2024, 1, 1), false)).ToImmutableArray();
        return new InventoryInput(albums, tracks, files, copies.ToDictionary(c => c.File, _ => Availability.Available));
    }

    private static void Policy()
    {
        var input = Library();
        var baseline = RecordingInventory.Build(input, new Ranks());
        var supports = new AcousticComparison(AcousticVerdict.Supports, "synthetic", 0.99);
        var withSupports = RecordingInventory.Build(input with { AcousticFindings = new Dictionary<int, AcousticComparison> { [1] = supports, [2] = supports } }, new Ranks());
        Expect(withSupports.Space == baseline.Space && withSupports.Groups.Single().Decision == baseline.Groups.Single().Decision &&
               withSupports.Releases.Select(r => r.Verdict).SequenceEqual(baseline.Releases.Select(r => r.Verdict)), "Supports changes nothing at all (advisory only)");
        var challenges = new AcousticComparison(AcousticVerdict.Challenges, "synthetic challenge", 0.55);
        var withChallenge = RecordingInventory.Build(input with { AcousticFindings = new Dictionary<int, AcousticComparison> { [2] = challenges } }, new Ranks());
        var group = withChallenge.Groups.Single();
        Expect(group.Decision == GroupDecision.Undecided && group.Reasons.Any(r => r.Contains("acoustic", StringComparison.Ordinal)), "Challenges sends the recording to review");
        Expect(withChallenge.Space.TheoreticalCopies <= baseline.Space.TheoreticalCopies && withChallenge.Space.TagVerifiedCandidateCopies == 0 &&
               withChallenge.Space.ActionEligibleCopies == 0 && withChallenge.Counters["actionEligible"] == 0, "and never adds space; action-eligible stays zero");
        foreach (var v in Enum.GetValues<AcousticVerdict>())
            Expect(AcousticEvidencePolicy.SendsToReview(v) == (v == AcousticVerdict.Challenges), $"{v}: only Challenges has any effect");
    }
}
