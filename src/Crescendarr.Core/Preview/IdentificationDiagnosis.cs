#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Crescendarr.Core.Preview;

public enum IdentificationCategory
{
    /// <summary>Lidarr accepted the match and chose the monitored edition.</summary>
    Identified,

    /// <summary>Lidarr confidently matched ANOTHER edition of this album (a genuine edition disagreement).</summary>
    AlternateEdition,

    /// <summary>Lidarr's own identification thresholds failed; its best guess is not an identification at all.</summary>
    WeakHostMatch,

    /// <summary>No single candidate release.</summary>
    Unidentified,
}

/// <summary>Download-level explanation. Diagnostic only: the planner's safety disposition is decided elsewhere and is unchanged.</summary>
public sealed record IdentificationDiagnosis(
    IdentificationCategory Category,
    bool EditionDiffers,
    double? AlbumMatchPercent,
    double? AlbumMatchRequiredPercent,
    double? WorstTrackMatchPercent,
    double? WorstTrackRequiredPercent,
    ImmutableArray<string> DifferingComponents,
    string Summary);

public static class IdentificationDiagnoser
{
    // Exact stock v3.1.6.5079 rejection texts (CloseAlbumMatchSpecification / CloseTrackMatchSpecification). Percentages are
    // formatted with the host culture ("72.0 %", "72,0%"), so the number pattern is tolerant; the prefixes are exact.
    private static readonly Regex AlbumPattern = new(@"^Album match is not close enough: (?<got>\d+(?:[.,]\d+)?)\s*%\s*vs\s*(?<need>\d+(?:[.,]\d+)?)\s*%\s*(?:\[(?<why>[^\]]*)\])?", RegexOptions.CultureInvariant);
    private static Regex AlbumRejection() => AlbumPattern;

    private static readonly Regex TrackPattern = new(@"^(?:Worst track match|Track match is not close enough): (?<got>\d+(?:[.,]\d+)?)\s*%\s*vs\s*(?<need>\d+(?:[.,]\d+)?)\s*%\s*(?:\[(?<why>[^\]]*)\])?", RegexOptions.CultureInvariant);
    private static Regex TrackRejection() => TrackPattern;

    /// <summary>True when a stock rejection reason is one of Lidarr's identification-confidence failures.</summary>
    public static bool IsIdentificationRejection(string? reason) =>
        reason != null && (AlbumRejection().IsMatch(reason) || TrackRejection().IsMatch(reason) || reason.StartsWith("No tracks matched", StringComparison.Ordinal));

    public static IdentificationDiagnosis Diagnose(string? candidateReleaseId, string? monitoredReleaseId, string? candidateTitle,
        IEnumerable<string?> stockRejections)
    {
        var reasons = stockRejections.Where(r => r != null).Select(r => r!).Distinct(StringComparer.Ordinal).ToList();
        double? album = null, albumNeed = null, track = null, trackNeed = null;
        var components = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var reason in reasons)
        {
            if (AlbumRejection().Match(reason) is { Success: true } a)
            {
                album = Min(album, Number(a.Groups["got"].Value));
                albumNeed = Number(a.Groups["need"].Value);
                Components(a, components);
            }
            else if (TrackRejection().Match(reason) is { Success: true } t)
            {
                track = Min(track, Number(t.Groups["got"].Value));
                trackNeed = Number(t.Groups["need"].Value);
                Components(t, components);
            }
        }

        var noTracks = reasons.Any(r => r.StartsWith("No tracks matched", StringComparison.Ordinal));
        var differs = candidateReleaseId != null && monitoredReleaseId != null && !SameId(candidateReleaseId, monitoredReleaseId);
        var parts = components.ToImmutableArray();
        string Scores()
        {
            var text = new List<string>();
            if (album != null) text.Add(string.Create(CultureInfo.InvariantCulture, $"album match {album:0.#}% (needs {albumNeed:0.#}%)"));
            if (track != null) text.Add(string.Create(CultureInfo.InvariantCulture, $"worst track match {track:0.#}% (needs {trackNeed:0.#}%)"));
            if (noTracks) text.Add("no tracks matched");
            if ((album != null && album >= albumNeed) || (track != null && track >= trackNeed))
                text.Add("a score shown equal to its threshold was rounded for display: Lidarr's exact score was just below it");
            if (!parts.IsEmpty) text.Add("differing: " + string.Join(", ", parts));
            return string.Join("; ", text);
        }

        if (candidateReleaseId == null)
            return new IdentificationDiagnosis(IdentificationCategory.Unidentified, false, album, albumNeed, track, trackNeed, parts,
                "Lidarr did not identify one release for this download.");

        if (album != null || track != null || noTracks)
        {
            var guess = differs
                ? $"Its best guess was a different edition ({candidateTitle ?? candidateReleaseId}) than the one you monitor; a rejected guess is not evidence of an alternate edition."
                : "Its best guess was the edition you monitor, but Lidarr rejected that match, so it is not treated as an identification.";
            return new IdentificationDiagnosis(IdentificationCategory.WeakHostMatch, differs, album, albumNeed, track, trackNeed, parts,
                $"Lidarr could not identify this download confidently: {Scores()}. {guess}");
        }

        return differs
            ? new IdentificationDiagnosis(IdentificationCategory.AlternateEdition, true, null, null, null, null, parts,
                $"Lidarr matched another edition of this album ({candidateTitle ?? candidateReleaseId}), not the one you monitor. Tracklists can differ between editions; nothing is merged across editions.")
            : new IdentificationDiagnosis(IdentificationCategory.Identified, false, null, null, null, null, parts,
                "Lidarr accepted the match to the edition you monitor.");
    }

    private static void Components(Match match, SortedSet<string> into)
    {
        foreach (var part in match.Groups["why"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) into.Add(part);
    }

    private static double? Min(double? current, double value) => current == null ? value : Math.Min(current.Value, value);

    private static double Number(string text) => double.Parse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static bool SameId(string a, string b) => Guid.TryParse(a, out var x) && Guid.TryParse(b, out var y) && x == y;
}
