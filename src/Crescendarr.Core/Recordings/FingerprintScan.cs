#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

// M31b-2d: PURE planning for the manual fingerprint scan (design §1, §5 "Cache", §13): which copies a run may inspect,
// and when a cached fingerprint may be reused. No I/O. The scan stays manual-only and default-off; nothing here starts it.
namespace Crescendarr.Core.Recordings;

public static class FingerprintScanPolicy
{
    public const int DefaultFilesPerRun = 10;
    public const int MaxFilesPerRun = 25;
    public const int TotalSeconds = 300;
    public const int CacheSchema = 1;
    public const int MaxCacheEntries = 5000;
    public const int MaxCachedItems = 4000;
    public const int MaxPathLength = 4096;
}

/// <summary>Everything a cached fingerprint is only valid for (design §5): file identity, binary, algorithm, window, policies.</summary>
public sealed record FingerprintKey(
    int TrackFileId, string Path, long ExpectedSize, long ObservedSize, long ModifiedTicks, string FpcalcSha256, string FpcalcVersion, int Algorithm,
    int WindowSeconds, string CalibrationPolicy, string StagingPolicy);

public sealed record FingerprintCacheEntry(int Schema, FingerprintKey Key, string RecordingId, long CatalogDurationMs, uint[] Items, DateTime CapturedUtc);

public static class FingerprintCache
{
    /// <summary>Structural validation; an invalid entry is ignored (never trusted, never "repaired").</summary>
    public static string? Validate(FingerprintCacheEntry? e)
    {
        if (e == null) return "missing entry";
        if (e.Schema != FingerprintScanPolicy.CacheSchema) return "unsupported cache schema";
        var k = e.Key;
        if (k == null || k.TrackFileId <= 0 || string.IsNullOrEmpty(k.Path) || k.Path.Length > FingerprintScanPolicy.MaxPathLength) return "invalid file identity";
        if (k.ExpectedSize <= 0 || k.ObservedSize != k.ExpectedSize || k.ModifiedTicks <= 0) return "sizes or modification time invalid or inconsistent";
        if (k.FpcalcSha256?.Length != 64 || string.IsNullOrEmpty(k.FpcalcVersion) || string.IsNullOrEmpty(k.CalibrationPolicy) || string.IsNullOrEmpty(k.StagingPolicy))
            return "binary or policy identity missing";
        if (e.Items == null || e.Items.Length == 0 || e.Items.Length > FingerprintScanPolicy.MaxCachedItems) return "fingerprint missing or oversized";
        if (string.IsNullOrEmpty(e.RecordingId) || e.CatalogDurationMs <= 0) return "recording identity missing";
        if (e.CapturedUtc.Kind != DateTimeKind.Utc || e.CapturedUtc > DateTime.UtcNow.AddMinutes(5)) return "capture time invalid";
        return null;
    }

    /// <summary>Reusable only if valid and EVERY key field (file identity, binary, version, algorithm, window, policies) matches.</summary>
    public static bool Reusable(FingerprintCacheEntry? cached, FingerprintKey current, string recordingId) =>
        Validate(cached) == null && cached!.Key == current && string.Equals(cached.RecordingId, recordingId, StringComparison.Ordinal);
}

public sealed record ScanCandidate(int TrackFileId, string RecordingId, string Path, long ExpectedSize, long CatalogDurationMs, bool Preferred);

public sealed record ScanSkip(int TrackFileId, string Reason);

public sealed record ScanSelection(IReadOnlyList<ScanCandidate> Selected, IReadOnlyList<ScanSkip> Skipped);

public static class FingerprintCandidates
{
    /// <summary>
    /// Copies a manual run may fingerprint: recordings held more than once, a single recording ID, every copy available and
    /// not linked to several recordings, tag evidence that does not already require review (Agrees or Incomplete), and a
    /// known catalog duration. Whole recordings only (a comparison needs every copy), preferred copy first, within the
    /// per-run limit. Everything not selected is reported with its reason.
    /// </summary>
    public static ScanSelection Select(InventoryResult result, IReadOnlyDictionary<int, long> catalogDurationMs, int filesPerRun)
    {
        var limit = Math.Clamp(filesPerRun, 1, FingerprintScanPolicy.MaxFilesPerRun);
        var selected = new List<ScanCandidate>();
        var skipped = new List<ScanSkip>();
        foreach (var group in result.Groups.Where(g => g.Copies.Length > 1).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            string? why = null;
            if (group.RecordingIds.Length != 1) why = "not a single recording ID";
            else if (group.Copies.Any(c => c.Availability != Availability.Available)) why = "not every copy is confirmed available";
            else if (group.Copies.Any(c => c.MultiRecordingFile)) why = "a copy is linked to several recordings";
            else if (group.Copies.Any(c => c.IdentityState is not (AudioIdentityState.Agrees or AudioIdentityState.Incomplete)))
                why = "embedded-tag evidence is missing or already requires review (tags first)";
            else if (group.Copies.Any(c => !catalogDurationMs.TryGetValue(c.TrackFileId, out var d) || d <= 0)) why = "a catalog duration is missing";
            else if (selected.Count + group.Copies.Length > limit) why = $"the per-run limit ({limit} files) is reached";
            if (why != null)
            {
                skipped.AddRange(group.Copies.Select(c => new ScanSkip(c.TrackFileId, why)));
                continue;
            }

            selected.AddRange(group.Copies.OrderByDescending(c => c.TrackFileId == group.PreferredFileId).ThenBy(c => c.TrackFileId)
                .Select(c => new ScanCandidate(c.TrackFileId, group.RecordingIds[0], c.Path, c.Size, catalogDurationMs[c.TrackFileId], c.TrackFileId == group.PreferredFileId)));
        }

        return new ScanSelection(selected, skipped);
    }
}
