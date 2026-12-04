// M29, AUDIT-ONLY: turn one stock observation into the host-neutral evidence the pure Core preview reasons about.
// Reads only objects the stock decision run already produced. It writes nothing and calls nothing that writes.
using System.Collections.Immutable;
using Crescendarr.Core.Preview;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public sealed class ProvisionalResult
    {
        public IdentificationDiagnosis Diagnosis;
        public ImmutableArray<IdentityAssessment> Assessments = ImmutableArray<IdentityAssessment>.Empty;
        public ProvisionalPreview Preview = ProvisionalPreview.Empty;
    }

    public static class ProvisionalFacts
    {
        public static ProvisionalResult Evaluate(Observation o)
        {
            var result = new ProvisionalResult
            {
                Diagnosis = IdentificationDiagnoser.Diagnose(o.CandidateRelease?.ForeignReleaseId, o.MonitoredRelease?.ForeignReleaseId,
                    o.CandidateRelease == null ? null : Describe(o.CandidateRelease),
                    o.Decisions.SelectMany(d => d.Rejections.Select(r => r.Reason))),
            };

            // No preview at all without a computed verified plan: blocked downloads (integrity, several editions, unsafe
            // sources) stay blocked, and the preview is always derived from the same snapshot as the verified plan.
            if (o.Blocked != null || o.Plan == null || o.PlannedDownload == null || o.PlannedAlbum == null || o.PlannedQuality == null || o.MonitoredRelease == null)
                return result;

            var verified = o.PlannedDownload.Files.Where(f => f.IdentityVerified).Select(f => f.CandidateKey).ToHashSet(StringComparer.Ordinal);
            var metadata = o.Artist.Metadata.Value;
            var release = new CatalogRelease(
                o.MonitoredRelease.ForeignReleaseId, (o.MonitoredRelease.OldForeignReleaseIds ?? new List<string>()).ToImmutableArray(),
                o.Album.Title, o.MonitoredRelease.Title, metadata.ForeignArtistId, metadata.Name,
                Math.Max(1, o.MonitoredRelease.Media?.Count ?? 1),
                o.AlbumTracks.Select(t => new CatalogTrack(t.ForeignRecordingId, (t.OldForeignRecordingIds ?? new List<string>()).ToImmutableArray(),
                    t.ForeignTrackId, (t.OldForeignTrackIds ?? new List<string>()).ToImmutableArray(), t.Title, t.MediumNumber, t.AbsoluteTrackNumber,
                    t.Duration)).ToImmutableArray());

            var candidates = o.ByCandidate.OrderBy(k => k.Key, StringComparer.Ordinal).Select(pair => Candidate(pair.Key, pair.Value, verified.Contains(pair.Key))).ToImmutableArray();
            var candidateIsMonitored = o.CandidateRelease != null && Guid.TryParse(o.CandidateRelease.ForeignReleaseId, out var c) &&
                Guid.TryParse(o.MonitoredRelease.ForeignReleaseId, out var m) && c == m;
            result.Assessments = ProvisionalIdentity.Assess(new DownloadEvidence(candidateIsMonitored, release, candidates));
            result.Preview = ProvisionalProjection.Project(o.PlannedDownload, o.PlannedAlbum, o.PlannedQuality, result.Assessments, o.Plan.PlanId);
            return result;
        }

        private static CandidateEvidence Candidate(string key, ImportDecision<LocalTrack> decision, bool strictlyVerified)
        {
            var local = decision.Item;
            var info = local.FileTrackInfo ?? new ParsedTrackInfo();
            var rejections = decision.Rejections.Select(r => r.Reason ?? string.Empty).ToImmutableArray();

            // Positive acceptance only (M29 review): either stock approved it with no rejection at all, or there is at least
            // one rejection and EVERY one is the quality-only "not an upgrade" text (so every identification spec passed).
            // An empty rejection list never counts as acceptance by itself; stock's Approved is Rejections.Empty() (native-tested).
            var accepted = (decision.Approved && rejections.IsEmpty) ||
                (!rejections.IsEmpty && rejections.All(r => r.StartsWith(HostAdapter.StockNotAnUpgrade, StringComparison.Ordinal)));
            double? trackMatch = local.Distance == null ? null : Math.Round((1 - local.Distance.NormalizedDistance()) * 100, 1);
            var mapped = (local.Tracks ?? new List<Music.Track>()).Select(t => t.ForeignRecordingId).ToImmutableArray();
            var tags = new EmbeddedTags(info.RecordingMBId, info.TrackMBId, info.ReleaseMBId, info.ArtistMBId, info.Title,
                info.TrackNumbers?.FirstOrDefault() ?? 0, info.DiscNumber, (int)Math.Round(info.Duration.TotalMilliseconds), info.AlbumTitle, info.ArtistTitle);
            return new CandidateEvidence(key, strictlyVerified, new HostMatch(accepted, rejections, trackMatch), mapped, tags);
        }

        private static string Describe(Music.AlbumRelease release) =>
            $"{release.Title}{(string.IsNullOrWhiteSpace(release.Disambiguation) ? string.Empty : " (" + release.Disambiguation + ")")} [{release.ForeignReleaseId}]";
    }
}
