#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Crescendarr.Core.Preview;

// M29: AUDIT PREVIEW ONLY. Nothing in this namespace may feed MergePlanner's verified decisions, a plan ID, an approval,
// an import or any other write. The write-enabled plugin must never reference it (CI greps for that).

/// <summary>How strongly a downloaded file is tied to one track of the monitored release.</summary>
public enum IdentityTier
{
    /// <summary>All four embedded MusicBrainz IDs equal the matched track (the unchanged strict rule).</summary>
    Verified,

    /// <summary>Lidarr accepted the match and the file's own tags independently agree, but its embedded IDs are absent or incomplete.</summary>
    Provisional,

    /// <summary>Neither; the uncertainty codes say why.</summary>
    Unverified,
}

/// <summary>What the file's own tags say (Lidarr's tag reader output, nothing inferred).</summary>
public sealed record EmbeddedTags(
    string? RecordingId,
    string? ReleaseTrackId,
    string? ReleaseId,
    string? ReleaseArtistId,
    string? Title,
    int TrackNumber,
    int DiscNumber,
    int DurationMs,
    string? AlbumTitle,
    string? ArtistName);

/// <summary>One track of the MONITORED release as Lidarr's catalog holds it.</summary>
public sealed record CatalogTrack(
    string RecordingId,
    ImmutableArray<string> OldRecordingIds,
    string ReleaseTrackId,
    ImmutableArray<string> OldReleaseTrackIds,
    string Title,
    int MediumNumber,
    int Position,
    int DurationMs);

public sealed record CatalogRelease(
    string ReleaseId,
    ImmutableArray<string> OldReleaseIds,
    string AlbumTitle,
    string ReleaseTitle,
    string ArtistId,
    string ArtistName,
    int MediumCount,
    ImmutableArray<CatalogTrack> Tracks);

/// <summary>
/// Stock Lidarr's verdict on one file. <see cref="Accepted"/> must be POSITIVE evidence: the stock decision was approved,
/// or its only rejections are quality ones (so every identification specification passed).
/// </summary>
public sealed record HostMatch(bool Accepted, ImmutableArray<string> Rejections, double? TrackMatchPercent);

public sealed record CandidateEvidence(
    string CandidateKey,
    bool StrictlyVerified,
    HostMatch Host,
    ImmutableArray<string> MappedRecordingIds,
    EmbeddedTags Tags);

public sealed record DownloadEvidence(bool CandidateIsMonitored, CatalogRelease Monitored, ImmutableArray<CandidateEvidence> Candidates);

public sealed record IdentityAssessment(
    string CandidateKey,
    string? RecordingId,
    IdentityTier Tier,
    ImmutableArray<string> Evidence,
    ImmutableArray<string> Uncertainty);

public static class UncertaintyCodes
{
    public const string HostMatchRejected = "HOST_MATCH_REJECTED";
    public const string HostTrackMatchUnknown = "HOST_TRACK_MATCH_UNKNOWN";
    public const string EditionDisagreement = "EDITION_DISAGREEMENT";
    public const string MoreFilesThanTracks = "MORE_FILES_THAN_RELEASE_TRACKS";
    public const string AlbumTagMissing = "ALBUM_TAG_MISSING";
    public const string AlbumTagMismatch = "ALBUM_TAG_MISMATCH";
    public const string AlbumTagInconsistent = "ALBUM_TAG_INCONSISTENT";
    public const string ArtistTagMissing = "ARTIST_TAG_MISSING";
    public const string ArtistTagMismatch = "ARTIST_TAG_MISMATCH";
    public const string CollaborativeCredit = "COLLABORATIVE_ARTIST_CREDIT";
    public const string AmbiguousFileMapping = "AMBIGUOUS_FILE_MAPPING";
    public const string NotOnMonitoredRelease = "NOT_ON_MONITORED_RELEASE";
    public const string AmbiguousRecording = "AMBIGUOUS_RECORDING";
    public const string DuplicateFileForTrack = "DUPLICATE_FILE_FOR_TRACK";
    public const string IdentityTagMalformed = "IDENTITY_TAG_MALFORMED";
    public const string ConflictRecording = "IDENTITY_CONFLICT_RECORDING";
    public const string ConflictReleaseTrack = "IDENTITY_CONFLICT_RELEASE_TRACK";
    public const string ConflictRelease = "IDENTITY_CONFLICT_RELEASE";
    public const string ConflictArtist = "IDENTITY_CONFLICT_ARTIST";
    public const string TitleTagMissing = "TITLE_TAG_MISSING";
    public const string TitleMismatch = "TITLE_MISMATCH";
    public const string TitleTooShort = "TITLE_TOO_SHORT_TO_CORROBORATE";
    public const string RepeatedTitle = "REPEATED_TITLE_ON_RELEASE";
    public const string TrackNumberMissing = "TRACK_NUMBER_MISSING";
    public const string TrackNumberMismatch = "TRACK_NUMBER_MISMATCH";
    public const string DiscNumberMissing = "DISC_NUMBER_MISSING";
    public const string DiscNumberMismatch = "DISC_NUMBER_MISMATCH";
    public const string DurationUnknown = "DURATION_UNKNOWN";
    public const string DurationMismatch = "DURATION_MISMATCH";
    public const string ShortTrack = "SHORT_TRACK";
}

