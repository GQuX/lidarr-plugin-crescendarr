#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

// M31b-2c: PURE acoustic comparison (design docs/architecture/m31b2-acoustic-fingerprinting.md §3.2a, §5, §12). No
// filesystem, network, process or Lidarr dependency. EXPERIMENTAL thresholds. Non-negotiable evidence policy: a fingerprint
// never merges recording IDs, never authorises deletion or replacement, never chooses which copy is right, never overrides
// metadata, never raises any space figure or category. Supports is advisory only; Challenges can only send a recording
// to REVIEW. Action-eligible space stays exactly zero.
namespace Crescendarr.Core.Recordings;

/// <summary>Calibration of the pinned x64 fpcalc (design §3.2a, CI run 47480075128). Only this binary may supply evidence.</summary>
public static class AcousticCalibration
{
    public const string Policy = "chromaprint-1.5.1-alg2-x64-v1";
    public const string CalibratedSha256 = "085a1adf67b4a71a2e57b7b05bc425c1ea21b371b2b43049fc8ba37b53cb472b";
    public const int Algorithm = 2;
    public const int WindowSeconds = 120;
    public const double ItemsPerSecond = 8.080;
    public const double OffsetItems = 21.7;
    public const int ToleranceItems = 8;

    /// <summary>Expected raw items for the window, from the CATALOG duration (fpcalc's JSON duration is header metadata).</summary>
    public static int ExpectedItems(long catalogDurationMs)
    {
        var seconds = Math.Min(WindowSeconds, catalogDurationMs / 1000.0);
        return Math.Max(0, (int)Math.Round(ItemsPerSecond * seconds - OffsetItems));
    }

    public static bool Sufficient(int items, long catalogDurationMs)
    {
        var expected = ExpectedItems(catalogDurationMs);
        return expected > 0 && items >= expected - ToleranceItems;
    }
}

/// <summary>One copy's fingerprint, with everything needed to decide whether it may be compared at all.</summary>
public sealed record AcousticSample(int TrackFileId, string RecordingId, long CatalogDurationMs, uint[]? Items, string FpcalcSha256, string CalibrationPolicy,
    int Algorithm, int WindowSeconds);

public enum AcousticVerdict { NotCompared, Inconclusive, Challenges, Supports }

public sealed record AcousticComparison(AcousticVerdict Verdict, string Reason, double? Similarity = null, int Offset = 0, int Overlap = 0,
    IReadOnlyList<double>? Profile = null, bool AmbiguousAlignment = false)
{
    /// <summary>All acoustic verdicts are experimental until real-audio validation (design §7.3).</summary>
    public bool Experimental => true;
}

public static class AcousticComparer
{
    public const double SupportsAtLeast = 0.95;
    public const double ChallengesBelow = 0.80;
    public const int MaxOffsetItems = 100;           // about 12 s either way
    public const int MinOverlapItems = 40;           // about 5 s
    public const int SegmentItems = 81;              // about 10 s
    public const double UniformLowShare = 0.70;
    public const double AmbiguityMargin = 0.02;
    public const double LowInformationDistinctShare = 0.10;
    public const long MinimumCatalogMs = 10_000;

    public static AcousticComparison Compare(AcousticSample? a, AcousticSample? b)
    {
        if (a == null || b == null) return Not("a fingerprint is missing");
        if (!string.Equals(a.RecordingId, b.RecordingId, StringComparison.Ordinal) || string.IsNullOrEmpty(a.RecordingId))
            return Not("different recording IDs are never compared acoustically");
        if (a.TrackFileId == b.TrackFileId) return Not("a copy is not compared with itself");
        foreach (var s in new[] { a, b })
        {
            if (!string.Equals(s.FpcalcSha256, AcousticCalibration.CalibratedSha256, StringComparison.Ordinal) ||
                !string.Equals(s.CalibrationPolicy, AcousticCalibration.Policy, StringComparison.Ordinal) ||
                s.Algorithm != AcousticCalibration.Algorithm || s.WindowSeconds != AcousticCalibration.WindowSeconds)
                return Not($"file {s.TrackFileId}: not produced by the calibrated fpcalc, algorithm and window");
            if (s.Items == null || s.Items.Length == 0) return Not($"file {s.TrackFileId}: empty fingerprint");
            if (s.CatalogDurationMs < MinimumCatalogMs) return Not($"file {s.TrackFileId}: shorter than 10 s");
            if (!AcousticCalibration.Sufficient(s.Items.Length, s.CatalogDurationMs))
                return Not($"file {s.TrackFileId}: insufficient decoded audio ({s.Items.Length} items, {AcousticCalibration.ExpectedItems(s.CatalogDurationMs)} expected)");
            if (LowInformation(s.Items)) return Not($"file {s.TrackFileId}: low-information audio (silence or a steady tone)");
        }

        var longer = Math.Max(a.CatalogDurationMs, b.CatalogDurationMs);
        var lengthsAgree = Math.Abs(a.CatalogDurationMs - b.CatalogDurationMs) <= Math.Min(3_000, longer / 10);
        var (best, offset, overlap, second) = Align(a.Items!, b.Items!);
        var required = Math.Max(MinOverlapItems, Math.Min(a.Items!.Length, b.Items!.Length) / 2);
        if (overlap < required) return Not($"insufficient overlap at the best alignment ({overlap} items, {required} required)");
        var profile = Profile(a.Items, b.Items, offset);
        // Ambiguity only means something when there IS a peak: for uniformly different audio every offset scores ~0.5.
        var ambiguous = best >= ChallengesBelow && second.Similarity >= best - AmbiguityMargin && Math.Abs(second.Offset - offset) > 3;
        if (ambiguous)
            return new AcousticComparison(AcousticVerdict.Inconclusive, $"ambiguous alignment (offsets {offset} and {second.Offset} score alike: repeated passages)",
                best, offset, overlap, profile, AmbiguousAlignment: true);

        if (best >= SupportsAtLeast)
        {
            return lengthsAgree
                ? new AcousticComparison(AcousticVerdict.Supports, "experimental: the opening matches and the catalog lengths agree (advisory only)", best, offset, overlap, profile)
                : new AcousticComparison(AcousticVerdict.Inconclusive, "the opening matches but the lengths disagree (an edit or truncation after the window)", best, offset, overlap, profile);
        }

        if (best < ChallengesBelow)
        {
            var low = profile.Count(p => p < ChallengesBelow);
            var uniform = profile.Length > 0 && low >= Math.Ceiling(UniformLowShare * profile.Length);
            return uniform
                ? new AcousticComparison(AcousticVerdict.Challenges, "experimental: uniformly different audio under one recording ID; review (cannot tell which file is wrong)", best, offset, overlap, profile)
                : new AcousticComparison(AcousticVerdict.Inconclusive, "a localised difference (possible damage or an edit), not a different recording", best, offset, overlap, profile);
        }

        return new AcousticComparison(AcousticVerdict.Inconclusive, "between the experimental bands (the remaster versus alternate-take zone)", best, offset, overlap, profile);
    }

