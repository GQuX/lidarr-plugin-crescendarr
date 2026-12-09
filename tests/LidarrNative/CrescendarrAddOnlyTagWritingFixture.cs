// M32: stock "Write Audio Tags" on a newly ADDED track, on the pinned stock importer (Lidarr 3.1.6.5079), real migrated SQLite,
// real files and stock's REAL tag writer (AudioTagService -> TagLib, with an embedded cover). Reproduces the beta.3 production
// finding: the added file's whole-file SHA-256 changes while its audio payload is byte-for-byte identical.
// Real: ImportApprovedTracks, UpgradeMediaFileService (move, then WriteTags), AudioTagService, MediaFile/Track/Release services and
// repositories, the Mono disk provider. Test-controlled: the track-file mover (a plain File.Move to the planned path, optionally
// injecting a transfer fault), the cover path, and IExtraService.ImportTrack, which is EXACTLY the stock call that runs
// Crescendarr's post-move boundary (CreateAfterTrackImport); its snapshot is what Crescendarr records there.
// Source media: Lidarr's own test files (Files/Media/nin.mp3, nin.flac, nin.png). Payload identity: Crescendarr.Core AudioPayload,
// the same source the plugin compiles. Synthetic album, synthetic IDs (no production values).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Crescendarr.Core.Domain;
using FizzWare.NBuilder;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Extras;
using NzbDrone.Core.Extras.Lyrics;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Commands;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Music;
using NzbDrone.Core.Music.Events;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Mono.Disk;
using NzbDrone.Test.Common;
using NzbDrone.Test.Common.AutoMoq;

namespace NzbDrone.Core.Test.MediaFiles
{
    [TestFixture]
    public class CrescendarrAddOnlyTagWritingFixture : DbTest
    {
        private const int Total = 3;
        private const int Missing = 2;
        private const string GroupId = "3d1f4b2a-8c55-4f0e-9a51-6f2b1c7d9e32";
        private const string MonitoredId = "0c1d2e3f-0000-4000-8000-000000000032";   // synthetic, not a real MBID
        private const string AlternateId = "a1b2c3d4-0000-4000-8000-000000000033";

        public enum Fault
        {
            None,
            TruncatedTransfer,
            CorruptedTransfer,
            WrongFile,
        }

        private sealed record Snapshot(string Point, bool Exists, string Sha, long Length, AudioPayloadResult Payload, int Rows, int Link);

        private readonly Dictionary<int, Track> _tracks = new Dictionary<int, Track>();
        private readonly Dictionary<string, string> _protected = new Dictionary<string, string>();
        private readonly List<Snapshot> _snapshots = new List<Snapshot>();
        private readonly List<Command> _pushed = new List<Command>();
        private string _media;
        private string _library;
        private string _staging;
        private string _cover;
        private Artist _artist;
        private Album _album;
        private AlbumRelease _monitored;
        private AlbumRelease _alternate;
        private Dictionary<int, int> _links;
        private Dictionary<int, string> _rows;
        private Fault _fault;

        private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

        private static AudioPayloadResult Payload(string path)
        {
            using var stream = File.OpenRead(path);
            return AudioPayload.Measure(stream, AudioPayload.ContainerFor(path).Value);
        }

        private Snapshot Snap(string point, string path) => new Snapshot(point, File.Exists(path), File.Exists(path) ? Sha(path) : null,
            File.Exists(path) ? new FileInfo(path).Length : 0, File.Exists(path) ? Payload(path) : null,
            Db.All<TrackFile>().Count, Db.All<Track>().Single(t => t.Id == _tracks[Missing].Id).TrackFileId);

