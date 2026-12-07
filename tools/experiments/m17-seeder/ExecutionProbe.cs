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