    private static AcousticComparison Not(string why) => new AcousticComparison(AcousticVerdict.NotCompared, why);

    /// <summary>Few distinct items or mostly zero bits: silence and steady tones fingerprint alike whatever the recording.</summary>
    public static bool LowInformation(uint[] items)
    {
        var distinct = items.Distinct().Count();
        if (distinct < Math.Max(4, items.Length * LowInformationDistinctShare)) return true;
        var transitions = 0;
        for (var i = 1; i < items.Length; i++) transitions += BitOperations.PopCount(items[i] ^ items[i - 1]);
        return items.Length > 1 && transitions / (double)(items.Length - 1) < 1.0;
    }

    /// <summary>Similarity 1 − bit error rate at the best alignment within ±MaxOffsetItems; also the best clearly different offset.</summary>
    public static (double Similarity, int Offset, int Overlap, (double Similarity, int Offset) Second) Align(uint[] a, uint[] b)
    {
        var scores = new List<(double Sim, int Off, int Overlap)>();
        for (var off = -MaxOffsetItems; off <= MaxOffsetItems; off++)
        {
            var (sim, overlap) = Score(a, b, off);
            if (overlap >= MinOverlapItems) scores.Add((sim, off, overlap));
        }

        if (scores.Count == 0) return (0, 0, 0, (0, 0));
        var best = scores.OrderByDescending(s => s.Sim).ThenBy(s => Math.Abs(s.Off)).First();
        var second = scores.Where(s => Math.Abs(s.Off - best.Off) > 3).OrderByDescending(s => s.Sim).Select(s => (s.Sim, s.Off)).DefaultIfEmpty((0, 0)).First();
        return (best.Sim, best.Off, best.Overlap, second);
    }

    private static (double Similarity, int Overlap) Score(uint[] a, uint[] b, int offset)
    {
        int startA = Math.Max(0, offset), startB = Math.Max(0, -offset);
        var overlap = Math.Min(a.Length - startA, b.Length - startB);
        if (overlap <= 0) return (0, 0);
        long bits = 0;
        for (var i = 0; i < overlap; i++) bits += BitOperations.PopCount(a[startA + i] ^ b[startB + i]);
        return (1.0 - bits / (32.0 * overlap), overlap);
    }

    /// <summary>Similarity in ~10 s segments at the chosen alignment (localised damage versus uniform difference).</summary>
    public static double[] Profile(uint[] a, uint[] b, int offset)
    {
        int startA = Math.Max(0, offset), startB = Math.Max(0, -offset);
        var overlap = Math.Min(a.Length - startA, b.Length - startB);
        var segments = new List<double>();
        for (var s = 0; s + SegmentItems / 2 <= overlap; s += SegmentItems)
        {
            var n = Math.Min(SegmentItems, overlap - s);
            long bits = 0;
            for (var i = 0; i < n; i++) bits += BitOperations.PopCount(a[startA + s + i] ^ b[startB + s + i]);
            segments.Add(1.0 - bits / (32.0 * n));
        }

        return segments.ToArray();
    }
}

/// <summary>The only effects acoustic evidence may have (non-negotiable policy, design §12).</summary>
public static class AcousticEvidencePolicy
{
    /// <summary>Challenges, and only Challenges, may send a recording to review. Nothing else changes anything.</summary>
    public static bool SendsToReview(AcousticVerdict verdict) => verdict == AcousticVerdict.Challenges;
}