        private void Seed(WriteAudioTagsType mode, bool embedCover, string extension, Fault fault = Fault.None)
        {
            _tracks.Clear();
            _protected.Clear();
            _snapshots.Clear();
            _pushed.Clear();
            _fault = fault;
            _media = Path.Combine(TestContext.CurrentContext.TestDirectory, "Files", "Media");
            var temp = Path.Combine(TestFolderInfo.AppDataFolder, "crescendarr-tag-writing");
            if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
            _library = Path.Combine(temp, "library", "artist", "album");
            _staging = Path.Combine(temp, "staging");
            Directory.CreateDirectory(_library);
            Directory.CreateDirectory(_staging);
            _cover = Path.Combine(temp, "cover.png");
            File.Copy(Path.Combine(_media, "nin.png"), _cover);

            var metadata = Builder<ArtistMetadata>.CreateNew().With(x => x.Id = 0).With(x => x.Name = "Synthetic Artist")
                .With(x => x.ForeignArtistId = "5c1d6e2f-0000-4000-8000-000000000032").With(x => x.Genres = new List<string> { "Rock" }).Build();
            Db.Insert(metadata);
            var profile = new QualityProfile { Name = "synthetic", Items = Qualities.QualityFixture.GetDefaultQualities(), Cutoff = Quality.FLAC.Id };
            Db.Insert(profile);
            _artist = Builder<Artist>.CreateNew().With(x => x.Id = 0).With(x => x.ArtistMetadataId = metadata.Id).With(x => x.Metadata = metadata)
                .With(x => x.Path = Path.GetDirectoryName(_library)).With(x => x.QualityProfileId = profile.Id).With(x => x.QualityProfile = profile).Build();
            Db.Insert(_artist);
            _album = Builder<Album>.CreateNew().With(x => x.Id = 0).With(x => x.ArtistMetadataId = metadata.Id).With(x => x.ArtistMetadata = metadata)
                .With(x => x.ForeignAlbumId = GroupId).With(x => x.Title = "Synthetic Album").With(x => x.Monitored = true).With(x => x.AnyReleaseOk = true)
                .With(x => x.ReleaseDate = new DateTime(2007, 4, 2)).With(x => x.AlbumType = "Single").With(x => x.Genres = new List<string>())
                .With(x => x.Images = new List<MediaCover.MediaCover> { new MediaCover.MediaCover(MediaCoverTypes.Cover, "https://example.invalid/cover.png") })
                .With(x => x.Artist = _artist).Build();
            Db.Insert(_album);
            AlbumRelease Release(string mbid, bool monitored, int count)
            {
                var release = Builder<AlbumRelease>.CreateNew().With(x => x.Id = 0).With(x => x.AlbumId = _album.Id).With(x => x.ForeignReleaseId = mbid)
                    .With(x => x.Title = "Synthetic Album").With(x => x.Status = "Official").With(x => x.Label = new List<string> { "Synthetic Label" })
                    .With(x => x.Country = new List<string> { "United Kingdom" }).With(x => x.Disambiguation = "").With(x => x.ReleaseDate = new DateTime(2007, 4, 2))
                    .With(x => x.Media = new List<Medium> { new Medium { Number = 1, Name = "", Format = "CD" } })
                    .With(x => x.TrackCount = count).With(x => x.Monitored = monitored).Build();
                Db.Insert(release);
                release.Album = _album;
                return release;
            }

            _monitored = Release(MonitoredId, true, Total);
            _alternate = Release(AlternateId, false, Total + 1);
            _album.AlbumReleases = new List<AlbumRelease> { _monitored, _alternate };

            var monitoredTracks = new List<Track>();
            for (var i = 1; i <= Total; i++)
            {
                // Owned tracks 1 and 3: FLAC with registered lyrics. Missing track 2: no file, but its PHYSICAL lyric is already present.
                var path = Path.Combine(_library, $"{i:D2} - Track {i}.flac");
                var lyric = Path.ChangeExtension(path, ".lrc");
                File.WriteAllBytes(lyric, Encoding.UTF8.GetBytes("[00:00.00] synthetic lyric " + i));
                _protected[lyric] = Sha(lyric);
                var fileId = 0;
                if (i != Missing)
                {
                    File.Copy(Path.Combine(_media, "nin.flac"), path);
                    var file = new TrackFile { Path = path, AlbumId = _album.Id, Size = new FileInfo(path).Length, Modified = File.GetLastWriteTimeUtc(path),
                        Quality = new QualityModel(Quality.FLAC), Artist = new LazyLoaded<Artist>(_artist) };
                    Db.Insert(file);
                    fileId = file.Id;
                    Db.Insert(new LyricFile { ArtistId = _artist.Id, AlbumId = _album.Id, TrackFileId = file.Id, RelativePath = Path.Combine("album", Path.GetFileName(lyric)),
                        Extension = ".lrc", Added = DateTime.UtcNow, LastUpdated = DateTime.UtcNow });
                    _protected[path] = Sha(path);
                }

                var track = Builder<Track>.CreateNew().With(x => x.Id = 0).With(x => x.ArtistMetadataId = metadata.Id).With(x => x.ArtistMetadata = metadata)
                    .With(x => x.AlbumReleaseId = _monitored.Id).With(x => x.Title = $"Synthetic Track {i}").With(x => x.MediumNumber = 1)
                    .With(x => x.TrackNumber = i.ToString()).With(x => x.AbsoluteTrackNumber = i)
                    .With(x => x.ForeignTrackId = $"7a0c0000-0000-4000-8000-{i:D12}").With(x => x.ForeignRecordingId = $"7ec00000-0000-4000-8000-{i:D12}")
                    .With(x => x.TrackFileId = fileId).Build();
                Db.Insert(track);
                _tracks[i] = track;
                monitoredTracks.Add(track);
            }

            _monitored.Tracks = new LazyLoaded<List<Track>>(monitoredTracks);
            _links = Db.All<Track>().ToDictionary(t => t.Id, t => t.TrackFileId);
            _rows = Db.All<TrackFile>().ToDictionary(f => f.Id, f => f.Path);

            // Real disk provider (the tag writer updates the row's size from the file) and stock's REAL tag writer.
            Mocker.SetConstant<IProcMountProvider>(Mocker.Resolve<ProcMountProvider>());
            Mocker.SetConstant<ISymbolicLinkResolver>(Mocker.Resolve<SymbolicLinkResolver>());
            Mocker.SetConstant<IDiskProvider>(Mocker.Resolve<IDiskProvider>(FileSystemType.Actual));
            Mocker.SetConstant<IMediaFileRepository>(Mocker.Resolve<MediaFileRepository>());
            Mocker.SetConstant<ITrackRepository>(Mocker.Resolve<TrackRepository>());
            Mocker.SetConstant<IReleaseRepository>(Mocker.Resolve<ReleaseRepository>());
            Mocker.SetConstant<IAlbumRepository>(Mocker.Resolve<AlbumRepository>());
            Mocker.SetConstant<IMediaFileService>(Mocker.Resolve<MediaFileService>());
            Mocker.SetConstant<ITrackService>(Mocker.Resolve<TrackService>());
            Mocker.SetConstant<IReleaseService>(Mocker.Resolve<ReleaseService>());
            var config = Mocker.GetMock<IConfigService>();
            config.SetupGet(x => x.EnableCompletedDownloadHandling).Returns(false);
            config.SetupGet(x => x.WriteAudioTags).Returns(mode);
            config.SetupGet(x => x.EmbedCoverArt).Returns(embedCover);
            config.SetupGet(x => x.ScrubAudioTags).Returns(false);
            Mocker.GetMock<IMapCoversToLocal>()
                .Setup(x => x.GetCoverPath(_album.Id, MediaCoverEntity.Album, MediaCoverTypes.Cover, It.IsAny<string>(), It.IsAny<int?>()))
                .Returns(_cover);
            Mocker.GetMock<IAlbumService>().Setup(x => x.GetAlbum(_album.Id)).Returns(_album);
            Mocker.SetConstant<IAudioTagService>(Mocker.Resolve<AudioTagService>());

            // The REAL AlbumEditedService receives the importer's AlbumEditedEvent; the row boundary (TrackFileAddedEvent, published
            // by MediaFileService.AddMany BEFORE SetFileIds) is snapshotted exactly as Crescendarr's row observer sees it.
            Mocker.GetMock<IManageCommandQueue>()
                .Setup(x => x.Push(It.IsAny<RescanFoldersCommand>(), It.IsAny<CommandPriority>(), It.IsAny<CommandTrigger>()))
                .Callback<RescanFoldersCommand, CommandPriority, CommandTrigger>((c, p, t) => _pushed.Add(c));
            var edited = new AlbumEditedService(Mocker.GetMock<IManageCommandQueue>().Object, Mocker.Resolve<ITrackService>());
            var bus = Mocker.GetMock<IEventAggregator>();
            bus.Setup(x => x.PublishEvent(It.IsAny<AlbumEditedEvent>())).Callback<AlbumEditedEvent>(e => edited.Handle(e));
            bus.Setup(x => x.PublishEvent(It.IsAny<TrackFileAddedEvent>())).Callback<TrackFileAddedEvent>(e => _snapshots.Add(Snap("post-row pre-link", e.TrackFile.Path)));

            // Crescendarr's post-move boundary runs inside IExtraService.ImportTrack (CreateAfterTrackImport): AFTER the move and the
            // tag write, BEFORE the row insert.
            Mocker.GetMock<IExtraService>()
                .Setup(x => x.ImportTrack(It.IsAny<LocalTrack>(), It.IsAny<TrackFile>(), It.IsAny<bool>()))
                .Callback<LocalTrack, TrackFile, bool>((l, f, r) => _snapshots.Add(Snap("post-move pre-row (boundary)", f.Path)));

            Mocker.GetMock<IMoveTrackFiles>()
                .Setup(x => x.MoveTrackFile(It.IsAny<TrackFile>(), It.IsAny<LocalTrack>()))
                .Returns((TrackFile file, LocalTrack local) =>
                {
                    var n = local.Tracks.Single().AbsoluteTrackNumber;
                    var destination = Path.Combine(_library, $"{n:D2} - Track {n}{extension}");
                    File.Move(file.Path, destination);
                    var bytes = File.ReadAllBytes(destination);
                    switch (_fault)
                    {
                        case Fault.TruncatedTransfer:
                            File.WriteAllBytes(destination, bytes[..(bytes.Length * 2 / 3)]);
                            break;
                        case Fault.CorruptedTransfer:
                            bytes[bytes.Length / 2] ^= 0x55;
                            File.WriteAllBytes(destination, bytes);
                            break;
                        case Fault.WrongFile:
                            // A VALID but different stream: an MPEG Layer II file, or the FLAC with another STREAMINFO (MD5 of the decoded audio).
                            var other = File.ReadAllBytes(Path.Combine(_media, extension == ".mp3" ? "nin.mp2" : "nin.flac"));
                            if (extension == ".flac") other[4 + 4 + 18] ^= 0xFF;
                            File.WriteAllBytes(destination, other);
                            break;
                    }

                    file.Path = destination;
                    _snapshots.Add(Snap("post-move pre-tag", destination));
                    return file;
                });
            Mocker.SetConstant<IUpgradeMediaFiles>(Mocker.Resolve<UpgradeMediaFileService>());
        }

