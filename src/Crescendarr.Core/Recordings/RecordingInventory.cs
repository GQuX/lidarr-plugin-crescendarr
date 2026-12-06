#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Crescendarr.Core.Policies;
using Crescendarr.Core.Preview;

namespace Crescendarr.Core.Recordings;

// M31a: READ-ONLY recording-first inventory. Pure: no I/O, no host calls, no writes. Availability is an INPUT produced by
// the host's bounded probe. Nothing here may feed the verified planner, an approval or any write (CI boundary check).

/// <summary>Release category used ONLY after availability, identity, profile compatibility and lyrics (operator order).</summary>
public enum ReleaseCategory { Album = 0, EP = 1, CompilationOrSoundtrack = 2, Single = 3, Other = 4 }

public enum Availability { Available, Missing, SizeMismatch, ReachedThroughLink, Unavailable, NotProbed }

/// <summary>Axis B. M31a never reads audio, so every copy is NotRead.</summary>
public enum AudioEvidence { NotRead, Verified, Provisional, Unverified }

public enum GroupDecision { Decided, Undecided, NoCopy, NoUsableCopy }

/// <summary>Axis A per album row. Never a statement about audio content and never an action authority.</summary>
public enum ReleaseVerdict { ContainsExclusive, CatalogUnknown, HoldsPreferredCopy, CatalogRedundantWithCopies, CatalogRedundantCatalogOnly, NoTracks }

public enum TrackCoverage { Exclusive, CoveredByCopy, CoveredCatalogOnly, HoldsPreferred, Unknown }

public sealed record CatalogAlbum(
    int AlbumId, int ArtistId, string ArtistName, string Title, string ForeignAlbumId, string PrimaryType,
    ImmutableArray<string> SecondaryTypes, bool Monitored, int MonitoredReleaseId, string? MonitoredReleaseForeignId, string ProfileKey,
    string? ArtistForeignId = null)
{
    public ReleaseCategory Category => Categorize(PrimaryType, SecondaryTypes);

    public static ReleaseCategory Categorize(string? primary, ImmutableArray<string> secondary)
    {
        var types = secondary.IsDefault ? ImmutableArray<string>.Empty : secondary;
        if (types.Any(s => string.Equals(s, "Compilation", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "Soundtrack", StringComparison.OrdinalIgnoreCase)))
            return ReleaseCategory.CompilationOrSoundtrack;
        return (primary ?? string.Empty).ToLowerInvariant() switch
        {
            "album" => ReleaseCategory.Album,
            "ep" => ReleaseCategory.EP,
            "single" => ReleaseCategory.Single,
            _ => ReleaseCategory.Other,
        };
    }
}

public sealed record CatalogTrack(
    int TrackId, int AlbumId, int ReleaseId, bool OnMonitoredRelease, string? RecordingId, ImmutableArray<string> OldRecordingIds,
    string Title, int Medium, int Position, int DurationMs, int TrackFileId);

public sealed record CatalogFile(
    int TrackFileId, int AlbumId, string Path, long Size, string QualityName, string QualityToken, DateTime DateAdded, bool HasLyric);

/// <summary>Quality comparison through the artist's stock profile; Incomparable whenever it cannot rank (Unknown etc.).</summary>
public interface IRecordingQualityComparer
{
    /// <summary>How <paramref name="a"/> compares with <paramref name="b"/> under <paramref name="profileKey"/>.</summary>
    IncomingQuality Compare(string profileKey, string a, string b);
}

public sealed record InventoryInput(
    ImmutableArray<CatalogAlbum> Albums,
    ImmutableArray<CatalogTrack> Tracks,
    ImmutableArray<CatalogFile> Files,
    IReadOnlyDictionary<int, Availability> FileAvailability,
    IReadOnlyDictionary<int, AudioEvidence>? FileEvidence = null,
    IReadOnlyDictionary<int, AudioIdentityResult>? FileIdentity = null,
    IReadOnlyDictionary<int, DateTime>? AvailabilityObservedUtc = null,
    DateTime? ObservationRunUtc = null);

public sealed record CopyView(
    int TrackFileId, int AlbumId, string Path, long Size, string QualityName, ReleaseCategory Category, bool AlbumMonitored,
    Availability Availability, AudioEvidence Evidence, int LinkedTracks, bool MultiRecordingFile, bool HasLyric, string Role, string? Note,
    AudioIdentityState IdentityState = AudioIdentityState.NotInspected, ImmutableArray<string> IdentityReasons = default,
    DateTime? AvailabilityObservedUtc = null);

public sealed record AppearanceView(int TrackId, int AlbumId, ReleaseCategory Category, bool AlbumMonitored, bool OnMonitoredRelease, int Medium, int Position, string Title, int DurationMs, int TrackFileId);

