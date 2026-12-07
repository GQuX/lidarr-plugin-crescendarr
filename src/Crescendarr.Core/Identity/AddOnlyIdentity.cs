#nullable enable
using System.Collections.Immutable;
using Crescendarr.Core.Domain;

namespace Crescendarr.Core.Identity;

// Add-only identity qualification (docs/architecture/addonly-identity-policy.md, rules I1-I4, X2, E1-E3). Pure: no Lidarr
// types, no I/O. A file that QUALIFIES here is only an identity candidate; whether it is EXECUTABLE is decided separately by
// stock's own decision on exactly the staged set (completeness, positive approval). Nothing here writes or approves.

/// <summary>One track of the MONITORED release. <see cref="MediumPosition"/> is the rank within its medium (catalog order).</summary>
public sealed record TrackFact(int TrackId, string RecordingId, ImmutableArray<string> OldRecordingIds, string ReleaseTrackId,
    ImmutableArray<string> OldReleaseTrackIds, string Title, int Medium, int MediumPosition, int DurationMs, bool HasFile);

/// <summary>The monitored release, and the (other) edition stock matched, when there is one: its exact (release-track, recording) pairs.</summary>
public sealed record ReleaseFact(string ReleaseId, string AlbumTitle, string ReleaseTitle, string ArtistId, string ArtistName, int MediumCount,
    ImmutableArray<TrackFact> Tracks, string? SiblingReleaseId = null, string? SiblingReleaseTitle = null,
    ImmutableArray<(string ReleaseTrackId, string RecordingId)> SiblingTracks = default);

/// <summary>Stock's per-track distance evidence: best track, second-best distance and every plausible track (null: unknown).</summary>
public sealed record UniquenessFact(int BestTrackId, double Best, double? SecondBest, ImmutableArray<int>? Plausible);

/// <summary>
/// One downloaded file: whether stock's per-track IDENTITY specification (the track-match distance check) accepts it (typed;
/// operational and album-level specifications are NOT identity, they decide executability, where stock's positive approval or
/// the typed check of every specification is required), its target
/// in the judged mode, its EMBEDDED values (never file-name fallbacks), its embedded IDs, and uniqueness with and without IDs.
/// </summary>
public sealed record FileFact(string Key, bool StockApproved, int? TargetTrackId, string? Title, int TrackNumber, int DiscNumber, int DurationMs,
    string? AlbumTag, string? ArtistTag, string? RecordingId, string? ReleaseTrackId, string? ReleaseId, string? ArtistId,
    UniquenessFact? WithIds, UniquenessFact? WithoutIds);

public enum IdentityOutcome
{
    /// <summary>Identity-qualified missing track: a candidate for an addition (executability is decided separately).</summary>
    Qualified,

    /// <summary>Identity-qualified, but its target already has a file (Add-only never replaces).</summary>
    NotMissing,

    /// <summary>Not qualified; the reasons say why. Its plausible targets are contested.</summary>
    Excluded,
}

public sealed record FileVerdict(string Key, int? TargetTrackId, IdentityOutcome Outcome, bool StrictIds, ImmutableArray<string> Reasons);

public sealed record IdentityVerdict(ImmutableArray<string> AlbumDoubts, ImmutableArray<int> Contested, ImmutableArray<FileVerdict> Files)
{
    public ImmutableArray<FileVerdict> Qualified => Files.Where(f => f.Outcome == IdentityOutcome.Qualified).ToImmutableArray();
}

public static class AddOnlyIdentity
{
    public const double ReferenceMargin = 0.10;
    public const double PlausibleDistance = 0.40;
    public const int MinimumCorroboratedDurationMs = 10_000;
    public const int MaximumDurationDifferenceMs = 3_000;
    private static readonly string[] CreditSeparators = { " & ", " x ", " X ", ", ", " feat. ", " feat ", " ft. ", " ft ", " featuring ", " and ", " with ", " vs. ", " vs " };