        private ImportDecision<LocalTrack> Candidate(string source)
        {
            var path = Path.Combine(_staging, "02-missing" + Path.GetExtension(source));
            File.Copy(Path.Combine(_media, source), path);
            return new ImportDecision<LocalTrack>(new LocalTrack
            {
                Artist = _artist, Album = _album, Release = _monitored, Tracks = new List<Track> { _tracks[Missing] }, Path = path,
                Size = new FileInfo(path).Length, Modified = File.GetLastWriteTimeUtc(path),
                Quality = new QualityModel(source.EndsWith(".flac", StringComparison.Ordinal) ? Quality.FLAC : Quality.MP3_320), FileTrackInfo = new ParsedTrackInfo()
            });
        }

        private List<ImportResult> Import(ImportDecision<LocalTrack> decision) =>
            Mocker.Resolve<ImportApprovedTracks>().Import(new List<ImportDecision<LocalTrack>> { decision }, false, importMode: ImportMode.Move);

        private void AssertProtectedUnchanged()
        {
            foreach (var (path, hash) in _protected) Assert.That(Sha(path), Is.EqualTo(hash), $"{Path.GetFileName(path)} bytes unchanged (FLAC audio and every lyric)");
            var rows = Db.All<TrackFile>().ToDictionary(f => f.Id, f => f.Path);
            foreach (var (id, path) in _rows) Assert.That(rows.TryGetValue(id, out var now) && now == path, Is.True, $"track file {id} row and path unchanged");
            foreach (var (trackId, fileId) in _links.Where(l => l.Key != _tracks[Missing].Id))
                Assert.That(Db.All<Track>().Single(t => t.Id == trackId).TrackFileId, Is.EqualTo(fileId), $"track {trackId} keeps its file link");
            Assert.That(Db.All<LyricFile>().Count, Is.EqualTo(2), "every registered lyric row remains; the missing track's physical lyric is not registered by the import");
            var releases = Db.All<AlbumRelease>().ToDictionary(r => r.Id);
            Assert.That(releases[_monitored.Id].Monitored && !releases[_alternate.Id].Monitored, Is.True, "the monitored edition is unchanged");
            Assert.That(Mocker.Resolve<IAlbumRepository>().Get(_album.Id).AnyReleaseOk, Is.True, "AnyReleaseOk is unchanged");
            Assert.That(_pushed, Is.Empty, "no rescan was queued");
        }

