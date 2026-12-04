using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Crescendarr.Core.Domain;
using Crescendarr.Core.Planning;
using Crescendarr.Core.Policies;

namespace Crescendarr.Core.Preview;

public enum TentativeAction { None, Add, Keep, Upgrade }

/// <summary>
/// A tentative, PREVIEW-ONLY comparison for a provisionally identified file. Deliberately not a <see cref="TrackDecision"/>:
/// it has no plan ID, no disposition and no expected track-file binding, so it cannot be handed to anything that writes.
/// </summary>
public sealed record TentativeComparison(
    string CandidateKey,
    string? RecordingId,
    TentativeAction Action,
    string Reason,
    bool PreservesExistingLyric);

public sealed record ProvisionalPreview(string Fingerprint, ImmutableArray<TentativeComparison> Comparisons)
{
    public static readonly ProvisionalPreview Empty = new(string.Empty, ImmutableArray<TentativeComparison>.Empty);
}

/// <summary>
/// M29: what the strict planner WOULD decide for provisionally identified files if their identity were confirmed. It
/// re-runs the UNCHANGED <see cref="MergePlanner"/> on an in-memory copy in which only Provisional files are treated as
/// identified, so every other rule still applies (edition, duplicates, ownership, existing-file verification, stock
/// eligibility, quality profile, lyrics). The what-if plan itself is discarded: only per-file tentative comparisons leave
/// this method, and the real plan, its ID and its disposition are computed elsewhere from the untouched snapshot.
/// </summary>
public static class ProvisionalProjection
{
    public static ProvisionalPreview Project(DownloadSnapshot incoming, AlbumSnapshot current, IHostQualityPolicy quality,
        ImmutableArray<IdentityAssessment> assessments, string verifiedPlanId)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(quality);
        var provisional = (assessments.IsDefault ? ImmutableArray<IdentityAssessment>.Empty : assessments)
            .Where(a => a.Tier == IdentityTier.Provisional).Select(a => a.CandidateKey).ToHashSet(StringComparer.Ordinal);
        if (provisional.Count == 0 || incoming.Files.IsDefault) return ProvisionalPreview.Empty;

        var whatIf = incoming with
        {
            Files = incoming.Files.Select(f => provisional.Contains(f.CandidateKey) && !f.IdentityVerified ? f with { IdentityVerified = true } : f).ToImmutableArray(),
        };
        var hypothetical = new MergePlanner().Plan(whatIf, current, quality);

        var comparisons = hypothetical.Decisions
            .Where(d => provisional.Contains(d.CandidateKey))
            .Select(d => new TentativeComparison(d.CandidateKey, d.RecordingIds.Length == 1 ? d.RecordingIds[0] : null,
                d.Action switch
                {
                    MergeAction.AddMissing => TentativeAction.Add,
                    MergeAction.Upgrade => TentativeAction.Upgrade,
                    MergeAction.KeepExisting => TentativeAction.Keep,
                    _ => TentativeAction.None,
                },
                d.ReasonCode, d.Lyrics.PreserveExistingLrc))
            .OrderBy(c => c.CandidateKey, StringComparer.Ordinal)
            .ToImmutableArray();
        return new ProvisionalPreview(Fingerprint(verifiedPlanId, assessments, comparisons), comparisons);
    }

    /// <summary>Its own namespace ("provisional-v1"), so it can never collide with or stand in for a verified plan ID.</summary>
    private static string Fingerprint(string verifiedPlanId, ImmutableArray<IdentityAssessment> assessments, ImmutableArray<TentativeComparison> comparisons)
    {
        var text = new StringBuilder("crescendarr-provisional-v1\n").Append(verifiedPlanId).Append('\n');
        foreach (var a in assessments.OrderBy(a => a.CandidateKey, StringComparer.Ordinal))
            text.Append(a.CandidateKey).Append('|').Append(a.Tier).Append('|').Append(string.Join(",", a.Uncertainty)).Append('\n');
        foreach (var c in comparisons)
            text.Append(c.CandidateKey).Append('|').Append(c.RecordingId).Append('|').Append(c.Action).Append('|').Append(c.Reason).Append('|').Append(c.PreservesExistingLyric).Append('\n');
        return "provisional-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
    }
}
