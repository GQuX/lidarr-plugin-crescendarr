// Plan (read-only), Import (the only writer) and Recover. Each runs inside ONE stock RequiresDiskAccess command.
// M18 (issue #48): ONE durable whole-operation journal (M13 format v3) covers album-wide lyric backups, every
// replacement, every missing-track addition, protected unselected tracks and the final album-wide lyric state.
// The M13 Reconciler decides every step, on the first run and after a restart; nothing is inferred from absence.
using System.Collections.Immutable;
using System.Text.Json;
using Crescendarr.Core.Domain;
using Crescendarr.Core.Inventory;
using Crescendarr.Core.Journal;
using NLog;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Extras.Files;
using NzbDrone.Core.Extras.Lyrics;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Music;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.RootFolders;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public sealed class CrescendarrPlanExecutor : IExecute<CrescendarrPlanCommand>
    {
        private readonly HostAdapter _adapter;
        private readonly IRootFolderService _rootFolders;
        private readonly IConfigService _config;
        private readonly Logger _logger;

        public CrescendarrPlanExecutor(HostAdapter adapter, IRootFolderService rootFolders, IConfigService config,
            NzbDrone.Core.Notifications.INotificationFactory notifications, IAppFolderInfo appFolder, Logger logger)
        {
#if ADDONLY_BUILD
            CrescendarrGuard.Configure(notifications, appFolder, rootFolders);
#endif
            _adapter = adapter;
            _rootFolders = rootFolders;
            _config = config;
            _logger = logger;
        }

        public void Execute(CrescendarrPlanCommand message)
        {
            var root = CrescendarrGuard.RequireRoot();
            CrescendarrGuard.RequireHostConfined(root, _rootFolders, _config);
            var plans = Disk.RequireConfined(root, Path.Combine(root, "crescendarr", "plans"), "plan folder");
            var items = _adapter.CompletedItems(root, out var notes);
            CrescendarrGuard.Emit(_logger, $"OBSERVED clientItems=[{string.Join(",", notes)}] completed={items.Count}");
            foreach (var (item, clientId, watch) in items)
            {
                var observation = _adapter.Observe(item, clientId, watch);
                var line = _adapter.Describe(observation);
                var stem = Disk.Sha(System.Text.Encoding.UTF8.GetBytes(item.DownloadId))[..16];
                Disk.WriteDurable(Path.Combine(plans, stem + ".txt"), line + "\n", replace: true);
                // Selective diagnostics (READ-ONLY in every writer build): identity-qualified vs executable. Only disposable builds
                // can import a selective proposal (DISPOSABLE_HOST_BUILD); here it is reported, never acted upon.
                Observation selective = null;
                try
                {
                    selective = _adapter.ObserveSelective(item, clientId, watch, null);
                    CrescendarrGuard.Emit(_logger, "SELECTIVE_PLAN " + _adapter.DescribeSelective(selective));
                }
                catch (Exception error)
                {
                    CrescendarrGuard.Emit(_logger, $"SELECTIVE_PLAN_FAILED download=\"{item.DownloadId}\" {error.GetType().Name}: {error.Message}");
                }

                // Identity diagnostics (facts only; no eligibility change). A failure here never affects planning.
                try
                {
                    var facts = IdentityFacts.Json(observation, newDownload => _adapter.DecideAgainst(observation.Folder, item, observation.Artist, observation.Album, observation.MonitoredRelease, newDownload), selective);
                    Disk.WriteDurable(Path.Combine(plans, stem + ".facts.json"), facts + "\n", replace: true);
                }
                catch (Exception error)
                {
                    CrescendarrGuard.Emit(_logger, $"IDENTITY_FACTS_FAILED download=\"{item.DownloadId}\" {error.GetType().Name}: {error.Message}");
                }
                CrescendarrGuard.Emit(_logger, "PLAN " + line);
            }
        }
    }

    /// <summary>State shared by the journal-driven loop for one operation.</summary>
    internal sealed partial class OperationContext
    {
        public string Root;
        public string OperationId;
        public string OperationRoot;
        public Artist Artist;
        public Album Album;
        public string ArtistMbid;
        public string Staging;
        public OperationManifest Manifest;
        public string LibraryIdentity;

        /// <summary>Guarded manual Add-only: persisted in operation.json ("mode") so that recovery keeps the restriction.</summary>
        public bool AddOnly;

        /// <summary>Selective Add-only (disposable hosts only): mode "add-only-selective"; decisions are re-derived the same way.</summary>
        public bool Selective;
        public string DownloadId;

        /// <summary>
        /// Add-only: the album's edition preference (AnyReleaseOk) as the edition preflight read it before the operation was
        /// published (operation.json "albumPreferences"); null for operations recorded by an earlier build. Never written to
        /// Lidarr: every native add re-reads it and stops for review if the owner changed it during the operation.
        /// </summary>
        public bool? AlbumAnyReleaseOk;

        /// <summary>Add-only: when the current native add's window opened (UTC); cleared once checked clean after the add.</summary>
        public DateTime? NativeWindowStart;
        public string StorageProblem;
        public List<string> Salvaged = new List<string>();
        public List<string> SalvageSkipped = new List<string>();
        public NextAction Proposal;
        public Func<bool> LoadStagedDecisions;
        public Dictionary<int, ImportDecision<LocalTrack>> StagedDecisionByTrack = new Dictionary<int, ImportDecision<LocalTrack>>();
    }

    public sealed partial class CrescendarrImportExecutor : IExecute<CrescendarrImportCommand>, IExecute<CrescendarrRecoverCommand>,
        IExecute<CrescendarrOperatorStatusCommand>, IExecute<CrescendarrProposeCommand>, IExecute<CrescendarrApproveCommand>, IExecute<CrescendarrReinitializeJournalCommand>
    {
        private const string Completed = "Completed";
        private const string RequiresReview = "RequiresReview";
        private const string OperatorApprovalRequired = "OperatorApprovalRequired";
        private const string Abandoned = "Abandoned";
        // W1: the journal store became Lost or Unreadable during a run. Nothing more is written; everything stays blocked.
        private const string JournalUnavailable = "JournalUnavailable";
        private const string Refused = "Refused";

        /// <summary>M23: transient, NOT terminal: the library storage was unreachable, unmounted or changed. Nothing was concluded.</summary>
        private const string StorageUnavailable = "StorageUnavailable";

        private readonly HostAdapter _adapter;
        private readonly IRootFolderService _rootFolders;
        private readonly IConfigService _config;
        private readonly IImportApprovedTracks _importer;
        private readonly IBuildFileNames _fileNames;
        private readonly IArtistService _artists;
        private readonly IAlbumService _albums;
        private readonly IReleaseService _releases;
        private readonly ITrackService _tracks;
        private readonly ITrackRepository _trackRepository;
        private readonly IAlbumRepository _albumRepository;
        private readonly IMediaFileService _mediaFiles;
        private readonly IExtraFileService<LyricFile> _lyrics;
        private readonly NzbDrone.Core.Notifications.INotificationFactory _notifications;
        private readonly IAppFolderInfo _appFolder;
        private readonly NzbDrone.Core.History.IHistoryService _history;
        private readonly IManageCommandQueue _commandQueue;
        private readonly Logger _logger;

        public CrescendarrImportExecutor(HostAdapter adapter, IRootFolderService rootFolders, IConfigService config, IImportApprovedTracks importer,
            IBuildFileNames fileNames, IArtistService artists, IAlbumService albums, IReleaseService releases, ITrackService tracks,
            ITrackRepository trackRepository, IAlbumRepository albumRepository, IMediaFileService mediaFiles, IExtraFileService<LyricFile> lyrics,
            NzbDrone.Core.Notifications.INotificationFactory notifications, IAppFolderInfo appFolder, NzbDrone.Core.History.IHistoryService history,
            IManageCommandQueue commandQueue, Logger logger)
        {
#if ADDONLY_BUILD
            CrescendarrGuard.Configure(notifications, appFolder, rootFolders);
#endif
            _commandQueue = commandQueue;
            _history = history;
            _appFolder = appFolder;
            _notifications = notifications;
            _adapter = adapter;
            _rootFolders = rootFolders;
            _config = config;
            _importer = importer;
            _fileNames = fileNames;
            _artists = artists;
            _albums = albums;
            _releases = releases;
            _tracks = tracks;
            _trackRepository = trackRepository;
            _albumRepository = albumRepository;
            _mediaFiles = mediaFiles;
            _lyrics = lyrics;
            _logger = logger;
        }

        // ------------------------------------------------------------------ import

        public void Execute(CrescendarrImportCommand message)
        {
            // Ownership: the writer reservation is taken BEFORE any state is read for a mutation decision.
            // Taken FIRST: it lives on local AppData and cannot block, unlike RequireRoot's storage checks (#72 matrix).
            _reachedOperation = false;
            _ownOperationExists = false;
            using var reservation = Reserve(null, "import", out var unreserved);
            if (reservation == null)
            {
                CrescendarrGuard.Emit(_logger, $"IMPORT_REFUSED download=\"{message.DownloadId}\" reason=\"{unreserved}\" mutations=0");
                RecordApprovalOutcome(message, Refused, unreserved);
                return;
            }

#if ADDONLY_BUILD
            // Command admission: an approved import starts only if its approval still stands in the FRESH settings (Crescendarr
            // and Add-only enabled, the approval field still holding the approving code). Settings only: no storage probe here.
            if (StorageGate.Latched == null && CrescendarrGuard.TryRoot(out var admissionRoot, out _))
                Faults.Point(_logger, admissionRoot, "before-import-admission");   // disposable hosts only
            var fresh = CrescendarrGuard.ReleaseSettings;
            if (ApprovalOutcomes.AdmissionProblem(fresh != null, fresh != null && fresh.Mode != (int)CrescendarrMode.Disabled, fresh?.EnableAddOnly == true,
                    fresh?.ApproveCode, message.ApprovalCode) is { } revoked)
            {
                CrescendarrGuard.Emit(_logger, $"IMPORT_REFUSED download=\"{message.DownloadId}\" reason=\"{revoked}\" mutations=0");
                RecordApprovalOutcome(message, Refused, revoked);
                return;
            }
#endif

#if SELECTIVE_IMPORT
            var selective = message.Selective;
#else
            const bool selective = false;
#endif
            string outcome;
            _lastRefusal = null;
            try
            {
#if ADDONLY_BUILD
                outcome = RunImport(message.DownloadId, message.PlanId, addOnly: true, selective);
#else
                outcome = RunImport(message.DownloadId, message.PlanId, message.AddOnly || selective, selective);
#endif
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                RecordApprovalOutcome(message, null, error.Message);
                throw;
            }

            RecordApprovalOutcome(message, outcome, outcome == Refused ? _lastRefusal : outcome);
            if (outcome != Completed && outcome != Refused) throw new CommandFailedException($"Crescendarr import ended {outcome}.");
        }

        private string _lastRefusal;

        /// <summary>Set by RunImport immediately before this command may write its operation folder (album-lyric backups onward).</summary>
        private bool _reachedOperation;

        /// <summary>Set by RunImport when it refuses because an operation for the SAME plan already exists.</summary>
        private bool _ownOperationExists;

        /// <summary>
        /// The approval lifecycle's end: what the import an approval queued actually did, recorded durably (approval-outcomes.json)
        /// and shown in System &gt; Status. Classified from this command's own progress (ApprovalOutcomes.Classify), never from a
        /// storage probe: an unavailable or latched store can never be read as "nothing was changed".
        /// </summary>
        private void RecordApprovalOutcome(CrescendarrImportCommand message, string outcome, string reason)
        {
            if (string.IsNullOrEmpty(message.ApprovalCode)) return;
            var kind = ApprovalOutcomes.Classify(outcome, _reachedOperation, _ownOperationExists);
            var record = new ApprovalOutcome(message.ApprovalCode, message.PlanId, kind, reason ?? string.Empty, DateTime.UtcNow);
            try
            {
                AppendApprovalOutcome(_appFolder.AppDataFolder, record);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                CrescendarrGuard.Emit(_logger, $"APPROVAL_OUTCOME_UNRECORDED code={message.ApprovalCode} {error.GetType().Name}: {error.Message}");
            }

            CrescendarrGuard.Emit(_logger, $"APPROVAL_OUTCOME code={message.ApprovalCode} plan={message.PlanId} outcome={kind} reason=\"{record.Reason}\"");
        }

        /// <summary>
        /// The ONE import path (manual command and M20 automatic cycle): re-observes, requires the exact approved plan ID,
        /// and returns Completed, Refused, RequiresReview or OperatorApprovalRequired. Must run inside a disk-access command.
        /// </summary>
        private string RunImport(string downloadId, string planId, bool addOnly = false, bool selective = false)
        {
#if ADDONLY_BUILD
            addOnly = true;
#endif
            // #72 latch: never start an operation while an earlier storage probe is still blocked in the kernel.
            if (StorageGate.Latched is { } latched)
            {
                CrescendarrGuard.Emit(_logger, $"IMPORT_REFUSED download=\"{downloadId}\" reason=\"{latched}\" mutations=0");
                return Refused;
            }

            var root = CrescendarrGuard.RequireRoot();
            CrescendarrGuard.RequireHostConfined(root, _rootFolders, _config);
            // W1 review C: one journal admission for every mutation path.
            if (AdmissionProblem(root) is { } inadmissible)
            {
                CrescendarrGuard.Emit(_logger, $"IMPORT_REFUSED download=\"{downloadId}\" reason=\"{inadmissible}\" mutations=0");
                return Refused;
            }
            var match = _adapter.CompletedItems(root, out _).Where(i => i.Item.DownloadId == downloadId).ToList();
            if (match.Count != 1) throw new CommandFailedException("Approved download is not exactly one completed client item.");
            var (item, clientId, watch) = match[0];

#if SELECTIVE_IMPORT
            var observed = selective ? _adapter.ObserveSelective(item, clientId, watch, null) : _adapter.Observe(item, clientId, watch);
#else
            var observed = _adapter.Observe(item, clientId, watch);
#endif
            if (observed.Blocked != null || observed.Plan == null)
            {
                return Refuse(downloadId, "blocked: " + observed.Blocked, observed);
            }

            var plan = observed.Plan;
            if (plan.PlanId != planId)
            {
                return Refuse(downloadId, $"plan no longer current (fresh plan {plan.PlanId} disposition={plan.Disposition})", observed);
            }

            if (plan.Disposition != PlanDisposition.Ready)
            {
                return Refuse(downloadId, "plan disposition " + plan.Disposition, observed);
            }

            var operationId = OperationId(plan.PlanId);
            var opRoot = Path.Combine(root, "crescendarr", "ops", operationId);
            var staging = Path.Combine(root, "crescendarr", "staging", operationId);

            // M18 P1: an album with an unfinished (RequiresReview or operator-blocked) operation is never auto-resumed
            // and never gets a second, overlapping operation.
            var blocking = UnfinishedOperations(root, _appFolder.AppDataFolder, observed.Album.Id);
            if (blocking.Count > 0)
            {
                _ownOperationExists = blocking.Contains(operationId);
                return Refuse(downloadId, $"album has an unfinished operation [{string.Join(",", blocking)}]; it is not auto-resumed and blocks new imports until an operator resolves it", observed);
            }

            // Ownership: at most ONE writer operation globally. An unresolved operation for ANY album (active, awaiting
            // approval, storage unavailable or under review) blocks every new operation until it is completed or resolved.
            var unresolved = UnresolvedOperations(root);
            if (unresolved.Count > 0)
            {
                return Refuse(downloadId, $"an earlier writer operation is unresolved [{string.Join(",", unresolved)}]; at most one writer operation exists at a time: recover or resolve it first", observed);
            }

            // Guarded manual Add-only: checked on the observed plan BEFORE any staging copy, so a refusal leaves nothing.
            if (addOnly && AddOnlyProblem(observed) is { } addOnlyProblem)
            {
                return Refuse(downloadId, "Add-only: " + addOnlyProblem, observed);
            }

            // A stock metadata refresh of this artist or album that is running now could change the monitored release while the
            // operation runs: refuse before anything is staged (the plan is offered again once it has ended).
            if (addOnly && ConcurrentRefreshProblem(observed.Artist.Id, observed.Album.Id, DateTime.UtcNow) is { } refreshing)
            {
                return Refuse(downloadId, "Add-only: " + refreshing + "; retry after it has ended", observed);
            }

            if (Disk.Occupied(opRoot))
            {
                _ownOperationExists = true;
                return Refuse(downloadId, "operation already exists; only the recovery command may continue it", observed);
            }

            // Staging copies (or a claim) left by an earlier attempt that failed BEFORE any operation existed: released only when
            // their ownership and state are proven (StagingOwnership); otherwise kept, and this import is refused.
            if (Disk.Occupied(staging) || Disk.Occupied(StagingOwnership.ClaimPath(staging)))
            {
                var (released, detail) = ReleaseStaging(root, opRoot, staging, operationId, "earlier-attempt");
                if (released != StagingOwnership.ReleaseOutcome.Released)
                    return Refuse(downloadId, $"staging copies from an earlier attempt were kept ({detail}); an operator must review them", observed);
            }

            // M18 P1: canonical confinement and link checks (dangling links included) for EVERY path, before any write.
            var unsafePath = PathSafety(root, observed, opRoot, staging);
            if (unsafePath != null)
            {
                return Refuse(downloadId, "path safety: " + unsafePath, observed);
            }

            // W1: initialize or reopen this root's journal store BEFORE its first operation folder can exist, and only
            // AFTER every refusal above: a refused import writes nothing (not even the journal identity), and the
            // journal folders are written only once path safety has proven they are not links leaving the root.
            if (!JournalRoot.MarkInUse(root, _appFolder.AppDataFolder))
                return Refuse(downloadId, "the journal store could not be initialized or reopened; no operation is started", observed);

            // Ownership of the staging copies is recorded BEFORE the first copy, so copies stranded by a failure (or a crash)
            // before the operation exists can later be released without guessing.
            StagingOwnership.Write(root, staging, new StagingOwnership.Claim(StagingOwnership.Schema, operationId, plan.PlanId, item.DownloadId,
                new Dictionary<string, string>(observed.IncomingSha, StringComparer.Ordinal)));
            try
            {
                // 1. Operation-owned staged copies of every candidate (the completed download itself is never touched).
                foreach (var (key, sha) in observed.IncomingSha)
                {
                    Disk.CopyVerified(observed.ByCandidate[key].Item.Path, Path.Combine(staging, key), sha);
                }

                Faults.Point(_logger, root, "after-staging-copies");   // disposable hosts only: a failure or crash before any operation exists

                // 2. Identical stock decisions on identical bytes, now pointing at the staged copies.
#if SELECTIVE_IMPORT
                var staged = selective ? _adapter.ObserveSelective(item, clientId, watch, staging, observed.Album) : _adapter.Observe(item, clientId, watch, staging);
#else
                var staged = _adapter.Observe(item, clientId, watch, staging);
#endif
                if (staged.Blocked != null || staged.Plan?.PlanId != plan.PlanId)
                    throw new CommandFailedException($"Staged copies did not reproduce the approved plan ({staged.Blocked}).");

                var selected = staged.Plan.Decisions.Where(d => addOnly ? d.Action == MergeAction.AddMissing : d.Action is MergeAction.Upgrade or MergeAction.AddMissing).ToList();
                if (addOnly)
                {
                    var skipped = staged.Plan.Decisions.Where(d => d.Action == MergeAction.Upgrade).Select(d => d.CandidateKey).ToList();
                    CrescendarrGuard.Emit(_logger, $"ADD_ONLY selected=[{string.Join(",", selected.Select(d => d.CandidateKey))}] upgradesSkipped=[{string.Join(",", skipped)}] replaced=0 recycled=0");
                }
                var selectedStock = selected.Select(d => staged.ByCandidate[d.CandidateKey]).ToList();

                // 3. Read-only stock edition gate (M14 preflight) over the exact decisions to be imported. Add-only preserves the
                // album's CURRENT monitored release whatever its AnyReleaseOk preference (see CrescendarrEditionPolicy); every
                // other writer path still requires the album to be locked to its edition.
                var preflight = new NzbDrone.Core.MediaFiles.TrackImport.CrescendarrEditionPreflight(_albumRepository, _releases, _trackRepository, _config)
                    .Check(staged.Album.Id, staged.Album.ForeignAlbumId, staged.MonitoredRelease.ForeignReleaseId, selectedStock, EditionPolicy(addOnly));
                if (!preflight.EditionMatches) throw new CommandFailedException("Edition preflight refused: " + preflight.Reason);

                var context = new OperationContext
                {
                    Root = root, OperationId = operationId, OperationRoot = opRoot, Artist = staged.Artist, Album = staged.Album,
                    ArtistMbid = staged.Artist.Metadata.Value.ForeignArtistId, Staging = staging, LibraryIdentity = Disk.MountIdentity(staged.Artist.Path),
                    AddOnly = addOnly, Selective = selective, DownloadId = item.DownloadId, AlbumAnyReleaseOk = preflight.AlbumAnyReleaseOk
                };
                var artistRoot = staged.Artist.Path.TrimEnd('/');
                var upgrades = new List<TrackBinding>();
                var additions = new List<AdditionBinding>();
                foreach (var decision in selected)
                {
                    var stock = staged.ByCandidate[decision.CandidateKey];
                    var track = stock.Item.Tracks.Single();
                    var destination = Destination(stock, staged.Artist, staged.Album);
                    context.StagedDecisionByTrack[track.Id] = stock;
                    if (decision.Action == MergeAction.AddMissing)
                    {
                        additions.Add(new AdditionBinding(track.Id, track.ForeignRecordingId, destination, stock.Item.Path, Content(stock.Item.Path)));
                        continue;
                    }

                    var original = staged.TrackFiles[track.TrackFileId];
                    var lyricRows = staged.AlbumLyrics.Where(l => l.TrackFileId == original.Id).ToList();
                    if (lyricRows.Count > 1) throw new CommandFailedException("More than one lyric row is linked to an upgraded track file.");
                    LyricBinding lyric = null;
                    if (lyricRows.Count == 1)
                    {
                        var lyricPath = Path.Combine(artistRoot, lyricRows[0].RelativePath);
                        lyric = new LyricBinding(lyricRows[0].Id, lyricRows[0].RelativePath, lyricPath, Content(lyricPath),
                            Path.Combine(opRoot, "track-lyrics", track.Id + ".lrc"));
                    }

                    upgrades.Add(new TrackBinding(track.Id, track.ForeignRecordingId, original.Id, original.Path, destination, stock.Item.Path,
                        Content(original.Path), Content(stock.Item.Path), Path.Combine(opRoot, "audio", track.Id + Path.GetExtension(original.Path)), lyric));
                }

                // Every other owned album track is PROTECTED: its bytes and its link to a row at its path must survive.
                var upgraded = upgrades.Select(u => u.TrackId).ToHashSet();
                var kept = new List<KeptTrackBinding>();
                foreach (var track in staged.AlbumTracks.Where(t => t.TrackFileId > 0 && !upgraded.Contains(t.Id)).OrderBy(t => t.Id))
                {
                    if (!staged.TrackFiles.TryGetValue(track.TrackFileId, out var file)) throw new CommandFailedException($"Kept track {track.Id} has no readable track-file row.");
                    kept.Add(new KeptTrackBinding(track.Id, track.ForeignRecordingId, file.Id, file.Path, Content(file.Path)));
                }

                // M32: the exact audio payload identity of every staged incoming addition. When stock will rewrite the tags of a new
                // file, an addition without one could not be proven afterwards: refused here, before any change.
                var payloads = additions.Select(a => (Binding: a, Payload: MeasureIncoming(a))).ToList();
                if (TagWritingProblem(_config, payloads.Select(x => (Path.GetFileName(x.Binding.IncomingPath), x.Payload))) is { } unverifiable)
                    throw new CommandFailedException("Add-only refused before any change: " + unverifiable);

                _reachedOperation = true;   // from here on this command may write its operation folder (approval outcome: OperationCreated)

                // 4. Album-wide lyric backups BEFORE any destructive step, including unselected (superior) tracks.
                var albumLyrics = new List<AlbumLyricBinding>();
                var albumLyricEvidence = new List<object>();
                foreach (var row in staged.AlbumLyrics.OrderBy(l => l.Id))
                {
                    var path = Path.Combine(artistRoot, row.RelativePath);
                    var owner = staged.AlbumTracks.FirstOrDefault(t => t.TrackFileId == (row.TrackFileId ?? 0) && t.TrackFileId > 0);
                    if (owner == null) throw new CommandFailedException($"Album lyric {row.RelativePath} is not linked to a monitored-release track.");
                    var sha = Disk.Sha(path);
                    var backup = Path.Combine(opRoot, "album-lyrics", row.Id + ".lrc");
                    Disk.CopyVerified(path, backup, sha);
                    albumLyrics.Add(new AlbumLyricBinding(row.Id, owner.Id, row.RelativePath, path, new ContentId(sha, new FileInfo(path).Length), backup));
                    albumLyricEvidence.Add(new { row.Id, row.TrackFileId, trackId = owner.Id, row.RelativePath, sha, backup });
                }

                Disk.WriteDurable(Path.Combine(opRoot, "album-lyrics.json"), JsonSerializer.Serialize(albumLyricEvidence), replace: false);
                // M32: write-ahead evidence for verifying the added files after stock's tag writer (before the journal exists).
                AdditionEvidenceRecord.Write(opRoot, operationId, payloads);
                Disk.WriteDurable(Path.Combine(opRoot, "operation.json"), JsonSerializer.Serialize(new
                {
                    operationId, planId = plan.PlanId, downloadId = item.DownloadId, clientId, staging, downloadFolder = observed.Folder,
                    mode = selective ? "add-only-selective" : addOnly ? "add-only" : "full",
                    candidates = observed.IncomingSha,
                    sourceDigest = ContentDigest(observed.SourceSha),   // the registry's source identity (complete download inventory)
                    artistId = staged.Artist.Id, albumId = staged.Album.Id, artistMbid = staged.Artist.Metadata.Value.ForeignArtistId,
                    storage = new { library = Disk.MountIdentity(artistRoot), operations = Disk.MountIdentity(opRoot) },
                    // Evidence of the owner's edition preference at publication; Crescendarr never writes it (checked before every add).
                    albumPreferences = new { anyReleaseOk = preflight.AlbumAnyReleaseOk, monitoredReleaseId = staged.MonitoredRelease.Id,
                        monitoredReleaseMbid = staged.MonitoredRelease.ForeignReleaseId, editionPolicy = preflight.Policy.ToString() },
                    additions = additions.Select(a => new { a.TrackId, a.DestinationPath }).ToList(),
                    kept = kept.Select(k => new { k.TrackId, k.TrackFileId, k.Path }).ToList()
                }), replace: false);

                // 5. ONE write-ahead journal for the whole operation, published before any destructive step.
                var binding = new OperationBinding(operationId,
                    InventoryText.IsValidDownloadId(item.DownloadId) ? new DownloadBinding(clientId, item.DownloadId, null) : null,
                    staged.Album.Id, staged.Album.ForeignAlbumId, staged.MonitoredRelease.Id, staged.MonitoredRelease.ForeignReleaseId,
                    PathStyle.Posix, Path.GetFullPath(_rootFolders.GetBestRootFolder(staged.Artist.Path).Path).TrimEnd('/'), staging, opRoot,
                    upgrades.ToImmutableArray(), artistRoot)
                {
                    Additions = additions.ToImmutableArray(),
                    Kept = kept.ToImmutableArray(),
                    AlbumLyrics = albumLyrics.ToImmutableArray(),
                };
                var manifest = JournalEngine.Begin(binding);
                Save(opRoot, manifest);
                // W1: index the published operation in the journal marker BEFORE the first destructive step, so that a later
                // loss of this operation folder alone is detected (Lost) instead of silently forgetting the album.
                if (!JournalRoot.RecordOperation(root, _appFolder.AppDataFolder, operationId))
                    throw new CommandFailedException("The operation could not be recorded in the journal index; no destructive step was taken (recovery will review it).");
                StagingOwnership.Retire(root, staging);   // the published operation's journal owns the staging copies from here on
                context.Manifest = manifest;
                CrescendarrGuard.Emit(_logger, $"OPERATION_PUBLISHED op={operationId} upgrades={upgrades.Count} additions={additions.Count} kept={kept.Count} albumLyricBackups={albumLyrics.Count}");

                string outcome;
                try
                {
                    outcome = RunJournal(context);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    outcome = FailClosed(context, error);
                }

                Finish(context, outcome);
                return OperationState(opRoot);
            }
            catch (Exception error) when (error is not OutOfMemoryException && !Disk.Occupied(opRoot))
            {
                // Failed before any operation folder existed: nothing was journaled and nothing in the library or the download
                // was touched. Release exactly the proven staging copies (or keep them, with the reason), then fail as before.
                ReleaseStaging(root, opRoot, staging, operationId, "failed-before-operation");
                throw;
            }
        }

        /// <summary>Journal-aware release of staging copies that no operation owns (see StagingOwnership); always logged.</summary>
        private (StagingOwnership.ReleaseOutcome Outcome, string Detail) ReleaseStaging(string root, string opRoot, string staging, string operationId, string why)
        {
            var store = JournalRoot.Read(root, _appFolder.AppDataFolder);
            var listed = store.Blocks ? null : store.Operations.Select(Path.GetFileName).ToList();
            var (outcome, detail) = StagingOwnership.Release(root, opRoot, staging, operationId, listed);
            CrescendarrGuard.Emit(_logger, (outcome == StagingOwnership.ReleaseOutcome.Refused ? "STAGING_KEPT" : "STAGING_RELEASED") +
                $" op={operationId} when={why} outcome={outcome} detail=\"{detail}\"");
            return (outcome, detail);
        }

        // ------------------------------------------------------------------ recovery after restart

        public void Execute(CrescendarrRecoverCommand message)
        {
            using var reservation = Reserve(null, "recover", out var unreserved);
            if (reservation == null)
            {
                CrescendarrGuard.Emit(_logger, "RECOVERY_REFUSED " + unreserved);
                throw new CommandFailedException("Crescendarr recovery refused: " + unreserved);
            }

            if (StorageGate.Latched is { } latched)
            {
                CrescendarrGuard.Emit(_logger, "RECOVERY_REFUSED " + latched);
                throw new CommandFailedException("Crescendarr recovery refused: " + latched);
            }

            var root = CrescendarrGuard.RequireRoot();
            CrescendarrGuard.RequireHostConfined(root, _rootFolders, _config);
            var ops = Path.Combine(root, "crescendarr", "ops");
            // W1: "nothing to recover" only when the journal store was never used; a lost or unreadable one is refused.
            var store = JournalRoot.Read(root, _appFolder.AppDataFolder);
            if (store.Blocks)
            {
                CrescendarrGuard.Emit(_logger, $"RECOVERY_REFUSED journal store {store.Status}: {store.Why}");
                throw new CommandFailedException("Crescendarr recovery refused: journal store " + store.Status + ": " + store.Why);
            }

            if (store.Status == JournalRootStatus.NeverUsed)
            {
                CrescendarrGuard.Emit(_logger, "RECOVERY_NONE no operations (journal store never used)");
                return;
            }

            Disk.RequireConfined(root, ops, "operation folder");
            var failures = new List<string>();
            foreach (var opRoot in store.Operations)
            {
                // W1 review B: a terminal outcome is honoured only when it validates; an invalid one is never resumed either.
                switch (OperationRecords.Outcome(opRoot, out var terminal, out var outcomeWhy))
                {
                    case RecordState.Valid:
                        // Sticky: a finished, abandoned or RequiresReview operation is never resumed automatically.
                        CrescendarrGuard.Emit(_logger, $"RECOVERY_SKIP op={Path.GetFileName(opRoot)} outcome={terminal}");
                        continue;
                    case RecordState.Invalid:
                        CrescendarrGuard.Emit(_logger, $"RECOVERY_REFUSED op={Path.GetFileName(opRoot)} invalid outcome record: {outcomeWhy}");
                        failures.Add($"{Path.GetFileName(opRoot)}=InvalidOutcomeRecord");
                        continue;
                }

                if (Disk.Probe(Path.Combine(opRoot, "journal.json")) == Disk.PathState.Absent && !store.Indexed.Contains(Path.GetFileName(opRoot)))
                {
                    // Never published: no destructive step was ever taken for it (the index follows publication).
                    CrescendarrGuard.Emit(_logger, $"RECOVERY_SKIP op={Path.GetFileName(opRoot)} unpublished");
                    continue;
                }

                var context = new OperationContext { Root = root, OperationId = Path.GetFileName(opRoot), OperationRoot = opRoot };
                string outcome;
                try
                {
                    outcome = RecoverOne(context);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    outcome = FailClosed(context, error);
                }

                if (!Finish(context, outcome) && outcome != Abandoned) failures.Add($"{context.OperationId}={outcome}");
            }

            if (failures.Count > 0) throw new CommandFailedException("Crescendarr recovery did not complete: " + string.Join(", ", failures));
        }

        private string RecoverOne(OperationContext context)
        {
            var prepared = PrepareContext(context);
            if (prepared != null) return prepared;
            CrescendarrGuard.Emit(_logger, $"RECOVERY_START op={context.OperationId} status={context.Manifest.Status} generation={context.Manifest.Generation}");
            return RunJournal(context);
        }

        /// <summary>Loads the journal and operation record into the context. Returns an outcome when it cannot.</summary>
        private string PrepareContext(OperationContext context)
        {
            var opRoot = context.OperationRoot;
            var journalPath = Path.Combine(opRoot, "journal.json");
            var operationPath = Path.Combine(opRoot, "operation.json");
            if (!File.Exists(journalPath))
            {
                // The journal is published before any destructive step: without it nothing destructive happened.
                CrescendarrGuard.Emit(_logger, $"RECOVERY_ABANDON op={context.OperationId} journal never published; nothing destructive ran");
                return Abandoned;
            }

            var load = JournalCodec.Decode(File.ReadAllText(journalPath), context.OperationId);
            if (!load.Succeeded) return RequiresReviewWithoutJournal(context, "journal unreadable: " + load.Error);
            context.Manifest = load.Manifest;
            if (!File.Exists(operationPath)) return RequiresReviewWithoutJournal(context, "operation record missing");
            var operation = JsonDocument.Parse(File.ReadAllText(operationPath)).RootElement;
            context.Staging = operation.GetProperty("staging").GetString();
            context.Album = _albums.GetAlbum(operation.GetProperty("albumId").GetInt32());
            context.Artist = _artists.GetArtist(operation.GetProperty("artistId").GetInt32());
            context.ArtistMbid = operation.GetProperty("artistMbid").GetString();
            // Add-only survives restarts: the restriction is read from the operation record, never from a command parameter.
            var storedMode = operation.TryGetProperty("mode", out var mode) && mode.ValueKind == JsonValueKind.String ? mode.GetString() : null;
            context.AddOnly = storedMode is "add-only" or "add-only-selective";
            context.Selective = storedMode == "add-only-selective";
#if SELECTIVE_IMPORT
            var knownModes = new[] { "add-only", "full", "add-only-selective" };
#else
            var knownModes = new[] { "add-only", "full" };   // a selective operation is recoverable only by a disposable build
#endif
            if (operation.TryGetProperty("mode", out _) && !knownModes.Contains(storedMode))
                return RequiresReviewWithoutJournal(context, "operation record has an unknown mode");
            context.DownloadId = operation.TryGetProperty("downloadId", out var dl) && dl.ValueKind == JsonValueKind.String ? dl.GetString() : null;
            if (operation.TryGetProperty("albumPreferences", out var preferences) && preferences.ValueKind == JsonValueKind.Object)
            {
                if (!preferences.TryGetProperty("anyReleaseOk", out var anyRelease) || anyRelease.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return RequiresReviewWithoutJournal(context, "operation record has an unreadable album preference");
                context.AlbumAnyReleaseOk = anyRelease.GetBoolean();
            }
#if ADDONLY_BUILD
            if (!context.AddOnly) return RequiresReviewWithoutJournal(context, "this Add-only build recovers only Add-only operations (the stored mode is not add-only)");
            if (!context.Manifest.Binding.Tracks.IsDefaultOrEmpty) return RequiresReviewWithoutJournal(context, "the journal holds upgrade bindings: not recoverable by the Add-only build");
#endif
            if (operation.TryGetProperty("storage", out var storage) && storage.TryGetProperty("library", out var library) && library.ValueKind == JsonValueKind.String)
                context.LibraryIdentity = library.GetString();
            var downloadFolder = operation.GetProperty("downloadFolder").GetString();
            var candidates = operation.GetProperty("candidates").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
            context.DownloadFolder = downloadFolder;
            context.Candidates = candidates;
            context.LoadStagedDecisions = () => RefillAndDecide(context, downloadFolder, candidates);
            return null;
        }

        /// <summary>A value the reconciler guarantees for this action. Throws the same exception <c>Nullable.Value</c> did,
        /// naming the broken invariant instead of a bare "Nullable object must have a value".</summary>
        private static T Required<T>(T? value, string what) where T : struct =>
            value ?? throw new InvalidOperationException("invariant broken: missing " + what);

        private string RequiresReviewWithoutJournal(OperationContext context, string why)
        {
            context.Proposal = null;
            CrescendarrGuard.Emit(_logger, $"RECOVERY_REVIEW op={context.OperationId} {why}");
            return RequiresReview + ":" + why;
        }

        /// <summary>
        /// Recovery: refill consumed staged copies from the STILL-INTACT completed download (hash-verified against the
        /// operation record), then recompute stock NEW-download decisions on the complete album. Never from stored
        /// command bodies, never NewDownload=false. Called lazily, only for a not-yet-declared native step.
        /// </summary>
        private bool RefillAndDecide(OperationContext context, string downloadFolder, Dictionary<string, string?> candidates)
        {
            Disk.RequireConfined(context.Root, context.Staging, "staging folder");
#if SELECTIVE_IMPORT
            // Selective: only the additions whose tracks are STILL missing are re-staged and re-decided. An already imported
            // addition is a library file now; a re-staged copy of it would compete with that file (stock then approves nothing).
            if (context.Selective)
            {
                var pending = context.Manifest.Binding.Additions.Where(a => _tracks.GetTrack(a.TrackId).TrackFileId == 0)
                    .Select(a => Path.GetFileName(a.IncomingPath)).ToHashSet(StringComparer.Ordinal);
                candidates = candidates.Where(c => pending.Contains(c.Key)).ToDictionary(c => c.Key, c => c.Value);
            }
#endif
            foreach (var (key, sha) in candidates)
            {
                var staged = Path.Combine(context.Staging, key);
                if (File.Exists(staged)) continue;
                var source = Path.Combine(downloadFolder, key);
                // A missing digest already failed this comparison; it is now explicit.
                if (sha == null || !Disk.IsRegularFile(context.Root, source) || Disk.Sha(source) != sha)
                {
                    CrescendarrGuard.Emit(_logger, $"RECOVERY_REVIEW completed download changed or vanished: {key}");
                    return false;
                }

                Disk.CopyVerified(source, staged, sha);
            }

            context.StagedDecisionByTrack.Clear();
#if SELECTIVE_IMPORT
            // Selective: the SAME decision mode as approval (new-download, forced onto the monitored release, existing files
            // included, exactly the staged qualified files); existing-file decisions are never import candidates.
            List<ImportDecision<LocalTrack>> decisions;
            if (context.Selective)
            {
                // The SAME executability rule as approval (stock approval, or the typed partial-set exception), for exactly the
                // pending staged files, each bound to its journaled target track.
                var targets = context.Manifest.Binding.Additions.ToDictionary(a => Path.GetFileName(a.IncomingPath), a => (int?)a.TrackId, StringComparer.Ordinal);
                var view = _adapter.ObservationFor(context.Album, context.Staging);
                decisions = view.Blocked == null
                    ? _adapter.ExecutableDecisions(view, context.Staging, candidates.Keys.ToHashSet(StringComparer.Ordinal), null, targets, out var why, out _) ?? new List<ImportDecision<LocalTrack>>()
                    : new List<ImportDecision<LocalTrack>>();
                if (decisions.Count == 0) CrescendarrGuard.Emit(_logger, "RECOVERY_REVIEW selective staged set is no longer executable: " + (view.Blocked ?? "see the executability rule"));
            }
            else
            {
                decisions = _adapter.Decide(context.Staging, null);
            }
            foreach (var decision in decisions)
#else
            foreach (var decision in _adapter.Decide(context.Staging, null))
#endif
            {
                if (decision.Item.Tracks?.Count == 1) context.StagedDecisionByTrack[decision.Item.Tracks[0].Id] = decision;
            }

            CrescendarrGuard.Emit(_logger, $"RECOVERY_DECISIONS staged={context.StagedDecisionByTrack.Count} approved={context.StagedDecisionByTrack.Values.Count(d => d.Approved)}");
            return true;
        }

        /// <summary>Only a stock NEW-download decision on an operation-owned staged copy may reach the native importer.</summary>
        private static bool SafeDecision(OperationContext context, ImportDecision<LocalTrack> decision, string boundIncoming, ContentId incoming) =>
            decision.Approved && !decision.Item.ExistingFile && context.Staging != null &&
            Disk.IsUnder(context.Staging.TrimEnd('/'), Path.GetFullPath(decision.Item.Path)) &&
            Path.GetFullPath(decision.Item.Path) == boundIncoming && Disk.IsRegularFile(context.Root, boundIncoming) && Disk.Sha(boundIncoming) == incoming.Sha256;

        // ------------------------------------------------------------------ the one journal loop

        private string RunJournal(OperationContext context)
        {
            var manifest = context.Manifest;
            var nativeCount = 0;
            // W1 review E: an operation is indexed (protected against selective loss) before ANY path, including recovery and
            // operator approval, can take a destructive step for it.
            if (LibraryBoundaryProblem(manifest.Binding.ArtistRoot) is { } outsideLibrary)
                return Review(outsideLibrary);
            if (!JournalRoot.RecordOperation(context.Root, _appFolder.AppDataFolder, context.OperationId))
                return JournalUnavailable + ":the operation could not be recorded in the journal index";
            string Review(string reason)
            {
                if (manifest.Status == OperationStatus.Active)
                {
                    manifest = JournalEngine.MarkReview(manifest, reason);
                    Save(context.OperationRoot, manifest);
                    context.Manifest = manifest;
                }

                CrescendarrGuard.Emit(_logger, "JOURNAL_REVIEW " + reason);
                return RequiresReview;
            }

            for (var guard = 0; guard < 1000; guard++)
            {
                context.Manifest = manifest;

                // W1 review E: the journal store can be lost DURING an operation; stop before the next step, write nothing.
                var journal = JournalRoot.Read(context.Root, _appFolder.AppDataFolder);
                if (journal.Blocks) return JournalUnavailable + ":journal store " + journal.Status + ": " + journal.Why;

                // Ownership: no step without a VALID writer reservation (held, and its lock file neither removed nor replaced).
                if (WriterReservation.Current is not { } reservation) return JournalUnavailable + ":no writer reservation is held";
                if (!reservation.Valid(out var lost)) return JournalUnavailable + ":" + lost;

                // PR #42 review: revalidate the FRESH artist MusicBrainz identity before every step.
                var freshArtist = _artists.GetArtist(context.Artist.Id);
                if (!string.Equals(freshArtist?.Metadata?.Value?.ForeignArtistId, context.ArtistMbid, StringComparison.OrdinalIgnoreCase) && manifest.Status == OperationStatus.Active)
                    return Review("artist MusicBrainz identity changed");

                // #72: a bounded metadata probe of the library BEFORE the step. A frozen share answers nothing: the
                // operation returns StorageUnavailable (durable, album blocked) instead of hanging the command thread.
                if (!StorageGate.Responsive(manifest.Binding.ArtistRoot, StorageGate.DefaultDeadline, out var gate))
                {
                    context.StorageProblem = gate;
                    CrescendarrGuard.Emit(_logger, $"STORAGE_UNAVAILABLE op={context.OperationId} gate=\"{gate}\"");
                    return StorageUnavailable + ":" + gate;
                }

                // #72 matrix: freeze IMMEDIATELY after a probe that answered (the probe promises nothing about the next call).
                Faults.Point(_logger, context.Root, "after-gate-" + (guard + 1));

                var host = HostSnapshot(manifest, context.Artist.Id);
                var fs = Observe(context, manifest);
                if (!fs.Available)
                {
                    // M23: an unreachable, unmounted or changed library proves nothing. Do not review, salvage or write.
                    CrescendarrGuard.Emit(_logger, $"STORAGE_UNAVAILABLE op={context.OperationId} {context.StorageProblem}");
                    return StorageUnavailable + ":" + context.StorageProblem;
                }

                // After a native add: a metadata refresh that overlapped the add window could have changed the monitored release
                // and had it set back by stock SetMonitored(bound release), which final equality cannot see. The overlap is the
                // evidence: stop for review before completing or adding more. Same for the owner's album preferences.
                if (context.AddOnly && context.NativeWindowStart is { } addWindow && manifest.Status == OperationStatus.Active)
                {
                    if ((ConcurrentRefreshProblem(context, addWindow) ?? AlbumPreferenceProblem(context)) is { } concurrent)
                        return Review("add-only: " + concurrent + "; the edition cannot be proven unchanged during the add");
                    context.NativeWindowStart = null;
                }

                var verdict = Reconciler.Reconcile(manifest, host, fs);
                var next = verdict.Next;
                CrescendarrGuard.Emit(_logger, $"JOURNAL gen={manifest.Generation} verdict={verdict.Verdict} next={next?.Action}:{next?.TrackId}:{next?.Mode} \"{next?.Reason}\"" +
                    (verdict.Blockers.IsEmpty ? string.Empty : " blockers=[" + string.Join("; ", verdict.Blockers) + "]"));
                switch (verdict.Verdict)
                {
                    case Verdict.Completed:
                        return Completed;
                    case Verdict.OperatorApprovalRequired:
                        // M19: host-row writes after an interruption run only through CrescendarrPropose/CrescendarrApprove.
                        context.Proposal = next;
                        return OperatorApprovalRequired;
                    case Verdict.RequiresReview:
                        context.Proposal = next is { Mode: ActionMode.OperatorApproval } ? next : null;
                        if (next?.Action == RecoveryAction.MarkReview && manifest.Status == OperationStatus.Active)
                        {
                            manifest = JournalEngine.MarkReview(manifest, next.Reason);
                            Save(context.OperationRoot, manifest);
                            context.Manifest = manifest;
                        }

                        return RequiresReview;
                }

                if (next == null) return Review("reconciler proposed no next step");
                var trackId = next.TrackId ?? 0;
                var isAddition = trackId > 0 && manifest.IsAddition(trackId);
                var binding = trackId > 0 && !isAddition && manifest.Binding.Tracks.Any(t => t.TrackId == trackId) ? manifest.BindingFor(trackId) : null;
                var progress = binding != null ? manifest.ProgressFor(trackId) : null;
                void Declared(JournalStep step)
                {
                    if (progress.InFlight != null) return;
                    manifest = JournalEngine.MarkInFlight(manifest, trackId, step);
                    Save(context.OperationRoot, manifest);
                }

                switch (next.Action)
                {
                    case RecoveryAction.CopyBackup:
                        Declared(JournalStep.CopyBackup);
                        CopyIfAbsent(context.Root, binding.OriginalPath, binding.BackupAudioPath, binding.Original.Sha256);
                        if (binding.Lyric != null) CopyIfAbsent(context.Root, binding.Lyric.Path, binding.Lyric.BackupPath, binding.Lyric.Content.Sha256);
                        break;
                    case RecoveryAction.DetachLyric:
                        Disk.RequireConfined(context.Root, binding.Lyric.Path, "bound lyric");
                        Declared(JournalStep.DetachLyric);
                        // After a recorded rebase the host rescan already removed the row; the step then only records that.
                        if (_lyrics.GetFilesByArtist(context.Artist.Id).Any(l => l.Id == binding.Lyric.LyricFileId)) _lyrics.Delete(binding.Lyric.LyricFileId);
                        break;
                    case RecoveryAction.RecordOriginalRebase:
                        manifest = JournalEngine.RecordOriginalRebase(manifest, trackId, Required(next.NewTrackFileId, "rebase track-file ID"));
                        Save(context.OperationRoot, manifest);
                        CrescendarrGuard.Emit(_logger, $"REBASE_ORIGINAL track={trackId} boundOriginal={manifest.BindingFor(trackId).OriginalTrackFileId} observedCurrent={next.NewTrackFileId} (evidence only; binding unchanged)");
                        break;
                    case RecoveryAction.InvokeNativeUpgrade:
                    {
#if ADDONLY_BUILD
                        return Review($"track {trackId} would be REPLACED: this build cannot replace tracks");
#else
                        if (context.AddOnly)
                            return Review($"add-only operation: track {trackId} would be REPLACED; an Add-only operation (or its recovery) never upgrades");
                        if (!context.StagedDecisionByTrack.ContainsKey(trackId) && context.LoadStagedDecisions != null && !context.LoadStagedDecisions())
                            return Review("completed download changed or vanished; cannot re-stage the replacement");
                        if (!context.StagedDecisionByTrack.TryGetValue(trackId, out var decision) || !SafeDecision(context, decision, binding.IncomingPath, binding.Incoming))
                            return Review($"track {trackId}: no safe staged new-download decision for the bound incoming file");
                        if (Destination(decision, context.Artist, context.Album) != binding.DestinationPath)
                            return Review($"track {trackId}: stock destination differs from the bound destination");
                        Disk.RequireConfined(context.Root, Path.GetDirectoryName(binding.DestinationPath), "replacement destination folder");
                        Disk.RequireConfined(context.Root, binding.OriginalPath, "replacement original");
                        Declared(JournalStep.NativeUpgrade);
                        List<ImportResult> results;
                        Faults.Point(_logger, context.Root, "before-native-" + (nativeCount + 1));
                        using (ImportScope.Enter(context.Root, context.OperationRoot, trackId, "upgrade"))
                            results = _importer.Import(new List<ImportDecision<LocalTrack>> { decision }, false, null, ImportMode.Move);
                        nativeCount++;
                        CrescendarrGuard.Emit(_logger, $"NATIVE_IMPORT kind=upgrade track={trackId} results=[{Results(results)}]");
                        Faults.Point(_logger, context.Root, "after-native-" + nativeCount);
                        break;
#endif
                    }

                    case RecoveryAction.InvokeNativeAdd:
                    {
                        var add = manifest.AdditionBindingFor(trackId);
                        if (!context.StagedDecisionByTrack.ContainsKey(trackId) && context.LoadStagedDecisions != null && !context.LoadStagedDecisions())
                            return Review("completed download changed or vanished; cannot re-stage the addition");
                        if (!context.StagedDecisionByTrack.TryGetValue(trackId, out var decision) || !SafeDecision(context, decision, add.IncomingPath, add.Incoming))
                            return Review($"addition {trackId}: no safe staged new-download decision for the bound incoming file");
                        if (Destination(decision, context.Artist, context.Album) != add.DestinationPath)
                            return Review($"addition {trackId}: stock destination differs from the bound destination");
                        Disk.RequireConfined(context.Root, Path.GetDirectoryName(add.DestinationPath), "addition destination folder");
                        if (Disk.Occupied(add.DestinationPath)) return Review($"addition {trackId}: destination occupied (refusing to overwrite)");
                        manifest = JournalEngine.MarkAdditionInFlight(manifest, trackId);
                        Save(context.OperationRoot, manifest);
                        List<ImportResult> results;
                        // The add window opens BEFORE the last pre-add point: a stock metadata refresh overlapping it is detected from
                        // Lidarr's command list (before the add, and again after it).
                        if (context.AddOnly) context.NativeWindowStart = DateTime.UtcNow;
                        Faults.Point(_logger, context.Root, "before-native-" + (nativeCount + 1));
                        // Fresh validation IMMEDIATELY before the native call: nothing runs between it and the import.
                        if (context.AddOnly && AddOnlyStepProblem(context, trackId) is { } stale)
                            return Review($"add-only: {stale}; nothing was added for track {trackId}");
                        using (ImportScope.Enter(context.Root, context.OperationRoot, trackId, "add"))
                            results = _importer.Import(new List<ImportDecision<LocalTrack>> { decision }, false, null, ImportMode.Move);
                        nativeCount++;
                        CrescendarrGuard.Emit(_logger, $"NATIVE_IMPORT kind=add track={trackId} results=[{Results(results)}]");
                        Faults.Point(_logger, context.Root, "after-native-" + nativeCount);
                        break;
                    }

                    case RecoveryAction.RelinkLyric:
                    {
                        var target = next.NewTrackFileId ?? Required(progress.NewTrackFileId, "relink track-file ID");
                        Faults.Point(_logger, context.Root, "before-relink-" + trackId);
                        Disk.RequireConfined(context.Root, binding.Lyric.Path, "bound lyric");
                        Declared(JournalStep.RelinkLyric);
                        // Re-read immediately before the insert; any row that appeared meanwhile goes back to the reconciler.
                        if (_lyrics.GetFilesByArtist(context.Artist.Id).Any(l => string.Equals(l.RelativePath, binding.Lyric.RelativePath, StringComparison.OrdinalIgnoreCase)) ||
                            _tracks.GetTrack(trackId).TrackFileId != target)
                            break;
                        _lyrics.Upsert(NewLyricRow(context, manifest.Binding.AlbumId, target, binding.Lyric.RelativePath));
                        break;
                    }

                    case RecoveryAction.RecordStepDone:
                        manifest = isAddition
                            ? JournalEngine.MarkAdditionDone(manifest, trackId, next.NewTrackFileId)
                            : JournalEngine.MarkDone(manifest, trackId, Required(progress.InFlight, "in-flight step"), next.NewTrackFileId, next.NewLyricFileId);
                        Save(context.OperationRoot, manifest);
                        break;
                    case RecoveryAction.AbandonStep:
                        manifest = isAddition ? JournalEngine.AbandonAddition(manifest, trackId) : JournalEngine.AbandonInFlight(manifest, trackId, Required(progress.InFlight, "in-flight step"));
                        Save(context.OperationRoot, manifest);
                        break;
                    case RecoveryAction.RestoreOriginalBytes:
                        Disk.RequireConfined(context.Root, binding.OriginalPath, "replacement original");
                        Disk.CopyVerified(binding.BackupAudioPath, binding.OriginalPath, binding.Original.Sha256);
                        break;
                    case RecoveryAction.RestoreAlbumLyric:
                    case RecoveryAction.BindAlbumLyric:
                        ApplyLyricAction(context, manifest, next);
                        break;

                    case RecoveryAction.CompleteOperation:
                        // M23: Completed only after every library file the operation relies on is flushed to the SERVER
                        // (fsync on CIFS is an SMB2 FLUSH round-trip); a client page cache must never stand in for it.
                        if (DurabilityBarrier(context, manifest) is { } unsynced)
                        {
                            context.StorageProblem = unsynced;
                            CrescendarrGuard.Emit(_logger, $"STORAGE_UNAVAILABLE op={context.OperationId} {unsynced}");
                            return StorageUnavailable + ":" + unsynced;
                        }

                        manifest = JournalEngine.Complete(manifest);
                        Save(context.OperationRoot, manifest);
                        break;
                    case RecoveryAction.MarkReview:
                        return Review(next.Reason);
                    default:
                        return Review("unsupported automatic action " + next.Action);
                }
            }

            return Review("journal loop did not converge");
        }

        /// <summary>
        /// OPERATOR-APPROVED only. The native import moved a file into the library but crashed before inserting its row.
        /// Register exactly that file through the stock importer as an existing library file (no album rescan, so no
        /// cascade). Every precondition is re-read; any doubt leaves the operation awaiting approval.
        /// </summary>
        /// <summary>
        /// Lyric-only actions shared by the journal loop and the protective salvage. Every precondition is re-read right
        /// before the write (no overwrite, exact hashes, the track's current row unchanged, no row at the path).
        /// </summary>
        private string ApplyLyricAction(OperationContext context, OperationManifest manifest, NextAction next)
        {
            var lyric = manifest.Binding.AlbumLyrics.Single(l => l.LyricFileId == next.AlbumLyricId);
            Disk.RequireConfined(context.Root, lyric.Path, "album lyric");
            Disk.RequireConfined(context.Root, lyric.BackupPath, "album lyric backup");
            if (next.Action == RecoveryAction.RestoreAlbumLyric)
            {
                if (Disk.Occupied(lyric.Path)) return null; // never overwrite; the reconciler re-evaluates what appeared
                Disk.CopyVerified(lyric.BackupPath, lyric.Path, lyric.Content.Sha256);
                CrescendarrGuard.Emit(_logger, $"RESTORE_ALBUM_LYRIC track={lyric.TrackId} \"{lyric.RelativePath}\" from verified backup sha={lyric.Content.Sha256[..12]}");
                Faults.Point(_logger, context.Root, "after-restore-lyric-" + lyric.TrackId);
                return "restored " + lyric.RelativePath;
            }

            var current = _tracks.GetTrack(lyric.TrackId).TrackFileId;
            if (current != next.NewTrackFileId || !Disk.IsRegularFile(context.Root, lyric.Path) || Disk.Sha(lyric.Path) != lyric.Content.Sha256 ||
                _trackRepository.GetTracksByFileId(current).Count != 1 ||
                _lyrics.GetFilesByArtist(context.Artist.Id).Any(l => string.Equals(l.RelativePath, lyric.RelativePath, StringComparison.OrdinalIgnoreCase)))
                return null; // drift since the snapshot: reconcile again before any insert
            _lyrics.Upsert(NewLyricRow(context, manifest.Binding.AlbumId, current, lyric.RelativePath));
            CrescendarrGuard.Emit(_logger, $"BIND_ALBUM_LYRIC track={lyric.TrackId} \"{lyric.RelativePath}\" -> current trackFile={current}");
            Faults.Point(_logger, context.Root, "after-bind-lyric-" + lyric.TrackId);
            return "bound " + lyric.RelativePath + "->" + current;
        }

        /// <summary>
        /// M19 protective salvage: lyric-only, bounded, each step from a fresh snapshot. It never touches audio, never
        /// changes the journal status and never completes the operation.
        /// </summary>
        private void RunSalvage(OperationContext context)
        {
            if (context.Manifest == null || context.Artist == null) return;
            var skipped = new List<string>();
            var reasons = new List<string>();
            for (var step = 0; step < 256; step++)
            {
                var plan = Reconciler.Salvage(context.Manifest, HostSnapshot(context.Manifest, context.Artist.Id), Observe(context, context.Manifest));
                skipped = plan.Skipped.ToList();
                reasons = plan.Reasons.ToList();
                var next = plan.Actions.FirstOrDefault();
                if (!plan.Applicable || next == null) break;
                var applied = ApplyLyricAction(context, context.Manifest, next);
                if (applied == null) break;
                context.Salvaged.Add(applied);
            }

            CrescendarrGuard.Emit(_logger, $"SALVAGE op={context.OperationId} restored=[{string.Join(",", context.Salvaged.Where(s => s.StartsWith("restored", StringComparison.Ordinal)))}] " +
                $"bound=[{string.Join(",", context.Salvaged.Where(s => s.StartsWith("bound", StringComparison.Ordinal)))}] skipped=[{string.Join("; ", skipped)}] notApplicable=[{string.Join("; ", reasons)}]");
            context.SalvageSkipped = skipped.Concat(reasons).ToList();
        }

        private bool RegisterPlaced(OperationContext context, OperationManifest manifest, int trackId)
        {
            if (AddOnlyOperatorProblem(context, manifest, trackId) is { } refused)
            {
                CrescendarrGuard.Emit(_logger, $"REGISTER_PLACED_REFUSED op={context.OperationId} track={trackId} reason=\"{refused}\"");
                return false;
            }

            var (destination, incoming) = manifest.IsAddition(trackId)
                ? (manifest.AdditionBindingFor(trackId).DestinationPath, manifest.AdditionBindingFor(trackId).Incoming)
                : (manifest.BindingFor(trackId).DestinationPath, manifest.BindingFor(trackId).Incoming);
            Disk.RequireConfined(context.Root, destination, "placed file");
            if (!Disk.IsRegularFile(context.Root, destination) || !PlacedContentVerified(context, manifest, trackId, destination, incoming) ||
                _mediaFiles.GetFileWithPath(new List<string> { destination }).Count > 0 || _tracks.GetTrack(trackId).TrackFileId != 0)
            {
                CrescendarrGuard.Emit(_logger, $"REGISTER_REFUSED track={trackId} preconditions no longer hold");
                return false;
            }

            var decision = _adapter.DecideExistingLibraryFile(context.Artist, destination);
            if (decision == null || !decision.Approved || !decision.Item.ExistingFile || decision.Item.Tracks?.Count != 1 || decision.Item.Tracks[0].Id != trackId ||
                decision.Item.Album?.Id != manifest.Binding.AlbumId || decision.Item.Release?.Id != manifest.Binding.MonitoredReleaseId)
            {
                CrescendarrGuard.Emit(_logger, $"REGISTER_REFUSED track={trackId} stock decision does not match exactly this track and edition: " +
                    (decision == null ? "none" : $"approved={decision.Approved} existing={decision.Item.ExistingFile} rejections={string.Join("|", decision.Rejections.Select(r => r.Reason))}"));
                return false;
            }

            var placedSha = Disk.Sha(destination);
            var results = _importer.Import(new List<ImportDecision<LocalTrack>> { decision }, false, null, ImportMode.Auto);
            // Postconditions: exactly one Imported result, the track linked to a row at the destination, and the audio
            // unchanged. Stock ExistingFile imports rewrite tags when "Write Audio Tags" is AllFiles or Sync: for an addition that
            // is a metadata-only change, recorded as the new native result only when the audio payload is still exactly the incoming one.
            if (manifest.IsAddition(trackId)) RecordRetaggedPlacement(context, manifest.AdditionBindingFor(trackId), placedSha);
            var linked = _tracks.GetTrack(trackId).TrackFileId;
            var row = linked > 0 ? ExistingRows(new[] { linked }).FirstOrDefault() : null;
            var ok = results.Count == 1 && results[0].Result == ImportResultType.Imported && row?.Path == destination &&
                Disk.IsRegularFile(context.Root, destination) && PlacedContentVerified(context, manifest, trackId, destination, incoming);
            CrescendarrGuard.Emit(_logger, $"REGISTER_PLACED track={trackId} ok={ok} path=\"{destination}\" row={row?.Id} results=[{Results(results)}] (operator approved)");
            return ok;
        }

        /// <summary>Operator-approved: link the track to the row the stock importer inserted before the crash.</summary>
        private bool LinkPlacedRow(OperationContext context, OperationManifest manifest, int trackId, int rowId)
        {
            if (AddOnlyOperatorProblem(context, manifest, trackId) is { } refused)
            {
                CrescendarrGuard.Emit(_logger, $"LINK_PLACED_REFUSED op={context.OperationId} track={trackId} reason=\"{refused}\"");
                return false;
            }

            var (destination, incoming) = manifest.IsAddition(trackId)
                ? (manifest.AdditionBindingFor(trackId).DestinationPath, manifest.AdditionBindingFor(trackId).Incoming)
                : (manifest.BindingFor(trackId).DestinationPath, manifest.BindingFor(trackId).Incoming);
            Disk.RequireConfined(context.Root, destination, "placed file");
            var row = ExistingRows(new[] { rowId }).FirstOrDefault();
            var track = _tracks.GetTrack(trackId);
            if (row == null || row.Path != destination || !Disk.IsRegularFile(context.Root, destination) || !PlacedContentVerified(context, manifest, trackId, destination, incoming) ||
                track.TrackFileId != 0 || _trackRepository.GetTracksByFileId(rowId).Count != 0)
            {
                CrescendarrGuard.Emit(_logger, $"LINK_REFUSED track={trackId} row={rowId} preconditions no longer hold");
                return false;
            }

            track.TrackFileId = rowId;
            _tracks.SetFileIds(new List<Track> { track });
            var ok = _tracks.GetTrack(trackId).TrackFileId == rowId && _trackRepository.GetTracksByFileId(rowId).Count == 1;
            CrescendarrGuard.Emit(_logger, $"LINK_PLACED_ROW track={trackId} row={rowId} ok={ok} (operator approved)");
            return ok;
        }

        /// <summary>
        /// fsync every library file the operation relies on (destinations, protected originals, album lyrics), then settle the
        /// TrackFile.Modified of every file this operation placed. Null when all flushed and settled.
        /// </summary>
        private string DurabilityBarrier(OperationContext context, OperationManifest manifest)
        {
            var flushed = FlushAll(manifest);
            return flushed ?? SettleModified(manifest);
        }

        /// <summary>
        /// M23: on the real kernel CIFS mount the server moved the mtime of freshly imported files ~2.4 s AFTER the client
        /// reported it (deferred close flushing buffered writes). Stock sets TrackFile.Modified at import and its rescan treats
        /// a >1 s mtime difference as a changed file, so the next rescan re-imported the whole album and unregistered every
        /// lyric. After flushing, wait out this mount's cache windows, record the SETTLED mtime in the rows this operation
        /// created (Modified only, through the stock service), and require it to stay stable.
        /// </summary>
        private string SettleModified(OperationManifest manifest)
        {
            var b = manifest.Binding;
            var placed = b.Tracks.Select(t => t.DestinationPath).Concat(b.Additions.Select(a => a.DestinationPath)).Distinct(StringComparer.Ordinal).ToList();
            var wait = Disk.CacheSettleSeconds(b.ArtistRoot);
            if (wait == 0) return null;
            Thread.Sleep(TimeSpan.FromSeconds(wait));
            var first = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            try
            {
                foreach (var path in placed)
                {
                    var info = new FileInfo(path);
                    info.Refresh();
                    first[path] = info.LastWriteTimeUtc;
                    var rows = _mediaFiles.GetFileWithPath(new List<string> { path });
                    if (rows.Count != 1) return $"expected exactly one TrackFile row at {path} before settling its mtime";
                    if (Math.Abs((rows[0].Modified.ToUniversalTime() - info.LastWriteTimeUtc).TotalSeconds) <= 0.5) continue;
                    CrescendarrGuard.Emit(_logger, $"MODIFIED_SETTLED \"{Path.GetFileName(path)}\" row={rows[0].Modified.ToUniversalTime():O} server={info.LastWriteTimeUtc:O}");
                    rows[0].Modified = info.LastWriteTimeUtc;
                    _mediaFiles.Update(rows[0]);
                }

                Thread.Sleep(TimeSpan.FromSeconds(wait));
                foreach (var path in placed)
                {
                    var info = new FileInfo(path);
                    info.Refresh();
                    if (Math.Abs((info.LastWriteTimeUtc - first[path]).TotalSeconds) > 0.5)
                        return $"mtime of {path} is still moving after the cache windows; a stock rescan could re-import the album";
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return $"settling mtimes failed ({error.GetType().Name}: {error.Message})";
            }

            return null;
        }

        private static string FlushAll(OperationManifest manifest)
        {
            var b = manifest.Binding;
            var paths = b.Tracks.Select(t => t.DestinationPath).Concat(b.Additions.Select(a => a.DestinationPath)).Concat(b.Kept.Select(k => k.Path))
                .Concat(b.AlbumLyrics.Select(l => l.Path)).Distinct(StringComparer.Ordinal);
            foreach (var path in paths)
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                    stream.Flush(flushToDisk: true);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return $"durability barrier failed ({error.GetType().Name}: {error.Message}) for {path}";
                }
            }

            return null;
        }

        private string FailClosed(OperationContext context, Exception error)
        {
            CrescendarrGuard.Emit(_logger, $"OPERATION_EXCEPTION op={context.OperationId} {error.GetType().Name}: {error.Message}");
            // M23: an I/O failure (EIO, timeout, stale or read-only mount) is a storage outage, not evidence. The journal stays
            // Active and the album stays blocked; recovery re-observes once storage answers again.
            if (error is IOException || error.InnerException is IOException)
            {
                context.StorageProblem = error.GetType().Name + ": " + error.Message;
                return StorageUnavailable + ":" + context.StorageProblem;
            }

            if (context.Manifest is { Status: OperationStatus.Active } manifest)
            {
                context.Manifest = JournalEngine.MarkReview(manifest, "unexpected " + error.GetType().Name + ": " + error.Message);
                Save(context.OperationRoot, context.Manifest);
            }

            return RequiresReview;
        }

        // ------------------------------------------------------------------ outcome, summary and verification

        private bool Finish(OperationContext context, string outcome)
        {
            string detail = null;
            var colon = outcome.IndexOf(':');
            if (colon > 0)
            {
                detail = outcome[(colon + 1)..];
                outcome = outcome[..colon];
            }

            if (outcome == JournalUnavailable)
            {
                // Nothing may be written into a store that is lost or no longer ours; the album stays blocked.
                CrescendarrGuard.Emit(_logger, $"IMPORT_OUTCOME op={context.OperationId} outcome={JournalUnavailable} detail=\"{detail}\" downloadSettled=false");
                return false;
            }

            if (outcome == Completed)
            {
                Faults.Point(_logger, context.Root, "before-finish");
                var verified = VerifyAlbumLyrics(context);
                if (verified != null)
                {
                    outcome = RequiresReview;
                    detail = verified;
                }
            }

            if (context.AddOnly && context.Manifest != null && outcome != JournalUnavailable)
            {
                // #7 honesty, AFTER final verification: an addition counts only when its track's file row points at the bound
                // destination AND the file there holds the incoming audio (exact bytes, or a verified metadata-only change by stock's
                // tag writer). A linked row alone proves nothing. M32: a file that WAS placed (or linked) but is not proven is
                // reported as such, never as "nothing added".
                var proven = context.Manifest.Binding.Additions.Where(a => AdditionProven(context, a)).Select(a => a.TrackId).ToList();
                var unproven = context.Manifest.Binding.Additions.Where(a => !proven.Contains(a.TrackId) && AdditionPlaced(context, a)).Select(a => a.TrackId).ToList();
                var notProven = context.Manifest.Binding.Additions.Select(a => a.TrackId).Except(proven).ToList();
                var notAdded = notProven.Except(unproven).ToList();
                if (outcome == Completed && notProven.Count > 0)
                {
                    outcome = RequiresReview;
                    detail = $"additions not proven by path and bytes: [{string.Join(",", notProven)}]";
                }

                var resultState = outcome == Completed ? "Completed"
                    : unproven.Count > 0 ? "AddedIntegrityUnproven"
                    : proven.Count > 0 && notAdded.Count > 0 ? "PartialApplied"
                    : proven.Count == 0 ? "NothingAdded" : outcome;
                CrescendarrGuard.Emit(_logger, $"ADD_ONLY_RESULT op={context.OperationId} outcome={outcome} added=[{string.Join(",", proven)}] " +
                    $"addedUnverified=[{string.Join(",", unproven)}] notAdded=[{string.Join(",", notAdded)}] replaced=0 state={resultState}" +
                    (unproven.Count > 0 ? " meaning=\"a file was placed or linked for these tracks but its final integrity is NOT proven; review it, nothing was replaced\"" : string.Empty));
            }

            // Completion cleanup: operation-owned staged copies only. Backups, journal and the completed download stay.
            if (outcome == Completed && context.Staging != null && Directory.Exists(context.Staging) && Disk.IsUnder(context.Root, context.Staging) &&
                !Disk.HasLinkInChain(context.Staging, context.Root))
                Directory.Delete(context.Staging, recursive: true);
            // M19: entering review triggers the protective lyric salvage (lyric-only, no overwrite, verified rows only).
#if !ADDONLY_BUILD
            if (outcome == RequiresReview) RunSalvage(context);   // rewrites existing lyric files: not in the Add-only build
#endif
            if (outcome is RequiresReview or OperatorApprovalRequired or StorageUnavailable) WriteSummary(context, outcome, detail);

            // OperatorApprovalRequired and StorageUnavailable are not terminal (the album stays blocked; recovery re-evaluates).
            if (outcome is not (OperatorApprovalRequired or StorageUnavailable))
            {
                Disk.WriteDurable(Path.Combine(context.OperationRoot, "outcome.json"), JsonSerializer.Serialize(new
                {
                    operationId = context.OperationId, outcome, detail,
                    operationComplete = outcome == Completed,
                    success = outcome == Completed,
                    downloadSettled = false,
                    settlement = "Completed Download Handling is OFF: Crescendarr never settles or removes the client item; this outcome is NOT host/download-client settlement.",
                    utc = DateTime.UtcNow
                }), replace: false);
            }

            CrescendarrGuard.Emit(_logger, $"IMPORT_OUTCOME op={context.OperationId} outcome={outcome} detail=\"{detail}\" downloadSettled=false");
            return outcome == Completed;
        }

        /// <summary>Every album lyric backed up before the operation must still exist with identical bytes and be registered.</summary>
        private string VerifyAlbumLyrics(OperationContext context)
        {
            var file = Path.Combine(context.OperationRoot, "album-lyrics.json");
            if (!File.Exists(file) || context.Artist == null) return "album lyric evidence missing";
            var rows = _lyrics.GetFilesByArtist(context.Artist.Id);
            foreach (var lyric in JsonDocument.Parse(File.ReadAllText(file)).RootElement.EnumerateArray())
            {
                var relative = lyric.GetProperty("RelativePath").GetString();
                var path = Path.Combine(context.Artist.Path, relative);
                if (!Disk.IsRegularFile(context.Root, path) || Disk.Sha(path) != lyric.GetProperty("sha").GetString()) return "album lyric bytes changed: " + relative;
                var trackId = lyric.GetProperty("trackId").GetInt32();
                var current = _tracks.GetTrack(trackId);
                if (current.TrackFileId <= 0 || rows.Count(r => r.RelativePath == relative && r.TrackFileId == current.TrackFileId) != 1)
                    return "album lyric not registered to its track's current file: " + relative;
            }

            return null;
        }

        /// <summary>
        /// M18 P1: inspectable operator summary. Pre/post physical hashes, TrackFile IDs, release/recording/release-track
        /// identity, lyric linkage and the refusal reasons. It never claims settlement or success.
        /// </summary>
        private void WriteSummary(OperationContext context, string outcome, string detail)
        {
            try
            {
                var manifest = context.Manifest;
                // M23: never touch unavailable storage while describing it (a frozen SMB server would block the summary).
                var storageDown = outcome == StorageUnavailable;
                // The review report references several backup paths twice. Hash each distinct path only once within
                // this read-only diagnostic snapshot, without re-reading a large FLAC or an unavailable SMB mount.
                var observedHashes = new Dictionary<string, string>(StringComparer.Ordinal);
                string Sha(string path)
                {
                    if (storageDown || path == null) return null;
                    if (!observedHashes.TryGetValue(path, out var value))
                    {
                        value = Disk.IsRegularFile(context.Root, path) ? Disk.Sha(path) : null;
                        observedHashes[path] = value;
                    }

                    return value;
                }

                Track Fresh(int id)
                {
                    try { return _tracks.GetTrack(id); }
                    catch (Exception) { return null; }
                }

                object Observed(int trackId, string expectedPath)
                {
                    var track = Fresh(trackId);
                    var row = track == null || track.TrackFileId <= 0 ? null : ExistingRows(new[] { track.TrackFileId }).FirstOrDefault();
                    return new
                    {
                        releaseTrackMbid = track?.ForeignTrackId, recordingMbid = track?.ForeignRecordingId, albumReleaseId = track?.AlbumReleaseId,
                        linkedTrackFileId = track?.TrackFileId, linkedRowExists = row != null, rowPath = row?.Path, shaAtExpectedPath = Sha(expectedPath)
                    };
                }

                var lyricRows = context.Artist == null ? new List<LyricFile>() : _lyrics.GetFilesByArtist(context.Artist.Id);
                var b = manifest?.Binding;
                var summary = new
                {
                    operationId = context.OperationId, status = outcome, detail, settled = false, success = false,
                    meaning = "NOT settled and NOT successful. The completed download is left in place. Nothing runs automatically for this album until an operator resolves it. Backups are kept.",
                    reasons = manifest == null ? new List<string> { detail } : manifest.ReviewReasons.ToList(),
                    proposal = context.Proposal == null ? null : new
                    {
                        action = context.Proposal.Action.ToString(), trackId = context.Proposal.TrackId, mode = context.Proposal.Mode.ToString(), reason = context.Proposal.Reason,
                        proposeAction = context.Proposal.Action == RecoveryAction.InsertFreshTrackFileForIncoming ? "register-placed" :
                            context.Proposal.Action == RecoveryAction.LinkPlacedRow ? "link-placed-row" : null
                    },
                    operatorAction = outcome == OperatorApprovalRequired
                        ? "Propose and approve the listed action (CrescendarrPropose then CrescendarrApprove with the returned token; it registers or links ONLY the placed file, no album rescan), " +
                          "or run a stock RescanFolders for the artist and then CrescendarrRecover (the rescan re-imports the whole album and recycles registered lyrics; recovery restores them from the verified backups)."
                        : "Inspect the files and rows below. Fix any conflict, then CrescendarrPropose action=salvage-lyrics and/or action=resolve and approve with the returned token. Crescendarr will not modify this album's audio again automatically.",
                    journal = manifest == null ? null : new { manifest.Status, manifest.Generation },
                    salvage = new { performed = context.Salvaged, notPerformed = context.SalvageSkipped },
                    resolution = "Use CrescendarrPropose/CrescendarrApprove (actions: salvage-lyrics, resolve, register-placed, link-placed-row). Never delete this folder: it holds the only independent backups.",
                    monitoredRelease = b == null ? null : new
                    {
                        b.MonitoredReleaseId, b.MonitoredReleaseMbid,
                        observedMonitored = _releases.GetReleasesByAlbum(b.AlbumId).Where(r => r.Monitored).Select(r => new { r.Id, r.ForeignReleaseId }).ToList()
                    },
                    tracks = b == null ? null : b.Tracks.Select(t => (object)new
                    {
                        role = "upgrade", t.TrackId, t.RecordingMbid, phase = manifest.ProgressFor(t.TrackId).Phase.ToString(), inFlight = manifest.ProgressFor(t.TrackId).InFlight?.ToString(),
                        original = new { trackFileId = t.OriginalTrackFileId, path = t.OriginalPath, sha = t.Original.Sha256, backup = t.BackupAudioPath, backupSha = Sha(t.BackupAudioPath) },
                        expected = new { path = t.DestinationPath, sha = t.Incoming.Sha256, recordedTrackFileId = manifest.ProgressFor(t.TrackId).NewTrackFileId },
                        observed = Observed(t.TrackId, t.DestinationPath)
                    }).Concat(b.Additions.Select(a => (object)new
                    {
                        role = "add", a.TrackId, a.RecordingMbid, phase = manifest.AdditionFor(a.TrackId).Phase.ToString(), inFlight = manifest.AdditionFor(a.TrackId).InFlight,
                        expected = new { path = a.DestinationPath, sha = a.Incoming.Sha256, recordedTrackFileId = manifest.AdditionFor(a.TrackId).NewTrackFileId },
                        content = storageDown ? null : ContentSummary(context, a),
                        observed = Observed(a.TrackId, a.DestinationPath)
                    })).Concat(b.Kept.Select(k => (object)new
                    {
                        role = "kept", k.TrackId, k.RecordingMbid,
                        expected = new { path = k.Path, sha = k.Content.Sha256, originalTrackFileId = k.TrackFileId },
                        observed = Observed(k.TrackId, k.Path)
                    })).ToList(),
                    albumLyrics = b == null ? null : b.AlbumLyrics.Select(l => new
                    {
                        originalLyricFileId = l.LyricFileId, l.TrackId, l.RelativePath, sha = l.Content.Sha256, observedSha = Sha(l.Path),
                        rows = lyricRows.Where(r => string.Equals(r.RelativePath, l.RelativePath, StringComparison.OrdinalIgnoreCase)).Select(r => new { r.Id, r.TrackFileId }).ToList(),
                        backup = l.BackupPath, backupSha = Sha(l.BackupPath), backupOk = Sha(l.BackupPath) == l.Content.Sha256
                    }).ToList(),
                    utc = DateTime.UtcNow
                };
                Disk.WriteDurable(Path.Combine(context.OperationRoot, "review.json"), JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }), replace: true);
            }
            catch (Exception error)
            {
                CrescendarrGuard.Emit(_logger, "REVIEW_SUMMARY_FAILED " + error.GetType().Name + ": " + error.Message);
            }
        }

        private string Refuse(string downloadId, string why, Observation observed)
        {
            _lastRefusal = why;
            CrescendarrGuard.Emit(_logger, $"IMPORT_REFUSED download=\"{downloadId}\" reason=\"{why}\" mutations=0 {_adapter.Describe(observed)}");
            return Refused;
        }

        /// <summary>Operation IDs for this album that are not finished (no outcome, or an outcome other than Completed/Abandoned).</summary>
        /// <summary>
        /// The writer reservation for one mutation-capable command: refused while a storage probe is stuck (#72 latch) or
        /// while another process holds the reservation. Null with the reason when refused.
        /// </summary>
        private WriterReservation Reserve(string root, string command, out string why)
        {
            if (StorageGate.Latched is { } latched)
            {
                why = latched;
                return null;
            }

            return WriterReservation.TryAcquire(_appFolder.AppDataFolder, command, out why);
        }

        /// <summary>
        /// Guarded manual Add-only pre-flight. Stock settings that could interleave a scan with an add or change monitoring
        /// must be off (named exactly); the plan must add at least one track; every selected candidate must map to exactly
        /// ONE track that has NO file. Null when allowed.
        /// </summary>
        private bool AdditionProven(OperationContext context, AdditionBinding add)
        {
            try
            {
                var fileId = _tracks.GetTrack(add.TrackId).TrackFileId;
                if (fileId <= 0) return false;
                var row = _mediaFiles.Get(fileId);
                return row != null && row.Path == add.DestinationPath && Disk.IsRegularFile(context.Root, add.DestinationPath) && AdditionContentVerified(context, add);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return false;
            }
        }

        /// <summary>
        /// Add-only build: a library path must lie inside the SELECTED library root (not merely inside the data root, which
        /// may contain sibling Lidarr root folders that were not approved). Null in the full writer.
        /// </summary>
        private static string LibraryBoundaryProblem(string path)
        {
#if ADDONLY_BUILD
            var library = CrescendarrGuard.ReleaseSettings?.LibraryRoot;
            if (string.IsNullOrEmpty(library) || !Path.IsPathFullyQualified(library)) return "no approved library root is configured";
            var root = Path.GetFullPath(library).TrimEnd('/');
            var full = Path.GetFullPath(path ?? "/").TrimEnd('/');
            if (!Disk.IsUnder(root, full) || Disk.HasLinkInChain(full, root))
                return $"{full} is outside the approved library root {root} (or reached through a link)";
#endif
            return null;
        }

        private string AddOnlyProblem(Observation observed)
        {
            if (StockImported(observed.Item?.DownloadId) is { } imported) return imported;
            return AddOnlySettingsProblem() is { } settingsProblem ? "stock settings: " + settingsProblem : AddOnlyPlanProblem(observed);
        }

        /// <summary>Stock already imported (all or part of) this download: its History says so.</summary>
        private string StockImported(string downloadId)
        {
            if (string.IsNullOrEmpty(downloadId)) return null;
            var imported = _history.FindByDownloadId(downloadId)
                .Where(h => h.EventType is NzbDrone.Core.History.EntityHistoryEventType.DownloadImported or NzbDrone.Core.History.EntityHistoryEventType.TrackFileImported)
                .ToList();
            return imported.Count == 0 ? null : $"stock Lidarr already imported this download (History: {string.Join(",", imported.Select(h => h.EventType).Distinct())})";
        }

        /// <summary>
        /// Operator host-row actions on an Add-only operation (always, in the Add-only build): only for an ADDITION binding, and
        /// only after the same fresh checks as the addition step (settings, the track is still missing, stock did not import).
        /// </summary>
        private string AddOnlyOperatorProblem(OperationContext context, OperationManifest manifest, int trackId)
        {
#if ADDONLY_BUILD
            if (!context.AddOnly) return "this Add-only build acts only on Add-only operations";
#else
            if (!context.AddOnly) return null;
#endif
            if (!manifest.IsAddition(trackId)) return $"track {trackId} is not an addition of this Add-only operation";
            return AddOnlyStepProblem(context, trackId);
        }

        /// <summary>Re-validated immediately before EVERY native add: settings, the track is still missing, stock did not import.</summary>
        private string AddOnlyStepProblem(OperationContext context, int trackId)
        {
            if (context.Manifest != null && context.Manifest.IsAddition(trackId) &&
                LibraryBoundaryProblem(context.Manifest.AdditionBindingFor(trackId).DestinationPath) is { } outside) return outside;
            if (AddOnlySettingsProblem() is { } settings) return "stock settings changed after approval: " + settings;
#if ADDONLY_BUILD
            // Disabled during an operation: stop before the NEXT add (never inside a step); the journal keeps it recoverable.
            var current = CrescendarrGuard.ReleaseSettings;
            if (current == null || current.Mode == (int)CrescendarrMode.Disabled || !current.EnableAddOnly)
                return "Crescendarr or Add-only was disabled during the operation; it stops before the next add (re-enable, then recover)";
#endif
            if (context.NativeWindowStart is { } windowStart && ConcurrentRefreshProblem(context, windowStart) is { } refreshed) return refreshed;
            var fresh = _tracks.GetTrack(trackId);
            if (fresh.TrackFileId != 0) return $"track {trackId} gained a file after approval (a stock import or rescan raced the operation)";
            if (IdentityStepProblem(context, fresh) is { } identity) return identity;
            if (AlbumPreferenceProblem(context) is { } preference) return preference;
#if SELECTIVE_IMPORT
            if (context.Selective && SelectiveStepProblem(context) is { } selectiveProblem) return selectiveProblem;
#endif
            return StockImported(context.DownloadId);
        }

        /// <summary>
        /// Swapped-ID rule at the execution and recovery boundary: the bound file (staged copy, or the placed file once stock
        /// moved it) must still corroborate the FRESH catalog track by its embedded title, number and length. Operations
        /// recorded by an earlier build are judged by the same rule.
        /// </summary>
        private string IdentityStepProblem(OperationContext context, Track fresh)
        {
            if (context.Manifest == null || !context.Manifest.IsAddition(fresh.Id)) return null;
            var add = context.Manifest.AdditionBindingFor(fresh.Id);
            var path = File.Exists(add.IncomingPath) ? add.IncomingPath : File.Exists(add.DestinationPath) ? add.DestinationPath : null;
            if (path == null) return null;   // nothing to read: the journal's own byte/identity checks decide
            var problems = HostAdapter.Corroboration(path, fresh, _tracks.GetTracksByRelease(fresh.AlbumReleaseId));
            return problems.IsEmpty ? null : $"track {fresh.Id}: the file does not corroborate the track ({string.Join(",", problems)}); nothing is added";
        }