        [TestCase("nin.mp3", WriteAudioTagsType.NewFiles, true)]
        [TestCase("nin.mp3", WriteAudioTagsType.AllFiles, false)]
        [TestCase("nin.mp3", WriteAudioTagsType.Sync, true)]
        [TestCase("nin.flac", WriteAudioTagsType.NewFiles, true)]
        [TestCase("nin.flac", WriteAudioTagsType.AllFiles, false)]
        public void stock_tag_writing_changes_only_the_metadata_of_the_added_file(string source, WriteAudioTagsType mode, bool embedCover)
        {
            var extension = Path.GetExtension(source);
            Seed(mode, embedCover, extension);
            var decision = Candidate(source);
            var incomingSha = Sha(decision.Item.Path);
            var incoming = Payload(decision.Item.Path);
            Assert.That(incoming.Payload, Is.Not.Null, "the incoming file has a payload identity: " + incoming.Problem);

            var results = Import(decision);

            Assert.That(results.Count(r => r.Result == ImportResultType.Imported), Is.EqualTo(1), "exactly one track imported");
            var added = Db.All<Track>().Single(t => t.Id == _tracks[Missing].Id);
            var row = Db.All<TrackFile>().Single(f => f.Id == added.TrackFileId);
            var final = Payload(row.Path);
            TestContext.Progress.WriteLine($"M32_TAG_WRITING source={source} mode={mode} cover={embedCover} incoming={new FileInfo(Path.Combine(_media, source)).Length} " +
                $"final={new FileInfo(row.Path).Length} wholeChanged={Sha(row.Path) != incomingSha} payloadEqual={final.Payload == incoming.Payload} payloadLength={incoming.Payload.Length}");

            // The production condition, reproduced: the whole file changed, the audio did not.
            Assert.That(Sha(row.Path), Is.Not.EqualTo(incomingSha), "stock rewrote the tags: the whole-file hash differs from the incoming copy");
            Assert.That(final.Payload, Is.EqualTo(incoming.Payload), "the audio payload is byte-for-byte the incoming one: " + final.Problem);
            Assert.That(row.Size, Is.EqualTo(new FileInfo(row.Path).Length), "stock updated the row's size to the tagged file");
            Assert.That(File.Exists(decision.Item.Path), Is.False, "the staged copy was moved");

            // What Crescendarr observes at its boundaries: before the tag write the exact incoming bytes; at the post-move boundary
            // (recorded in boundary-<track>.json) already the FINAL bytes; at the row boundary the same bytes, row inserted, not linked.
            var points = _snapshots.ToDictionary(s => s.Point);
            Assert.That(points["post-move pre-tag"].Sha, Is.EqualTo(incomingSha), "after the move and before the tag write: the incoming bytes");
            Assert.That(points["post-move pre-tag"].Rows, Is.EqualTo(2), "no row yet");
            Assert.That(points["post-move pre-row (boundary)"].Sha, Is.EqualTo(Sha(row.Path)), "the post-move boundary sees exactly the final native bytes");
            Assert.That(points["post-move pre-row (boundary)"].Payload.Payload, Is.EqualTo(incoming.Payload), "with the incoming payload");
            Assert.That(points["post-move pre-row (boundary)"].Rows == 2 && points["post-move pre-row (boundary)"].Link == 0, Is.True, "no row and no link at the boundary");
            Assert.That(points["post-row pre-link"].Sha == Sha(row.Path) && points["post-row pre-link"].Rows == 3 && points["post-row pre-link"].Link == 0, Is.True,
                "row inserted, not yet linked, same final bytes");
            AssertProtectedUnchanged();
        }

