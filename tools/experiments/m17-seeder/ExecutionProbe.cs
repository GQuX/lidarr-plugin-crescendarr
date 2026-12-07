// TEST HARNESS ONLY (disposable CI; part of the fixture seeder plugin, never shipped). Characterizes stock Lidarr's
// NATIVE execution path for an Add-only design: stock NEW-DOWNLOAD decisions on a STAGED folder that holds only the
// eligible files, identification forced onto the album's MONITORED release, optionally with the album's existing library
// files included (IncludeExisting) so that a partial staged set can still map to a complete release. With Execute, it
// imports exactly the approved, non-existing decisions through stock ImportApprovedTracks (Move from the staging copy).
// It writes a JSON report; the harness verifies destination, database path, monitored release, source and existing files.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using NLog;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Music;

namespace NzbDrone.Core.Plugins.CrescendarrFixtureSeeder
{
    /// <summary>
    /// PARTIAL-SET research prototype (disposable harness only). Typed, specification-level evidence for a staged subset of
    /// missing tracks: stock's own album and track specifications are evaluated ONE BY ONE (class name + accepted), the
    /// track mapping is inspected directly (MBExtra = missing catalog tracks, LocalExtra = unmatched files) and the album
    /// distance is recomputed with stock's own Distance API excluding missing tracks. Prototype policy: every TRACK
    /// specification accepts; every ALBUM specification accepts, except NoMissingOrUnmatchedTracksSpecification when the
    /// mapping has ONLY missing catalog tracks (LocalExtra = 0) and CloseAlbumMatchSpecification when the distance
    /// EXCLUDING missing tracks is within stock's album threshold and the worst staged track within its track threshold.
    /// No rejection text is read. With Execute, the staged files are imported the way stock's manual import executes
    /// (explicit decisions for the identified tracks).
    /// </summary>
    public sealed class CrescendarrTypedPartialProbeCommand : Command
    {
        public string Folder { get; set; } = string.Empty;
        public int AlbumId { get; set; }
        public bool Execute { get; set; }
        public string Report { get; set; } = string.Empty;
        public override bool RequiresDiskAccess => true;
        public override bool SendUpdatesToClient => true;
        public override bool UpdateScheduledTask => false;
    }

    public sealed class CrescendarrTypedPartialProbeExecutor : IExecute<CrescendarrTypedPartialProbeCommand>
    {
        private const double AlbumThreshold = 0.20;   // CloseAlbumMatchSpecification._albumThreshold
        private const double TrackThreshold = 0.40;   // CloseAlbumMatchSpecification._trackThreshold / CloseTrackMatchSpecification
        private readonly IDiskScanService _diskScan;
        private readonly IMakeImportDecision _decisions;
        private readonly NzbDrone.Core.MediaFiles.TrackImport.Identification.IIdentificationService _identification;
        private readonly IEnumerable<IImportDecisionEngineSpecification<NzbDrone.Core.Parser.Model.LocalTrack>> _trackSpecs;
        private readonly IEnumerable<IImportDecisionEngineSpecification<NzbDrone.Core.Parser.Model.LocalAlbumRelease>> _albumSpecs;
        private readonly IImportApprovedTracks _importer;
        private readonly IAlbumService _albums;
        private readonly IArtistService _artists;
        private readonly IReleaseService _releases;
        private readonly Logger _logger;

        public CrescendarrTypedPartialProbeExecutor(IDiskScanService diskScan, IMakeImportDecision decisions,
            NzbDrone.Core.MediaFiles.TrackImport.Identification.IIdentificationService identification,
            IEnumerable<IImportDecisionEngineSpecification<NzbDrone.Core.Parser.Model.LocalTrack>> trackSpecs,
            IEnumerable<IImportDecisionEngineSpecification<NzbDrone.Core.Parser.Model.LocalAlbumRelease>> albumSpecs,
            IImportApprovedTracks importer, IAlbumService albums, IArtistService artists, IReleaseService releases, Logger logger)
        {
            _diskScan = diskScan;
            _decisions = decisions;
            _identification = identification;
            _trackSpecs = trackSpecs;
            _albumSpecs = albumSpecs;
            _importer = importer;
            _albums = albums;
            _artists = artists;
            _releases = releases;
            _logger = logger;
        }