public sealed record RecordingGroup(
    string Key, ImmutableArray<string> RecordingIds, string Title, ImmutableArray<AppearanceView> Appearances, ImmutableArray<CopyView> Copies,
    GroupDecision Decision, int? PreferredFileId, ImmutableArray<string> Reasons);

public sealed record TrackFinding(int TrackId, int Medium, int Position, string Title, string? RecordingKey, TrackCoverage Coverage, ImmutableArray<int> OtherAlbumIds, string Reason);

public sealed record ReleaseFinding(
    int AlbumId, int ArtistId, string ArtistName, string Title, ReleaseCategory Category, ImmutableArray<string> SecondaryTypes, bool Monitored,
    int MonitoredReleaseId, string? MonitoredReleaseForeignId, ReleaseVerdict Verdict, AudioEvidence AudioEvidence, string ActionEligibility,
    ImmutableArray<string> BlockingReasons, ImmutableArray<TrackFinding> Tracks, int InternalDuplicateRecordings, long RedundantCopyBytes);

public sealed record EditionOverlap(int ArtistId, int AlbumA, int AlbumB, int Shared, int TotalA, int TotalB, bool AContainedInB, bool BContainedInA);

public sealed record NeighbourVariant(string Key, string Title, int DurationMs, int Albums);

public sealed record VersionNeighbours(int ArtistId, string BaseTitle, ImmutableArray<NeighbourVariant> Variants, bool CatalogReviewHint);

public sealed record SpaceFigures(long TheoreticalBytes, int TheoreticalCopies, long BlockedWhileMonitoredBytes, int BlockedWhileMonitoredCopies,
    long TagVerifiedCandidateBytes, int TagVerifiedCandidateCopies, string TagVerifiedCandidateNote, long UndecidedBytes, int UndecidedCopies,
    long ActionEligibleBytes = 0, int ActionEligibleCopies = 0, string ActionEligibleNote = SpaceWording.NothingEligible);

/// <summary>Space wording kept in one place so every report says the same thing.</summary>
public static class SpaceWording
{
    public const string NothingEligible =
        "0: no action is eligible in this build. Every figure here is a recommendation; nothing may be deleted, unmonitored or replaced on its basis (write-enabled Crescendarr is NO-GO).";
}

public sealed record InventoryResult(
    ImmutableArray<RecordingGroup> Groups, ImmutableArray<ReleaseFinding> Releases, ImmutableArray<EditionOverlap> Overlaps,
    ImmutableArray<VersionNeighbours> Neighbours, SpaceFigures Space, IReadOnlyDictionary<string, int> Counters);

public static class RecordingInventory
{
    public const int NeighbourDurationHintMs = 3_000;
    public const int MaxOverlaps = 2_000;
    public const int MaxNeighbours = 2_000;

    private static readonly Regex VersionSuffix = new(@"\s*[\(\[][^\)\]]*[\)\]]\s*$", RegexOptions.CultureInvariant);

    public static InventoryResult Build(InventoryInput input, IRecordingQualityComparer quality)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(quality);
        var albums = (input.Albums.IsDefault ? ImmutableArray<CatalogAlbum>.Empty : input.Albums).ToDictionary(a => a.AlbumId);
        var tracks = input.Tracks.IsDefault ? ImmutableArray<CatalogTrack>.Empty : input.Tracks;
        var files = (input.Files.IsDefault ? ImmutableArray<CatalogFile>.Empty : input.Files).ToDictionary(f => f.TrackFileId);
        var identity = input.FileIdentity ?? new Dictionary<int, AudioIdentityResult>();
        var evidence = new Dictionary<int, AudioEvidence>(input.FileEvidence ?? new Dictionary<int, AudioEvidence>());
        foreach (var (file, result) in identity) evidence[file] = result.Evidence;   // M31b: the file's own evidence wins

        // 1. Recording keys: union-find over current + merged (old) IDs, Guid-normalised.
        var keys = new UnionFind();
        foreach (var t in tracks)
        {
            if (Id(t.RecordingId) is not { } current) continue;
            keys.Add(current);
            foreach (var old in t.OldRecordingIds.IsDefault ? ImmutableArray<string>.Empty : t.OldRecordingIds)
                if (Id(old) is { } o) keys.Union(current, o);
        }

        string? KeyOf(CatalogTrack t) => Id(t.RecordingId) is { } id ? keys.Find(id) : null;

        // 2. Appearances (monitored-release tracks or file-linked tracks) and file -> linked tracks (global, M15).
        var inScope = tracks.Where(t => t.OnMonitoredRelease || t.TrackFileId > 0).ToList();
        var linked = tracks.Where(t => t.TrackFileId > 0).GroupBy(t => t.TrackFileId).ToDictionary(g => g.Key, g => g.ToList());
        var fileKeys = linked.ToDictionary(p => p.Key, p => p.Value.Select(KeyOf).Distinct().ToList());

