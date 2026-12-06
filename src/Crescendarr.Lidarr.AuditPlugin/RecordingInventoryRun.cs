// M31a: READ-ONLY recording-first inventory (docs/architecture/m31-recording-first-deduplication.md).
// Its own command, never inside the download-audit cycle. Phase 1 reads Lidarr's database through stock READ APIs only.
// Phase 2 asks the bounded, isolated probe (BoundedProbe) for stat-only availability of copies that matter (recordings
// with two or more files). It never reads audio, never changes monitoring, files, tags, links or rows, and writes only
// its reports under <AppData>/crescendarr-audit/recordings/. Every finding is catalog-level: audio identity NotRead,
// action eligibility NotEligible.
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Crescendarr.Core.Policies;
using Crescendarr.Core.Recordings;
using NLog;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Core.Extras.Files;
using NzbDrone.Core.Extras.Lyrics;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Music;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.RootFolders;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    /// <summary>Recording-first inventory (M31a). Reads; writes nothing but its report folder.</summary>
    public sealed class CrescendarrRecordingInventoryCommand : Command
    {
        public string Reason { get; set; } = "manual";
        public override bool RequiresDiskAccess => false;
        public override bool SendUpdatesToClient => true;
        public override bool UpdateScheduledTask => false;
    }

    public sealed class CrescendarrRecordingInventoryExecutor : IExecute<CrescendarrRecordingInventoryCommand>
    {
        public const int ProbeBudget = 2000;
        public static readonly TimeSpan PerProbe = TimeSpan.FromSeconds(2);
        public static readonly TimeSpan ProbeTotal = TimeSpan.FromSeconds(60);

        /// <summary>Beta 2: the per-run root-folder check (one bounded stat per root).</summary>
        public static readonly TimeSpan RootTotal = TimeSpan.FromSeconds(20);

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

        private readonly INotificationFactory _notifications;
        private readonly IArtistService _artists;
        private readonly IAlbumService _albums;
        private readonly IReleaseService _releases;
        private readonly ITrackService _tracks;
        private readonly ITrackRepository _trackRepository;
        private readonly IMediaFileRepository _mediaFiles;
        private readonly ILyricFileRepository _lyrics;
        private readonly IRootFolderService _rootFolders;
        private readonly IAppFolderInfo _appFolder;
        private readonly Logger _logger;

        public CrescendarrRecordingInventoryExecutor(INotificationFactory notifications, IArtistService artists, IAlbumService albums, IReleaseService releases,
            ITrackService tracks, ITrackRepository trackRepository, IMediaFileRepository mediaFiles, ILyricFileRepository lyrics,
            IRootFolderService rootFolders, IAppFolderInfo appFolder, Logger logger)
        {
            _notifications = notifications;
            _artists = artists;
            _albums = albums;
            _releases = releases;
            _tracks = tracks;
            _trackRepository = trackRepository;
            _mediaFiles = mediaFiles;
            _lyrics = lyrics;
            _rootFolders = rootFolders;
            _appFolder = appFolder;
            _logger = logger;
        }

        public void Execute(CrescendarrRecordingInventoryCommand message)
        {
            var settings = CrescendarrAuditConfiguration.Read(_notifications, out var problem);
            if (settings == null || settings.Mode != (int)CrescendarrAuditMode.AuditOnly)
            {
                AuditLog.Emit(_logger, $"AUDIT_RECORDINGS_SKIPPED reason=\"{problem ?? "disabled"}\"");
                return;
            }

            // Beta 2: opt-in. Off (the default, and what every beta 1 configuration reads as) never runs, however pushed.
            if (settings.RecordingInventory != (int)CrescendarrRecordingInventory.Daily)
            {
                AuditLog.Emit(_logger, "AUDIT_RECORDINGS_SKIPPED reason=\"recording inventory is Off\"");
                return;
            }

            var state = AuditBarrier.Initialise(_appFolder, _rootFolders);
            var clock = Stopwatch.StartNew();
            AuditLog.Emit(_logger, $"AUDIT_RECORDINGS_START reason={message.Reason}");

            // Phase 1: database only (no filesystem access).
            var (input, profiles, tokens, paths) = ReadCatalog();
            var ranking = new ProfileRanking(profiles, tokens);
            var dbSeconds = clock.Elapsed.TotalSeconds;

            // Phase 2: bounded, isolated stat-only probe of copies a verdict depends on (recordings with several copies, or one
            // copy and appearances on several releases). Beta 2 (D7): ROTATING coverage. Each run probes the next window of
            // whole recording groups within the same per-run budget, and earlier runs' observations (path and size unchanged,
            // younger than AvailabilityRotation.MaxObservationAge) may support a decision, which then says so with the date.
            var runUtc = DateTime.UtcNow;
            var preliminary = RecordingInventory.Build(input, ranking);
            var roots = _rootFolders.All().Select(r => Path.GetFullPath(r.Path).TrimEnd('/')).OrderByDescending(r => r.Length).ToList();
            var dependent = preliminary.Groups.Where(g => g.Copies.Length > 1 || (g.Copies.Length == 1 && g.Appearances.Select(a => a.AlbumId).Distinct().Count() > 1)).ToList();
            var wanted = dependent.SelectMany(g => g.Copies).Select(c => c.TrackFileId).Distinct().ToList();
            var outsideRoots = new HashSet<int>();
            var rootOf = new Dictionary<int, string>();
            var fileById = input.Files.ToDictionary(f => f.TrackFileId);
            foreach (var id in wanted)
            {
                var full = Path.GetFullPath(fileById[id].Path);
                var root = roots.FirstOrDefault(r => Disk.IsUnder(r, full));
                if (root == null) outsideRoots.Add(id);
                else rootOf[id] = root;
            }

            var eligible = AvailabilityRotation.Normalize(dependent.Select(g => new RotationGroup(g.Key,
                g.Copies.Where(c => rootOf.ContainsKey(c.TrackFileId)).Select(c => new RotationCopy(c.TrackFileId, Path.GetFullPath(fileById[c.TrackFileId].Path), fileById[c.TrackFileId].Size))
                    .GroupBy(c => c.TrackFileId).Select(c => c.First()).ToImmutableArray())));
            var rotationPath = Path.Combine(state, "recordings", "availability-observations.json");
            var (rotationState, rotationReset) = AvailabilityRotation.Deserialize(File.Exists(rotationPath) ? File.ReadAllText(rotationPath) : null);
            var plan = AvailabilityRotation.Plan(eligible, rotationState, ProbeBudget);
            // Every root folder of an eligible copy is checked in THIS run (one bounded stat each). Copies on a root that does
            // not answer as available (or after the worker got stuck) may not use an earlier run's observation: their
            // storage is unavailable or unknown now, so history never supports a current availability claim for them.
            var rootStates = BoundedProbe.Shared.ProbeRoots(rootOf.Values, PerProbe, RootTotal);
            var requests = plan.Requests.Select(c => new ProbeRequest(c.TrackFileId, c.Path, c.Size, rootOf[c.TrackFileId])).ToList();
            var probe = BoundedProbe.Shared.Run(requests, PerProbe, ProbeTotal, ProbeBudget);
            var answers = probe.Answers.ToDictionary(a => a.Key, a => Enum.Parse<Availability>(a.Value.ToString()));
            var unavailableRoots = BoundedProbe.UnavailableRoots(rootOf.Values, rootStates, probe);
            var historyUnusable = rootOf.Where(p => unavailableRoots.Contains(p.Value)).Select(p => p.Key).ToHashSet();
            var rotation = AvailabilityRotation.Apply(plan, eligible, rotationState, answers, runUtc, historyUnusable);
            // Saved before anything else: a run interrupted from here on repeats nothing it already observed; one interrupted
            // before this point simply probes the same window again (conservative).
            Disk.WriteDurable(rotationPath, AvailabilityRotation.Serialize(rotation.State), replace: true);
            var availability = new Dictionary<int, Availability>(rotation.Availability);
            foreach (var id in outsideRoots) availability[id] = Availability.Unavailable;
            var observedAt = new Dictionary<int, DateTime>(rotation.ObservedUtc);
            var result = RecordingInventory.Build(input with { FileAvailability = availability, AvailabilityObservedUtc = observedAt, ObservationRunUtc = runUtc }, ranking);

            // Phase 3 (M31b, opt-in): embedded-tag evidence for duplicate candidates only, on the same single worker.
            InspectionReport inspection = null;
            if (settings.AudioInspection == (int)CrescendarrAudioInspection.EmbeddedTags)
            {
                var candidates = RecordingInventory.InspectionCandidates(result)
                    .Select(c => new InspectionCandidate(c.TrackFileId, Path.GetFullPath(c.Path), c.Size)).ToList();
                var cachePath = Path.Combine(state, "recordings", "audio-evidence-cache.json");
                var cache = AudioEvidenceInspector.LoadCache(cachePath);
                inspection = new AudioEvidenceInspector(BoundedProbe.Shared, StockTagReader.Read).Inspect(candidates, cache, settings.AudioInspectionBudget, AudioEvidenceInspector.Total);
                Disk.WriteDurable(cachePath, AudioEvidenceInspector.Serialize(cache), replace: true);
                // M31b-1.1: a file found changed during inspection keeps no stale 'Available' from the M31a probe. Beta 2: the
                // change is also written into the rotation state (and saved again), so the earlier observation cannot reappear
                // on the next run.
                var changes = inspection.AvailabilityChanges ?? new Dictionary<int, Availability>();
                foreach (var (id, observed) in changes)
                {
                    availability[id] = observed;
                    observedAt[id] = runUtc;
                }

                if (changes.Count > 0)
                    Disk.WriteDurable(rotationPath, AvailabilityRotation.Serialize(AvailabilityRotation.RecordLater(rotation.State, eligible, changes, runUtc)), replace: true);
                var identities = Identities(input, result, inspection.Readings);
                result = RecordingInventory.Build(input with { FileAvailability = availability, FileIdentity = identities, AvailabilityObservedUtc = observedAt, ObservationRunUtc = runUtc }, ranking);
            }

            var notes = new List<string>(probe.Notes);
            if (outsideRoots.Count > 0) notes.Add($"{outsideRoots.Count} cop(ies) lie outside every configured root folder: treated as unknown");
            if (rotationReset != null) notes.Add(rotationReset);
            notes.Add($"availability coverage: this run confirmed {rotation.Counters["confirmedThisRun"]} of {rotation.Counters["eligibleFiles"]} eligible copies " +
                $"({rotation.Counters["windowGroups"]} of {rotation.Counters["eligibleGroups"]} recordings in this run's window); {rotation.Counters["uncheckableThisRun"]} could not be checked " +
                $"(unavailable now: no earlier observation is used for them); {rotation.Counters["unreachedThisRun"]} were not reached this run (each keeps only its earlier, DATED observation, if any, " +
                $"and is otherwise unknown); {rotation.Counters["historySuppressedStorageUnavailable"]} copies on storage that is unavailable now are unavailable and ignore earlier observations; " +
                $"{rotation.Counters["usableFromEarlierRuns"]} copies use an earlier run's " +
                $"observation (at most {AvailabilityRotation.MaxObservationAge.TotalDays:0} days old); {rotation.Counters["neverObserved"] + rotation.Counters["expiredObservations"]} have no current observation and stay undecided; " +
                $"full passes completed: {rotation.Counters["completedCycles"]}");
            WriteReports(state, input, result, paths, notes, probe, rotation.Counters, dbSeconds, clock.Elapsed.TotalSeconds, message.Reason, settings, inspection);
            AuditLog.Emit(_logger, "AUDIT_RECORDINGS_SUMMARY " + string.Join(" ", result.Counters.Select(c => c.Key + "=" + c.Value)) +
                $" probed={probe.Performed} workerStuck={probe.WorkerStuck} rotation={string.Join(",", rotation.Counters.Select(c => c.Key + ":" + c.Value))} audio={(inspection == null ? "off" : $"candidates:{inspection.Candidates},reads:{inspection.Reads},cacheHits:{inspection.CacheHits},failures:{inspection.Failures},changed:{inspection.Changed}")} theoreticalBytes={result.Space.TheoreticalBytes} tagVerifiedCandidateBytes={result.Space.TagVerifiedCandidateBytes} seconds={clock.Elapsed.TotalSeconds:0.0}");
        }

        private (InventoryInput, Dictionary<string, QualityProfile>, Dictionary<string, QualityModel>, Dictionary<int, string>) ReadCatalog()
        {
            var artists = _artists.GetAllArtists();
            var artistByMetadata = artists.GroupBy(a => a.ArtistMetadataId).ToDictionary(g => g.Key, g => g.First());
            var allReleases = _releases.GetAllReleases();
            var monitoredRelease = allReleases.Where(r => r.Monitored).GroupBy(r => r.AlbumId).ToDictionary(g => g.Key, g => g.OrderBy(r => r.Id).First());
            var profiles = new Dictionary<string, QualityProfile>(StringComparer.Ordinal);
            var albums = new List<CatalogAlbum>();
            foreach (var album in _albums.GetAllAlbums().OrderBy(a => a.Id))
            {
                if (!artistByMetadata.TryGetValue(album.ArtistMetadataId, out var artist)) continue;
                var profileKey = "profile-" + artist.QualityProfileId;
                if (!profiles.ContainsKey(profileKey)) profiles[profileKey] = artist.QualityProfile.Value;
                monitoredRelease.TryGetValue(album.Id, out var release);
                albums.Add(new CatalogAlbum(album.Id, artist.Id, artist.Name, album.Title, album.ForeignAlbumId, album.AlbumType,
                    (album.SecondaryTypes ?? new List<SecondaryAlbumType>()).Select(s => s.Name).ToImmutableArray(), album.Monitored,
                    release?.Id ?? 0, release?.ForeignReleaseId, profileKey, artist.Metadata?.Value?.ForeignArtistId));
            }

            var releaseToAlbum = monitoredRelease.Values.ToDictionary(r => r.Id, r => r.AlbumId);
            var tracks = new Dictionary<int, Track>();
            foreach (var chunk in monitoredRelease.Values.Select(r => r.Id).Chunk(500))
                foreach (var t in _tracks.GetTracksByReleases(chunk.ToList())) tracks[t.Id] = t;

            // Beta 2 scale fix: ONE bulk read each instead of two queries per artist. On a running stock Lidarr the per-artist
            // reads made the database phase quadratic (each GetFilesByArtist is a five-table join filtered by artist): 26 min
            // at 250,000 tracks. Same selection as before: a file counts when one of its tracks is on a MONITORED release
            // (stock GetFilesByArtist filters AlbumRelease.Monitored) of a known artist; lyrics of known artists.
            var artistIds = artists.Select(a => a.Id).ToHashSet();
            var monitoredReleaseIds = allReleases.Where(r => r.Monitored).Select(r => r.Id).ToHashSet();
            var files = new Dictionary<int, TrackFile>();
            foreach (var f in _mediaFiles.All())
            {
                var owner = f.Artist?.Value;
                if (owner == null || !artistIds.Contains(owner.Id)) continue;
                var linked = f.Tracks?.Value;
                if (linked != null && linked.Any(t => monitoredReleaseIds.Contains(t.AlbumReleaseId))) files[f.Id] = f;
            }

            var lyricFiles = new HashSet<int>();
            foreach (var l in _lyrics.All())
                if (artistIds.Contains(l.ArtistId) && l.TrackFileId is int lyricOwner && lyricOwner > 0) lyricFiles.Add(lyricOwner);

            // Tracks linked to files but not on a monitored release (global sharer set, M15).
            foreach (var chunk in files.Keys.Chunk(500))
                foreach (var t in _trackRepository.GetTracksByFileId(chunk)) tracks.TryAdd(t.Id, t);
            // Releases of file-linked tracks that are not monitored: from the release list already read (was one query each).
            var releaseById = allReleases.ToDictionary(r => r.Id);
            foreach (var id in tracks.Values.Select(t => t.AlbumReleaseId).Where(id => !releaseToAlbum.ContainsKey(id)).Distinct())
                if (releaseById.TryGetValue(id, out var r)) releaseToAlbum[id] = r.AlbumId;

            var tokens = new Dictionary<string, QualityModel>(StringComparer.Ordinal);
            var paths = new Dictionary<int, string>();
            var catalogFiles = files.Values.OrderBy(f => f.Id).Select(f =>
            {
                var token = StockQualityPolicy.Token(f.Quality);
                tokens[token] = f.Quality;
                paths[f.Id] = f.Path;
                return new CatalogFile(f.Id, f.AlbumId, f.Path, f.Size, f.Quality?.Quality?.Name ?? "Unknown", token, f.DateAdded, lyricFiles.Contains(f.Id));
            }).ToImmutableArray();

            var monitoredIds = monitoredRelease.Values.Select(r => r.Id).ToHashSet();
            var catalogTracks = tracks.Values.Where(t => releaseToAlbum.ContainsKey(t.AlbumReleaseId)).OrderBy(t => t.Id).Select(t => new CatalogTrack(
                t.Id, releaseToAlbum[t.AlbumReleaseId], t.AlbumReleaseId, monitoredIds.Contains(t.AlbumReleaseId),
                t.ForeignRecordingId, (t.OldForeignRecordingIds ?? new List<string>()).ToImmutableArray(), t.Title, t.MediumNumber,
                t.AbsoluteTrackNumber, t.Duration, t.TrackFileId)).ToImmutableArray();

            return (new InventoryInput(albums.ToImmutableArray(), catalogTracks, catalogFiles, new Dictionary<int, Availability>()), profiles, tokens, paths);
        }

        /// <summary>Catalog facts for each inspected copy: its group's recording IDs, its own album's artist, its tracks' titles and length.</summary>
        private static Dictionary<int, AudioIdentityResult> Identities(InventoryInput input, InventoryResult result, Dictionary<int, TagReading> readings)
        {
            var albums = input.Albums.ToDictionary(a => a.AlbumId);
            var files = input.Files.ToDictionary(f => f.TrackFileId);
            var tracksByFile = input.Tracks.Where(t => t.TrackFileId > 0).GroupBy(t => t.TrackFileId).ToDictionary(g => g.Key, g => g.ToList());
            var groupIds = result.Groups.SelectMany(g => g.Copies.Select(c => (c.TrackFileId, g.RecordingIds))).GroupBy(x => x.TrackFileId).ToDictionary(g => g.Key, g => g.First().RecordingIds);
            var identities = new Dictionary<int, AudioIdentityResult>();
            foreach (var (fileId, reading) in readings)
            {
                if (!files.TryGetValue(fileId, out var file) || !groupIds.TryGetValue(fileId, out var ids)) continue;
                var linked = tracksByFile.TryGetValue(fileId, out var list) ? list : new List<CatalogTrack>();
                var facts = new CopyCatalogFacts(ids, albums.TryGetValue(file.AlbumId, out var album) ? album.ArtistForeignId : null,
                    linked.Select(t => t.Title).Distinct().ToImmutableArray(), linked.Count == 1 ? linked[0].DurationMs : 0);
                identities[fileId] = AudioIdentity.Assess(reading, facts);
            }

            return identities;
        }

        private static void WriteReports(string state, InventoryInput input, InventoryResult result, Dictionary<int, string> paths, List<string> notes,
            ProbeReport probe, IReadOnlyDictionary<string, int> coverage, double dbSeconds, double totalSeconds, string reason, CrescendarrAuditSettings settings, InspectionReport inspection)
        {
            var folder = Path.Combine(state, "recordings");
            var albumTitles = input.Albums.ToDictionary(a => a.AlbumId, a => a.Title);
            var report = new
            {
                schema = 1,
                version = CrescendarrBuild.Version,
                build = CrescendarrBuild.Flavor,
                generatedUtc = DateTime.UtcNow,
                reason,
                notice = InventoryWording.Notice(inspection != null),
                axes = new { catalogRedundancy = "Lidarr database", audioIdentity = InventoryWording.AudioAxis(inspection != null), actionEligibility = "NotEligible (recommendations only)" },
                counters = result.Counters,
                space = result.Space,
                probe = new { performed = probe.Performed, workerStuck = probe.WorkerStuck, notes, databaseSeconds = dbSeconds, totalSeconds },
                availabilityCoverage = coverage,
                audio = inspection == null
                    ? (object)new { mode = "Off", note = "audio inspection is off: audio identity is NotRead for every copy" }
                    : new
                    {
                        mode = "EmbeddedTags", policy = AudioEvidenceInspector.CachePolicy, candidates = inspection.Candidates, reads = inspection.Reads,
                        cacheHits = inspection.CacheHits, failures = inspection.Failures, changed = inspection.Changed,
                        availabilityChanges = inspection.AvailabilityChanges?.ToDictionary(k => k.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), k => k.Value.ToString()), budget = settings.AudioInspectionBudget, budgetExhausted = inspection.BudgetExhausted,
                        workerStuck = inspection.WorkerStuck, notes = inspection.Notes,
                    },
                releases = result.Releases,
                overlaps = result.Overlaps,
                neighbours = result.Neighbours,
                recordings = result.Groups.Where(g => g.Appearances.Select(a => a.AlbumId).Distinct().Count() > 1 || g.Copies.Length > 1),
            };
            // UTF-8 bytes directly: no intermediate UTF-16 string of the whole report (hundreds of MB at 250,000 tracks).
            Disk.WriteDurable(Path.Combine(folder, "inventory.json"), JsonSerializer.SerializeToUtf8Bytes(report, Json), replace: true);
            Disk.WriteDurable(Path.Combine(folder, "inventory.md"), Markdown(result, albumTitles, inspection == null ? notes : notes.Concat(inspection.Notes).ToList(), inspection != null), replace: true);
            Disk.WriteDurable(Path.Combine(folder, "inventory-redacted.json"), JsonSerializer.Serialize(new
            {
                schema = 1,
                version = CrescendarrBuild.Version,
                counters = result.Counters,
                space = new
                {
                    result.Space.TheoreticalCopies, result.Space.TheoreticalBytes, result.Space.BlockedWhileMonitoredCopies, result.Space.BlockedWhileMonitoredBytes,
                    result.Space.TagVerifiedCandidateCopies, result.Space.TagVerifiedCandidateBytes, result.Space.UndecidedCopies, result.Space.UndecidedBytes,
                    result.Space.ActionEligibleCopies, result.Space.ActionEligibleBytes,
                },
                audioMode = inspection == null ? "Off" : "EmbeddedTags",
                verdicts = result.Releases.GroupBy(r => (r.Category, r.Verdict)).Select(g => new { category = g.Key.Category, verdict = g.Key.Verdict, count = g.Count() }),
                undecidedReasons = result.Groups.Where(g => g.Decision == GroupDecision.Undecided).SelectMany(g => g.Reasons.Take(1))
                    .Select(r => r.Split(':')[0]).GroupBy(r => r).Select(g => new { reason = g.Key, count = g.Count() }),
                probe = new { performed = probe.Performed, workerStuck = probe.WorkerStuck, unknownRootFolders = notes.Count(n => n.StartsWith("root folder", StringComparison.Ordinal)) },
                availabilityCoverage = coverage,
            }, Json), replace: true);
        }

        public static string Markdown(InventoryResult result, Dictionary<int, string> titles, List<string> notes, bool tagsInspected)
        {
            string T(int id) => titles.TryGetValue(id, out var t) ? t.Replace("|", "/", StringComparison.Ordinal) : "album " + id;
            static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.00} GiB" : $"{bytes / (double)(1L << 20):0.0} MiB";
            var text = new StringBuilder();
            text.Append(tagsInspected ? "# Crescendarr recording inventory (audit only, catalog level + embedded tags)\n\n" : "# Crescendarr recording inventory (audit only, catalog level)\n\n");
            text.Append(InventoryWording.MarkdownBanner(tagsInspected));
            text.Append("## Summary\n\n| | |\n|---|---|\n");
            foreach (var (k, v) in result.Counters) text.Append("| ").Append(k).Append(" | ").Append(v).Append(" |\n");
            var s = result.Space;
            text.Append("\n## Space (kept apart, never summed)\n\n| Figure | Copies | Size |\n|---|---|---|\n")
                .Append($"| Theoretical, if every catalog match is confirmed | {s.TheoreticalCopies} | {Size(s.TheoreticalBytes)} |\n")
                .Append($"| ...of which blocked while their release stays monitored | {s.BlockedWhileMonitoredCopies} | {Size(s.BlockedWhileMonitoredBytes)} |\n")
                .Append($"| Tag-verified potential savings (metadata only, NOT permission to delete) | {s.TagVerifiedCandidateCopies} | {Size(s.TagVerifiedCandidateBytes)} |\n")
                .Append($"| Undecided (storage unknown, profiles differ, incomparable quality, doubtful audio evidence) | {s.UndecidedCopies} | {Size(s.UndecidedBytes)} |\n")
                .Append($"| **Action-eligible** | **{s.ActionEligibleCopies}** | **{Size(s.ActionEligibleBytes)}** |\n\n")
                .Append("Tag-verified potential savings: ").Append(s.TagVerifiedCandidateNote).Append('\n')
                .Append("\nAction-eligible: ").Append(s.ActionEligibleNote).Append('\n');
            if (notes.Count > 0)
            {
                text.Append("\n## Storage notes\n\n");
                foreach (var n in notes) text.Append("- ").Append(n).Append('\n');
            }

            void Releases(string heading, Func<ReleaseFinding, bool> filter, int limit)
            {
                var list = result.Releases.Where(filter).Take(limit).ToList();
                if (list.Count == 0) return;
                text.Append("\n## ").Append(heading).Append("\n\n| Artist | Release | Type | Monitored | Catalog verdict | Why |\n|---|---|---|---|---|---|\n");
                foreach (var r in list)
                    text.Append("| ").Append(r.ArtistName.Replace("|", "/", StringComparison.Ordinal)).Append(" | ").Append(r.Title.Replace("|", "/", StringComparison.Ordinal))
                        .Append(" | ").Append(r.Category).Append(" | ").Append(r.Monitored ? "yes" : "no").Append(" | ").Append(r.Verdict)
                        .Append(" | ").Append(string.Join("; ", r.Tracks.Select(t => $"{t.Position}. {t.Title}: {t.Coverage}")).Replace("|", "/", StringComparison.Ordinal)).Append(" |\n");
            }

            Releases("Singles and EPs whose every recording appears elsewhere (catalog-level, review only)",
                r => r.Category is ReleaseCategory.Single or ReleaseCategory.EP && r.Verdict is ReleaseVerdict.CatalogRedundantWithCopies or ReleaseVerdict.CatalogRedundantCatalogOnly, 500);
            Releases("Singles and EPs that must stay monitored (exclusive recordings)", r => r.Category is ReleaseCategory.Single or ReleaseCategory.EP && r.Verdict == ReleaseVerdict.ContainsExclusive, 500);
            Releases("Releases with undecided recordings", r => r.Verdict == ReleaseVerdict.CatalogUnknown, 200);

            var contained = result.Overlaps.Where(o => o.AContainedInB || o.BContainedInA).Take(200).ToList();
            if (contained.Count > 0)
            {
                text.Append("\n## Editions fully contained in another (for example standard vs deluxe)\n\n| Contained | In | Shared recordings |\n|---|---|---|\n");
                foreach (var o in contained)
                {
                    var (inner, outer) = o.AContainedInB ? (o.AlbumA, o.AlbumB) : (o.AlbumB, o.AlbumA);
                    text.Append("| ").Append(T(inner)).Append(" | ").Append(T(outer)).Append(" | ").Append(o.Shared).Append(" |\n");
                }
            }

            var doubtful = result.Groups.SelectMany(g => g.Copies.Where(c => c.IdentityState is AudioIdentityState.Contradicts or AudioIdentityState.Ambiguous or AudioIdentityState.InspectionFailed)
                .Select(c => (g, c))).Take(200).ToList();
            if (result.Counters.TryGetValue("copiesInspected", out var inspected) && inspected > 0)
            {
                text.Append("\n## Audio evidence (embedded tags; supporting evidence only)\n\n| State | Copies |\n|---|---|\n")
                    .Append("| Agrees with the catalog | ").Append(result.Counters["copiesVerified"]).Append(" |\n")
                    .Append("| Tags incomplete (not assumed wrong) | ").Append(result.Counters["copiesIncomplete"]).Append(" |\n")
                    .Append("| Contradicts the catalog | ").Append(result.Counters["copiesContradicting"]).Append(" |\n")
                    .Append("| Ambiguous | ").Append(result.Counters["copiesAmbiguous"]).Append(" |\n")
                    .Append("| Inspection could not be completed | ").Append(result.Counters["copiesInspectionFailed"]).Append(" |\n");
                if (doubtful.Count > 0)
                {
                    text.Append("\nRecordings sent to review by audio evidence:\n\n");
                    foreach (var (g, c) in doubtful)
                        text.Append("- ").Append(g.Title.Replace("|", "/", StringComparison.Ordinal)).Append(" — ").Append(T(c.AlbumId)).Append(": ").Append(c.IdentityState)
                            .Append(" (").Append(c.IdentityReasons.IsDefault ? string.Empty : c.IdentityReasons.LastOrDefault()).Append(")\n");
                }
            }

            var hints = result.Neighbours.Where(n => n.CatalogReviewHint).Take(200).ToList();
            if (hints.Count > 0)
            {
                text.Append("\n## Catalog review: same title, different recordings within 3 s (kept separate)\n\n");
                foreach (var n in hints)
                    text.Append("- ").Append(n.BaseTitle).Append(": ").Append(string.Join(", ", n.Variants.Select(v => $"{v.Title} ({v.DurationMs / 1000.0:0.0} s, {v.Albums} release(s), {v.Key[..8]})"))).Append('\n');
            }

            return text.ToString();
        }
    }
}