    public static IdentityVerdict Evaluate(ReleaseFact release, ImmutableArray<FileFact> files, double margin = ReferenceMargin)
    {
        ArgumentNullException.ThrowIfNull(release);
        var tracks = release.Tracks.IsDefault ? ImmutableArray<TrackFact>.Empty : release.Tracks;
        files = files.IsDefault ? ImmutableArray<FileFact>.Empty : files;
        var byId = tracks.ToDictionary(t => t.TrackId);
        var recordingCount = tracks.GroupBy(t => Norm(t.RecordingId)).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var titleCount = tracks.GroupBy(t => IdentityCorroboration.NormalizeTitle(t.Title)).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var filesPerTarget = files.Where(f => f.TargetTrackId != null).GroupBy(f => f.TargetTrackId!.Value).ToDictionary(g => g.Key, g => g.Count());
        var albumDoubts = AlbumDoubts(release, files).ToImmutableArray();

        var verdicts = new List<FileVerdict>();
        foreach (var f in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var reasons = new List<string>();
            var target = f.TargetTrackId is { } id && byId.TryGetValue(id, out var t) ? t : null;
            var strict = target != null && SameId(f.RecordingId, target.RecordingId) && SameId(f.ReleaseTrackId, target.ReleaseTrackId) &&
                         SameId(f.ReleaseId, release.ReleaseId) && SameId(f.ArtistId, release.ArtistId);
            if (target == null) reasons.Add("NOT_ON_MONITORED_RELEASE");
            else
            {
                if (!f.StockApproved) reasons.Add("STOCK_TRACK_SPECIFICATION_REJECTED");
                reasons.AddRange(albumDoubts.Select(d => "ALBUM_LEVEL:" + d));
                if (recordingCount.GetValueOrDefault(Norm(target.RecordingId)) > 1) reasons.Add("AMBIGUOUS_RECORDING");
                if (filesPerTarget.GetValueOrDefault(target.TrackId) > 1) reasons.Add("DUPLICATE_FILE_FOR_TRACK");
                reasons.AddRange(IdProblems(f, target, release));
                reasons.AddRange(TitleProblems(f, target, titleCount));
                reasons.AddRange(PositionProblems(f, target, release));
                reasons.AddRange(DurationProblems(f, target));
                reasons.AddRange(UniquenessProblems(f, target, margin));
            }

            var outcome = reasons.Count > 0 ? IdentityOutcome.Excluded : target!.HasFile ? IdentityOutcome.NotMissing : IdentityOutcome.Qualified;
            verdicts.Add(new FileVerdict(f.Key, target?.TrackId, outcome, strict, reasons.ToImmutableArray()));
        }

        // E2: every track an excluded file maps to or plausibly IS (with and without IDs) is contested; an unknown plausible
        // set contests every track.
        var contested = new HashSet<int>();
        foreach (var v in verdicts.Where(v => v.Outcome == IdentityOutcome.Excluded))
        {
            if (v.TargetTrackId is { } id) contested.Add(id);
            var f = files.First(x => x.Key == v.Key);
            foreach (var u in new[] { f.WithIds, f.WithoutIds })
            {
                if (u?.Plausible is { } plausible) contested.UnionWith(plausible);
                else contested.UnionWith(tracks.Select(x => x.TrackId));
            }
        }

        var final = verdicts.Select(v => v.Outcome == IdentityOutcome.Qualified && contested.Contains(v.TargetTrackId!.Value)
            ? v with { Outcome = IdentityOutcome.Excluded, Reasons = v.Reasons.Add("CONTESTED_TRACK") } : v).ToImmutableArray();
        return new IdentityVerdict(albumDoubts, contested.OrderBy(x => x).ToImmutableArray(), final);
    }