        public void Execute(CrescendarrTypedPartialProbeCommand message)
        {
            var root = Environment.GetEnvironmentVariable("CRESCENDARR_M17_ROOT") ?? string.Empty;
            if (Environment.GetEnvironmentVariable("CRESCENDARR_M17_SEEDER_OPT_IN") != "DISPOSABLE_SYNTHETIC_ONLY" || root.Length == 0 ||
                !Path.GetFullPath(message.Folder).StartsWith(Path.GetFullPath(root) + "/", StringComparison.Ordinal) ||
                !Path.GetFullPath(message.Report).StartsWith(Path.GetFullPath(root) + "/", StringComparison.Ordinal))
                throw new CommandFailedException("Typed partial probe: disposable harness only, paths inside the disposable root.");

            var album = _albums.GetAlbum(message.AlbumId);
            var artist = _artists.GetArtist(album.ArtistId);
            var monitored = _releases.GetReleasesByAlbum(album.Id).Single(r => r.Monitored);
            var overrides = new IdentificationOverrides { Artist = artist, Album = album, AlbumRelease = monitored };
            var config = new ImportDecisionMakerConfig { Filter = FilterFilesType.None, NewDownload = true, SingleRelease = true, IncludeExisting = true, AddNewArtists = false };
            var files = _diskScan.GetAudioFiles(message.Folder).ToList();
            var decisions = _decisions.GetImportDecisions(files, overrides, new ImportDecisionMakerInfo(), config);
            var staged = decisions.Where(d => !d.Item.ExistingFile).Select(d => d.Item).ToList();

            // Album-level match for exactly the staged files (stock re-identification; existing files join via the config).
            var releases = _identification.Identify(staged, overrides, config);
            var release = releases.Single();
            // Exactly as ImportDecisionMaker does before its album specifications: the NEW-DOWNLOAD context (without it,
            // NoMissingOrUnmatchedTracksSpecification and the new-download branch of CloseAlbumMatchSpecification never apply).
            release.NewDownload = config.NewDownload;
            var albumTyped = _albumSpecs.Select(s => (spec: s.GetType().Name, d: s.IsSatisfiedBy(release, null))).ToList();
            release.PopulateMatch();
            var stagedPaths = staged.Select(s => s.Path).ToHashSet(StringComparer.Ordinal);
            var trackTyped = release.LocalTracks.Where(t => stagedPaths.Contains(t.Path))
                .Select(t => (track: t, specs: _trackSpecs.Select(s => (spec: s.GetType().Name, d: s.IsSatisfiedBy(t, null))).ToList())).ToList();

            var missingCatalog = release.TrackMapping.MBExtra?.Count ?? 0;
            var unmatchedFiles = release.TrackMapping.LocalExtra?.Count ?? 0;
            var full = release.Distance.NormalizedDistance();
            var excludingMissing = release.Distance.NormalizedDistanceExcluding(new List<string> { "missing_tracks" });
            var worst = trackTyped.Select(t => t.track.Distance?.NormalizedDistance() ?? 1.0).DefaultIfEmpty(1.0).Max();
            var problems = new List<string>();
            if (release.AlbumRelease?.Id != monitored.Id) problems.Add("the staged files did not identify the monitored release");
            foreach (var (track, specs) in trackTyped)
                foreach (var (spec, d) in specs.Where(x => !x.d.Accepted)) problems.Add($"track spec {spec} rejects {Path.GetFileName(track.Path)}");
            foreach (var (spec, d) in albumTyped.Where(x => !x.d.Accepted))
            {
                if (spec == "NoMissingOrUnmatchedTracksSpecification" && unmatchedFiles == 0 && missingCatalog > 0) continue;   // only catalog tracks are missing
                if (spec == "CloseAlbumMatchSpecification" && excludingMissing <= AlbumThreshold && worst <= TrackThreshold) continue;   // typed distance excluding missing tracks
                problems.Add($"album spec {spec} rejects");
            }

            if (trackTyped.Any(t => t.track.Tracks?.Count != 1 || t.track.Tracks[0].TrackFileId != 0)) problems.Add("a staged file does not map to exactly one MISSING track");
            List<ImportResult> results = null;
            if (message.Execute && problems.Count == 0)
            {
                // Stock manual-import execution semantics: explicit decisions for the identified tracks of exactly these files.
                var explicitDecisions = trackTyped.Select(t => new ImportDecision<NzbDrone.Core.Parser.Model.LocalTrack>(t.track)).ToList();
                results = _importer.Import(explicitDecisions, false, null, ImportMode.Move);
            }

            File.WriteAllText(message.Report, JsonSerializer.Serialize(new
            {
                release = release.AlbumRelease?.ForeignReleaseId, monitored = monitored.ForeignReleaseId,
                missingCatalogTracks = missingCatalog, unmatchedFiles,
                albumDistance = Math.Round(full, 4), albumDistanceExcludingMissing = Math.Round(excludingMissing, 4), worstStagedTrack = Math.Round(worst, 4),
                albumSpecs = albumTyped.Select(x => new { x.spec, accepted = x.d.Accepted }),
                trackSpecs = trackTyped.Select(t => new { file = Path.GetFileName(t.track.Path), trackIds = t.track.Tracks?.Select(x => x.Id).ToList(),
                    specs = t.specs.Select(x => new { x.spec, accepted = x.d.Accepted }) }),
                policyAccepted = problems.Count == 0, problems,
                executed = results != null,
                results = results?.Select(r => new { path = r.ImportDecision.Item.Path, result = r.Result.ToString() }),
            }, new JsonSerializerOptions { WriteIndented = true }));
            _logger.Info($"CRESCENDARR_TYPED_PARTIAL_PROBE missing={missingCatalog} unmatched={unmatchedFiles} policyAccepted={problems.Count == 0} executed={results != null}");
        }
    }

