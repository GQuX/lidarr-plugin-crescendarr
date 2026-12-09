// Add-only edition safety on the pinned stock importer (Lidarr 3.1.6.5079), real migrated SQLite and real files.
// Production shape (synthetic): a 12-track monitored CD release, a 13-track alternate edition (bonus track) of the same
// album, 11 owned FLAC files + 11 LRC sidecars, track 8 missing, supplied by one MP3. Both AnyReleaseOk values.
// Real: ImportApprovedTracks, UpgradeMediaFileService, MediaFile/Track/Release services and repositories, AlbumRepository,
// AlbumEditedService, the Crescendarr edition preflight. Test-controlled: the track-file mover (a plain File.Move to the
// planned path) and the event aggregator, which forwards AlbumEditedEvent to the REAL AlbumEditedService.
// NOT a full daemon test: the Add-only daemon lanes (run_disposable_m18.py three-addonly-any-edition*) cover that.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using FizzWare.NBuilder;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Extras.Lyrics;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Commands;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music;
using NzbDrone.Core.Music.Events;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Test.Common;

namespace NzbDrone.Core.Test.MediaFiles
{
    [TestFixture]
    public class CrescendarrAnyEditionAddOnlyImportFixture : DbTest
    {
        private const int Total = 12;
        private const int Missing = 8;
        private const string GroupId = "3d1f4b2a-8c55-4f0e-9a51-6f2b1c7d9e01";
        private const string MonitoredId = "0c1d2e3f-0000-4000-8000-000000000001";   // synthetic, not a real MBID
        private const string AlternateId = "a1b2c3d4-0000-4000-8000-000000000002";

        private string _library;
        private string _staging;
        private Artist _artist;
        private Album _album;
        private AlbumRelease _monitored;
        private AlbumRelease _alternate;
        private readonly Dictionary<int, Track> _tracks = new Dictionary<int, Track>();
        private readonly Dictionary<int, Track> _alternateTracks = new Dictionary<int, Track>();
        private readonly Dictionary<string, string> _originalHashes = new Dictionary<string, string>();
        private Dictionary<int, int> _originalLinks;
        private Dictionary<int, string> _originalFilePaths;
        private readonly List<AlbumEditedEvent> _edited = new List<AlbumEditedEvent>();
        private readonly List<Command> _pushed = new List<Command>();

        private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

