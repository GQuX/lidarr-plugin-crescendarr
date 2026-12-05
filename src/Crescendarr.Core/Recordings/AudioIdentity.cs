#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using Crescendarr.Core.Preview;

namespace Crescendarr.Core.Recordings;

// M31b: AUDIT-ONLY audio identity evidence from a file's own embedded tags. Pure: the host reads the tags (bounded,
// isolated, cached) and passes them in. Evidence can CORROBORATE or CHALLENGE a catalog link; it never authorises an action.

public enum InspectionStatus
{
    /// <summary>The tags were read.</summary>
    Read,

    /// <summary>The file was reached but its tags/stream could not be parsed (corrupt or unsupported).</summary>
    Unreadable,

    /// <summary>The storage call did not return in time, or the worker is stuck: UNKNOWN, never "missing".</summary>
    StorageUnavailable,

    /// <summary>
    /// M31b-1.1: the file no longer matches what the inventory was built on (size differs from Lidarr's record, it vanished,
    /// or its size/modification time moved while it was being read). Any reading is discarded and not cached.
    /// </summary>
    Changed,
}

/// <summary>What the host read from one file (or took from its cache).</summary>
public sealed record TagReading(
    InspectionStatus Status, string? RecordingId, string? ReleaseArtistId, string? Title, string? ArtistName, int DurationMs,
    bool FromCache, string? Detail);

/// <summary>Catalog facts the file's tags are checked against (its group's recording IDs, its own album's artist).</summary>
public sealed record CopyCatalogFacts(ImmutableArray<string> RecordingIds, string? AlbumArtistId, ImmutableArray<string> Titles, int CatalogDurationMs);

public enum AudioIdentityState
{
    /// <summary>Embedded recording ID equals the catalog recording (current or merged) and nothing contradicts it.</summary>
    Agrees,

    /// <summary>No embedded recording ID. Not assumed wrong; title/length may still corroborate (Provisional).</summary>
    Incomplete,

    /// <summary>An embedded identifier points elsewhere (another recording or another release artist).</summary>
    Contradicts,

    /// <summary>Malformed identifiers, or the length disagrees with the catalog despite an agreeing ID (edit or mis-tag?).</summary>
    Ambiguous,

    /// <summary>Not inspected in this run (inspection off, outside the budget, not a duplicate candidate).</summary>
    NotInspected,

    /// <summary>Inspection could not be completed (unreadable file, storage unavailable): unknown, never "missing".</summary>
    InspectionFailed,
}

public sealed record AudioIdentityResult(AudioIdentityState State, AudioEvidence Evidence, ImmutableArray<string> Reasons)
{
    public static readonly AudioIdentityResult NotInspected =
        new(AudioIdentityState.NotInspected, AudioEvidence.NotRead, ImmutableArray.Create("not inspected in this run"));

    /// <summary>States that must send the recording to review instead of a recommendation.</summary>
    public bool RequiresReview => State is AudioIdentityState.Contradicts or AudioIdentityState.Ambiguous or AudioIdentityState.InspectionFailed;
}

public static class AudioIdentity
{
    /// <summary>Lengths are compared only for tracks of at least this length (shorter ones carry little evidence).</summary>
    public const int MinimumComparableDurationMs = 10_000;

    /// <summary>Allowed length difference: 3 s, and never more than 10 % (same rule as M29).</summary>
    public const int MaximumDurationDifferenceMs = 3_000;