/// <summary>
/// Pure, strict two-tier identity assessment. A file is Provisional only when Lidarr positively accepted the match AND
/// every independent check of the file's own tags agrees AND nothing about the release makes the mapping ambiguous.
/// Any single doubt leaves it Unverified with the reason. Lidarr's inferred release is never promoted to Verified.
/// </summary>
public static class ProvisionalIdentity
{
    /// <summary>Tracks shorter than this carry too little duration evidence (e.g. one-letter interludes).</summary>
    public const int MinimumCorroboratedDurationMs = 10_000;

    /// <summary>Allowed length difference: 3 s, and never more than 10 % of the catalog length.</summary>
    public const int MaximumDurationDifferenceMs = 3_000;

    private static readonly string[] CreditSeparators = { " & ", " x ", " X ", ", ", " feat. ", " feat ", " ft. ", " ft ", " featuring ", " and ", " with ", " vs. ", " vs " };

    public static ImmutableArray<IdentityAssessment> Assess(DownloadEvidence download)
    {
        ArgumentNullException.ThrowIfNull(download);
        var release = download.Monitored;
        var candidates = download.Candidates.IsDefault ? ImmutableArray<CandidateEvidence>.Empty : download.Candidates;
        var tracks = release.Tracks.IsDefault ? ImmutableArray<CatalogTrack>.Empty : release.Tracks;

        // Download-level doubts apply to EVERY file: a provisional preview needs the whole album to hang together.
        var albumDoubts = new List<string>();
        if (!download.CandidateIsMonitored) albumDoubts.Add(UncertaintyCodes.EditionDisagreement);
        if (candidates.Any(c => !c.Host.Accepted)) albumDoubts.Add(UncertaintyCodes.HostMatchRejected);
        if (candidates.Length > tracks.Length) albumDoubts.Add(UncertaintyCodes.MoreFilesThanTracks);
        albumDoubts.AddRange(AlbumTagDoubts(candidates, release));
        albumDoubts.AddRange(ArtistTagDoubts(candidates, release));

        var recordingCounts = tracks.GroupBy(t => Normalize(t.RecordingId)).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var titleCounts = tracks.GroupBy(t => NormalizeTitle(t.Title)).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var filesPerRecording = candidates.Where(c => !c.MappedRecordingIds.IsDefault && c.MappedRecordingIds.Length == 1)
            .GroupBy(c => Normalize(c.MappedRecordingIds[0])).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var result = ImmutableArray.CreateBuilder<IdentityAssessment>();
        foreach (var candidate in candidates.OrderBy(c => c.CandidateKey, StringComparer.Ordinal))
        {
            var mapped = candidate.MappedRecordingIds.IsDefault ? ImmutableArray<string>.Empty : candidate.MappedRecordingIds;
            var recording = mapped.Length == 1 ? mapped[0] : null;
            var evidence = new List<string>();
            var doubts = new List<string>(albumDoubts);

            if (candidate.StrictlyVerified)
            {
                result.Add(new IdentityAssessment(candidate.CandidateKey, recording, IdentityTier.Verified,
                    ImmutableArray.Create("all four embedded MusicBrainz IDs (recording, release track, release, release artist) equal the matched track"),
                    ImmutableArray<string>.Empty));
                continue;
            }

            if (candidate.Host.Accepted && candidate.Host.TrackMatchPercent is { } percent)
                evidence.Add(string.Create(CultureInfo.InvariantCulture, $"Lidarr accepted the match (this track {percent:0.#}%)"));
            else if (candidate.Host.Accepted)
                doubts.Add(UncertaintyCodes.HostTrackMatchUnknown);

            var track = recording == null ? null : tracks.Where(t => SameId(t.RecordingId, recording)).ToList() is { Count: 1 } one ? one[0] : null;
            if (recording == null) doubts.Add(UncertaintyCodes.AmbiguousFileMapping);
            else if (!recordingCounts.TryGetValue(Normalize(recording), out var onRelease)) doubts.Add(UncertaintyCodes.NotOnMonitoredRelease);
            else if (onRelease > 1) doubts.Add(UncertaintyCodes.AmbiguousRecording);
            if (recording != null && filesPerRecording.TryGetValue(Normalize(recording), out var files) && files > 1) doubts.Add(UncertaintyCodes.DuplicateFileForTrack);

            var tags = candidate.Tags;
            doubts.AddRange(IdDoubts(tags, track, release, evidence));
            if (track != null)
            {
                doubts.AddRange(TitleDoubts(tags, track, titleCounts));
                doubts.AddRange(PositionDoubts(tags, track, release));
                doubts.AddRange(DurationDoubts(tags, track, evidence));
                if (!doubts.Any(d => d is UncertaintyCodes.TitleTagMissing or UncertaintyCodes.TitleMismatch or UncertaintyCodes.TitleTooShort or UncertaintyCodes.RepeatedTitle))
                    evidence.Add("the file's title tag equals the monitored track's title");
                if (!doubts.Any(d => d.StartsWith("TRACK_NUMBER", StringComparison.Ordinal) || d.StartsWith("DISC_NUMBER", StringComparison.Ordinal)))
                    evidence.Add(string.Create(CultureInfo.InvariantCulture, $"the file's disc/track number equals the monitored position ({track.MediumNumber}-{track.Position})"));
            }

            var distinct = doubts.Distinct(StringComparer.Ordinal).ToImmutableArray();
            result.Add(new IdentityAssessment(candidate.CandidateKey, recording,
                distinct.IsEmpty ? IdentityTier.Provisional : IdentityTier.Unverified,
                evidence.ToImmutableArray(), distinct));
        }

        return result.ToImmutable();
    }