        var byKey = inScope.Where(t => KeyOf(t) != null).GroupBy(t => KeyOf(t)!, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal);
        var groups = new List<RecordingGroup>();
        var preferredByKey = new Dictionary<string, (GroupDecision Decision, CatalogFile? Preferred)>(StringComparer.Ordinal);
        var copyRoles = new Dictionary<int, CopyView>();
        var preferredOf = new Dictionary<int, int>();
        foreach (var g in byKey)
        {
            var ids = g.SelectMany(t => new[] { t.RecordingId }.Concat(t.OldRecordingIds.IsDefault ? ImmutableArray<string>.Empty : t.OldRecordingIds))
                .Select(Id).Where(i => i != null).Select(i => i!).Distinct(StringComparer.Ordinal).OrderBy(i => i, StringComparer.Ordinal).ToImmutableArray();
            var appearances = g.OrderBy(t => t.AlbumId).ThenBy(t => t.Medium).ThenBy(t => t.Position)
                .Select(t => new AppearanceView(t.TrackId, t.AlbumId, Category(albums, t.AlbumId), albums.TryGetValue(t.AlbumId, out var a) && a.Monitored,
                    t.OnMonitoredRelease, t.Medium, t.Position, t.Title, t.DurationMs, t.TrackFileId)).ToImmutableArray();
            var copyFiles = g.Where(t => t.TrackFileId > 0).Select(t => t.TrackFileId).Distinct().Where(files.ContainsKey).Select(id => files[id]).OrderBy(f => f.TrackFileId).ToList();
            var onlyRelease = g.Select(t => t.AlbumId).Distinct().Count() == 1;
            var (decision, preferred, reasons, lyricOnly) = Choose(copyFiles, albums, input.FileAvailability, evidence, fileKeys, quality, onlyRelease, identity);
            // Beta 2 rotation: a decision that relies on availability observed in an EARLIER run says so, with the date.
            if (decision == GroupDecision.Decided && input.ObservationRunUtc is { } runUtc && input.AvailabilityObservedUtc != null)
            {
                var earlier = copyFiles.Select(f => input.AvailabilityObservedUtc.TryGetValue(f.TrackFileId, out var at) ? at : (DateTime?)null)
                    .Where(at => at != null && at < runUtc).Select(at => at!.Value).ToList();
                if (earlier.Count > 0)
                    reasons = reasons.Add($"availability of {earlier.Count} cop{(earlier.Count == 1 ? "y" : "ies")} observed in an earlier run (oldest {earlier.Min():yyyy-MM-dd}); recheck before acting");
            }

            preferredByKey[g.Key] = (decision, preferred);

            var copies = copyFiles.Select(f =>
            {
                var availability = input.FileAvailability.TryGetValue(f.TrackFileId, out var av) ? av : Availability.NotProbed;
                var multi = fileKeys.TryGetValue(f.TrackFileId, out var fk) && fk.Count > 1;
                var linkedCount = linked.TryGetValue(f.TrackFileId, out var lt) ? lt.Count : 0;
                var role = decision != GroupDecision.Decided ? "Undecided" : f.TrackFileId == preferred!.TrackFileId ? "Preferred" : "Redundant";
                string? note = null;
                if (role == "Redundant" && lyricOnly.Contains(f.TrackFileId)) note = "LyricOnlyOnThisCopy: the only lyric of this recording is on this copy";
                else if (role == "Redundant" && linkedCount > 1) note = "SharedTrackFile: this file serves several tracks; not counted as reclaimable";
                else if (role == "Redundant" && availability != Availability.Available) note = $"not usable ({availability})";
                var id = identity.TryGetValue(f.TrackFileId, out var found) ? found : AudioIdentityResult.NotInspected;
                var view = new CopyView(f.TrackFileId, f.AlbumId, f.Path, f.Size, f.QualityName, Category(albums, f.AlbumId),
                    albums.TryGetValue(f.AlbumId, out var al) && al.Monitored, availability, evidence.TryGetValue(f.TrackFileId, out var ev) ? ev : AudioEvidence.NotRead,
                    linkedCount, multi, f.HasLyric, role, note, id.State, id.Reasons,
                    input.AvailabilityObservedUtc != null && input.AvailabilityObservedUtc.TryGetValue(f.TrackFileId, out var seen) ? seen : null);
                if (preferred != null) preferredOf[f.TrackFileId] = preferred.TrackFileId;
                copyRoles[f.TrackFileId] = view;
                return view;
            }).ToImmutableArray();

            var title = appearances.OrderBy(a => a.Category).ThenBy(a => a.AlbumId).First().Title;
            groups.Add(new RecordingGroup(g.Key, ids, title, appearances, copies, decision, preferred?.TrackFileId, reasons));
        }