    public static AudioIdentityResult Assess(TagReading? reading, CopyCatalogFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (reading == null) return AudioIdentityResult.NotInspected;
        if (reading.Status == InspectionStatus.StorageUnavailable)
            return new(AudioIdentityState.InspectionFailed, AudioEvidence.NotRead,
                ImmutableArray.Create("storage did not answer in time: inspection incomplete (unknown, never treated as missing)"));
        if (reading.Status == InspectionStatus.Changed)
            return new(AudioIdentityState.InspectionFailed, AudioEvidence.NotRead,
                ImmutableArray.Create("the file changed since Lidarr's record or during inspection: no evidence kept, recording needs review" + (reading.Detail == null ? string.Empty : " (" + reading.Detail + ")")));
        if (reading.Status == InspectionStatus.Unreadable)
            return new(AudioIdentityState.InspectionFailed, AudioEvidence.NotRead,
                ImmutableArray.Create("the file's tags or stream could not be parsed (corrupt or unsupported)" + (reading.Detail == null ? string.Empty : ": " + reading.Detail)));

        var reasons = new List<string>();
        if (reading.FromCache) reasons.Add("from the evidence cache (file size and modification time unchanged)");
        var catalogIds = (facts.RecordingIds.IsDefault ? ImmutableArray<string>.Empty : facts.RecordingIds).Select(Id).Where(i => i != null).Select(i => i!).ToHashSet(StringComparer.Ordinal);

        // Release artist: compared with THIS copy's album artist (a compilation copy legitimately carries Various Artists).
        if (!string.IsNullOrWhiteSpace(reading.ReleaseArtistId))
        {
            if (Id(reading.ReleaseArtistId) is not { } tagArtist)
                return new(AudioIdentityState.Ambiguous, AudioEvidence.Unverified, Append(reasons, "embedded release-artist ID is malformed"));
            if (Id(facts.AlbumArtistId) is { } catalogArtist && tagArtist != catalogArtist)
                return new(AudioIdentityState.Contradicts, AudioEvidence.Unverified, Append(reasons, $"embedded release-artist ID {Short(tagArtist)} differs from the album's artist {Short(catalogArtist)}"));
        }

        var duration = DurationCheck(reading.DurationMs, facts.CatalogDurationMs);
        if (!string.IsNullOrWhiteSpace(reading.RecordingId))
        {
            if (Id(reading.RecordingId) is not { } tagRecording)
                return new(AudioIdentityState.Ambiguous, AudioEvidence.Unverified, Append(reasons, "embedded recording ID is malformed (several values or not a MusicBrainz ID)"));
            if (!catalogIds.Contains(tagRecording))
                return new(AudioIdentityState.Contradicts, AudioEvidence.Unverified,
                    Append(reasons, $"embedded recording ID {Short(tagRecording)} differs from the catalog recording {string.Join("/", catalogIds.Select(Short))}"));
            if (duration.Mismatch)
                return new(AudioIdentityState.Ambiguous, AudioEvidence.Unverified,
                    Append(reasons, $"embedded recording ID agrees, but the file's length differs from the catalog by {duration.DifferenceMs / 1000.0:0.0} s (possible edit or mis-tag)"));
            reasons.Add("embedded recording ID equals the catalog recording (metadata consistency; the audio itself is not compared)");
            reasons.Add(duration.Agrees ? $"length within {duration.DifferenceMs / 1000.0:0.0} s of the catalog" : "length not compared (" + duration.Why + ")");
            return new(AudioIdentityState.Agrees, AudioEvidence.Verified, reasons.ToImmutableArray());
        }

        // No embedded recording ID: never assumed wrong. Title + length can corroborate (Provisional), nothing more.
        var titles = (facts.Titles.IsDefault ? ImmutableArray<string>.Empty : facts.Titles).Select(ProvisionalIdentity.NormalizeTitle).Where(t => t.Length > 0).ToHashSet(StringComparer.Ordinal);
        var tagTitle = ProvisionalIdentity.NormalizeTitle(reading.Title);
        var titleAgrees = tagTitle.Length > 0 && titles.Contains(tagTitle);
        if (duration.Mismatch)
            return new(AudioIdentityState.Ambiguous, AudioEvidence.Unverified,
                Append(reasons, $"no embedded recording ID, and the file's length differs from the catalog by {duration.DifferenceMs / 1000.0:0.0} s"));
        reasons.Add("no embedded recording ID (tags incomplete; not assumed wrong)");
        if (titleAgrees && duration.Agrees)
        {
            reasons.Add($"title tag and length (within {duration.DifferenceMs / 1000.0:0.0} s) agree with the catalog");
            return new(AudioIdentityState.Incomplete, AudioEvidence.Provisional, reasons.ToImmutableArray());
        }

        reasons.Add(tagTitle.Length == 0 ? "no title tag" : titleAgrees ? "title agrees" : "title tag differs from the catalog titles (versions are often labelled differently)");
        if (!duration.Agrees) reasons.Add("length not compared (" + duration.Why + ")");
        return new(AudioIdentityState.Incomplete, AudioEvidence.NotRead, reasons.ToImmutableArray());
    }

    private static (bool Agrees, bool Mismatch, int DifferenceMs, string Why) DurationCheck(int fileMs, int catalogMs)
    {
        if (fileMs <= 0 || catalogMs <= 0) return (false, false, 0, "length unknown");
        if (catalogMs < MinimumComparableDurationMs) return (false, false, 0, "track shorter than 10 s");
        var difference = Math.Abs(fileMs - catalogMs);
        var allowed = Math.Min(MaximumDurationDifferenceMs, catalogMs / 10);
        return difference <= allowed ? (true, false, difference, string.Empty) : (false, true, difference, string.Empty);
    }

    private static ImmutableArray<string> Append(List<string> reasons, string reason)
    {
        reasons.Add(reason);
        return reasons.ToImmutableArray();
    }

    private static string? Id(string? value) => Guid.TryParse(value?.Trim(), out var g) && g != Guid.Empty ? g.ToString("D") : null;

    /// <summary>Full IDs: MusicBrainz IDs can share a prefix, so an abbreviated pair could look identical (seen in CI).</summary>
    private static string Short(string id) => id;

    /// <summary>Formats a duration for reports.</summary>
    public static string Seconds(int ms) => (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s";
}
