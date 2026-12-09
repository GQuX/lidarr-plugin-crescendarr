// Completeness-preserving SELECTIVE Add-only: READ-ONLY qualification and executability (every writer build, for diagnostics);
// the IMPORT wiring (command flag, operation mode, recovery) exists only in disposable builds (DISPOSABLE_HOST_BUILD, Executors.cs).
//
// One mode for identification AND execution: stock NEW-DOWNLOAD decisions forced onto the album's MONITORED release with
// the album's existing library files included (IncludeExisting), so a partial set of missing tracks can map to a complete
// release. Identity qualification (Core.Identity.AddOnlyIdentity) selects only independently qualified missing tracks; a
// qualified set is EXECUTABLE only when stock positively approves exactly that set, decided on exactly those files.
// Existing rows count toward completeness only when their physical files are present, unchanged and unambiguous.
#if !CRESCENDARR_AUDIT_BUILD
using System.Collections.Immutable;
using Crescendarr.Core.Identity;
using NzbDrone.Core.Download;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.MediaFiles.TrackImport.Identification;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;

using Crescendarr.Core.Domain;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public sealed partial class HostAdapter
    {
        /// <summary>Stock new-download decisions for exactly these files, forced onto <paramref name="release"/> (existing files included by default).</summary>
        public List<ImportDecision<LocalTrack>> DecideSubset(string folder, ICollection<string> keys, DownloadClientItem item, Artist artist, Album album, AlbumRelease release,
            bool includeExisting = true)
        {
            var files = _diskScan.GetAudioFiles(folder).Where(f => keys.Contains(Path.GetFileName(f.FullName))).ToList();
            return _decisions.GetImportDecisions(files, new IdentificationOverrides { Artist = artist, Album = album, AlbumRelease = release },
                new ImportDecisionMakerInfo { DownloadClientItem = item },
                new ImportDecisionMakerConfig { Filter = FilterFilesType.None, NewDownload = true, SingleRelease = true, IncludeExisting = includeExisting, AddNewArtists = false });
        }

        /// <summary>
        /// Typed per-track IDENTITY evidence: stock's track-match specification (CloseTrackMatchSpecification, the per-track
        /// distance check), evaluated on the file's stock identification. Operational specifications (quality upgrade, free
        /// space, unpacking, file contents) are not identity: they, and every album-level specification, decide EXECUTABILITY,
        /// where stock's positive approval (or the typed partial-set check of EVERY specification) is required. Fails closed
        /// when the identity specification is not present.
        /// </summary>
        private bool TrackSpecificationsAccept(LocalTrack local)
        {
            var identity = _trackSpecifications.Where(s => IdentitySpecifications.Contains(s.GetType().Name)).ToList();
            return identity.Count == IdentitySpecifications.Count && identity.All(s => s.IsSatisfiedBy(local, null).Accepted);
        }

        private static readonly HashSet<string> IdentitySpecifications = new(StringComparer.Ordinal) { "CloseTrackMatchSpecification" };

        /// <summary>
        /// The selective observation. With <paramref name="qualify"/> (the completed download): identity qualification over all
        /// of its files, then executability of the qualified missing tracks. Without (the operation's staging copies, which hold
        /// exactly the qualified files): executability only. The returned observation holds ONLY the executable decisions, and
        /// its plan marks exactly them as identity-verified; anything else is Blocked with the reason.
        /// </summary>
        public Observation ObserveSelective(DownloadClientItem item, int clientId, string watchFolder, string decisionFolder, Album operationAlbum = null)
        {
            // The completed download: stock's own identification names the album (it must be exactly one). The staging copies
            // (a partial set): the album is the OPERATION's album, never re-identified from a subset of files.
            var qualify = operationAlbum == null;
            var o = qualify ? Observe(item, clientId, watchFolder, decisionFolder) : ObserveStaged(item, clientId, watchFolder, decisionFolder, operationAlbum);
            o.Selective = true;
            if (o.Album == null || o.MonitoredRelease == null) return o;   // stock found no single album/edition: stays blocked
            var folder = decisionFolder ?? o.Folder;
            if (o.Blocked != null && !o.Blocked.StartsWith("stock import decision rejected", StringComparison.Ordinal)) return o;
            o.Blocked = null;

            if (ExistingIntegrityProblem(o) is { } existing) { o.Blocked = "EXISTING_FILES_UNVERIFIED: " + existing; return o; }

            var allKeys = o.ByCandidate.Keys.ToHashSet(StringComparer.Ordinal);
            HashSet<string> qualified;
            if (qualify)
            {
                // Identity is judged on the DOWNLOAD's own files forced onto the monitored release (existing files are not part
                // of identity: a download's copy of an owned track would otherwise compete with the library file).
                var judged = DecideSubset(folder, allKeys, item, o.Artist, o.Album, o.MonitoredRelease, includeExisting: false);
                o.Identity = Qualify(o, judged);
                qualified = o.Identity.Qualified.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
                if (qualified.Count == 0) { o.Blocked = "NO_QUALIFIED_MISSING_TRACK"; return o; }
            }
            else
            {
                qualified = allKeys;
            }

            // Executability (one function for planning, staging and recovery): stock's positive approval of exactly the qualified
            // set, or the narrowly typed PARTIAL-SET exception.
            var targets = o.Identity?.Files.Where(f => qualified.Contains(f.Key)).ToDictionary(f => f.Key, f => f.TargetTrackId, StringComparer.Ordinal);
            var staged = ExecutableDecisions(o, folder, qualified, item, targets, out var why, out var partial);
            o.SelectiveQualified = qualified;
            o.Partial = partial;
            if (staged == null) { o.Blocked = why; return o; }

            // The observation now holds ONLY the executable decisions; the unchanged planner marks exactly them verified.
            o.Decisions = staged;
            o.ByCandidate.Clear();
            var shas = new Dictionary<string, string>(o.IncomingSha, StringComparer.Ordinal);
            o.IncomingSha.Clear();
            foreach (var d in staged)
            {
                var key = Path.GetFileName(d.Item.Path);
                o.ByCandidate[key] = d;
                o.IncomingSha[key] = shas.TryGetValue(key, out var sha) ? sha : Disk.Sha(d.Item.Path);
            }

            o.CandidateRelease = o.MonitoredRelease;
            o.SelectiveQualified = qualified;
            o.Plan = BuildPlan(o);

            // Eligibility is decided where the proposal is made, by the SAME read-only edition gate the executor runs again
            // immediately before import: an import already known to be refused is never offered an approval code.
            if ((EditionEligibilityProblem(o) ?? TagVerificationProblem(o)) is { } ineligible) { o.Blocked = ineligible; o.EligibilityBlocker = ineligible; }
            return o;
        }

        /// <summary>
        /// M32: when stock will rewrite the tags of a newly imported file ("Write Audio Tags" not No), an addition is provable afterwards
        /// only through its audio payload identity (MP3, FLAC). The SAME rule the executor applies before any change. Null when eligible.
        /// </summary>
        private string TagVerificationProblem(Observation o)
        {
            if (_config.WriteAudioTags == NzbDrone.Core.Configuration.WriteAudioTagsType.No) return null;
            var paths = o.Plan?.Decisions.Where(d => d.Action == global::Crescendarr.Core.Domain.MergeAction.AddMissing && o.ByCandidate.ContainsKey(d.CandidateKey))
                .Select(d => o.ByCandidate[d.CandidateKey].Item.Path).ToList();
            if (paths == null || paths.Count == 0) return null;
            AudioPayloadResult Measure(string path)
            {
                try
                {
                    return AdditionEvidenceRecord.MeasureFile(path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return new AudioPayloadResult(null, "unreadable: " + error.GetType().Name);
                }
            }

            return CrescendarrImportExecutor.TagWritingProblem(_config, paths.Select(p => (Path.GetFileName(p), Measure(p))));
        }

        /// <summary>
        /// The edition gate over exactly the planned additions (Add-only policy: the album's CURRENT monitored release is
        /// preserved whatever its AnyReleaseOk preference). Null when eligible or when nothing would be added.
        /// </summary>
        private string EditionEligibilityProblem(Observation o)
        {
            var selected = o.Plan?.Decisions.Where(d => d.Action == global::Crescendarr.Core.Domain.MergeAction.AddMissing && o.ByCandidate.ContainsKey(d.CandidateKey))
                .Select(d => o.ByCandidate[d.CandidateKey]).ToList();
            if (selected == null || selected.Count == 0) return null;
            var result = new CrescendarrEditionPreflight(_albumRepository, _releases, _trackRepository, _config)
                .Check(o.Album.Id, o.Album.ForeignAlbumId, o.MonitoredRelease.ForeignReleaseId, selected, CrescendarrEditionPolicy.PreserveMonitoredEdition);
            o.EditionEvidence = $"{result.Reason} policy={result.Policy} anyReleaseOk={(result.AlbumAnyReleaseOk?.ToString() ?? "unread")} monitoredRelease={o.MonitoredRelease.ForeignReleaseId}";
            return result.EditionMatches ? null : EligibilityText(result.Reason);
        }

        /// <summary>The operator-facing blocker for an edition gate refusal (identity verified, import not eligible).</summary>
        public static string EligibilityText(CrescendarrEditionPreflightReason reason)
        {
            var why = reason switch
            {
                CrescendarrEditionPreflightReason.CandidateEditionMismatch =>
                    "the files were matched to a different edition than the album's monitored release; importing them would switch the album's edition, which Crescendarr never does",
                CrescendarrEditionPreflightReason.MonitoredReleaseAmbiguous => "the album does not have exactly one monitored release, so the edition to preserve is unknown",
                CrescendarrEditionPreflightReason.SelectedEditionChanged => "the album's monitored release changed while the proposal was being made",
                CrescendarrEditionPreflightReason.AlbumUnmonitored => "the album is not monitored",
                CrescendarrEditionPreflightReason.AlbumIdentityChanged => "the album's catalog identity changed",
                CrescendarrEditionPreflightReason.TrackIdentityMismatch => "a target track's catalog row (release membership, IDs or file link) changed or is not a single track",
                CrescendarrEditionPreflightReason.AlbumAllowsAnyEdition => "the album allows any edition and this import path requires a locked edition",
                CrescendarrEditionPreflightReason.CompletedDownloadHandlingEnabled => "stock Completed Download Handling is on",
                CrescendarrEditionPreflightReason.HostReadFailed => "Lidarr's album, release or track rows could not be read",
                _ => "the planned additions could not be checked",
            };
            return $"EDITION_BLOCKED:{reason}: {why}. Track identity may be verified, but the import is not eligible now, so no approval code is offered; " +
                "it is re-evaluated every cycle";
        }

        /// <summary>Recovery: an observation of the operation's album (fresh catalog state) for the executability rule.</summary>
        public Observation ObservationFor(Album album, string folder) => ObserveStaged(null, 0, null, folder, album);

        /// <summary>The staging copies of an operation, observed for a KNOWN album (catalog state read fresh).</summary>
        private Observation ObserveStaged(DownloadClientItem item, int clientId, string watchFolder, string folder, Album operationAlbum)
        {
            var o = new Observation { Item = item, ClientDefinitionId = clientId, WatchFolder = watchFolder, Folder = Path.GetFullPath(folder).TrimEnd('/') };
            o.Album = _albums.GetAlbum(operationAlbum.Id);
            o.Artist = _artists.GetArtist(o.Album.ArtistId);
            var albumReleases = _releases.GetReleasesByAlbum(o.Album.Id);
            var monitored = albumReleases.Where(r => r.Monitored).ToList();
            if (monitored.Count != 1) { o.Blocked = $"album has {monitored.Count} monitored releases"; return o; }
            o.MonitoredRelease = monitored[0];
            o.CandidateRelease = monitored[0];
            o.AlbumTracks = _tracks.GetTracksByRelease(o.MonitoredRelease.Id);
            o.CandidateTracks = o.AlbumTracks;
            foreach (var file in _mediaFiles.GetFilesByAlbum(o.Album.Id)) o.TrackFiles[file.Id] = file;
            o.AlbumLyrics = _lyrics.GetFilesByArtist(o.Artist.Id).Where(l => l.AlbumId == o.Album.Id).ToList();
            o.ArtistTrackFileCount = _mediaFiles.GetFilesByArtist(o.Artist.Id).Count;
            foreach (var path in Directory.GetFiles(o.Folder)) o.ByCandidate[Path.GetFileName(path)] = null;
            return o;
        }

        /// <summary>
        /// The ONE executability rule. (1) Stock positively approves exactly these files (new-download decisions forced onto the
        /// monitored release, existing files included): its own decisions are returned. (2) Otherwise the narrowly typed
        /// PARTIAL-SET exception: stock's album match for exactly these files is re-derived in the NEW-DOWNLOAD context and
        /// every stock album specification must accept EXCEPT NoMissingOrUnmatchedTracksSpecification, and only when the
        /// mapping has missing CATALOG tracks and no unmatched FILE, the missing count being exactly the still-missing tracks
        /// outside this set; every stock per-track specification must accept; each file maps to exactly one still-missing
        /// target. Then explicit decisions for exactly those identified tracks are returned (stock manual-import semantics).
        /// CloseAlbumMatchSpecification is never overridden. Null with the reason otherwise.
        /// </summary>
        public List<ImportDecision<LocalTrack>> ExecutableDecisions(Observation o, string folder, ICollection<string> keys, DownloadClientItem item,
            IReadOnlyDictionary<string, int?> targets, out string why, out bool partial)
        {
            partial = false;
            var exec = DecideSubset(folder, keys, item, o.Artist, o.Album, o.MonitoredRelease);
            if (ExistingDecisionProblem(o, exec) is { } ambiguous) { why = "EXISTING_FILES_UNVERIFIED: " + ambiguous; return null; }
            var staged = exec.Where(d => !d.Item.ExistingFile && keys.Contains(Path.GetFileName(d.Item.Path))).ToList();
            bool OnTarget(LocalTrack l) => l.Tracks?.Count == 1 && l.Release?.Id == o.MonitoredRelease.Id && l.Tracks[0].TrackFileId == 0 &&
                (targets == null || (targets.TryGetValue(Path.GetFileName(l.Path), out var t) && t == l.Tracks[0].Id));
            o.StockEvidence = AcoustIdEvidence(exec.Select(d => d.Item));
            var stockApproved = staged.Count == keys.Count && staged.All(d => d.Approved && OnTarget(d.Item));
            var fingerprintGap = stockApproved ? FingerprintEvidenceProblem(exec.Select(d => d.Item), null, null, o) : null;
            if (stockApproved)
            {
                // Stock approved, but possibly only because its fingerprint lookup failed: then it is not executable.
                why = fingerprintGap == null ? null : "COMPLETENESS_BLOCKED: stock approval without the identity evidence stock asked for (" + fingerprintGap + ")";
                return fingerprintGap == null ? staged : null;
            }

            var overrides = new IdentificationOverrides { Artist = o.Artist, Album = o.Album, AlbumRelease = o.MonitoredRelease };
            var config = new ImportDecisionMakerConfig { Filter = FilterFilesType.None, NewDownload = true, SingleRelease = true, IncludeExisting = true, AddNewArtists = false };
            var releases = _identification.Identify(staged.Select(d => d.Item).ToList(), overrides, config);
            if (releases.Count != 1 || releases[0].AlbumRelease?.Id != o.MonitoredRelease.Id)
            {
                why = "COMPLETENESS_BLOCKED: the staged set does not identify exactly the monitored release";
                return null;
            }

            var release = releases[0];
            release.NewDownload = true;   // exactly as ImportDecisionMaker before its album specifications
            o.StockEvidence = AcoustIdEvidence(release.LocalTracks.Concat(release.ExistingTracks ?? new List<LocalTrack>()));
            var albumVerdicts = _albumSpecifications.Select(s => (Name: s.GetType().Name, Verdict: s.IsSatisfiedBy(release, null))).Where(v => !v.Verdict.Accepted).ToList();
            var rejecting = albumVerdicts.Select(v => v.Name).ToList();
            var missingCatalog = release.TrackMapping?.MBExtra?.Count ?? -1;
            var unmatchedFiles = release.TrackMapping?.LocalExtra?.Count ?? -1;
            var stillMissing = o.AlbumTracks.Count(t => t.TrackFileId == 0) - keys.Count;
            release.PopulateMatch();
            var stagedPaths = staged.Select(d => d.Item.Path).ToHashSet(StringComparer.Ordinal);
            var locals = release.LocalTracks.Where(l => stagedPaths.Contains(l.Path)).ToList();
            var trackRejecting = locals.SelectMany(l => _trackSpecifications.Where(s => !s.IsSatisfiedBy(l, null).Accepted).Select(s => s.GetType().Name + "@" + Path.GetFileName(l.Path))).ToList();
            var problems = new List<string>();
            // Stock's own rejection text (component names and percentages only) and whether AcoustID results took part:
            // stock fingerprints NEW downloads through a web service, so this verdict can differ between cycles on unchanged bytes.
            problems.AddRange(albumVerdicts.Where(v => v.Name != "NoMissingOrUnmatchedTracksSpecification")
                .Select(v => "album:" + v.Name + (v.Name == "CloseAlbumMatchSpecification" ? $"[{v.Verdict.Reason}; {o.StockEvidence}]" : string.Empty)));
            if (rejecting.Contains("NoMissingOrUnmatchedTracksSpecification") && !(unmatchedFiles == 0 && missingCatalog > 0 && missingCatalog == stillMissing))
                problems.Add($"album:NoMissingOrUnmatchedTracksSpecification(missing={missingCatalog},unmatched={unmatchedFiles},expectedMissing={stillMissing})");
            problems.AddRange(trackRejecting.Select(r => "track:" + r));
            if (FingerprintEvidenceProblem(release.LocalTracks.Concat(release.ExistingTracks ?? new List<LocalTrack>()), release.Distance, release.TrackMapping, o) is { } gap)
                problems.Add(gap);
            if (locals.Count != keys.Count || !locals.All(OnTarget)) problems.Add("a staged file does not map to exactly its qualified, still-missing target");
            if (problems.Count > 0)
            {
                why = "COMPLETENESS_BLOCKED: neither stock approval nor the typed partial-set exception (" + string.Join("; ", problems.Take(5)) + ")";
                return null;
            }

            partial = true;
            why = null;
            return locals.Select(l => new ImportDecision<LocalTrack>(l)).ToList();
        }

        /// <summary>
        /// Stock asks for ACOUSTIC evidence exactly when IdentificationService.ShouldFingerprint holds (album distance above
        /// 0.15, an unmatched file, a missing catalog track, or a track match worse than 0.40) and fingerprinting is allowed for
        /// new downloads (AllowFingerprinting NewFiles or AllFiles; Crescendarr's decisions are always NewDownload). Stock's lookup
        /// is a web call whose failure is logged and ignored, so the SAME files are then judged without the acoustic check. A
        /// failed or unanswered lookup is never identity evidence: when stock wanted fingerprints and NONE of the matched files
        /// (download and library) carries an AcoustID result, the set is not executable. Stock's own acceptance rules are
        /// unchanged; when fpcalc is not set up stock never fingerprints, so nothing is expected and nothing is added.
        /// <paramref name="distance"/>/<paramref name="mapping"/> null: rebuilt from stock's decisions exactly as stock computed
        /// them (with no AcoustID result present, the final distance IS the pre-fingerprint distance).
        /// </summary>
        private string FingerprintEvidenceProblem(IEnumerable<LocalTrack> tracks, Distance distance, TrackMapping mapping, Observation o)
        {
            var allowed = _config.AllowFingerprinting != NzbDrone.Core.Configuration.AllowFingerprinting.Never;
            var setup = allowed && _fingerprinting.IsSetup();
            var matched = tracks.Where(t => t != null).GroupBy(t => t.Path, StringComparer.Ordinal).Select(g => g.First()).ToList();
            var answered = matched.Count(t => t.AcoustIdResults != null);
            if (!setup || answered > 0)
            {
                o.StockEvidence = $"acoustid={answered}/{matched.Count} fingerprinting={(allowed ? setup ? "allowed" : "fpcalc-unavailable" : "never")}";
                return null;
            }

            if (mapping == null)
            {
                var mapped = matched.Where(t => t.Tracks?.Count == 1 && t.Distance != null).ToList();
                var mappedIds = mapped.Select(t => t.Tracks[0].Id).ToHashSet();
                mapping = new TrackMapping
                {
                    Mapping = mapped.ToDictionary(t => t, t => Tuple.Create(t.Tracks[0], t.Distance)),
                    LocalExtra = matched.Except(mapped).ToList(),
                    MBExtra = o.AlbumTracks.Where(t => !mappedIds.Contains(t.Id)).ToList(),
                };
                distance = DistanceCalculator.AlbumReleaseDistance(matched, o.MonitoredRelease, mapping);
            }

            var album = distance?.NormalizedDistance() ?? 1.0;
            var worst = mapping.Mapping.Values.Select(v => v.Item2.NormalizedDistance()).DefaultIfEmpty(1.0).Max();
            var wanted = new List<string>();
            if (album > 0.15) wanted.Add($"album distance {album:0.000} > 0.15");
            if (mapping.LocalExtra?.Count > 0) wanted.Add($"{mapping.LocalExtra.Count} unmatched file(s)");
            if (mapping.MBExtra?.Count > 0) wanted.Add($"{mapping.MBExtra.Count} missing catalog track(s)");
            if (worst > 0.40) wanted.Add($"worst track {worst:0.000} > 0.40");
            o.StockEvidence = $"acoustid=0/{matched.Count} fingerprinting=allowed wanted={(wanted.Count > 0 ? "yes" : "no")}";
            return wanted.Count == 0 ? null
                : $"fingerprint:EVIDENCE_UNAVAILABLE[stock requires AcoustID evidence ({string.Join(", ", wanted)}) and its lookup returned none for all {matched.Count} files; a failed lookup is never identity evidence]";
        }

        /// <summary>How many of the files stock matched carried AcoustID results (stock's fingerprint lookup); diagnostics only.</summary>
        private static string AcoustIdEvidence(IEnumerable<LocalTrack> tracks)
        {
            var all = tracks.Where(t => t != null).GroupBy(t => t.Path, StringComparer.Ordinal).Select(g => g.First()).ToList();
            return $"acoustid={all.Count(t => t.AcoustIdResults != null)}/{all.Count}";
        }

        /// <summary>Every owned track of the monitored release: one row, its file present at that path with the row's size, unshared.</summary>
        private string ExistingIntegrityProblem(Observation o)
        {
            foreach (var track in o.AlbumTracks.Where(t => t.TrackFileId > 0))
            {
                if (!o.TrackFiles.TryGetValue(track.TrackFileId, out var file)) return $"track {track.Id}: its file row is not an album row";
                var state = Disk.Probe(file.Path);
                if (state != Disk.PathState.File) return $"track {track.Id}: {file.Path} is {state}";
                if (Disk.HasLinkInChain(file.Path, o.Artist.Path)) return $"track {track.Id}: {file.Path} is reached through a link";
                if (new FileInfo(file.Path).Length != file.Size) return $"track {track.Id}: {file.Path} changed size";
                if (o.AlbumTracks.Count(t => t.TrackFileId == track.TrackFileId) != 1 || _trackRepository.GetTracksByFileId(new List<int> { track.TrackFileId }).Count != 1)
                    return $"track {track.Id}: its file row is shared";
            }

            return null;
        }

        /// <summary>Stock's EXISTING decisions must be exactly the verified owned files, one each (no extra, missing or doubled).</summary>
        private static string ExistingDecisionProblem(Observation o, List<ImportDecision<LocalTrack>> decisions)
        {
            var owned = o.AlbumTracks.Where(t => t.TrackFileId > 0).Select(t => Path.GetFullPath(o.TrackFiles[t.TrackFileId].Path)).OrderBy(p => p, StringComparer.Ordinal).ToList();
            var existing = decisions.Where(d => d.Item.ExistingFile).Select(d => Path.GetFullPath(d.Item.Path)).OrderBy(p => p, StringComparer.Ordinal).ToList();
            return owned.SequenceEqual(existing, StringComparer.Ordinal) ? null : $"stock's existing files ({existing.Count}) are not exactly the {owned.Count} verified owned files";
        }

        private IdentityVerdict Qualify(Observation o, List<ImportDecision<LocalTrack>> judged)
        {
            var medium = o.AlbumTracks.GroupBy(t => t.MediumNumber).SelectMany(g => g.OrderBy(t => t.AbsoluteTrackNumber).ThenBy(t => t.Id).Select((t, i) => (t, rank: i + 1)))
                .ToDictionary(x => x.t.Id, x => x.rank);
            var sibling = o.CandidateRelease != null && o.CandidateRelease.Id != o.MonitoredRelease.Id ? o.CandidateRelease : null;
            var release = new ReleaseFact(o.MonitoredRelease.ForeignReleaseId, o.Album.Title, o.MonitoredRelease.Title, o.Artist.Metadata.Value.ForeignArtistId,
                o.Artist.Metadata.Value.Name, Math.Max(1, o.MonitoredRelease.Media?.Count ?? 1),
                o.AlbumTracks.Select(t => new TrackFact(t.Id, t.ForeignRecordingId, (t.OldForeignRecordingIds ?? new List<string>()).ToImmutableArray(), t.ForeignTrackId,
                    (t.OldForeignTrackIds ?? new List<string>()).ToImmutableArray(), t.Title ?? string.Empty, t.MediumNumber, medium[t.Id], t.Duration, t.TrackFileId > 0)).ToImmutableArray(),
                sibling?.ForeignReleaseId, sibling?.Title,
                sibling == null ? default : o.CandidateTracks.Select(t => (t.ForeignTrackId, t.ForeignRecordingId)).ToImmutableArray());
            var facts = judged.Where(d => !d.Item.ExistingFile).Select(d =>
            {
                var local = d.Item;
                var info = local.FileTrackInfo ?? new ParsedTrackInfo();
                AudioTag tag = null;
                try { tag = new AudioTag(local.Path); } catch (Exception) { }
                var readable = tag?.IsValid == true;
                return new FileFact(Path.GetFileName(local.Path), local.Tracks?.Count == 1 && TrackSpecificationsAccept(local), local.Tracks?.Count == 1 ? local.Tracks[0].Id : null,
                    readable ? tag.Title : null, readable ? (int)tag.Track : 0, readable ? (int)tag.Disc : 0, readable ? (int)Math.Round(tag.Duration.TotalMilliseconds) : 0,
                    readable ? tag.Album : null, readable ? (tag.AlbumArtists?.FirstOrDefault() ?? tag.Performers?.FirstOrDefault()) : null,
                    info.RecordingMBId, info.TrackMBId, info.ReleaseMBId, info.ArtistMBId,
                    Uniqueness(local, o.AlbumTracks), Uniqueness(WithoutIds(local, info), o.AlbumTracks));
            }).ToImmutableArray();
            return AddOnlyIdentity.Evaluate(release, facts);
        }

        private static LocalTrack WithoutIds(LocalTrack local, ParsedTrackInfo info) => new LocalTrack
        {
            Path = local.Path,
            FileTrackInfo = new ParsedTrackInfo
            {
                Title = info.Title, CleanTitle = info.CleanTitle, ArtistTitle = info.ArtistTitle, TrackNumbers = info.TrackNumbers, DiscNumber = info.DiscNumber, Duration = info.Duration,
            },
        };

        private static UniquenessFact Uniqueness(LocalTrack local, List<Track> tracks)
        {
            if (local.FileTrackInfo == null || tracks.Count == 0) return null;
            var ranked = tracks.Select(t => (t, dist: DistanceCalculator.TrackDistance(local, t, DistanceCalculator.GetTotalTrackNumber(t, tracks)).NormalizedDistance()))
                .OrderBy(x => x.dist).ThenBy(x => x.t.MediumNumber).ThenBy(x => x.t.AbsoluteTrackNumber).ToList();
            return new UniquenessFact(ranked[0].t.Id, ranked[0].dist, ranked.Count > 1 ? ranked[1].dist : null,
                ranked.Where(x => x.dist <= AddOnlyIdentity.PlausibleDistance).Select(x => x.t.Id).ToImmutableArray());
        }

        public string DescribeSelective(Observation o)
        {
            var files = o.Identity?.Files ?? ImmutableArray<FileVerdict>.Empty;
            return $"download=\"{o.Item.DownloadId}\" planId={(o.Blocked == null ? o.Plan?.PlanId : "none")} executable={o.Blocked == null} partial={o.Partial} blocked=\"{o.Blocked}\" " +
                   $"qualified=[{string.Join(",", files.Where(f => f.Outcome == IdentityOutcome.Qualified).Select(f => f.Key))}] " +
                   $"notMissing={files.Count(f => f.Outcome == IdentityOutcome.NotMissing)} contested=[{string.Join(",", o.Identity?.Contested ?? ImmutableArray<int>.Empty)}] " +
                   $"excluded=[{string.Join(";", files.Where(f => f.Outcome == IdentityOutcome.Excluded).Select(f => f.Key + ":" + string.Join("|", f.Reasons)))}]";
        }
    }
}
#endif