    public sealed class CrescendarrExecutionProbeCommand : Command
    {
        public string Folder { get; set; } = string.Empty;
        public int AlbumId { get; set; }
        public bool IncludeExisting { get; set; }
        public bool Execute { get; set; }
        public string Report { get; set; } = string.Empty;
        public override bool RequiresDiskAccess => true;
        public override bool SendUpdatesToClient => true;
        public override bool UpdateScheduledTask => false;
    }

    public sealed class CrescendarrExecutionProbeExecutor : IExecute<CrescendarrExecutionProbeCommand>
    {
        private readonly IDiskScanService _diskScan;
        private readonly IMakeImportDecision _decisions;
        private readonly IImportApprovedTracks _importer;
        private readonly IAlbumService _albums;
        private readonly IArtistService _artists;
        private readonly IReleaseService _releases;
        private readonly Logger _logger;

        public CrescendarrExecutionProbeExecutor(IDiskScanService diskScan, IMakeImportDecision decisions, IImportApprovedTracks importer, IAlbumService albums,
            IArtistService artists, IReleaseService releases, Logger logger)
        {
            _diskScan = diskScan;
            _decisions = decisions;
            _importer = importer;
            _albums = albums;
            _artists = artists;
            _releases = releases;
            _logger = logger;
        }

        public void Execute(CrescendarrExecutionProbeCommand message)
        {
            var root = Environment.GetEnvironmentVariable("CRESCENDARR_M17_ROOT") ?? string.Empty;
            if (Environment.GetEnvironmentVariable("CRESCENDARR_M17_SEEDER_OPT_IN") != "DISPOSABLE_SYNTHETIC_ONLY" || root.Length == 0 ||
                !Path.GetFullPath(message.Folder).StartsWith(Path.GetFullPath(root) + "/", StringComparison.Ordinal) ||
                !Path.GetFullPath(message.Report).StartsWith(Path.GetFullPath(root) + "/", StringComparison.Ordinal))
                throw new CommandFailedException("Execution probe: disposable harness only, paths inside the disposable root.");

            var album = _albums.GetAlbum(message.AlbumId);
            var artist = _artists.GetArtist(album.ArtistId);
            var monitored = _releases.GetReleasesByAlbum(album.Id).Single(r => r.Monitored);
            var files = _diskScan.GetAudioFiles(message.Folder).ToList();
            var decisions = _decisions.GetImportDecisions(files, new IdentificationOverrides { Artist = artist, Album = album, AlbumRelease = monitored },
                new ImportDecisionMakerInfo(),
                new ImportDecisionMakerConfig { Filter = FilterFilesType.None, NewDownload = true, SingleRelease = true, IncludeExisting = message.IncludeExisting, AddNewArtists = false });

            var selected = decisions.Where(d => d.Approved && !d.Item.ExistingFile && Path.GetFullPath(d.Item.Path).StartsWith(Path.GetFullPath(message.Folder) + "/", StringComparison.Ordinal)).ToList();
            List<ImportResult> results = null;
            if (message.Execute && selected.Count > 0) results = _importer.Import(selected, false, null, ImportMode.Move);

            var report = new
            {
                folder = message.Folder,
                includeExisting = message.IncludeExisting,
                executed = message.Execute && selected.Count > 0,
                monitoredReleaseBefore = monitored.ForeignReleaseId,
                monitoredReleaseAfter = _releases.GetReleasesByAlbum(album.Id).Single(r => r.Monitored).ForeignReleaseId,
                decisions = decisions.Select(d => new
                {
                    path = d.Item.Path,
                    staged = Path.GetFullPath(d.Item.Path).StartsWith(Path.GetFullPath(message.Folder) + "/", StringComparison.Ordinal),
                    existingFile = d.Item.ExistingFile,
                    approved = d.Approved,
                    release = d.Item.Release?.ForeignReleaseId,
                    trackIds = (d.Item.Tracks ?? new List<Track>()).Select(t => t.Id).ToList(),
                    rejections = d.Rejections.Select(r => r.Reason).ToList(),
                }),
                selected = selected.Select(d => d.Item.Path).ToList(),
                results = results?.Select(r => new { path = r.ImportDecision.Item.Path, result = r.Result.ToString(), errors = r.Errors }).ToList(),
            };
            File.WriteAllText(message.Report, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            _logger.Info($"CRESCENDARR_EXECUTION_PROBE includeExisting={message.IncludeExisting} decisions={decisions.Count} approvedNew={selected.Count} executed={report.executed}");
        }
    }
}