        // 3. Release verdicts (axis A) for every album with a monitored release.
        var appearancesByKey = inScope.Where(t => t.OnMonitoredRelease && KeyOf(t) != null).GroupBy(t => KeyOf(t)!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(t => t.AlbumId).Distinct().ToList(), StringComparer.Ordinal);
        var releaseFindings = new List<ReleaseFinding>();
        var verdictByAlbum = new Dictionary<int, ReleaseVerdict>();
        var tracksByAlbum = tracks.Where(t => t.OnMonitoredRelease).GroupBy(t => t.AlbumId).ToDictionary(g => g.Key, g => g.OrderBy(t => t.Medium).ThenBy(t => t.Position).ToList());
        var redundantBytesByAlbum = copyRoles.Values.Where(c => c.Role == "Redundant").GroupBy(c => c.AlbumId).ToDictionary(g => g.Key, g => g.Sum(c => c.Size));
        // Per-album copy evidence, built ONCE (in copyRoles order): scanning every copy for every album was quadratic
        // (about 160 s per build at 250,000 tracks, audit beta 2 scale benchmark).
        var evidenceByAlbum = copyRoles.Values.GroupBy(c => c.AlbumId).ToDictionary(g => g.Key, g => g.Select(c => c.Evidence).ToList());
        foreach (var album in albums.Values.OrderBy(a => a.ArtistId).ThenBy(a => a.AlbumId))
        {
            var own = tracksByAlbum.TryGetValue(album.AlbumId, out var ownTracks) ? ownTracks : new List<CatalogTrack>();
            var findings = new List<TrackFinding>();
            foreach (var t in own)
            {
                var key = KeyOf(t);
                if (key == null) { findings.Add(new TrackFinding(t.TrackId, t.Medium, t.Position, t.Title, null, TrackCoverage.Unknown, ImmutableArray<int>.Empty, "no valid recording ID")); continue; }
                var others = appearancesByKey.TryGetValue(key, out var list) ? list.Where(id => id != album.AlbumId).OrderBy(i => i).ToImmutableArray() : ImmutableArray<int>.Empty;
                var (decision, preferred) = preferredByKey.TryGetValue(key, out var p) ? p : (GroupDecision.NoCopy, null);
                TrackFinding F(TrackCoverage c, string why) => new(t.TrackId, t.Medium, t.Position, t.Title, key, c, others, why);
                if (others.IsEmpty) findings.Add(F(TrackCoverage.Exclusive, "no other release group in the library has this recording"));
                else if (decision == GroupDecision.Undecided) findings.Add(F(TrackCoverage.Unknown, "recording group undecided (see group reasons)"));
                else if (decision == GroupDecision.Decided && preferred!.AlbumId == album.AlbumId) findings.Add(F(TrackCoverage.HoldsPreferred, "this release holds the preferred copy"));
                else if (decision == GroupDecision.Decided) findings.Add(F(TrackCoverage.CoveredByCopy, $"preferred copy is file {preferred!.TrackFileId} on album {preferred.AlbumId} (available; audio not read)"));
                else findings.Add(F(TrackCoverage.CoveredCatalogOnly, decision == GroupDecision.NoUsableCopy ? "appears elsewhere, but no usable copy exists" : "appears elsewhere; no copy downloaded anywhere yet"));
            }

            var internalDuplicates = own.Select(KeyOf).Where(k => k != null).GroupBy(k => k).Count(g => g.Count() > 1);
            var verdict = findings.Count == 0 ? ReleaseVerdict.NoTracks
                : findings.Any(f => f.Coverage == TrackCoverage.Exclusive) ? ReleaseVerdict.ContainsExclusive
                : findings.Any(f => f.Coverage == TrackCoverage.Unknown) ? ReleaseVerdict.CatalogUnknown
                : findings.Any(f => f.Coverage == TrackCoverage.HoldsPreferred) ? ReleaseVerdict.HoldsPreferredCopy
                : findings.All(f => f.Coverage == TrackCoverage.CoveredByCopy) ? ReleaseVerdict.CatalogRedundantWithCopies
                : ReleaseVerdict.CatalogRedundantCatalogOnly;
            verdictByAlbum[album.AlbumId] = verdict;

            var releaseEvidence = ReleaseEvidence(album.AlbumId, findings, copyRoles, preferredByKey, evidenceByAlbum);
            var blocking = new List<string>
            {
                releaseEvidence switch
                {
                    AudioEvidence.Verified => "embedded tags agree with the catalog for every copy involved (metadata consistency, not the audio itself; still a recommendation only)",
                    AudioEvidence.Provisional => "audio identity only provisional (tags incomplete; title and length agree)",
                    AudioEvidence.Unverified => "audio evidence contradicts or is ambiguous for a copy involved",
                    _ => "audio identity not read for every copy involved",
                },
                "write-enabled Crescendarr is NO-GO; recommendations only",
            };
            if (verdict == ReleaseVerdict.ContainsExclusive) blocking.Insert(0, "contains recordings found on no other release: the whole release must stay monitored");
            if (verdict == ReleaseVerdict.CatalogUnknown) blocking.Insert(0, "at least one recording is undecided or has no valid ID");
            if (verdict == ReleaseVerdict.HoldsPreferredCopy) blocking.Insert(0, "this release holds the preferred copy of at least one recording");
            if (verdict == ReleaseVerdict.CatalogRedundantCatalogOnly) blocking.Insert(0, "the covering releases have no usable copy yet");
            var redundantBytes = redundantBytesByAlbum.TryGetValue(album.AlbumId, out var bytes) ? bytes : 0;
            releaseFindings.Add(new ReleaseFinding(album.AlbumId, album.ArtistId, album.ArtistName, album.Title, album.Category,
                album.SecondaryTypes.IsDefault ? ImmutableArray<string>.Empty : album.SecondaryTypes, album.Monitored, album.MonitoredReleaseId,
                album.MonitoredReleaseForeignId, verdict, releaseEvidence, "NotEligible", blocking.ToImmutableArray(), findings.ToImmutableArray(),
                internalDuplicates, redundantBytes));
        }