        [TestCase("nin.mp3")]
        [TestCase("nin.flac")]
        public void without_tag_writing_the_added_file_is_byte_identical(string source)
        {
            Seed(WriteAudioTagsType.No, true, Path.GetExtension(source));
            var decision = Candidate(source);
            var incomingSha = Sha(decision.Item.Path);

            var results = Import(decision);

            Assert.That(results.Count(r => r.Result == ImportResultType.Imported), Is.EqualTo(1));
            var added = Db.All<Track>().Single(t => t.Id == _tracks[Missing].Id);
            Assert.That(Sha(Db.All<TrackFile>().Single(f => f.Id == added.TrackFileId).Path), Is.EqualTo(incomingSha),
                "Write Audio Tags = No (Lidarr's default, and every earlier test's setting): exactly the incoming bytes");
            Assert.That(_snapshots.All(s => s.Sha == incomingSha), Is.True, "every boundary sees the incoming bytes");
            AssertProtectedUnchanged();
        }

        [TestCase("nin.mp3", Fault.TruncatedTransfer)]
        [TestCase("nin.mp3", Fault.CorruptedTransfer)]
        [TestCase("nin.mp3", Fault.WrongFile)]
        [TestCase("nin.flac", Fault.TruncatedTransfer)]
        [TestCase("nin.flac", Fault.CorruptedTransfer)]
        [TestCase("nin.flac", Fault.WrongFile)]
        public void a_faulty_transfer_followed_by_stock_tag_writing_never_carries_the_incoming_payload(string source, Fault fault)
        {
            ExceptionVerification.IgnoreWarns();
            ExceptionVerification.IgnoreErrors();
            Seed(WriteAudioTagsType.NewFiles, true, Path.GetExtension(source), fault);
            var decision = Candidate(source);
            var incoming = Payload(decision.Item.Path).Payload;

            var results = Import(decision);

            var destination = Path.Combine(_library, $"{Missing:D2} - Track {Missing}{Path.GetExtension(source)}");
            Assert.That(File.Exists(destination), Is.True, "the faulty file was placed");
            var final = Payload(destination);
            TestContext.Progress.WriteLine($"M32_FAULT source={source} fault={fault} results=[{string.Join(",", results.Select(r => r.Result))}] " +
                $"payload={(final.Payload == null ? "none: " + final.Problem : final.Payload.Length.ToString())} incoming={incoming.Length}");
            Assert.That(final.Payload, Is.Not.EqualTo(incoming), "a truncated, corrupted or wrong file is never the incoming audio, whatever stock's tag writer did");
            Assert.That(_snapshots.Where(s => s.Exists).All(s => s.Payload.Payload != incoming), Is.True, "at no boundary does it look like the incoming audio");
            AssertProtectedUnchanged();
        }
    }
}