        private void Seed(bool anyReleaseOk)
        {
            // NUnit reuses the fixture instance across tests: start every test from empty state and a fresh folder.
            _tracks.Clear();
            _alternateTracks.Clear();
            _originalHashes.Clear();
            _edited.Clear();
            _pushed.Clear();
            var temp = Path.Combine(TestFolderInfo.AppDataFolder, "crescendarr-any-edition");
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
            _library = Path.Combine(temp, "library", "artist", "album");
            _staging = Path.Combine(temp, "staging");
            Directory.CreateDirectory(_library);
            Directory.CreateDirectory(_staging);

            var metadata = Builder<ArtistMetadata>.CreateNew().With(x => x.Id = 0)
                .With(x => x.ForeignArtistId = "5c1d6e2f-0000-4000-8000-000000000003").With(x => x.Name = "Synthetic Artist").Build();
            Db.Insert(metadata);
            var profile = new QualityProfile { Name = "synthetic", Items = Qualities.QualityFixture.GetDefaultQualities(), Cutoff = Quality.FLAC.Id };
            Db.Insert(profile);
            _artist = Builder<Artist>.CreateNew().With(x => x.Id = 0).With(x => x.ArtistMetadataId = metadata.Id)
                .With(x => x.Path = Path.GetDirectoryName(_library)).With(x => x.QualityProfileId = profile.Id).With(x => x.QualityProfile = profile).Build();
            Db.Insert(_artist);
            _album = Builder<Album>.CreateNew().With(x => x.Id = 0).With(x => x.ArtistMetadataId = metadata.Id)
                .With(x => x.ForeignAlbumId = GroupId).With(x => x.Monitored = true).With(x => x.AnyReleaseOk = anyReleaseOk)
                .With(x => x.Artist = _artist).Build();
            Db.Insert(_album);

            _monitored = Builder<AlbumRelease>.CreateNew().With(x => x.Id = 0).With(x => x.AlbumId = _album.Id)
                .With(x => x.ForeignReleaseId = MonitoredId).With(x => x.TrackCount = Total).With(x => x.Monitored = true).Build();
            Db.Insert(_monitored);
            _alternate = Builder<AlbumRelease>.CreateNew().With(x => x.Id = 0).With(x => x.AlbumId = _album.Id)
                .With(x => x.ForeignReleaseId = AlternateId).With(x => x.TrackCount = Total + 1).With(x => x.Monitored = false).Build();
            Db.Insert(_alternate);
            _monitored.Album = _album;
            _alternate.Album = _album;
            _album.AlbumReleases = new List<AlbumRelease> { _monitored, _alternate };

            for (var i = 1; i <= Total + 1; i++)
            {
                // The alternate edition shares recordings 1-12 and adds a bonus recording 13.
                var alt = Builder<Track>.CreateNew().With(x => x.Id = 0).With(x => x.ArtistMetadataId = metadata.Id)
                    .With(x => x.AlbumReleaseId = _alternate.Id).With(x => x.AbsoluteTrackNumber = i)
                    .With(x => x.ForeignTrackId = $"a17e0000-0000-4000-8000-{i:D12}").With(x => x.ForeignRecordingId = $"7ec00000-0000-4000-8000-{i:D12}")
                    .With(x => x.TrackFileId = 0).Build();
                Db.Insert(alt);
                _alternateTracks[i] = alt;
                if (i > Total) continue;

                var path = Path.Combine(_library, $"{i:D2} - Track {i}.flac");
                File.WriteAllBytes(path, Encoding.UTF8.GetBytes("SYNTHETIC-FLAC-" + i));
                File.WriteAllBytes(Path.ChangeExtension(path, ".lrc"), Encoding.UTF8.GetBytes("[00:00.00] synthetic lyric " + i));
                var fileId = 0;
                if (i != Missing)
                {
                    var file = new TrackFile { Path = path, AlbumId = _album.Id, Size = new FileInfo(path).Length, Modified = File.GetLastWriteTimeUtc(path),
                        Quality = new QualityModel(Quality.FLAC), Artist = new LazyLoaded<Artist>(_artist) };
                    Db.Insert(file);
                    fileId = file.Id;
                    Db.Insert(new LyricFile { ArtistId = _artist.Id, AlbumId = _album.Id, TrackFileId = file.Id,
                        RelativePath = Path.Combine("album", Path.GetFileName(Path.ChangeExtension(path, ".lrc"))), Extension = ".lrc",
                        Added = DateTime.UtcNow, LastUpdated = DateTime.UtcNow });
                    _originalHashes[path] = Sha(path);
                    _originalHashes[Path.ChangeExtension(path, ".lrc")] = Sha(Path.ChangeExtension(path, ".lrc"));
                }
                else
                {
                    File.Delete(path);
                    File.Delete(Path.ChangeExtension(path, ".lrc"));
                }

                var track = Builder<Track>.CreateNew().With(x => x.Id = 0).With(x => x.ArtistMetadataId = metadata.Id)
                    .With(x => x.AlbumReleaseId = _monitored.Id).With(x => x.AbsoluteTrackNumber = i)
                    .With(x => x.ForeignTrackId = $"7a0c0000-0000-4000-8000-{i:D12}").With(x => x.ForeignRecordingId = $"7ec00000-0000-4000-8000-{i:D12}")
                    .With(x => x.TrackFileId = fileId).Build();
                Db.Insert(track);
                _tracks[i] = track;
            }

            Assert.That(_originalHashes.Count, Is.EqualTo(22), "11 FLAC + 11 LRC originals");
            _originalLinks = Db.All<Track>().ToDictionary(t => t.Id, t => t.TrackFileId);
            _originalFilePaths = Db.All<TrackFile>().ToDictionary(f => f.Id, f => f.Path);

            Mocker.SetConstant<IMediaFileRepository>(Mocker.Resolve<MediaFileRepository>());
            Mocker.SetConstant<ITrackRepository>(Mocker.Resolve<TrackRepository>());
            Mocker.SetConstant<IReleaseRepository>(Mocker.Resolve<ReleaseRepository>());
            Mocker.SetConstant<IAlbumRepository>(Mocker.Resolve<AlbumRepository>());
            Mocker.SetConstant<IMediaFileService>(Mocker.Resolve<MediaFileService>());
            Mocker.SetConstant<ITrackService>(Mocker.Resolve<TrackService>());
            Mocker.SetConstant<IReleaseService>(Mocker.Resolve<ReleaseService>());
            Mocker.GetMock<IConfigService>().SetupGet(x => x.EnableCompletedDownloadHandling).Returns(false);
            Mocker.GetMock<IAlbumService>().Setup(x => x.GetAlbum(_album.Id)).Returns(_album);

            // The REAL AlbumEditedService receives every AlbumEditedEvent the importer publishes; its rescans are recorded.
            Mocker.GetMock<IManageCommandQueue>()
                .Setup(x => x.Push(It.IsAny<RescanFoldersCommand>(), It.IsAny<CommandPriority>(), It.IsAny<CommandTrigger>()))
                .Callback<RescanFoldersCommand, CommandPriority, CommandTrigger>((c, p, t) => _pushed.Add(c));
            var edited = new AlbumEditedService(Mocker.GetMock<IManageCommandQueue>().Object, Mocker.Resolve<ITrackService>());
            Mocker.GetMock<IEventAggregator>()
                .Setup(x => x.PublishEvent(It.IsAny<AlbumEditedEvent>()))
                .Callback<AlbumEditedEvent>(e =>
                {
                    _edited.Add(e);
                    edited.Handle(e);
                });

            Mocker.GetMock<IMoveTrackFiles>()
                .Setup(x => x.MoveTrackFile(It.IsAny<TrackFile>(), It.IsAny<LocalTrack>()))
                .Returns((TrackFile file, LocalTrack local) =>
                {
                    var n = local.Tracks.Single().AbsoluteTrackNumber;
                    var destination = Path.Combine(_library, $"{n:D2} - Track {n}.mp3");
                    File.Move(file.Path, destination);
                    file.Path = destination;
                    return file;
                });
            Mocker.SetConstant<IUpgradeMediaFiles>(Mocker.Resolve<UpgradeMediaFileService>());
        }