#if SELECTIVE_IMPORT
        /// <summary>
        /// Selective Add-only, immediately before every native add: the monitored release is still the bound one, and every
        /// other owned track's file is still present at its row's path with the row's size (completeness premise).
        /// </summary>
        private string SelectiveStepProblem(OperationContext context)
        {
            var monitored = _releases.GetReleasesByAlbum(context.Album.Id).Where(r => r.Monitored).ToList();
            if (monitored.Count != 1 || monitored[0].Id != context.Manifest.Binding.MonitoredReleaseId)
                return "the monitored release changed after approval";
            foreach (var track in _tracks.GetTracksByRelease(monitored[0].Id).Where(t => t.TrackFileId > 0))
            {
                var file = _mediaFiles.Get(track.TrackFileId);
                if (file == null || Disk.Probe(file.Path) != Disk.PathState.File || new FileInfo(file.Path).Length != file.Size)
                    return $"existing track {track.Id}'s file is missing or changed after approval (completeness premise broken)";
            }

            return null;
        }

#endif
        /// <summary>A stock metadata refresh covering this album that overlapped [<paramref name="from"/>, now] (Lidarr's command list).</summary>
        private string ConcurrentRefreshProblem(OperationContext context, DateTime from) => ConcurrentRefreshProblem(context.Artist.Id, context.Album.Id, from);

        private string ConcurrentRefreshProblem(int artistId, int albumId, DateTime from)
        {
            var commands = _commandQueue.All().Select(c => c.Body switch
            {
                NzbDrone.Core.Music.Commands.RefreshAlbumCommand a => new CommandWindow("RefreshAlbum", a.AlbumId, Array.Empty<int>(), c.StartedAt, c.EndedAt),
                NzbDrone.Core.Music.Commands.RefreshArtistCommand r => new CommandWindow("RefreshArtist", null, r.ArtistIds ?? new List<int>(), c.StartedAt, c.EndedAt),
                NzbDrone.Core.Music.Commands.BulkRefreshArtistCommand b => new CommandWindow("BulkRefreshArtist", null, b.ArtistIds ?? new List<int>(), c.StartedAt, c.EndedAt),
                _ => null,
            }).Where(w => w != null).ToList();
            return ConcurrentRefresh.Overlap(commands, artistId, albumId, from, DateTime.UtcNow);
        }

        /// <summary>Add-only preserves the monitored edition whatever the album's AnyReleaseOk; every other writer path needs it locked.</summary>
        internal static NzbDrone.Core.MediaFiles.TrackImport.CrescendarrEditionPolicy EditionPolicy(bool addOnly) => addOnly
            ? NzbDrone.Core.MediaFiles.TrackImport.CrescendarrEditionPolicy.PreserveMonitoredEdition
            : NzbDrone.Core.MediaFiles.TrackImport.CrescendarrEditionPolicy.RequireLockedEdition;

        /// <summary>
        /// Immediately before every native add: the album is still monitored, still has exactly the bound monitored release, and
        /// the owner's edition preference (AnyReleaseOk) is the one read before the operation was published. Stock reacts to
        /// some preference edits on its own (AlbumEditedService unlinks every track file and rescans when the monitored release
        /// changes or AnyReleaseOk is turned on), so any change stops the operation for review instead of adding into it.
        /// </summary>
        private string AlbumPreferenceProblem(OperationContext context)
        {
            if (context.Manifest == null || context.Album == null) return null;
            var album = _albumRepository.Get(context.Album.Id);
            if (album == null || !album.Monitored) return "the album was unmonitored or removed after approval";
            if (context.AlbumAnyReleaseOk is { } recorded && album.AnyReleaseOk != recorded)
                return $"the album's edition preference changed after approval (AnyReleaseOk {recorded} -> {album.AnyReleaseOk})";
            var monitored = _releases.GetReleasesByAlbum(album.Id).Where(r => r.Monitored).ToList();
            if (monitored.Count != 1 || monitored[0].Id != context.Manifest.Binding.MonitoredReleaseId)
                return "the monitored release changed after approval";
            return null;
        }

        private string AddOnlySettingsProblem()
        {
            var settings = new List<string>();
            if (_config.EnableCompletedDownloadHandling) settings.Add("Completed Download Handling (EnableCompletedDownloadHandling) must be Off");
            if (_config.RescanAfterRefresh != NzbDrone.Core.Configuration.RescanAfterRefreshType.Never) settings.Add($"Rescan Artist Folder after Refresh (RescanAfterRefresh) must be Never (is {_config.RescanAfterRefresh})");
            if (_config.WatchLibraryForChanges) settings.Add("Watch Root Folders for file changes (WatchLibraryForChanges) must be Off");
            if (_config.AutoUnmonitorPreviouslyDownloadedTracks) settings.Add("Unmonitor deleted tracks (AutoUnmonitorPreviouslyDownloadedTracks) must be Off");
            if (string.IsNullOrWhiteSpace(_config.RecycleBin)) settings.Add("Recycle Bin (RecycleBin) must be set");
            return settings.Count > 0 ? string.Join("; ", settings) : null;
        }

        private string AddOnlyPlanProblem(Observation observed)
        {
            var adds = observed.Plan.Decisions.Where(d => d.Action == MergeAction.AddMissing).ToList();
            if (adds.Count == 0) return "the approved plan adds no missing track";
            foreach (var decision in adds)
            {
                var item = observed.ByCandidate[decision.CandidateKey].Item;
                var first = item.Tracks.FirstOrDefault();
                if (AddOnlyRules.CandidateProblem(new AddCandidate(decision.CandidateKey, item.Tracks.Count, first?.Id ?? 0, first?.TrackFileId ?? 0)) is { } problem) return problem;
            }

            return null;
        }

        /// <summary>Every operation that is published (or indexed) and neither completed, abandoned nor validly resolved.</summary>
        private List<string> UnresolvedOperations(string root)
        {
            var result = new List<string>();
            var store = JournalRoot.Read(root, _appFolder.AppDataFolder);
            if (store.Blocks) return new List<string> { "journal-store-" + store.Status.ToString().ToLowerInvariant() };
            foreach (var opRoot in store.Operations)
            {
                var state = OperationState(opRoot);
                if (state is Completed or Abandoned or "Resolved" or "Unpublished") continue;
                result.Add(Path.GetFileName(opRoot) + "=" + state);
            }

            return result;
        }

        private static List<string> UnfinishedOperations(string root, string appData, int albumId)
        {
            var result = new List<string>();
            // W1: a lost or unreadable journal store may hide an unfinished operation for ANY album: block them all.
            var store = JournalRoot.Read(root, appData);
            if (store.Blocks) return new List<string> { "journal-store-" + store.Status.ToString().ToLowerInvariant() };
            foreach (var opRoot in store.Operations)
            {
                var id = Path.GetFileName(opRoot);
                // W1 review B: ownership must be PROVEN. Missing or invalid metadata of a published (journal present) or indexed
                // operation may hide ANY album: block them all. Only an unindexed folder without a journal is unpublished.
                switch (OperationRecords.Operation(opRoot, out var owner, out var why))
                {
                    case RecordState.Invalid:
                        return new List<string> { $"operation-unreadable-{id} ({why})" };
                    case RecordState.Absent:
                        if (store.Indexed.Contains(id) || Disk.Probe(Path.Combine(opRoot, "journal.json")) != Disk.PathState.Absent)
                            return new List<string> { $"operation-metadata-lost-{id}" };
                        continue;
                }

                var state = OperationState(opRoot);
                if (state == "Unreadable") return new List<string> { $"operation-unreadable-{id}" };
                if (owner != albumId) continue;
                // M19: a VALID operator resolution releases the album block (not import completion or settlement).
                if (state is not (Completed or Abandoned or "Resolved")) result.Add(id);
            }

            return result;
        }

        /// <summary>Every path the import will read, write or rely on, checked BEFORE the first write. Returns the first problem.</summary>
        private string PathSafety(string root, Observation o, string opRoot, string staging)
        {
            foreach (var folder in new[] { Path.Combine(root, "crescendarr"), Path.GetDirectoryName(opRoot), opRoot, Path.GetDirectoryName(staging), staging })
            {
                if (!Disk.IsUnder(root, Path.GetFullPath(folder)) || Disk.HasLinkInChain(folder, root)) return "operation storage traverses a link or escapes the root: " + folder;
            }

            var artistRoot = o.Artist.Path.TrimEnd('/');
            if (!Disk.IsUnder(root, artistRoot) || Disk.HasLinkInChain(artistRoot, root)) return "artist folder escapes the root or is reached through a link";
            if (LibraryBoundaryProblem(artistRoot) is { } outside) return outside;
            if (Disk.Probe(artistRoot) != Disk.PathState.Directory) return "artist folder is not reachable as a directory (unmounted or unavailable storage)";
            // M23: a read-only or failing library must be refused BEFORE any destructive step (stock recycles first).
            if (Disk.WriteProbeProblem(artistRoot) is { } notWritable) return "library is not writable: " + notWritable;
            foreach (var decision in o.Decisions)
            {
                var path = Path.GetFullPath(decision.Item.Path);
                if (!Disk.IsUnder(o.Folder, path) || !Disk.IsRegularFile(root, path)) return "download candidate is not a regular file inside the download folder: " + Path.GetFileName(path);
            }

            foreach (var file in o.TrackFiles.Values)
            {
                if (!Disk.IsUnder(artistRoot, file.Path) || !Disk.IsRegularFile(root, file.Path)) return "album audio is missing, outside the artist folder, or a link: " + Path.GetFileName(file.Path);
            }

            foreach (var lyric in o.AlbumLyrics)
            {
                var path = Path.Combine(artistRoot, lyric.RelativePath);
                if (!Disk.IsUnder(artistRoot, Path.GetFullPath(path)) || !Disk.IsRegularFile(root, path)) return "registered lyric is missing or a link (dangling links included): " + lyric.RelativePath;
            }

            foreach (var decision in o.Plan.Decisions.Where(d => d.Action is MergeAction.Upgrade or MergeAction.AddMissing))
            {
                var stock = o.ByCandidate[decision.CandidateKey];
                var destination = Destination(stock, o.Artist, o.Album);
                if (!Disk.IsUnder(artistRoot, destination) || Disk.HasLinkInChain(Path.GetDirectoryName(destination), root)) return "destination escapes the artist folder or traverses a link: " + Path.GetFileName(destination);
                var original = stock.Item.Tracks.Single().TrackFileId > 0 && o.TrackFiles.TryGetValue(stock.Item.Tracks.Single().TrackFileId, out var row) ? row.Path : null;
                if (destination != original && Disk.Occupied(destination)) return "destination is occupied (a file, folder or dangling link): " + Path.GetFileName(destination);
            }

            return null;
        }

        /// <summary>
        /// The destination stock will use: the same TrackFile fields ImportApprovedTracks sets before TrackFileMovingService
        /// builds the path (M21: with renaming ON, stock naming dereferences Quality and reads MediaInfo / ReleaseGroup).
        /// Any remaining difference is caught by the bound-destination check and the post-import byte verification.
        /// </summary>
        private string Destination(ImportDecision<LocalTrack> stock, Artist artist, Album album) =>
            Path.GetFullPath(_fileNames.BuildTrackFilePath(stock.Item.Tracks, artist, album,
                new TrackFile
                {
                    Path = stock.Item.Path, SceneName = stock.Item.SceneName, Size = stock.Item.Size, Quality = stock.Item.Quality,
                    MediaInfo = stock.Item.FileTrackInfo?.MediaInfo, ReleaseGroup = stock.Item.ReleaseGroup
                }, Path.GetExtension(stock.Item.Path)));

        private static LyricFile NewLyricRow(OperationContext context, int albumId, int trackFileId, string relativePath) => new LyricFile
        {
            ArtistId = context.Artist.Id, AlbumId = albumId, TrackFileId = trackFileId, RelativePath = relativePath,
            Extension = Path.GetExtension(relativePath), Added = DateTime.UtcNow, LastUpdated = DateTime.UtcNow
        };

        private static string Results(List<ImportResult> results) => string.Join(",", results.Select(r => r.Result + ":" + string.Join("|", r.Errors)));

        // ------------------------------------------------------------------ observation for the reconciler

        /// <summary>
        /// Fresh host view. M18 P0-B: global sharers are re-queried on EVERY snapshot for the union of original IDs,
        /// recorded fresh IDs, every bound track's CURRENT link, every album row and every row at a bound path. The
        /// album query alone is never taken as complete. TrackFileId 0 is excluded (it is "unlinked", not a row).
        /// </summary>
        private HostSnapshot HostSnapshot(OperationManifest manifest, int artistId)
        {
            try
            {
                var b = manifest.Binding;
                var album = _albums.GetAlbum(b.AlbumId);
                var artist = _artists.GetArtist(artistId);
                if (album.ArtistMetadataId != artist.ArtistMetadataId) throw new InvalidOperationException("album/artist mismatch");
                var releases = _releases.GetReleasesByAlbum(b.AlbumId);
                var releaseTracks = _tracks.GetTracksByReleases(releases.Select(r => r.Id).ToList());
                var bound = b.Tracks.Select(t => t.TrackId).Concat(b.Additions.Select(a => a.TrackId)).Concat(b.Kept.Select(k => k.TrackId)).ToHashSet();
                var albumFiles = _mediaFiles.GetFilesByAlbum(b.AlbumId);
                var paths = b.Tracks.SelectMany(t => new[] { t.OriginalPath, t.DestinationPath }).Concat(b.Additions.Select(a => a.DestinationPath)).Concat(b.Kept.Select(k => k.Path))
                    .Distinct(StringComparer.Ordinal).ToList();
                // The list overload returns zero or more rows; the single-path overload throws when no row exists.
                var pathRows = _mediaFiles.GetFileWithPath(paths);
                var ids = new HashSet<int>();
                ids.UnionWith(b.Tracks.Select(t => t.OriginalTrackFileId));
                ids.UnionWith(b.Kept.Select(k => k.TrackFileId));
                ids.UnionWith(manifest.Progress.Select(p => p.NewTrackFileId).OfType<int>());
                ids.UnionWith(manifest.Additions.Select(a => a.NewTrackFileId).OfType<int>());
                ids.UnionWith(releaseTracks.Where(t => bound.Contains(t.Id)).Select(t => t.TrackFileId));
                ids.UnionWith(albumFiles.Select(f => f.Id));
                ids.UnionWith(pathRows.Select(f => f.Id));
                ids.Remove(0);
                var sharers = ids.Count == 0 ? new List<Track>() : _trackRepository.GetTracksByFileId(ids);
                var tracks = releaseTracks.Concat(sharers).GroupBy(t => t.Id).Select(g => g.First()).ToList();
                var lyrics = _lyrics.GetFilesByArtist(artist.Id);
                var known = albumFiles.Concat(pathRows).Select(f => f.Id).ToHashSet();
                var wanted = tracks.Select(t => t.TrackFileId).Concat(lyrics.Select(l => l.TrackFileId ?? 0)).Concat(ids).Where(id => id > 0 && !known.Contains(id)).Distinct().ToList();
                var files = albumFiles.Concat(pathRows).Concat(wanted.Count == 0 ? new List<TrackFile>() : ExistingRows(wanted)).GroupBy(f => f.Id).Select(g => g.First()).ToList();
                var foreign = sharers.Where(t => !releaseTracks.Any(r => r.Id == t.Id)).ToList();
                if (foreign.Count > 0)
                    CrescendarrGuard.Emit(_logger, $"SNAPSHOT_GLOBAL_SHARERS rows=[{string.Join(",", ids.OrderBy(i => i))}] foreignTracks=[{string.Join(",", foreign.Select(t => t.Id + "->" + t.TrackFileId))}]");

                return new HostSnapshot(true, b.AlbumId,
                    releases.Select(r => new HostRelease(r.Id, r.ForeignReleaseId, r.Monitored)).ToImmutableArray(),
                    tracks.Select(t => new HostTrack(t.Id, t.ForeignRecordingId, t.TrackFileId)).ToImmutableArray(),
                    files.Select(f => new HostTrackFile(f.Id, f.Path)).ToImmutableArray(),
                    lyrics.Select(l => new HostLyric(l.Id, l.TrackFileId ?? 0, l.RelativePath)).ToImmutableArray(),
                    artist.Path.TrimEnd('/'));
            }
            catch (Exception error)
            {
                CrescendarrGuard.Emit(_logger, "HOST_SNAPSHOT_FAILED " + error.GetType().Name + ": " + error.Message);
                return new HostSnapshot(false, manifest.Binding.AlbumId, ImmutableArray<HostRelease>.Empty, ImmutableArray<HostTrack>.Empty,
                    ImmutableArray<HostTrackFile>.Empty, ImmutableArray<HostLyric>.Empty, null);
            }
        }

        /// <summary>
        /// Rows that exist among the IDs. Stock BasicRepository.Get(IEnumerable) throws unless EVERY ID exists, but deleted
        /// originals and dangling links are exactly what the reconciler must see as absent.
        /// </summary>
        private List<TrackFile> ExistingRows(IEnumerable<int> ids)
        {
            var rows = new List<TrackFile>();
            foreach (var id in ids.Where(i => i > 0).Distinct())
            {
                try
                {
                    rows.Add(_mediaFiles.Get(id));
                }
                catch (NzbDrone.Core.Datastore.ModelNotFoundException)
                {
                    // absent row: the reconciler decides what that means
                }
            }

            return rows;
        }

        /// <summary>
        /// M23: the snapshot is UNAVAILABLE (never "everything absent") when the library mount differs from the one the
        /// operation recorded (e.g. unmounted, leaving an empty local directory) or any bound path cannot be examined.
        /// </summary>
        private static FilesystemSnapshot Observe(OperationContext context, OperationManifest manifest)
        {
            var root = context.Root;
            context.StorageProblem = null;
            var files = ImmutableDictionary.CreateBuilder<string, FileObservation>(StringComparer.Ordinal);
            var available = Directory.Exists(root);
            if (context.LibraryIdentity != null)
            {
                var current = Disk.MountIdentity(manifest.Binding.ArtistRoot);
                if (!string.Equals(current, context.LibraryIdentity, StringComparison.Ordinal))
                {
                    context.StorageProblem = $"library storage changed or unmounted (recorded {context.LibraryIdentity}, now {current})";
                    return new FilesystemSnapshot(false, files.ToImmutable());
                }
            }

            var artistState = Disk.Probe(manifest.Binding.ArtistRoot);
            if (artistState != Disk.PathState.Directory)
            {
                context.StorageProblem = $"artist folder is not reachable as a directory ({artistState})";
                return new FilesystemSnapshot(false, files.ToImmutable());
            }

            foreach (var path in Reconciler.AllBoundPaths(manifest.Binding))
            {
                var escapes = !Disk.IsUnder(root, path) || Disk.HasLinkInChain(path, root);
                var state = Disk.Probe(path);
                if (state == Disk.PathState.Error)
                {
                    context.StorageProblem = "a bound path could not be examined (I/O error): " + path;
                    return new FilesystemSnapshot(false, files.ToImmutable());
                }

                try
                {
                    files[path] = state == Disk.PathState.File && !escapes
                        ? new FileObservation(true, new FileInfo(path).Length, Disk.Sha(path), false)
                        : (state != Disk.PathState.Absent || Disk.IsLink(path) ? new FileObservation(true, null, null, escapes) : FileObservation.Absent with { Escapes = escapes });
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    context.StorageProblem = $"a bound file could not be read ({error.GetType().Name}): {path}";
                    return new FilesystemSnapshot(false, files.ToImmutable());
                }
            }

            // M32: an added file whose bytes differ from the incoming copy gets its audio payload identity measured, so the reconciler
            // can recognise a metadata-only change by stock's tag writer (and nothing else).
            var evidence = AdditionEvidenceFor(context, manifest, a => files.TryGetValue(a.DestinationPath, out var o) && o.Exists && !o.Is(a.Incoming));
            foreach (var a in manifest.Binding.Additions)
            {
                if (!files.TryGetValue(a.DestinationPath, out var observed)) continue;
                evidence.TryGetValue(a.TrackId, out var mine);
                try
                {
                    files[a.DestinationPath] = WithPayload(a.DestinationPath, observed, a, mine);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    context.StorageProblem = $"an added file could not be read ({error.GetType().Name}): {a.DestinationPath}";
                    return new FilesystemSnapshot(false, files.ToImmutable());
                }
            }

            return new FilesystemSnapshot(available, files.ToImmutable()) { Additions = evidence };
        }

        // ------------------------------------------------------------------ helpers

        private static void Save(string opRoot, OperationManifest manifest) =>
            Disk.WriteDurable(Path.Combine(opRoot, "journal.json"), JournalCodec.Encode(manifest), replace: true);

        private static void CopyIfAbsent(string root, string source, string destination, string sha)
        {
            Disk.RequireConfined(root, source, "backup source");
            Disk.RequireConfined(root, destination, "backup destination");
            if (File.Exists(destination))
            {
                if (Disk.Sha(destination) != sha) throw new CommandFailedException("An existing backup has unexpected bytes.");
                return;
            }

            Disk.CopyVerified(source, destination, sha);
        }

        private static ContentId Content(string path) => new ContentId(Disk.Sha(path), new FileInfo(path).Length);

        private static string OperationId(string planId)
        {
            var bytes = Convert.FromHexString(planId[..32]);
            bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
            bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
            return new Guid(bytes, true).ToString("D");
        }
    }
}
