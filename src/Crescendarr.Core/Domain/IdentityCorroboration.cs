using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Crescendarr.Core.Domain;

/// <summary>
/// Swapped-ID safety rule (strict tier). Embedded MusicBrainz IDs that agree with the host's matched track are NOT independent
/// evidence: the host chose that track partly FROM those IDs, so a self-consistently mistagged file "matches" its wrong
/// track. The file's own EMBEDDED title and track number (never values inferred from the file name) must therefore agree
/// with the matched track as well, and its length must not differ flagrantly.
/// </summary>
public static class IdentityCorroboration
{
    public const string TitleMissing = "EMBEDDED_TITLE_MISSING";
    public const string TitleMismatch = "TITLE_MISMATCH";
    public const string TrackNumberMissing = "EMBEDDED_TRACK_NUMBER_MISSING";
    public const string TrackNumberMismatch = "TRACK_NUMBER_MISMATCH";
    public const string DiscNumberMismatch = "DISC_NUMBER_MISMATCH";
    public const string DurationMismatch = "DURATION_MISMATCH";

    /// <summary>Flagrant length difference: beyond the host's own free window (10 s) and beyond 10 % of the track.</summary>
    public const int FreeDurationDifferenceMs = 10_000;

    /// <summary>What the file itself carries: embedded tags and the decoded length (never file-name fallbacks).</summary>
    public sealed record Embedded(string? Title, int TrackNumber, int DiscNumber, int DurationMs);

    /// <summary>
    /// The matched catalog track. <paramref name="Position"/> is the catalog's track position, <paramref name="TotalPosition"/>
    /// the position counted across all media and <paramref name="MediumPosition"/> the rank within its medium (derived from the
    /// catalog order): a file's track number may be any of them, so per-disc and absolute numbering both corroborate whichever
    /// convention the catalog stores.
    /// </summary>
    public sealed record Matched(string Title, int Position, int TotalPosition, int Medium, int DurationMs, int MediumPosition = 0);

    public static ImmutableArray<string> Problems(Embedded file, Matched track)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(track);
        var problems = ImmutableArray.CreateBuilder<string>();
        var title = NormalizeTitle(file.Title);
        if (title.Length == 0) problems.Add(TitleMissing);
        else if (title != NormalizeTitle(track.Title)) problems.Add(TitleMismatch);
        if (file.TrackNumber <= 0) problems.Add(TrackNumberMissing);
        else if (file.TrackNumber != track.Position && file.TrackNumber != track.TotalPosition && (track.MediumPosition <= 0 || file.TrackNumber != track.MediumPosition))
            problems.Add(TrackNumberMismatch);
        if (file.DiscNumber > 0 && file.DiscNumber != track.Medium) problems.Add(DiscNumberMismatch);
        if (file.DurationMs > 0 && track.DurationMs > 0 &&
            Math.Abs(file.DurationMs - track.DurationMs) > Math.Max(FreeDurationDifferenceMs, track.DurationMs / 10)) problems.Add(DurationMismatch);
        return problems.ToImmutable();
    }

    /// <summary>Case, accents, punctuation and spacing are ignored; letters and digits in any script are kept; "&amp;" is "and".</summary>
    public static string NormalizeTitle(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var decomposed = value.Normalize(NormalizationForm.FormKD);
        var text = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(c)) text.Append(char.ToLowerInvariant(c));
            else if (c == '&') text.Append("and");
        }

        return text.ToString();
    }
}