        private ImportDecision<LocalTrack> Candidate(AlbumRelease release, Track track, string name)
        {
            var path = Path.Combine(_staging, name);
            File.WriteAllBytes(path, Encoding.UTF8.GetBytes("SYNTHETIC-MP3-" + name));
            return new ImportDecision<LocalTrack>(new LocalTrack
            {
                Artist = _artist, Album = _album, Release = release, Tracks = new List<Track> { track }, Path = path,
                Size = new FileInfo(path).Length, Modified = File.GetLastWriteTimeUtc(path), Quality = new QualityModel(Quality.MP3_320),
                FileTrackInfo = new ParsedTrackInfo()
            });
        }

        private CrescendarrEditionPreflightResult Gate(ImportDecision<LocalTrack> decision, CrescendarrEditionPolicy policy) =>
            new CrescendarrEditionPreflight(Mocker.Resolve<IAlbumRepository>(), Mocker.Resolve<IReleaseService>(), Mocker.Resolve<ITrackRepository>(),
                Mocker.Resolve<IConfigService>()).Check(_album.Id, GroupId, MonitoredId, new List<ImportDecision<LocalTrack>> { decision }, policy);

        private void AssertOriginalsUntouched()
        {
            foreach (var (path, hash) in _originalHashes) Assert.That(Sha(path), Is.EqualTo(hash), $"{Path.GetFileName(path)} bytes unchanged");
            var files = Db.All<TrackFile>().ToDictionary(f => f.Id, f => f.Path);
            foreach (var (id, path) in _originalFilePaths) Assert.That(files.TryGetValue(id, out var now) && now == path, Is.True, $"track file {id} row and path unchanged");
            Assert.That(Db.All<LyricFile>().Count, Is.EqualTo(11), "every registered lyric row remains");
            Assert.That(Db.All<LyricFile>().All(l => _originalFilePaths.ContainsKey(l.TrackFileId ?? 0)), Is.True, "lyric rows still point at the original files");
        }