    private static IEnumerable<string> AlbumTagDoubts(ImmutableArray<CandidateEvidence> candidates, CatalogRelease release)
    {
        var tags = candidates.Select(c => NormalizeTitle(c.Tags.AlbumTitle)).Distinct(StringComparer.Ordinal).ToList();
        if (tags.Any(t => t.Length == 0)) yield return UncertaintyCodes.AlbumTagMissing;
        else if (tags.Count > 1) yield return UncertaintyCodes.AlbumTagInconsistent;
        else if (tags.Count == 1 && tags[0] != NormalizeTitle(release.AlbumTitle) && tags[0] != NormalizeTitle(release.ReleaseTitle))
            yield return UncertaintyCodes.AlbumTagMismatch;
    }

    private static IEnumerable<string> ArtistTagDoubts(ImmutableArray<CandidateEvidence> candidates, CatalogRelease release)
    {
        var expected = NormalizeTitle(release.ArtistName);
        foreach (var raw in candidates.Select(c => c.Tags.ArtistName).Distinct(StringComparer.Ordinal))
        {
            var tag = NormalizeTitle(raw);
            if (tag.Length == 0) { yield return UncertaintyCodes.ArtistTagMissing; continue; }
            if (tag == expected) continue;

            // "Dave & Central Cee" is NOT "Dave": a joint credit is reported as such and never treated as interchangeable.
            var parts = (raw ?? string.Empty).Split(CreditSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(NormalizeTitle).ToList();
            yield return parts.Count > 1 && parts.Contains(expected) ? UncertaintyCodes.CollaborativeCredit : UncertaintyCodes.ArtistTagMismatch;
        }
    }

    private static IEnumerable<string> IdDoubts(EmbeddedTags tags, CatalogTrack? track, CatalogRelease release, List<string> evidence)
    {
        var present = 0;
        string? Check(string? value, string expected, ImmutableArray<string> old, string conflict, string what)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            present++;
            if (!Guid.TryParse(value, out var id) || id == Guid.Empty) return UncertaintyCodes.IdentityTagMalformed;
            if (SameId(value, expected)) { evidence.Add($"embedded {what} ID agrees"); return null; }
            if (!old.IsDefault && old.Any(o => SameId(o, value)))
            {
                evidence.Add($"embedded {what} ID is a merged (older) MusicBrainz ID of the matched one");
                return null;
            }

            return conflict;
        }

        var doubts = new List<string?>
        {
            Check(tags.ReleaseId, release.ReleaseId, release.OldReleaseIds, UncertaintyCodes.ConflictRelease, "release"),
            Check(tags.ReleaseArtistId, release.ArtistId, ImmutableArray<string>.Empty, UncertaintyCodes.ConflictArtist, "release artist"),
        };
        if (track != null)
        {
            doubts.Add(Check(tags.RecordingId, track.RecordingId, track.OldRecordingIds, UncertaintyCodes.ConflictRecording, "recording"));
            doubts.Add(Check(tags.ReleaseTrackId, track.ReleaseTrackId, track.OldReleaseTrackIds, UncertaintyCodes.ConflictReleaseTrack, "release track"));
        }
        else if (!string.IsNullOrWhiteSpace(tags.RecordingId) || !string.IsNullOrWhiteSpace(tags.ReleaseTrackId))
        {
            present++;
        }

        if (present == 0) evidence.Add("the file carries no embedded MusicBrainz IDs");
        return doubts.Where(d => d != null).Select(d => d!);
    }

