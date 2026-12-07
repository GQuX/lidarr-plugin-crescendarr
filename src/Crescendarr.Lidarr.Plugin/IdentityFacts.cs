// Identity diagnostics (read-only FACTS, no verdict). For every candidate file: which of the four embedded MusicBrainz
// IDs is absent, malformed, a merged (old) ID or a mismatch; stock's own per-track match distance and its components;
// the track it was matched to and whether that track already has a file; how unique the match is on the MONITORED
// release (best vs second-best stock track distance); each stock rejection classified as album-wide, per-track or
// quality-only. For an edition mismatch, stock is re-run against the MONITORED release (stock's release override,
// read-only) so recordings can be compared across editions.
//
// Nothing here decides eligibility: MergePlanner, IdentityVerified, plan IDs and dispositions are untouched, and this
// file never references the audit-only provisional preview (core.yml boundary). Assessment happens in tools/identity-eval.
using System.Collections.Immutable;
using System.Text.Json;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.MediaFiles.TrackImport.Identification;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public static class IdentityFacts
    {
        public const int Schema = 4;

        // Stock album-level specifications copy their rejection onto EVERY track of the release (ImportDecisionMaker).
        private static readonly string[] AlbumLevel =
        {
            "Album match is not close enough", "Worst track match", "No tracks matched", "Has fewer tracks than existing release",
            "Has unmatched tracks", "Has missing tracks", "Album release not requested", "Album already imported",
            "Destination folder", "Multiple versions of an album not supported", "Couldn't find similar album",
        };

        public static string Scope(string reason)
        {
            reason ??= string.Empty;
            if (reason.StartsWith(HostAdapter.StockNotAnUpgrade, StringComparison.Ordinal) || reason.StartsWith("Not an upgrade for existing album file", StringComparison.Ordinal))
                return "quality";
            return AlbumLevel.Any(p => reason.StartsWith(p, StringComparison.Ordinal)) ? "album" : "track";
        }

        /// <summary>absent | malformed | match | old-id | mismatch: one embedded ID against the matched catalog value.</summary>
        public static string Check(string tag, string expected, IEnumerable<string> old)
        {
            if (string.IsNullOrWhiteSpace(tag)) return "absent";
            if (!Guid.TryParse(tag, out var t) || t == Guid.Empty) return "malformed";
            if (Guid.TryParse(expected, out var e) && t == e) return "match";
            return (old ?? Enumerable.Empty<string>()).Any(x => Guid.TryParse(x, out var y) && y == t) ? "old-id" : "mismatch";
        }

        /// <summary>The four strict-rule checks for one stock decision, in the strict rule's order.</summary>
        public static (string Recording, string ReleaseTrack, string Release, string Artist) Checks(ImportDecision<LocalTrack> decision, Artist artist)
        {
            var local = decision.Item;
            var info = local.FileTrackInfo ?? new ParsedTrackInfo();
            var track = local.Tracks?.Count == 1 ? local.Tracks[0] : null;
            var metadata = artist?.Metadata?.Value;
            return (
                Check(info.RecordingMBId, track?.ForeignRecordingId, track?.OldForeignRecordingIds),
                Check(info.TrackMBId, track?.ForeignTrackId, track?.OldForeignTrackIds),
                Check(info.ReleaseMBId, local.Release?.ForeignReleaseId, local.Release?.OldForeignReleaseIds),
                Check(info.ArtistMBId, metadata?.ForeignArtistId, metadata?.OldForeignArtistIds));
        }

        /// <summary>Compact form for the one-line plan report: only the failing checks, e.g. "recording:absent|artist:mismatch".</summary>
        public static string Summary(ImportDecision<LocalTrack> decision, Artist artist)
        {
            var c = Checks(decision, artist);
            var failing = new[] { ("recording", c.Recording), ("releaseTrack", c.ReleaseTrack), ("release", c.Release), ("artist", c.Artist) }
                .Where(x => x.Item2 != "match").Select(x => x.Item1 + ":" + x.Item2).ToList();
            return failing.Count == 0 ? "ids-match" : string.Join("|", failing);
        }

        public static string Json(Observation o, Func<bool, List<ImportDecision<LocalTrack>>> monitoredReidentification, Observation selective = null)
        {
            var monitoredTracks = o.AlbumTracks ?? new List<Track>();
            var editionMatches = o.CandidateRelease != null && o.MonitoredRelease != null && o.CandidateRelease.Id == o.MonitoredRelease.Id;
            var plannedByKey = o.Plan?.Decisions.ToDictionary(d => d.CandidateKey, StringComparer.Ordinal);
            var candidates = o.Decisions.OrderBy(d => Path.GetFileName(d.Item.Path), StringComparer.Ordinal)
                .Select(d => Candidate(o, d, monitoredTracks, plannedByKey)).ToList();

            var albumRejected = o.Decisions.Any(d => d.Rejections.Any(r => Scope(r.Reason) == "album"));
            object crossEdition = !editionMatches && o.MonitoredRelease != null && o.Blocked == null
                ? Forced(o, monitoredTracks, () => monitoredReidentification(true), "stock re-identification forced onto the monitored release, new-download (automatic) mode")
                : null;
            object existingFileIdentification = (!editionMatches || albumRejected) && o.MonitoredRelease != null && o.Blocked == null
                ? Forced(o, monitoredTracks, () => monitoredReidentification(false), "stock re-identification forced onto the monitored release in EXISTING-FILE identification (NewDownload=false; not stock Manual Import, which identifies with NewDownload=true)")
                : null;
            var rejections = o.Decisions.SelectMany(d => d.Rejections.Select(r => r.Reason ?? string.Empty)).Distinct().OrderBy(r => r, StringComparer.Ordinal)
                .Select(r => new { text = r, scope = Scope(r), files = o.Decisions.Count(d => d.Rejections.Any(x => x.Reason == r)) });
            return JsonSerializer.Serialize(new
            {
                schema = Schema,
                downloadId = o.Item?.DownloadId,
                folder = Path.GetFileName(o.Folder ?? string.Empty),
                blocked = o.Blocked,
                disposition = o.Blocked != null ? "Blocked" : o.Plan?.Disposition.ToString(),
                planId = o.Plan?.PlanId,
                album = o.Album == null ? null : new { id = o.Album.Id, title = o.Album.Title, artist = o.Artist?.Metadata?.Value?.Name },
                monitoredRelease = Release(o.MonitoredRelease),
                candidateRelease = Release(o.CandidateRelease),
                candidateReleaseAlbumId = o.CandidateRelease?.AlbumId,
                candidateReleaseTracks = editionMatches ? null : o.CandidateTracks.OrderBy(t => t.MediumNumber).ThenBy(t => t.AbsoluteTrackNumber)
                    .Select(t => new { releaseTrackId = t.ForeignTrackId, recordingId = t.ForeignRecordingId, medium = t.MediumNumber, position = t.AbsoluteTrackNumber }),
                editionMatches,
                monitoredTrackCount = monitoredTracks.Count,
                monitoredTracksWithFile = monitoredTracks.Count(t => t.TrackFileId > 0),
                artistMbid = o.Artist?.Metadata?.Value?.ForeignArtistId,
                monitoredTracks = monitoredTracks.OrderBy(t => t.MediumNumber).ThenBy(t => t.AbsoluteTrackNumber).Select(t => new
                {
                    id = t.Id, recordingId = t.ForeignRecordingId, oldRecordingIds = t.OldForeignRecordingIds ?? new List<string>(),
                    releaseTrackId = t.ForeignTrackId, oldReleaseTrackIds = t.OldForeignTrackIds ?? new List<string>(),
                    title = t.Title, medium = t.MediumNumber, position = t.AbsoluteTrackNumber, durationMs = t.Duration, hasFile = t.TrackFileId > 0,
                }),
                stockRejections = rejections,
                candidates,
                crossEdition,
                existingFileIdentification,
                selective = Selective(selective),
            }, new JsonSerializerOptions { WriteIndented = true });
        }

        private static object Candidate(Observation o, ImportDecision<LocalTrack> d, List<Track> monitoredTracks, Dictionary<string, global::Crescendarr.Core.Domain.TrackDecision> planned)
        {
            var local = d.Item;
            var key = Path.GetFileName(local.Path);
            var info = local.FileTrackInfo ?? new ParsedTrackInfo();
            var track = local.Tracks?.Count == 1 ? local.Tracks[0] : null;
            var checks = Checks(d, o.Artist);
            var monitoredEquivalents = track == null ? new List<Track>() : monitoredTracks.Where(t => SameId(t.ForeignRecordingId, track.ForeignRecordingId)).ToList();

            // Uniqueness on the MONITORED release: stock's own track distance to every monitored track, and the same distance
            // with the embedded recording ID (and any fingerprint result) removed, so circular ID evidence cannot inflate it.
            var (uniqueness, plausible) = local.FileTrackInfo != null ? Uniqueness(local, monitoredTracks) : (null, null);
#if CRESCENDARR_AUDIT_BUILD
            (object uniquenessWithoutIds, object plausibleWithoutIds) = (null, null);   // the audit build writes no facts report and constructs no Lidarr model objects
#else
            var (uniquenessWithoutIds, plausibleWithoutIds) = local.FileTrackInfo != null ? Uniqueness(new LocalTrack
            {
                Path = local.Path,
                FileTrackInfo = new ParsedTrackInfo
                {
                    Title = info.Title, CleanTitle = info.CleanTitle, ArtistTitle = info.ArtistTitle, TrackNumbers = info.TrackNumbers,
                    DiscNumber = info.DiscNumber, Duration = info.Duration,
                },
            }, monitoredTracks) : (null, null);
#endif

            // What the file itself EMBEDS (stock's tag reader), as opposed to stock's parsed values, which fill missing tags
            // from the file and folder names.
            object embedded;
            try
            {
                var tag = new AudioTag(local.Path);
                embedded = new { readable = tag.IsValid, title = tag.Title, trackNumber = (int)tag.Track, discNumber = (int)tag.Disc, discCount = (int)tag.DiscCount, album = tag.Album,
                    artist = tag.Performers?.FirstOrDefault(), albumArtist = tag.AlbumArtists?.FirstOrDefault() };
            }
            catch (Exception error)
            {
                embedded = new { readable = false, error = error.GetType().Name };
            }

            planned ??= new Dictionary<string, global::Crescendarr.Core.Domain.TrackDecision>(StringComparer.Ordinal);
            planned.TryGetValue(key, out var plannedDecision);
            return new
            {
                key,
                sizeBytes = local.Size,
                quality = local.Quality?.Quality?.Name,
                stockApproved = d.Approved,
                rejections = d.Rejections.Select(r => new { text = r.Reason, scope = Scope(r.Reason) }),
                distance = Distance(local.Distance),
                embedded,
                corroboration = o.Corroboration.TryGetValue(key, out var corroboration) ? corroboration : (IEnumerable<string>)null,
                tags = new   // stock's PARSED values (may come from the file name where a tag is missing); IDs only ever come from tags
                {
                    title = info.Title, trackNumber = info.TrackNumbers?.FirstOrDefault() ?? 0, discNumber = info.DiscNumber, discCount = info.DiscCount,
                    durationMs = (int)Math.Round(info.Duration.TotalMilliseconds), album = info.AlbumTitle, artist = info.ArtistTitle,
                    recordingId = info.RecordingMBId, releaseTrackId = info.TrackMBId, releaseId = info.ReleaseMBId, artistId = info.ArtistMBId,
                },
                idChecks = new { recording = checks.Recording, releaseTrack = checks.ReleaseTrack, release = checks.Release, artist = checks.Artist },
                matchedTrack = Track(track),
                matchedRelease = local.Release?.ForeignReleaseId,
                monitoredEquivalents = monitoredEquivalents.Select(t => new { id = t.Id, position = $"{t.MediumNumber}-{t.AbsoluteTrackNumber}", hasFile = t.TrackFileId > 0 }),
                uniqueness,
                uniquenessWithoutIds,
                plausible,
                plausibleWithoutIds,
                planner = plannedDecision == null ? null : new { action = plannedDecision.Action.ToString(), reason = plannedDecision.ReasonCode },
            };
        }

        /// <summary>
        /// Schema 4: the selective proposal as the writer computes it (read-only): identity-qualified files and targets,
        /// whether stock positively approves exactly that set (executable) or why not (completeness-blocked), the
        /// individually excluded files with their reasons, and the contested target tracks.
        /// </summary>
        private static object Selective(Observation s)
        {
#if CRESCENDARR_AUDIT_BUILD
            return null;
#else
            if (s == null) return null;
            var files = s.Identity?.Files ?? System.Collections.Immutable.ImmutableArray<global::Crescendarr.Core.Identity.FileVerdict>.Empty;
            return new
            {
                executable = s.Blocked == null && s.Plan != null,
                completenessBlocked = s.Blocked?.StartsWith("COMPLETENESS_BLOCKED", StringComparison.Ordinal) == true,
                partialSet = s.Blocked == null && s.Partial,
                blocked = s.Blocked,
                planId = s.Blocked == null ? s.Plan?.PlanId : null,
                albumDoubts = s.Identity?.AlbumDoubts,
                contested = s.Identity?.Contested,
                files = files.Select(f => new { key = f.Key, targetTrackId = f.TargetTrackId, outcome = f.Outcome.ToString(), strictIds = f.StrictIds, reasons = f.Reasons }),
            };
#endif
        }

        private static object Forced(Observation o, List<Track> monitoredTracks, Func<List<ImportDecision<LocalTrack>>> decide, string method)
        {
            try
            {
                var forced = decide();
                var originalByKey = o.Decisions.GroupBy(d => Path.GetFileName(d.Item.Path)).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
                return new
                {
                    method,
                    candidates = forced.OrderBy(d => Path.GetFileName(d.Item.Path), StringComparer.Ordinal).Select(d =>
                    {
                        var key = Path.GetFileName(d.Item.Path);
                        var monitored = d.Item.Tracks?.Count == 1 ? d.Item.Tracks[0] : null;
                        var original = originalByKey.TryGetValue(key, out var od) && od.Item.Tracks?.Count == 1 ? od.Item.Tracks[0] : null;
                        return new
                        {
                            key,
                            stockApproved = d.Approved,
                            rejections = d.Rejections.Select(r => new { text = r.Reason, scope = Scope(r.Reason) }),
                            monitoredTrack = Track(monitored),
                            distance = Distance(d.Item.Distance),
                            candidateReleaseRecording = original?.ForeignRecordingId,
                            recordingAgrees = monitored != null && original != null && SameId(monitored.ForeignRecordingId, original.ForeignRecordingId),
                            monitoredRecordingOccurrences = monitored == null ? 0 : monitoredTracks.Count(t => SameId(t.ForeignRecordingId, monitored.ForeignRecordingId)),
                        };
                    }).ToList(),
                };
            }
            catch (Exception error)
            {
                return new { method, error = error.GetType().Name + ": " + error.Message };
            }
        }

        /// <summary>Stock's per-track acceptance threshold (CloseTrackMatchSpecification): a track within it is one the file plausibly IS.</summary>
        public const double PlausibleTrackDistance = 0.40;

        /// <summary>Best / second-best summary, and EVERY monitored track within stock's acceptance distance (schema 3).</summary>
        private static (object Summary, object Plausible) Uniqueness(LocalTrack local, List<Track> monitoredTracks)
        {
            if (monitoredTracks.Count == 0) return (null, null);
            var ranked = monitoredTracks.Select(t => (t, dist: DistanceCalculator.TrackDistance(local, t, DistanceCalculator.GetTotalTrackNumber(t, monitoredTracks)).NormalizedDistance()))
                .OrderBy(x => x.dist).ThenBy(x => x.t.MediumNumber).ThenBy(x => x.t.AbsoluteTrackNumber).ToList();
            return (new
            {
                bestTrackId = ranked[0].t.Id,
                bestPosition = $"{ranked[0].t.MediumNumber}-{ranked[0].t.AbsoluteTrackNumber}",
                best = Math.Round(ranked[0].dist, 4),
                secondBest = ranked.Count > 1 ? Math.Round(ranked[1].dist, 4) : (double?)null,
            }, ranked.Where(x => x.dist <= PlausibleTrackDistance)
                .Select(x => new { trackId = x.t.Id, position = $"{x.t.MediumNumber}-{x.t.AbsoluteTrackNumber}", distance = Math.Round(x.dist, 4) }).ToList());
        }

        private static object Track(Track t) => t == null ? null : new
        {
            id = t.Id, recordingId = t.ForeignRecordingId, releaseTrackId = t.ForeignTrackId, title = t.Title, medium = t.MediumNumber,
            position = t.AbsoluteTrackNumber, durationMs = t.Duration, hasFile = t.TrackFileId > 0,
        };

        private static object Release(AlbumRelease r) => r == null ? null : new
        {
            id = r.Id, mbid = r.ForeignReleaseId, title = r.Title, disambiguation = r.Disambiguation, media = r.Media?.Count ?? 0, tracks = r.TrackCount,
        };

        private static object Distance(Distance d) => d == null ? null : new
        {
            normalized = Math.Round(d.NormalizedDistance(), 4),
            components = d.Penalties.Where(p => p.Value.Count > 0).ToDictionary(p => p.Key, p => Math.Round(p.Value.Max(), 4)),
        };

        private static bool SameId(string a, string b) => Guid.TryParse(a, out var x) && Guid.TryParse(b, out var y) && x == y && x != Guid.Empty;
    }
}