        private void AssertEditionAndPreference(bool anyReleaseOk)
        {
            var releases = Db.All<AlbumRelease>().ToDictionary(r => r.Id);
            Assert.That(releases[_monitored.Id].Monitored, Is.True, "the monitored edition is unchanged");
            Assert.That(releases[_alternate.Id].Monitored, Is.False, "the alternate edition stays unmonitored");
            Assert.That(Mocker.Resolve<IAlbumRepository>().Get(_album.Id).AnyReleaseOk, Is.EqualTo(anyReleaseOk), "the owner's AnyReleaseOk is unchanged");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void addonly_import_of_one_missing_track_preserves_edition_preference_files_and_links(bool anyReleaseOk)
        {
            Seed(anyReleaseOk);
            var decision = Candidate(_monitored, _tracks[Missing], "08-missing.mp3");
            var incomingHash = Sha(decision.Item.Path);

            Assert.That(Gate(decision, CrescendarrEditionPolicy.RequireLockedEdition).Reason, Is.EqualTo(anyReleaseOk
                ? CrescendarrEditionPreflightReason.AlbumAllowsAnyEdition : CrescendarrEditionPreflightReason.ExactEditionConfirmed));
            var gate = Gate(decision, CrescendarrEditionPolicy.PreserveMonitoredEdition);
            Assert.That(gate.Reason, Is.EqualTo(CrescendarrEditionPreflightReason.ExactEditionConfirmed));
            Assert.That(gate.SelectedReleaseRowId, Is.EqualTo(_monitored.Id));

            var results = Mocker.Resolve<ImportApprovedTracks>().Import(new List<ImportDecision<LocalTrack>> { decision }, false, importMode: ImportMode.Move);

            Assert.That(results.Count(r => r.Result == ImportResultType.Imported), Is.EqualTo(1), "exactly one track imported");
            Assert.That(Db.All<TrackFile>().Count, Is.EqualTo(12));
            var added = Db.All<Track>().Single(t => t.Id == _tracks[Missing].Id);
            Assert.That(added.TrackFileId, Is.GreaterThan(0));
            Assert.That(Sha(Db.All<TrackFile>().Single(f => f.Id == added.TrackFileId).Path), Is.EqualTo(incomingHash));
            foreach (var (trackId, fileId) in _originalLinks.Where(l => l.Key != _tracks[Missing].Id))
                Assert.That(Db.All<Track>().Single(t => t.Id == trackId).TrackFileId, Is.EqualTo(fileId), $"track {trackId} keeps its file link");
            AssertOriginalsUntouched();
            AssertEditionAndPreference(anyReleaseOk);

            // Stock published AlbumEditedEvent(album, album): the REAL AlbumEditedService did nothing (no unlink, no rescan).
            Assert.That(_edited.Count, Is.EqualTo(1));
            Assert.That(ReferenceEquals(_edited[0].Album, _edited[0].OldAlbum), Is.True);
            Assert.That(_pushed, Is.Empty, "no rescan was queued");
            Mocker.GetMock<IRecycleBinProvider>().Verify(x => x.DeleteFile(It.IsAny<string>(), It.IsAny<string>()), Times.Never());
        }

        [TestCase("same-recording")]
        [TestCase("bonus-track")]
        public void alternate_edition_candidates_are_refused_before_any_importer_call(string kind)
        {
            Seed(anyReleaseOk: true);
            var track = kind == "bonus-track" ? _alternateTracks[Total + 1] : _alternateTracks[Missing];
            var decision = Candidate(_alternate, track, kind + ".mp3");
            var gate = Gate(decision, CrescendarrEditionPolicy.PreserveMonitoredEdition);
            Assert.That(gate.Reason, Is.EqualTo(CrescendarrEditionPreflightReason.CandidateEditionMismatch),
                "stock would accept another edition when AnyReleaseOk is on; the gate refuses it");
            // The executor stops here: zero importer calls. Prove nothing moved.
            Assert.That(File.Exists(decision.Item.Path), Is.True);
            Assert.That(Db.All<TrackFile>().Count, Is.EqualTo(11));
            AssertOriginalsUntouched();
            AssertEditionAndPreference(true);
            Assert.That(_edited, Is.Empty);
        }

        [Test]
        public void characterization_stock_switches_the_edition_when_given_an_alternate_candidate()
        {
            // Why the gate exists even with replaceExisting=false: stock SetMonitored follows the CANDIDATE's release.
            Seed(anyReleaseOk: true);
            var decision = Candidate(_alternate, _alternateTracks[Missing], "alt.mp3");
            Mocker.Resolve<ImportApprovedTracks>().Import(new List<ImportDecision<LocalTrack>> { decision }, false, importMode: ImportMode.Move);
            var releases = Db.All<AlbumRelease>().ToDictionary(r => r.Id);
            Assert.That(releases[_alternate.Id].Monitored, Is.True, "stock switched the monitored edition");
            Assert.That(releases[_monitored.Id].Monitored, Is.False);
        }

        [Test]
        public void characterization_owner_turning_on_any_release_ok_makes_stock_unlink_every_track_file()
        {
            // An owner edit during an operation (AlbumService.UpdateAlbum publishes AlbumEditedEvent(updated, stored)): stock
            // unlinks EVERY track of the album and queues a rescan. Crescendarr therefore re-reads the preference before every
            // add (AlbumPreferenceProblem) and its journal requires every kept track to stay linked.
            Seed(anyReleaseOk: false);
            var stored = Mocker.Resolve<IAlbumRepository>().Get(_album.Id);
            stored.AlbumReleases = new List<AlbumRelease> { _monitored, _alternate };
            stored.Artist = _artist;
            var updated = Mocker.Resolve<IAlbumRepository>().Get(_album.Id);
            updated.AnyReleaseOk = true;
            updated.Artist = _artist;
            updated.AlbumReleases = new List<AlbumRelease> { _monitored, _alternate };
            Mocker.Resolve<IEventAggregator>().PublishEvent(new AlbumEditedEvent(updated, stored));
            Assert.That(Db.All<Track>().All(t => t.TrackFileId == 0), Is.True, "every track was unlinked by stock");
            Assert.That(_pushed.Count, Is.EqualTo(1), "and a rescan was queued");
        }

        [Test]
        public void characterization_refresh_between_validation_and_set_monitored_is_masked_by_stock()
        {
            // The exact race (review item 3): 1. Crescendarr validates monitored release A. 2. A concurrent metadata refresh
            // persists monitored = B (RefreshAlbumService.MonitorSingleRelease writes the release rows; it publishes no
            // AlbumEditedEvent, so no track file is unlinked). 3. Stock ImportApprovedTracks calls SetMonitored(A). 4. The final
            // state shows A again: FINAL EQUALITY CANNOT REVEAL THE INTERVENING CHANGE. Crescendarr therefore detects the
            // overlapping refresh itself from Lidarr's command list (ConcurrentRefresh.Overlap) and stops for review.
            Seed(anyReleaseOk: true);
            var decision = Candidate(_monitored, _tracks[Missing], "08-race.mp3");
            Assert.That(Gate(decision, CrescendarrEditionPolicy.PreserveMonitoredEdition).Reason, Is.EqualTo(CrescendarrEditionPreflightReason.ExactEditionConfirmed));

            Mocker.Resolve<IReleaseRepository>().SetMonitored(_alternate);   // the refresh's persisted effect, between check and use
            Assert.That(Db.All<AlbumRelease>().Single(r => r.Id == _alternate.Id).Monitored, Is.True, "the refresh switched the edition");
            Assert.That(Db.All<Track>().Where(t => t.Id != _tracks[Missing].Id && t.AlbumReleaseId == _monitored.Id).All(t => t.TrackFileId > 0), Is.True,
                "a refresh's monitored-release write alone unlinks nothing");

            var results = Mocker.Resolve<ImportApprovedTracks>().Import(new List<ImportDecision<LocalTrack>> { decision }, false, importMode: ImportMode.Move);
            Assert.That(results.Count(r => r.Result == ImportResultType.Imported), Is.EqualTo(1));
            var releases = Db.All<AlbumRelease>().ToDictionary(r => r.Id);
            Assert.That(releases[_monitored.Id].Monitored, Is.True, "stock SetMonitored(A) set the edition BACK to A");
            Assert.That(releases[_alternate.Id].Monitored, Is.False);
            AssertOriginalsUntouched();
            AssertEditionAndPreference(true);   // indistinguishable from an undisturbed import: the masking this test characterizes
            Assert.That(_pushed, Is.Empty, "no rescan was queued by the importer's AlbumEditedEvent(album, album)");
        }

        [Test]
        public void characterization_refresh_that_removed_the_validated_release_makes_stock_set_monitored_throw()
        {
            // If the refresh DELETED release A (gone from MusicBrainz), SetMonitored(A) finds no row to monitor and stock's
            // Ensure throws before any file is moved: the native add fails closed (the journal then records no addition).
            Seed(anyReleaseOk: true);
            var decision = Candidate(_monitored, _tracks[Missing], "08-gone.mp3");
            Db.Delete(Db.All<AlbumRelease>().Single(r => r.Id == _monitored.Id));
            Assert.That(() => Mocker.Resolve<ImportApprovedTracks>().Import(new List<ImportDecision<LocalTrack>> { decision }, false, importMode: ImportMode.Move),
                Throws.Exception);
            ExceptionVerification.ExpectedWarns(1);   // stock's Ensure failure is logged as a warning
            Assert.That(Db.All<TrackFile>().Count, Is.EqualTo(11), "no track file was added");
            Assert.That(File.Exists(decision.Item.Path), Is.True, "the staged file was not moved");
        }
    }
}