        // 4. Space figures, kept apart (design §7).
        var theoretical = copyRoles.Values.Where(c => c.Role == "Redundant" && c.Availability == Availability.Available && c.LinkedTracks <= 1 && !c.MultiRecordingFile
            && (c.Note == null || !c.Note.StartsWith("LyricOnlyOnThisCopy", StringComparison.Ordinal))).ToList();
        bool Blocked(CopyView c) => c.AlbumMonitored && verdictByAlbum.TryGetValue(c.AlbumId, out var v) &&
            v is ReleaseVerdict.ContainsExclusive or ReleaseVerdict.HoldsPreferredCopy or ReleaseVerdict.CatalogUnknown;
        var blocked = theoretical.Where(Blocked).ToList();
        bool PreferredVerified(CopyView c) => preferredOf.TryGetValue(c.TrackFileId, out var p) && copyRoles.TryGetValue(p, out var pv) && pv.Evidence == AudioEvidence.Verified;
        var verified = theoretical.Where(c => c.Evidence == AudioEvidence.Verified && PreferredVerified(c) && !Blocked(c) &&
            verdictByAlbum.TryGetValue(c.AlbumId, out var v) && v == ReleaseVerdict.CatalogRedundantWithCopies).ToList();
        var undecided = groups.Where(g => g.Decision == GroupDecision.Undecided).SelectMany(g => g.Copies).GroupBy(c => c.TrackFileId).Select(c => c.First()).ToList();
        var space = new SpaceFigures(theoretical.Sum(c => c.Size), theoretical.Count, blocked.Sum(c => c.Size), blocked.Count,
            verified.Sum(c => c.Size), verified.Count,
            verified.Count == 0
                ? "0: no redundant copy and its preferred copy are both tag-verified (tags not inspected, incomplete or doubtful); this is not a statement that nothing can be reclaimed"
                : "POTENTIAL savings only: both the redundant and the preferred copy carry the catalog's recording ID in their embedded tags (metadata consistency, not the audio waveform), the release is catalog-redundant and not blocked. This is NOT permission to delete anything: no action is eligible.",
            undecided.Sum(c => c.Size), undecided.Count);

        // 5. Edition overlaps (same artist) and version neighbours (same artist, same base title, different recordings).
        var keySets = inScope.Where(t => t.OnMonitoredRelease && KeyOf(t) != null).GroupBy(t => t.AlbumId)
            .ToDictionary(g => g.Key, g => g.Select(t => KeyOf(t)!).ToHashSet(StringComparer.Ordinal));
        var overlaps = new List<EditionOverlap>();
        foreach (var artist in albums.Values.GroupBy(a => a.ArtistId).OrderBy(g => g.Key))
        {
            var list = artist.Where(a => keySets.ContainsKey(a.AlbumId)).OrderBy(a => a.AlbumId).ToList();
            for (var i = 0; i < list.Count; i++)
            for (var j = i + 1; j < list.Count; j++)
            {
                var a = keySets[list[i].AlbumId];
                var b = keySets[list[j].AlbumId];
                var shared = a.Count(b.Contains);
                if (shared == 0) continue;
                overlaps.Add(new EditionOverlap(artist.Key, list[i].AlbumId, list[j].AlbumId, shared, a.Count, b.Count, shared == a.Count, shared == b.Count));
            }
        }