    private static IEnumerable<string> TitleDoubts(EmbeddedTags tags, CatalogTrack track, Dictionary<string, int> titleCounts)
    {
        var expected = NormalizeTitle(track.Title);
        // A title with no letters or digits ("=") carries no identity at all. One-letter titles are allowed, but the
        // repeated-title and short-track rules below still refuse interludes such as G-O-D-=-L-O-V-E.
        if (expected.Length == 0) yield return UncertaintyCodes.TitleTooShort;
        if (titleCounts.TryGetValue(expected, out var count) && count > 1) yield return UncertaintyCodes.RepeatedTitle;
        var tag = NormalizeTitle(tags.Title);
        if (tag.Length == 0) yield return UncertaintyCodes.TitleTagMissing;
        else if (tag != expected) yield return UncertaintyCodes.TitleMismatch;
    }

    private static IEnumerable<string> PositionDoubts(EmbeddedTags tags, CatalogTrack track, CatalogRelease release)
    {
        if (tags.TrackNumber <= 0) yield return UncertaintyCodes.TrackNumberMissing;
        else if (tags.TrackNumber != track.Position) yield return UncertaintyCodes.TrackNumberMismatch;
        if (tags.DiscNumber > 0 && tags.DiscNumber != track.MediumNumber) yield return UncertaintyCodes.DiscNumberMismatch;
        else if (tags.DiscNumber <= 0 && release.MediumCount > 1) yield return UncertaintyCodes.DiscNumberMissing;
    }

    private static IEnumerable<string> DurationDoubts(EmbeddedTags tags, CatalogTrack track, List<string> evidence)
    {
        if (track.DurationMs <= 0 || tags.DurationMs <= 0) { yield return UncertaintyCodes.DurationUnknown; yield break; }
        if (track.DurationMs < MinimumCorroboratedDurationMs) { yield return UncertaintyCodes.ShortTrack; yield break; }
        var allowed = Math.Min(MaximumDurationDifferenceMs, track.DurationMs / 10);
        var difference = Math.Abs(tags.DurationMs - track.DurationMs);
        if (difference > allowed) yield return UncertaintyCodes.DurationMismatch;
        else evidence.Add(string.Create(CultureInfo.InvariantCulture, $"the file's length is within {difference / 1000.0:0.0} s of the monitored track"));
    }

    /// <summary>Case, accents, punctuation and spacing are ignored; letters and digits in any script are kept.</summary>
    public static string NormalizeTitle(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var decomposed = value.Normalize(NormalizationForm.FormKD);
        var text = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(c)) text.Append(char.ToLowerInvariant(c));
            else if (c == '&') text.Append("and");
        }

        return text.ToString();
    }

    private static string Normalize(string id) => Guid.TryParse(id, out var g) ? g.ToString("D") : id.Trim().ToLowerInvariant();

    private static bool SameId(string? a, string? b) => Guid.TryParse(a, out var x) && Guid.TryParse(b, out var y) && x == y && x != Guid.Empty;
}
