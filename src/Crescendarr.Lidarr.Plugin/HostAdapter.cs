// Read-only host adapter: stock download client -> stock identification/decisions -> Crescendarr.Core planner.
using System.Collections.Immutable;
using System.Text;
using Crescendarr.Core.Domain;
using Crescendarr.Core.Planning;
using Crescendarr.Core.Policies;
using NLog;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.Clients.Blackhole;
using NzbDrone.Core.Extras.Files;
using NzbDrone.Core.Extras.Lyrics;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using CoreDecision = Crescendarr.Core.Domain.TrackDecision;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    /// <summary>Everything one plan was computed from; the executor recomputes it inside its own command.</summary>
    public sealed class Observation
    {
        public DownloadClientItem Item;
        public int ClientDefinitionId;
        public string WatchFolder;
        public string Folder;
        public List<ImportDecision<LocalTrack>> Decisions = new List<ImportDecision<LocalTrack>>();
        public Dictionary<string, ImportDecision<LocalTrack>> ByCandidate = new Dictionary<string, ImportDecision<LocalTrack>>(StringComparer.Ordinal);
        public Dictionary<string, string> IncomingSha = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// The download's SOURCE identity: every audio file stock found in the observed folder with its SHA-256, recorded
        /// once by <see cref="HostAdapter.Observe"/> and never narrowed. <see cref="IncomingSha"/> may later hold only the
        /// files selected for import (selective Add-only), which depends on the planner's verdict, not on the download.
        /// </summary>
        public Dictionary<string, string> SourceSha = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>Diagnostics only: the stock identification evidence behind the executability verdict (e.g. AcoustID participation).</summary>
        public string StockEvidence;

        /// <summary>
        /// Add-only proposals: the edition gate's verdict on the planned additions (the same read-only preflight the executor runs
        /// again immediately before import), e.g. "ExactEditionConfirmed policy=PreserveMonitoredEdition anyReleaseOk=True".
        /// </summary>
        public string EditionEvidence;

        /// <summary>Set when the planned additions are identity-verified but NOT eligible for import (no approval code is offered).</summary>
        public string EligibilityBlocker;
        public Artist Artist;
        public Album Album;
        public AlbumRelease MonitoredRelease;
        public AlbumRelease CandidateRelease;
        public List<Track> AlbumTracks = new List<Track>();
        public Dictionary<int, TrackFile> TrackFiles = new Dictionary<int, TrackFile>();

        /// <summary>M29: track files of this album's tracks whose row belongs to ANOTHER album (shown, never assumed owned).</summary>
        public Dictionary<int, TrackFile> OtherAlbumFiles = new Dictionary<int, TrackFile>();
        public List<LyricFile> AlbumLyrics = new List<LyricFile>();

        /// <summary>Swapped-ID rule: per candidate, the embedded title / number / length disagreements with its matched track.</summary>
        public Dictionary<string, ImmutableArray<string>> Corroboration = new Dictionary<string, ImmutableArray<string>>(StringComparer.Ordinal);

        /// <summary>Diagnostics only: the tracks of the (other) edition stock matched, for exact sibling-ID relationships.</summary>
        public List<Track> CandidateTracks = new List<Track>();
#if !CRESCENDARR_AUDIT_BUILD

        /// <summary>Selective Add-only: identity verdict, and the keys the plan marks identity-verified (import wiring: disposable builds only).</summary>
        public bool Selective;
        public global::Crescendarr.Core.Identity.IdentityVerdict Identity;
        public HashSet<string> SelectiveQualified;

        /// <summary>True when executability rests on the typed partial-set exception (missing catalog tracks only).</summary>
        public bool Partial;
#endif
        public MergePlan Plan;

        /// <summary>M29: exactly the inputs the verified plan was computed from (read by the audit-only preview, never by a writer).</summary>
        public DownloadSnapshot PlannedDownload;
        public AlbumSnapshot PlannedAlbum;
        public IHostQualityPolicy PlannedQuality;

        /// <summary>M29: track files Lidarr records for the whole artist (diagnostic wording only; -1 when not read).</summary>
        public int ArtistTrackFileCount = -1;
        public string Blocked;
    }

    /// <summary>What every Crescendarr-named stock client reported this time, with unsafe items and failing clients isolated.</summary>
    public sealed class ClientObservation
    {
        public List<(DownloadClientItem Item, int ClientId, string WatchFolder)> Completed = new List<(DownloadClientItem, int, string)>();
        public List<(DownloadClientItem Item, int ClientId, string Folder, string Reason)> Refused = new List<(DownloadClientItem, int, string, string)>();
        public List<string> ClientErrors = new List<string>();
        public List<string> Notes = new List<string>();
    }

    public sealed partial class HostAdapter
    {
        // Exact stock UpgradeSpecification rejection prefix (v3.1.6.5079). Any other rejection is NOT eligible.
        public const string StockNotAnUpgrade = "Not an upgrade for existing track file(s)";

        private readonly IDownloadClientFactory _clients;
        private readonly IDiskScanService _diskScan;
        private readonly IMakeImportDecision _decisions;
        private readonly IAlbumService _albums;
        private readonly IArtistService _artists;
        private readonly IReleaseService _releases;
        private readonly ITrackService _tracks;
        private readonly ITrackRepository _trackRepository;
        private readonly IMediaFileService _mediaFiles;
        private readonly IExtraFileService<LyricFile> _lyrics;
        private readonly Logger _logger;
#if !CRESCENDARR_AUDIT_BUILD

        /// <summary>Stock's per-TRACK import specifications, evaluated one by one (typed evidence, never rejection text).</summary>
        private readonly IEnumerable<IImportDecisionEngineSpecification<LocalTrack>> _trackSpecifications;
        private readonly IEnumerable<IImportDecisionEngineSpecification<LocalAlbumRelease>> _albumSpecifications;
        private readonly NzbDrone.Core.MediaFiles.TrackImport.Identification.IIdentificationService _identification;

        /// <summary>Read only: whether stock may fingerprint new downloads (AllowFingerprinting) and whether fpcalc is set up.</summary>
        private readonly NzbDrone.Core.Configuration.IConfigService _config;
        private readonly NzbDrone.Core.Parser.IFingerprintingService _fingerprinting;

        /// <summary>Read only: the album row as stored (the edition preflight's source of the album's preferences).</summary>
        private readonly IAlbumRepository _albumRepository;
#endif

        public HostAdapter(IDownloadClientFactory clients, IDiskScanService diskScan, IMakeImportDecision decisions, IAlbumService albums,
            IArtistService artists, IReleaseService releases, ITrackService tracks, ITrackRepository trackRepository,
            IMediaFileService mediaFiles, IExtraFileService<LyricFile> lyrics, Logger logger
#if !CRESCENDARR_AUDIT_BUILD
            , IEnumerable<IImportDecisionEngineSpecification<LocalTrack>> trackSpecifications,
            IEnumerable<IImportDecisionEngineSpecification<LocalAlbumRelease>> albumSpecifications,
            NzbDrone.Core.MediaFiles.TrackImport.Identification.IIdentificationService identification,
            NzbDrone.Core.Configuration.IConfigService config, NzbDrone.Core.Parser.IFingerprintingService fingerprinting,
            IAlbumRepository albumRepository
#endif
            )
        {
#if !CRESCENDARR_AUDIT_BUILD
            _albumRepository = albumRepository;
            _config = config;
            _fingerprinting = fingerprinting;
            _trackSpecifications = trackSpecifications;
            _albumSpecifications = albumSpecifications;
            _identification = identification;
#endif
            _clients = clients;
            _diskScan = diskScan;
            _decisions = decisions;
            _albums = albums;
            _artists = artists;
            _releases = releases;
            _tracks = tracks;
            _trackRepository = trackRepository;
            _mediaFiles = mediaFiles;
            _lyrics = lyrics;
            _logger = logger;
        }

        /// <summary>Real stock identification and import decisions for a folder, as a NEW single-release download.</summary>
        /// <remarks>
        /// ALWAYS NewDownload=true: stock ImportDecisionMaker sets ExistingFile = !NewDownload, and an
        /// "existing" decision is imported IN PLACE wherever the file lives (observed on the real daemon).
        /// </remarks>
        public List<ImportDecision<LocalTrack>> Decide(string folder, DownloadClientItem item) => DecideFiles(_diskScan.GetAudioFiles(folder).ToList(), item);

        private List<ImportDecision<LocalTrack>> DecideFiles(List<System.IO.Abstractions.IFileInfo> files, DownloadClientItem item)
        {
            return _decisions.GetImportDecisions(files, null, new ImportDecisionMakerInfo { DownloadClientItem = item },
                new ImportDecisionMakerConfig
                {
                    Filter = FilterFilesType.None,
                    NewDownload = true,
                    SingleRelease = true,
                    IncludeExisting = false,
                    AddNewArtists = false
                });
        }

        /// <summary>
        /// Identity diagnostics only (read-only): stock's identification of the same files FORCED onto one release (stock's
        /// release override). Never used for a plan, an approval or an import.
        /// </summary>
        public List<ImportDecision<LocalTrack>> DecideAgainst(string folder, DownloadClientItem item, Artist artist, Album album, AlbumRelease release, bool newDownload)
        {
            var files = _diskScan.GetAudioFiles(folder).ToList();
            return _decisions.GetImportDecisions(files, new IdentificationOverrides { Artist = artist, Album = album, AlbumRelease = release },
                new ImportDecisionMakerInfo { DownloadClientItem = item },
                new ImportDecisionMakerConfig
                {
                    Filter = FilterFilesType.None,
                    NewDownload = newDownload,   // false = EXISTING-FILE identification (not stock Manual Import, which uses true)
                    SingleRelease = true,
                    IncludeExisting = false,
                    AddNewArtists = false
                });
        }

        /// <summary>
        /// M18, OPERATOR-APPROVED recovery only: the stock disk-scan decision (existing file, IncludeExisting for identity)
        /// for ONE file already at its final library path. Only the decision for exactly that path is returned, so the
        /// album's other tracked files are never re-imported (no album-wide cascade, no lyric recycling).
        /// </summary>
        public ImportDecision<LocalTrack> DecideExistingLibraryFile(Artist artist, string path)
        {
            var files = _diskScan.GetAudioFiles(Path.GetDirectoryName(path), false).Where(f => f.FullName == path).ToList();
            if (files.Count != 1) return null;
            var decisions = _decisions.GetImportDecisions(files, new IdentificationOverrides { Artist = artist }, null,
                new ImportDecisionMakerConfig
                {
                    Filter = FilterFilesType.None,
                    NewDownload = false,
                    SingleRelease = false,
                    IncludeExisting = true,
                    AddNewArtists = false
                });
            var matching = decisions.Where(d => d.Item.Path == path).ToList();
            return matching.Count == 1 ? matching[0] : null;
        }

        public Observation Observe(DownloadClientItem item, int clientId, string watchFolder, string decisionFolder = null)
        {
            var o = new Observation { Item = item, ClientDefinitionId = clientId, WatchFolder = watchFolder, Folder = Path.GetFullPath(item.OutputPath.FullPath).TrimEnd('/') };
            var folder = decisionFolder ?? o.Folder;

            // The SOURCE inventory comes from the disk listing (stock's audio-file definition, all subfolders), BEFORE and
            // independent of any stock decision: rejected, unparsable or unmatched audio counts exactly like importable audio.
            var audio = _diskScan.GetAudioFiles(folder).ToList();
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var file in audio)
            {
                var sha = Disk.Sha(file.FullName);
                hashes[file.FullName] = sha;
                o.SourceSha[Path.GetRelativePath(folder, file.FullName).Replace(Path.DirectorySeparatorChar, '/')] = sha;
            }

            o.Decisions = DecideFiles(audio, item);
            foreach (var decision in o.Decisions)
            {
                var key = Path.GetFileName(decision.Item.Path);
                if (o.ByCandidate.ContainsKey(key)) { o.Blocked = "duplicate candidate file name"; continue; }
                o.ByCandidate[key] = decision;
                o.IncomingSha[key] = hashes.TryGetValue(decision.Item.Path, out var known) ? known : Disk.Sha(decision.Item.Path);
            }

            // M22: a client may report "Completed" for a job with a missing article (real SABnzbd without par2 does). Every
            // incoming MP3 must be an unbroken MPEG frame chain, or the whole download is refused with the reason.
            foreach (var (key, decision) in o.ByCandidate.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (!string.Equals(Path.GetExtension(decision.Item.Path), ".mp3", StringComparison.OrdinalIgnoreCase)) continue;
                var bytes = File.ReadAllBytes(decision.Item.Path);
                var problem = global::Crescendarr.Core.Domain.AudioIntegrity.Mp3Problem(bytes);
                if (problem != null)
                {
                    // M29: the diagnosis only explains the refusal; acceptance is decided by Mp3Problem alone.
                    var diagnosis = global::Crescendarr.Core.Domain.AudioIntegrity.Diagnose(bytes);
                    o.Blocked = $"incoming audio failed the integrity check ({key}: {problem}); the download may be incomplete" + (diagnosis == null ? string.Empty : $" [{diagnosis}]");
                    break;
                }
            }

            var albums = o.Decisions.Where(d => d.Item.Album != null).Select(d => d.Item.Album.Id).Distinct().ToList();
            var releases = o.Decisions.Where(d => d.Item.Release != null).Select(d => d.Item.Release.Id).Distinct().ToList();
            if (o.Blocked != null) return o;
            if (o.Decisions.Count == 0) o.Blocked = "no audio files";
            else if (albums.Count != 1 || releases.Count != 1 || o.Decisions.Any(d => d.Item.Album == null || d.Item.Release == null))
                o.Blocked = "candidate files do not identify exactly one album edition";
            if (o.Blocked != null) return o;

            o.Album = _albums.GetAlbum(albums[0]);
            o.Artist = _artists.GetArtist(o.Decisions[0].Item.Artist.Id);
            if (o.Album.ArtistMetadataId != o.Artist.ArtistMetadataId) { o.Blocked = "album and artist identities disagree"; return o; }
            o.ArtistTrackFileCount = _mediaFiles.GetFilesByArtist(o.Artist.Id).Count;
            var albumReleases = _releases.GetReleasesByAlbum(o.Album.Id);
            o.CandidateRelease = albumReleases.Single(r => r.Id == releases[0]);
            var monitored = albumReleases.Where(r => r.Monitored).ToList();
            if (monitored.Count != 1) { o.Blocked = $"album has {monitored.Count} monitored releases"; return o; }
            o.MonitoredRelease = monitored[0];
            o.AlbumTracks = _tracks.GetTracksByRelease(o.MonitoredRelease.Id);
            o.CandidateTracks = o.CandidateRelease.Id == o.MonitoredRelease.Id ? o.AlbumTracks : _tracks.GetTracksByRelease(o.CandidateRelease.Id);
            foreach (var file in _mediaFiles.GetFilesByAlbum(o.Album.Id)) o.TrackFiles[file.Id] = file;
            o.AlbumLyrics = _lyrics.GetFilesByArtist(o.Artist.Id).Where(l => l.AlbumId == o.Album.Id).ToList();
            o.Plan = BuildPlan(o);
            return o;
        }

        private MergePlan BuildPlan(Observation o)
        {
            var tokens = new Dictionary<string, QualityModel>(StringComparer.Ordinal);
            string Remember(QualityModel q)
            {
                var token = StockQualityPolicy.Token(q);
                tokens[token] = q;
                return token;
            }

            var incoming = ImmutableArray.CreateBuilder<IncomingFile>();
            var inventory = new StringBuilder();
            foreach (var (key, decision) in o.ByCandidate.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var local = decision.Item;
                var tracks = local.Tracks ?? new List<Track>();
                var track = tracks.Count == 1 ? tracks[0] : null;
                var info = local.FileTrackInfo ?? new ParsedTrackInfo();

                // Identity must agree between the file's own tags and the stock-matched release track.
                var identity = track != null && local.Release != null && track.AlbumReleaseId == local.Release.Id &&
                    Same(info.RecordingMBId, track.ForeignRecordingId) && Same(info.TrackMBId, track.ForeignTrackId) &&
                    Same(info.ReleaseMBId, local.Release.ForeignReleaseId) &&
                    Same(info.ArtistMBId, o.Artist.Metadata.Value.ForeignArtistId);
                // Swapped-ID safety rule: stock chose the track partly FROM these IDs, so they never prove identity on their own.
                // The file's EMBEDDED title and number (not file-name fallbacks) must agree too, and its length must not differ
                // flagrantly. Re-checked at execution (plan identity) and before every native add (AddOnlyStepProblem).
                if (identity)
                {
                    var problems = Corroboration(local.Path, track, local.Release.Id == o.MonitoredRelease.Id ? o.AlbumTracks : o.CandidateTracks);
                    o.Corroboration[key] = problems;
                    identity = problems.IsEmpty;
                }
#if !CRESCENDARR_AUDIT_BUILD
                // Selective Add-only: exactly the identity-qualified, positively approved files (Core.Identity) count as verified.
                if (o.SelectiveQualified != null) identity = o.SelectiveQualified.Contains(key) && track != null;
#endif
                // Explicit positive evidence (M29 review): at least one rejection and every one is the stock quality-only text.
                // Stock defines Approved as Rejections.Empty(), so an unapproved decision always has a rejection (native-tested).
                var onlyQualityRejections = decision.Rejections.Count > 0 &&
                    decision.Rejections.All(r => r.Reason != null && r.Reason.StartsWith(StockNotAnUpgrade, StringComparison.Ordinal));
                var lrc = File.Exists(Path.ChangeExtension(local.Path, ".lrc"));
                var stable = File.Exists(local.Path) && new FileInfo(local.Path).Length == local.Size && Disk.Sha(local.Path) == o.IncomingSha[key];
                incoming.Add(new IncomingFile(key, track == null ? ImmutableArray<string>.Empty : ImmutableArray.Create(track.ForeignRecordingId),
                    local.Quality == null ? null : Remember(local.Quality), identity, stable, decision.Approved || onlyQualityRejections, lrc));
                inventory.Append(key).Append('|').Append(o.IncomingSha[key]).Append('|').Append(local.Size).Append('\n');
            }

            var existing = ImmutableArray.CreateBuilder<ExistingFile>();
            var state = new StringBuilder();

            // M15's global ownership proof is still mandatory. Fetch ALL sharers of ALL album TrackFile IDs in one
            // host query, then group locally instead of querying the database once per track (up to 28+ round trips).
            // Never substitute GetFilesByAlbum here: it misses owners in other albums.
            var ownedTracks = o.AlbumTracks.Where(t => t.TrackFileId > 0).OrderBy(t => t.Id).ToList();
            var fileIds = ownedTracks.Select(t => t.TrackFileId).Distinct().ToList();
            var sharersByFile = (fileIds.Count == 0 ? new List<Track>() : _trackRepository.GetTracksByFileId(fileIds))
                .GroupBy(t => t.TrackFileId).ToDictionary(g => g.Key, g => g.OrderBy(t => t.Id).ToList());
            // Sharer order feeds the plan fingerprint (RecordingIds are hashed in order), and SQL gives no ORDER BY
            // guarantee for an IN query, so fix it by track ID: the order the per-file index lookup produced before.
            foreach (var track in ownedTracks)
            {
                o.TrackFiles.TryGetValue(track.TrackFileId, out var file);
                if (file == null)
                {
                    file = _mediaFiles.Get(track.TrackFileId);
                    if (file != null) o.OtherAlbumFiles[file.Id] = file;
                }

                // Includes every global sharer, even when the owner belongs to a different album.
                var sharers = sharersByFile.TryGetValue(track.TrackFileId, out var linked) ? linked : new List<Track>();
                var present = file != null && File.Exists(file.Path) && new FileInfo(file.Path).Length == file.Size &&
                    !Disk.HasLinkInChain(file.Path, o.Artist.Path);
                var lyricRows = o.AlbumLyrics.Where(l => l.TrackFileId == track.TrackFileId).ToList();
                existing.Add(new ExistingFile(track.TrackFileId, sharers.Select(s => s.ForeignRecordingId).ToImmutableArray(),
                    file?.Quality == null ? null : Remember(file.Quality),
                    sharers.Count == 1 && sharers[0].Id == track.Id && file?.AlbumId == o.Album.Id, present, lyricRows.Count > 0));
                state.Append(track.Id).Append('|').Append(track.TrackFileId).Append('|').Append(file?.Path).Append('|').Append(file?.Size)
                    .Append('|').Append(file == null ? string.Empty : StockQualityPolicy.Token(file.Quality))
                    .Append('|').Append(string.Join(",", lyricRows.Select(l => l.Id + ":" + l.RelativePath))).Append('\n');
            }

            // M24: the quality profile decides Upgrade vs Keep, so it is part of the album state an approval is bound to.
            state.Append("profile|").Append(ProfileToken(o.Artist.QualityProfile.Value)).Append('\n');
            var download = new DownloadSnapshot(o.Item.DownloadId, o.Album.Id, o.CandidateRelease.ForeignReleaseId,
                Disk.Sha(Encoding.UTF8.GetBytes(inventory.ToString())), incoming.ToImmutable());
            var album = new AlbumSnapshot(o.Album.Id, o.MonitoredRelease.ForeignReleaseId,
                Disk.Sha(Encoding.UTF8.GetBytes(state.ToString())), existing.ToImmutable());
            var quality = new StockQualityPolicy(o.Artist.QualityProfile.Value, tokens);
            var plan = new MergePlanner().Plan(download, album, quality);
            o.PlannedDownload = download;
            o.PlannedAlbum = album;
            o.PlannedQuality = quality;

            // Stock must agree with every write the planner wants; anything else blocks the whole plan.
            var disagreements = plan.Decisions.Where(d => d.Action is MergeAction.Upgrade or MergeAction.AddMissing && !o.ByCandidate[d.CandidateKey].Approved).ToList();
            if (disagreements.Count > 0 && plan.Disposition == PlanDisposition.Ready)
            {
                o.Blocked = "stock import decision rejected a planned write: " + string.Join(",", disagreements.Select(d => d.CandidateKey));
            }

            return plan;
        }

        /// <summary>Ranking-relevant profile state: ID, upgrade flag, cutoff and every item (with group members) in order.</summary>
        public static string ProfileToken(QualityProfile profile)
        {
            var text = new StringBuilder();
            text.Append(profile.Id).Append(';').Append(profile.UpgradeAllowed).Append(';').Append(profile.Cutoff).Append(';');
            foreach (var item in profile.Items)
            {
                text.Append('[').Append(item.Id).Append(':').Append(item.Quality?.Id).Append(':').Append(item.Allowed);
                foreach (var member in item.Items ?? new List<QualityProfileQualityItem>()) text.Append(',').Append(member.Quality?.Id).Append(':').Append(member.Allowed);
                text.Append(']');
            }

            return Disk.Sha(Encoding.UTF8.GetBytes(text.ToString()))[..16];
        }

        public string Describe(Observation o)
        {
            var text = new StringBuilder();
            text.Append($"download=\"{o.Item.DownloadId}\" disposition={(o.Blocked != null ? "Blocked" : o.Plan?.Disposition.ToString())} ");
            text.Append($"planId={o.Plan?.PlanId ?? "none"} blocked=\"{o.Blocked}\" album={o.Album?.Id} monitoredRelease={o.MonitoredRelease?.ForeignReleaseId} ");
            text.Append($"candidateRelease={o.CandidateRelease?.ForeignReleaseId} decisions=[");
            if (o.Plan != null)
            {
                text.Append(string.Join(";", o.Plan.Decisions.Select(d => DescribeDecision(o, d))));
            }
            else
            {
                text.Append(string.Join(";", o.Decisions.Select(d => $"{Path.GetFileName(d.Item.Path)}:stockApproved={d.Approved}:{string.Join("|", d.Rejections.Select(r => r.Reason))}")));
            }

            return text.Append(']').ToString();
        }

        private static string DescribeDecision(Observation o, CoreDecision d)
        {
            var stock = o.ByCandidate[d.CandidateKey];
            var track = stock.Item.Tracks?.Count == 1 ? stock.Item.Tracks[0] : null;
            return $"{d.CandidateKey}:track={track?.AbsoluteTrackNumber}:{d.Action}:{d.ReasonCode}:in={stock.Item.Quality?.Quality.Name}:" +
                $"existingFile={d.ExpectedExistingTrackFileId}:keepLyric={d.Lyrics.PreserveExistingLrc}:stockApproved={stock.Approved}" +
                (d.ReasonCode == ReasonCodes.UnverifiedIdentity ? ":identity=" + IdentityFacts.Summary(stock, o.Artist) +
                    (o.Corroboration.TryGetValue(d.CandidateKey, out var c) && !c.IsEmpty ? ":corroboration=" + string.Join("|", c) : string.Empty) : string.Empty) +
                (stock.Approved ? string.Empty : ":" + string.Join("|", stock.Rejections.Select(r => IdentityFacts.Scope(r.Reason) + "/" + r.Reason)));
        }

        /// <summary>
        /// Swapped-ID rule for one file against one catalog track, from the file's EMBEDDED tags (stock's own tag reader) and
        /// decoded length (AudioTag.Duration, read fresh here: never a cached parse, so no caller can skip it). An unreadable file cannot
        /// corroborate anything.
        /// </summary>
        public static ImmutableArray<string> Corroboration(string path, Track track, List<Track> releaseTracks)
        {
            AudioTag tag;
            try
            {
                tag = new AudioTag(path);
            }
            catch (Exception)
            {
                return ImmutableArray.Create("EMBEDDED_TAGS_UNREADABLE");
            }

            if (!tag.IsValid) return ImmutableArray.Create("EMBEDDED_TAGS_UNREADABLE");
            var onRelease = releaseTracks != null && releaseTracks.Any(t => t.Id == track.Id);
            var total = onRelease
                ? NzbDrone.Core.MediaFiles.TrackImport.Identification.DistanceCalculator.GetTotalTrackNumber(track, releaseTracks)
                : track.AbsoluteTrackNumber;
            var mediumPosition = onRelease
                ? releaseTracks.Where(t => t.MediumNumber == track.MediumNumber).OrderBy(t => t.AbsoluteTrackNumber).ThenBy(t => t.Id).ToList().FindIndex(t => t.Id == track.Id) + 1
                : 0;
            return IdentityCorroboration.Problems(
                new IdentityCorroboration.Embedded(tag.Title, (int)tag.Track, (int)tag.Disc, (int)Math.Round(tag.Duration.TotalMilliseconds)),
                new IdentityCorroboration.Matched(track.Title ?? string.Empty, track.AbsoluteTrackNumber, total, track.MediumNumber, track.Duration, mediumPosition));
        }

        private static bool Same(string a, string b) => Guid.TryParse(a, out var x) && Guid.TryParse(b, out var y) && x == y && x != Guid.Empty;
    }
}