    private static IEnumerable<string> AlbumDoubts(ReleaseFact release, ImmutableArray<FileFact> files)
    {
        string AlbumOf(string? tag)
        {
            var n = IdentityCorroboration.NormalizeTitle(tag);
            return release.SiblingReleaseTitle != null && n == IdentityCorroboration.NormalizeTitle(release.SiblingReleaseTitle) ? IdentityCorroboration.NormalizeTitle(release.AlbumTitle) : n;
        }

        var albums = files.Select(f => AlbumOf(f.AlbumTag)).Distinct(StringComparer.Ordinal).ToList();
        if (albums.Any(a => a.Length == 0)) yield return "ALBUM_TAG_MISSING";
        else if (albums.Count > 1) yield return "ALBUM_TAG_INCONSISTENT";
        else if (albums.Count == 1 && albums[0] != IdentityCorroboration.NormalizeTitle(release.AlbumTitle) && albums[0] != IdentityCorroboration.NormalizeTitle(release.ReleaseTitle))
            yield return "ALBUM_TAG_MISMATCH";
        var expected = IdentityCorroboration.NormalizeTitle(release.ArtistName);
        foreach (var raw in files.Select(f => f.ArtistTag).Distinct(StringComparer.Ordinal))
        {
            var tag = IdentityCorroboration.NormalizeTitle(raw);
            if (tag.Length == 0) { yield return "ARTIST_TAG_MISSING"; continue; }
            if (tag == expected) continue;
            var parts = (raw ?? string.Empty).Split(CreditSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(IdentityCorroboration.NormalizeTitle).ToList();
            yield return parts.Count > 1 && parts.Contains(expected) ? "COLLABORATIVE_ARTIST_CREDIT" : "ARTIST_TAG_MISMATCH";
        }
    }

    private static IEnumerable<string> IdProblems(FileFact f, TrackFact target, ReleaseFact release)
    {
        string? Check(string? tag, Func<string, bool> ok, string conflict) =>
            string.IsNullOrWhiteSpace(tag) ? null : !Guid.TryParse(tag, out var g) || g == Guid.Empty ? "IDENTITY_TAG_MALFORMED" : ok(tag) ? null : conflict;
        var siblingPairs = release.SiblingTracks.IsDefault ? ImmutableArray<(string ReleaseTrackId, string RecordingId)>.Empty : release.SiblingTracks;
        // X2: the sibling edition's IDs only by EXACT catalog relationship (a release-track of that release whose recording
        // is the target's recording), and never when the file's own recording ID contradicts the target.
        var recordingOk = string.IsNullOrWhiteSpace(f.RecordingId) || SameId(f.RecordingId, target.RecordingId) || target.OldRecordingIds.Any(o => SameId(o, f.RecordingId));
        var siblingTrack = recordingOk && release.SiblingReleaseId != null &&
                           siblingPairs.Any(p => SameId(p.ReleaseTrackId, f.ReleaseTrackId) && SameId(p.RecordingId, target.RecordingId));
        var problems = new[]
        {
            Check(f.RecordingId, x => SameId(x, target.RecordingId) || target.OldRecordingIds.Any(o => SameId(o, x)), "IDENTITY_CONFLICT_RECORDING"),
            Check(f.ReleaseTrackId, x => SameId(x, target.ReleaseTrackId) || target.OldReleaseTrackIds.Any(o => SameId(o, x)) || siblingTrack, "IDENTITY_CONFLICT_RELEASE_TRACK"),
            Check(f.ReleaseId, x => SameId(x, release.ReleaseId) || (recordingOk && SameId(x, release.SiblingReleaseId) &&
                                                                     (string.IsNullOrWhiteSpace(f.ReleaseTrackId) || siblingTrack)), "IDENTITY_CONFLICT_RELEASE"),
            Check(f.ArtistId, x => SameId(x, release.ArtistId), "IDENTITY_CONFLICT_ARTIST"),
        };
        return problems.Where(p => p != null).Select(p => p!).Distinct();
    }

    private static IEnumerable<string> TitleProblems(FileFact f, TrackFact target, Dictionary<string, int> titleCount)
    {
        var expected = IdentityCorroboration.NormalizeTitle(target.Title);
        if (expected.Length == 0) yield return "TITLE_TOO_SHORT_TO_CORROBORATE";
        if (titleCount.GetValueOrDefault(expected) > 1) yield return "REPEATED_TITLE_ON_RELEASE";
        var tag = IdentityCorroboration.NormalizeTitle(f.Title);
        if (tag.Length == 0) yield return "TITLE_TAG_MISSING";
        else if (tag != expected) yield return "TITLE_MISMATCH";
    }

    private static IEnumerable<string> PositionProblems(FileFact f, TrackFact target, ReleaseFact release)
    {
        if (f.TrackNumber <= 0) yield return "TRACK_NUMBER_MISSING";
        else if (f.TrackNumber != target.MediumPosition) yield return "TRACK_NUMBER_MISMATCH";
        if (f.DiscNumber > 0 && f.DiscNumber != target.Medium) yield return "DISC_NUMBER_MISMATCH";
        else if (f.DiscNumber <= 0 && release.MediumCount > 1) yield return "DISC_NUMBER_MISSING";
    }

    private static IEnumerable<string> DurationProblems(FileFact f, TrackFact target)
    {
        if (target.DurationMs <= 0 || f.DurationMs <= 0) { yield return "DURATION_UNKNOWN"; yield break; }
        if (target.DurationMs < MinimumCorroboratedDurationMs) { yield return "SHORT_TRACK"; yield break; }
        if (Math.Abs(f.DurationMs - target.DurationMs) > Math.Min(MaximumDurationDifferenceMs, target.DurationMs / 10)) yield return "DURATION_MISMATCH";
    }

    private static IEnumerable<string> UniquenessProblems(FileFact f, TrackFact target, double margin)
    {
        foreach (var (u, name) in new[] { (f.WithIds, "WITH_IDS"), (f.WithoutIds, "WITHOUT_IDS") })
        {
            if (u == null) { yield return "UNIQUENESS_EVIDENCE_MISSING:" + name; continue; }
            var m = u.SecondBest is { } second ? second - u.Best : 1.0;
            if (u.BestTrackId != target.TrackId || m < margin) yield return "NOT_UNIQUE_ON_MONITORED_RELEASE:" + name;
        }
    }

    private static string Norm(string id) => Guid.TryParse(id, out var g) ? g.ToString("D") : (id ?? string.Empty).Trim().ToLowerInvariant();
    private static bool SameId(string? a, string? b) => Guid.TryParse(a, out var x) && Guid.TryParse(b, out var y) && x == y && x != Guid.Empty;
}