        var neighbours = new List<VersionNeighbours>();
        foreach (var byArtist in inScope.Where(t => KeyOf(t) != null && albums.ContainsKey(t.AlbumId)).GroupBy(t => albums[t.AlbumId].ArtistId).OrderBy(g => g.Key))
        foreach (var byTitle in byArtist.GroupBy(t => BaseTitle(t.Title), StringComparer.Ordinal).Where(g => g.Key.Length > 0).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var variants = byTitle.GroupBy(t => KeyOf(t)!, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new NeighbourVariant(g.Key, g.First().Title, g.Max(t => t.DurationMs), g.Select(t => t.AlbumId).Distinct().Count())).ToImmutableArray();
            if (variants.Length < 2) continue;
            var durations = variants.Where(v => v.DurationMs > 0).Select(v => v.DurationMs).OrderBy(d => d).ToList();
            var hint = durations.Zip(durations.Skip(1), (x, y) => y - x).Any(d => d <= NeighbourDurationHintMs);
            neighbours.Add(new VersionNeighbours(byArtist.Key, byTitle.Key, variants, hint));
        }

        var counters = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["recordings"] = groups.Count,
            ["recordingsWithSeveralCopies"] = groups.Count(g => g.Copies.Length > 1),
            ["undecidedRecordings"] = groups.Count(g => g.Decision == GroupDecision.Undecided),
            ["albums"] = releaseFindings.Count,
            ["catalogRedundantWithCopies"] = releaseFindings.Count(r => r.Verdict == ReleaseVerdict.CatalogRedundantWithCopies),
            ["catalogRedundantCatalogOnly"] = releaseFindings.Count(r => r.Verdict == ReleaseVerdict.CatalogRedundantCatalogOnly),
            ["containsExclusive"] = releaseFindings.Count(r => r.Verdict == ReleaseVerdict.ContainsExclusive),
            ["holdsPreferredCopy"] = releaseFindings.Count(r => r.Verdict == ReleaseVerdict.HoldsPreferredCopy),
            ["catalogUnknown"] = releaseFindings.Count(r => r.Verdict == ReleaseVerdict.CatalogUnknown),
            ["redundantSinglesAndEps"] = releaseFindings.Count(r => r.Category is ReleaseCategory.Single or ReleaseCategory.EP &&
                r.Verdict is ReleaseVerdict.CatalogRedundantWithCopies or ReleaseVerdict.CatalogRedundantCatalogOnly),
            ["editionOverlaps"] = overlaps.Count,
            ["fullyContainedEditions"] = overlaps.Count(o => o.AContainedInB || o.BContainedInA),
            ["versionNeighbourSets"] = neighbours.Count,
            ["actionEligible"] = 0,
            ["copiesAvailabilityFromEarlierRuns"] = input.ObservationRunUtc is { } run
                ? copyRoles.Values.Count(c => c.AvailabilityObservedUtc is { } at && at < run) : 0,
            ["copiesInspected"] = copyRoles.Values.Count(c => c.IdentityState != AudioIdentityState.NotInspected),
            ["copiesVerified"] = copyRoles.Values.Count(c => c.IdentityState == AudioIdentityState.Agrees),
            ["copiesIncomplete"] = copyRoles.Values.Count(c => c.IdentityState == AudioIdentityState.Incomplete),
            ["copiesContradicting"] = copyRoles.Values.Count(c => c.IdentityState == AudioIdentityState.Contradicts),
            ["copiesAmbiguous"] = copyRoles.Values.Count(c => c.IdentityState == AudioIdentityState.Ambiguous),
            ["copiesInspectionFailed"] = copyRoles.Values.Count(c => c.IdentityState == AudioIdentityState.InspectionFailed),
            ["copiesChangedDuringInspection"] = input.FileIdentity == null ? 0 : copyRoles.Values.Count(c =>
                c.IdentityState == AudioIdentityState.InspectionFailed && input.FileIdentity.TryGetValue(c.TrackFileId, out var fi) &&
                fi.Reasons.Any(r => r.StartsWith("the file changed", StringComparison.Ordinal))),
        };

        return new InventoryResult(groups.ToImmutableArray(), releaseFindings.ToImmutableArray(),
            overlaps.OrderByDescending(o => o.Shared).ThenBy(o => o.AlbumA).ThenBy(o => o.AlbumB).Take(MaxOverlaps).ToImmutableArray(),
            neighbours.Take(MaxNeighbours).ToImmutableArray(), space, counters);
    }

    /// <summary>Design §6, in order. Returns the decision, the preferred file and copies holding the only lyric.</summary>
    private static (GroupDecision, CatalogFile?, ImmutableArray<string>, HashSet<int>) Choose(List<CatalogFile> copies, Dictionary<int, CatalogAlbum> albums,
        IReadOnlyDictionary<int, Availability> availability, IReadOnlyDictionary<int, AudioEvidence> evidence, Dictionary<int, List<string?>> fileKeys,
        IRecordingQualityComparer quality, bool onlyRelease, IReadOnlyDictionary<int, AudioIdentityResult> identity)
    {
        var none = new HashSet<int>();
        ImmutableArray<string> R(params string[] reasons) => reasons.ToImmutableArray();
        if (copies.Count == 0) return (GroupDecision.NoCopy, null, R("no file in the library for this recording"), none);
        if (copies.Any(c => fileKeys.TryGetValue(c.TrackFileId, out var k) && k.Count > 1))
            return (GroupDecision.Undecided, null, R("a file is linked to tracks of different recordings (multi-recording file)"), none);

        // M31b: a copy whose own audio evidence contradicts the catalog, is ambiguous, or could not be inspected sends the
        // recording to review. Evidence may downgrade a recommendation; it never upgrades one past the catalog rules.
        var doubtful = copies.Select(c => identity.TryGetValue(c.TrackFileId, out var r) ? (c, r) : (c, null)).Where(x => x.Item2 is { RequiresReview: true }).ToList();
        if (doubtful.Count > 0)
            return (GroupDecision.Undecided, null, R($"audio evidence requires review ({doubtful.Count} cop{(doubtful.Count == 1 ? "y" : "ies")}): " +
                string.Join("; ", doubtful.Select(d => $"file {d.Item1.TrackFileId} {d.Item2!.State}: {d.Item2.Reasons.LastOrDefault()}"))), none);

        // One copy, and the recording appears on no other release: no deduplication decision depends on it, so storage is
        // not checked. Nothing is ever redundant or reclaimable in such a group.
        if (copies.Count == 1 && onlyRelease)
            return (GroupDecision.Decided, copies[0], R("the only copy, on the only release with this recording; storage not checked (no decision depends on it)"), none);

        Availability Of(CatalogFile f) => availability.TryGetValue(f.TrackFileId, out var a) ? a : Availability.NotProbed;
        var unknown = copies.Where(c => Of(c) is Availability.Unavailable or Availability.NotProbed).ToList();
        if (unknown.Count > 0)
            return (GroupDecision.Undecided, null, R($"storage not confirmed for {unknown.Count} cop{(unknown.Count == 1 ? "y" : "ies")} (unavailable or not probed): an unknown copy might be the better one"), none);

        var usable = copies.Where(c => Of(c) == Availability.Available &&
            (!evidence.TryGetValue(c.TrackFileId, out var e) || e != AudioEvidence.Unverified)).ToList();
        if (usable.Count == 0) return (GroupDecision.NoUsableCopy, null, R("no usable copy (missing, size mismatch, symlinked or unverified)"), none);

        var profiles = usable.Select(c => albums.TryGetValue(c.AlbumId, out var a) ? a.ProfileKey : "?").Distinct(StringComparer.Ordinal).ToList();
        if (profiles.Count > 1) return (GroupDecision.Undecided, null, R("quality profiles differ between the copies' artists: " + string.Join(", ", profiles)), none);

        // Identity tier (axis B): Verified > Provisional > NotRead. In M31a everything is NotRead.
        int Tier(CatalogFile f) => evidence.TryGetValue(f.TrackFileId, out var e) ? e switch { AudioEvidence.Verified => 0, AudioEvidence.Provisional => 1, _ => 2 } : 2;
        var bestTier = usable.Min(Tier);
        var candidates = usable.Where(c => Tier(c) == bestTier).ToList();

        var profile = profiles[0];
        for (var i = 0; i < candidates.Count; i++)
        for (var j = i + 1; j < candidates.Count; j++)
            if (quality.Compare(profile, candidates[i].QualityToken, candidates[j].QualityToken) == IncomingQuality.Incomparable)
                return (GroupDecision.Undecided, null, R($"quality not comparable under the profile ({candidates[i].QualityName} vs {candidates[j].QualityName})"), none);
        var best = candidates.Where(c => !candidates.Any(d => d != c && quality.Compare(profile, d.QualityToken, c.QualityToken) == IncomingQuality.StrictlyPreferred)).ToList();

        var withLyric = best.Where(c => c.HasLyric).ToList();
        var pool = withLyric.Count > 0 ? withLyric : best;
        var preferred = pool
            .OrderBy(c => albums.TryGetValue(c.AlbumId, out var a) ? (int)a.Category : (int)ReleaseCategory.Other)
            .ThenBy(c => albums.TryGetValue(c.AlbumId, out var a) && a.Monitored ? 0 : 1)
            .ThenBy(c => c.DateAdded).ThenBy(c => c.TrackFileId).First();

        var reasons = new List<string>
        {
            $"usable copies: {usable.Count} of {copies.Count}",
            best.Count == candidates.Count ? $"equal quality under the profile ({preferred.QualityName})" : $"best quality under the profile: {preferred.QualityName}",
        };
        if (withLyric.Count > 0 && withLyric.Count < best.Count) reasons.Add("preferred: has the lyric sidecar");
        reasons.Add($"release category {(albums.TryGetValue(preferred.AlbumId, out var pa) ? pa.Category : ReleaseCategory.Other)}");
        reasons.Add("audio identity not read (M31a)");

        var lyricOnly = preferred.HasLyric ? none : copies.Where(c => c.HasLyric && c.TrackFileId != preferred.TrackFileId).Select(c => c.TrackFileId).ToHashSet();
        if (lyricOnly.Count > 0) reasons.Add("a lyric exists only on a non-preferred copy: that copy is never counted as reclaimable");
        return (GroupDecision.Decided, preferred, reasons.ToImmutableArray(), lyricOnly);
    }

    /// <summary>
    /// M31b: the ONLY copies whose audio may be inspected: available, single-recording copies of recordings held more than
    /// once (deduplication candidates). Everything else is never opened.
    /// </summary>
    public static ImmutableArray<CopyView> InspectionCandidates(InventoryResult result) =>
        result.Groups.Where(g => g.Copies.Length > 1)
            .SelectMany(g => g.Copies.Where(c => c.Availability == Availability.Available && !c.MultiRecordingFile))
            .GroupBy(c => c.TrackFileId).Select(c => c.First()).OrderBy(c => c.TrackFileId).ToImmutableArray();

    /// <summary>Weakest evidence among this album's own copies and the preferred copies its tracks rely on.</summary>
    private static AudioEvidence ReleaseEvidence(int albumId, List<TrackFinding> findings, Dictionary<int, CopyView> copies,
        Dictionary<string, (GroupDecision Decision, CatalogFile? Preferred)> preferredByKey, Dictionary<int, List<AudioEvidence>> evidenceByAlbum)
    {
        static int Rank(AudioEvidence e) => e switch { AudioEvidence.Verified => 3, AudioEvidence.Provisional => 2, AudioEvidence.NotRead => 1, _ => 0 };
        var involved = evidenceByAlbum.TryGetValue(albumId, out var own) ? new List<AudioEvidence>(own) : new List<AudioEvidence>();
        foreach (var f in findings.Where(f => f.RecordingKey != null && f.Coverage is TrackCoverage.CoveredByCopy or TrackCoverage.HoldsPreferred))
            if (preferredByKey.TryGetValue(f.RecordingKey!, out var p) && p.Preferred != null && copies.TryGetValue(p.Preferred.TrackFileId, out var view))
                involved.Add(view.Evidence);
        return involved.Count == 0 ? AudioEvidence.NotRead : involved.OrderBy(Rank).First();
    }

    public static string BaseTitle(string? title)
    {
        var t = title ?? string.Empty;
        string previous;
        do { previous = t; t = VersionSuffix.Replace(t, string.Empty); } while (t != previous);
        return ProvisionalIdentity.NormalizeTitle(t);
    }

    private static ReleaseCategory Category(Dictionary<int, CatalogAlbum> albums, int albumId) =>
        albums.TryGetValue(albumId, out var a) ? a.Category : ReleaseCategory.Other;

    private static string? Id(string? value) => Guid.TryParse(value, out var g) && g != Guid.Empty ? g.ToString("D") : null;

    /// <summary>Deterministic union-find: the representative is the ordinally smallest ID of its set.</summary>
    private sealed class UnionFind
    {
        private readonly Dictionary<string, string> _parent = new(StringComparer.Ordinal);

        public void Add(string id) => _parent.TryAdd(id, id);

        public string Find(string id)
        {
            Add(id);
            var root = id;
            while (_parent[root] != root) root = _parent[root];
            while (_parent[id] != root) { var next = _parent[id]; _parent[id] = root; id = next; }
            return root;
        }

        public void Union(string a, string b)
        {
            var (x, y) = (Find(a), Find(b));
            if (x == y) return;
            if (string.CompareOrdinal(x, y) < 0) _parent[y] = x; else _parent[x] = y;
        }
    }
}
