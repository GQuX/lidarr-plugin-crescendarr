// Source-pinned characterization (Lidarr v3.1.6.5079): why a selective Add-only proposal can flip between Ready and
// Blocked ("album:CloseAlbumMatchSpecification") across cycles with UNCHANGED download bytes and UNCHANGED library state.
//
// It runs stock IdentificationService exactly as Crescendarr's typed partial-set check calls it (release forced onto the
// monitored release, NewDownload, SingleRelease, IncludeExisting) and stock CloseAlbumMatchSpecification on the result,
// over a migrated runner-local SQLite DbTest with synthetic rows and synthetic tags. The ONLY input that differs between
// cycles is what stock's own fingerprint lookup returns (stock fingerprints new downloads by default: AllowFingerprinting
// = NewFiles; the lookup is an AcoustID web call with a 5 s timeout whose failure is logged and ignored). That outcome is
// simulated through IFingerprintingService; no network, fpcalc, audio file, daemon, NAS or production data is used.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FizzWare.NBuilder;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.MediaFiles.TrackImport.Aggregation;
using NzbDrone.Core.MediaFiles.TrackImport.Identification;
using NzbDrone.Core.MediaFiles.TrackImport.Specifications;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.MediaFiles
{
    [TestFixture]
    public class CrescendarrStockFingerprintVarianceCharacterizationFixture : DbTest
    {
        // Two shapes. PARTIAL: a 13-track release, 11 owned, track 8 downloaded, track 13 still missing (the typed partial-set
        // exception; a missing catalog track alone makes stock fingerprint). COMPLETING (the reported album's shape): a 12-track
        // release, 11 owned, the ONE missing track 8 downloaded; stock fingerprints only when the match is otherwise imperfect.
        private const int Added = 8;
        private const string OtherReleaseMbid = "5b0e6c0e-55b4-4c36-a6ac-0a3d3c3f1d04";
        private const string ArtistMbid = "5b0e6c0e-55b4-4c36-a6ac-0a3d3c3f1d01";
        private const string AlbumMbid = "5b0e6c0e-55b4-4c36-a6ac-0a3d3c3f1d02";
        private const string ReleaseMbid = "5b0e6c0e-55b4-4c36-a6ac-0a3d3c3f1d03";

        private ArtistMetadata _metadata;
        private Artist _artist;
        private Album _album;
        private int _releaseId;
        private Dictionary<int, Track> _tracks;
        private Dictionary<string, ParsedTrackInfo> _ownedTags;
        private string _downloadPath;
        private int _trackCount;
        private int? _stillMissing;
        private bool _remasterTaggedLibrary;

        [SetUp]
        public void SetUp()
        {
            Mocker.SetConstant<IArtistRepository>(Mocker.Resolve<ArtistRepository>());
            Mocker.SetConstant<IArtistMetadataRepository>(Mocker.Resolve<ArtistMetadataRepository>());
            Mocker.SetConstant<IAlbumRepository>(Mocker.Resolve<AlbumRepository>());
            Mocker.SetConstant<IReleaseRepository>(Mocker.Resolve<ReleaseRepository>());
            Mocker.SetConstant<ITrackRepository>(Mocker.Resolve<TrackRepository>());
            Mocker.SetConstant<IMediaFileRepository>(Mocker.Resolve<MediaFileRepository>());
            Mocker.SetConstant<IArtistService>(Mocker.Resolve<ArtistService>());
            Mocker.SetConstant<IAlbumService>(Mocker.Resolve<AlbumService>());
            Mocker.SetConstant<IReleaseService>(Mocker.Resolve<ReleaseService>());
            Mocker.SetConstant<ITrackService>(Mocker.Resolve<TrackService>());
            Mocker.SetConstant<IMediaFileService>(Mocker.Resolve<MediaFileService>());
            Mocker.SetConstant<ITrackGroupingService>(Mocker.Resolve<TrackGroupingService>());
            Mocker.SetConstant<ICandidateService>(Mocker.Resolve<CandidateService>());

            // Augmentation only fills gaps from file and folder names; every synthetic tag is complete, so it is a no-op.
            Mocker.GetMock<IAugmentingService>();
        }

        /// <param name="remasterTaggedLibrary">The OWNED files carry another release's MBID and a remaster year (a library
        /// imported from a different pressing): the album match is imperfect but still accepted (distance in (0.15, 0.20]).</param>
        private void SeedLibrary(int trackCount, int? stillMissing, bool remasterTaggedLibrary = false)
        {
            _trackCount = trackCount;
            _stillMissing = stillMissing;
            _remasterTaggedLibrary = remasterTaggedLibrary;
            _metadata = Builder<ArtistMetadata>.CreateNew()
                .With(x => x.Id = 0)
                .With(x => x.Name = "Crescendarr Synthetic Band")
                .With(x => x.ForeignArtistId = ArtistMbid)
                .Build();
            Db.Insert(_metadata);

            var profile = new QualityProfile { Name = "Crescendarr fingerprint variance", Items = Qualities.QualityFixture.GetDefaultQualities(), Cutoff = Quality.FLAC.Id };
            Db.Insert(profile);

            var root = Path.Combine(TestFolderInfo.AppDataFolder, "crescendarr-fingerprint-variance");
            _artist = Builder<Artist>.CreateNew()
                .With(x => x.Id = 0)
                .With(x => x.ArtistMetadataId = _metadata.Id)
                .With(x => x.Path = Path.Combine(root, "library", "Crescendarr Synthetic Band"))
                .With(x => x.QualityProfileId = profile.Id)
                .With(x => x.QualityProfile = profile)
                .With(x => x.Metadata = _metadata)
                .Build();
            Db.Insert(_artist);

            var released = new DateTime(1995, 11, 7);
            _album = Builder<Album>.CreateNew()
                .With(x => x.Id = 0)
                .With(x => x.ArtistMetadataId = _metadata.Id)
                .With(x => x.ForeignAlbumId = AlbumMbid)
                .With(x => x.Title = "Synthetic Self-Titled")
                .With(x => x.CleanTitle = "syntheticselftitled")
                .With(x => x.ReleaseDate = released)
                .With(x => x.AlbumType = "Album")
                .With(x => x.SecondaryTypes = new List<SecondaryAlbumType>())
                .With(x => x.Genres = new List<string>())
                .With(x => x.Images = new List<MediaCover.MediaCover>())
                .With(x => x.Links = new List<Links>())
                .With(x => x.OldForeignAlbumIds = new List<string>())
                .With(x => x.Monitored = true)
                .With(x => x.Artist = _artist)
                .With(x => x.ArtistMetadata = _metadata)
                .Build();
            Db.Insert(_album);

            var release = Builder<AlbumRelease>.CreateNew()
                .With(x => x.Id = 0)
                .With(x => x.AlbumId = _album.Id)
                .With(x => x.ForeignReleaseId = ReleaseMbid)
                .With(x => x.Title = _album.Title)
                .With(x => x.Status = "Official")
                .With(x => x.Label = new List<string>())
                .With(x => x.Country = new List<string> { "United States" })
                .With(x => x.Disambiguation = "")
                .With(x => x.OldForeignReleaseIds = new List<string>())
                .With(x => x.ReleaseDate = released)
                .With(x => x.Media = new List<Medium> { new Medium { Number = 1, Name = "", Format = "CD" } })
                .With(x => x.TrackCount = _trackCount)
                .With(x => x.Monitored = true)
                .Build();
            Db.Insert(release);
            _releaseId = release.Id;

            _tracks = new Dictionary<int, Track>();
            _ownedTags = new Dictionary<string, ParsedTrackInfo>(StringComparer.Ordinal);
            for (var n = 1; n <= _trackCount; n++)
            {
                var owned = n != Added && n != _stillMissing;
                var fileId = 0;
                if (owned)
                {
                    var file = new TrackFile
                    {
                        Path = Path.Combine(_artist.Path, _album.Title, $"{n:00} - Synthetic Song {n}.flac"),
                        AlbumId = _album.Id,
                        Size = 30000000 + n,
                        Modified = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                        Quality = new QualityModel(Quality.FLAC),
                        Artist = new LazyLoaded<Artist>(_artist)
                    };
                    Db.Insert(file);
                    fileId = file.Id;
                }

                var track = Builder<Track>.CreateNew()
                    .With(x => x.Id = 0)
                    .With(x => x.ArtistMetadataId = _metadata.Id)
                    .With(x => x.AlbumReleaseId = _releaseId)
                    .With(x => x.TrackFileId = fileId)
                    .With(x => x.Title = $"Synthetic Song {n}")
                    .With(x => x.TrackNumber = n.ToString())
                    .With(x => x.AbsoluteTrackNumber = n)
                    .With(x => x.MediumNumber = 1)
                    .With(x => x.Duration = 240000 + (n * 1000))
                    .With(x => x.ForeignTrackId = Mbid("t", n))
                    .With(x => x.ForeignRecordingId = Mbid("r", n))
                    .With(x => x.OldForeignTrackIds = new List<string>())
                    .With(x => x.OldForeignRecordingIds = new List<string>())
                    .With(x => x.Explicit = false)
                    .With(x => x.Ratings = new Ratings())
                    .Build();
                Db.Insert(track);
                _tracks[n] = track;
                if (owned)
                {
                    var tags = Tags(n);
                    if (_remasterTaggedLibrary)
                    {
                        tags.ReleaseMBId = OtherReleaseMbid;
                        tags.Year = 2022;
                    }

                    _ownedTags[Path.Combine(_artist.Path, _album.Title, $"{n:00} - Synthetic Song {n}.flac")] = tags;
                }
            }

            Mocker.GetMock<IAudioTagService>().Setup(x => x.ReadTags(It.IsAny<string>())).Returns<string>(path => Copy(_ownedTags[path]));

            _downloadPath = Path.Combine(root, "downloads", "complete", "synthetic-release", $"{Added:00} - Synthetic Song {Added}.flac");
        }

        private static string Mbid(string kind, int n) => $"5b0e6c0e-55b4-4c36-a6ac-{(kind == "t" ? "1" : "2")}{n:00000000000}";

        // A different recording AcoustID links to the same audio (e.g. a remaster, or an ID MusicBrainz later merged).
        private static string OtherRecording(int n) => $"5b0e6c0e-55b4-4c36-a6ac-3{n:00000000000}";

        private ParsedTrackInfo Tags(int n)
        {
            return new ParsedTrackInfo
            {
                Title = $"Synthetic Song {n}",
                CleanTitle = $"Synthetic Song {n}",
                ArtistTitle = _metadata.Name,
                AlbumTitle = _album.Title,
                ArtistMBId = ArtistMbid,
                AlbumMBId = AlbumMbid,
                ReleaseMBId = ReleaseMbid,
                RecordingMBId = Mbid("r", n),
                TrackMBId = Mbid("t", n),
                TrackNumbers = new[] { n },
                DiscNumber = 1,
                DiscCount = 1,
                Year = 1995,
                Duration = TimeSpan.FromMilliseconds(240000 + (n * 1000)),
                Quality = new QualityModel(Quality.FLAC),
            };
        }

        private static ParsedTrackInfo Copy(ParsedTrackInfo t) => new ParsedTrackInfo
        {
            Title = t.Title, CleanTitle = t.CleanTitle, ArtistTitle = t.ArtistTitle, AlbumTitle = t.AlbumTitle, ArtistMBId = t.ArtistMBId, AlbumMBId = t.AlbumMBId,
            ReleaseMBId = t.ReleaseMBId, RecordingMBId = t.RecordingMBId, TrackMBId = t.TrackMBId, TrackNumbers = t.TrackNumbers.ToArray(), DiscNumber = t.DiscNumber,
            DiscCount = t.DiscCount, Year = t.Year, Duration = t.Duration, Quality = t.Quality,
        };

        private int Number(string path)
        {
            var name = Path.GetFileName(path);
            return int.Parse(name.Substring(0, 2));
        }

        /// <summary>Stock's fingerprint lookup as it can end on a given cycle: answered (AcoustID results set) or failed (nothing set).</summary>
        private void GivenFingerprinting(AllowFingerprinting allow, bool answered)
        {
            Mocker.GetMock<IConfigService>().Setup(x => x.AllowFingerprinting).Returns(allow);
            var lookup = Mocker.GetMock<IFingerprintingService>();
            lookup.Reset();
            lookup.Setup(x => x.IsSetup()).Returns(true);
            lookup.Setup(x => x.Lookup(It.IsAny<List<LocalTrack>>(), It.IsAny<double>()))
                .Callback<List<LocalTrack>, double>((tracks, threshold) =>
                {
                    if (!answered)
                    {
                        return;   // stock: "AcoustId API lookup failed" / HTTP error / timeout: logged, results left null
                    }

                    foreach (var t in tracks)
                    {
                        t.AcoustIdResults = new List<string> { OtherRecording(Number(t.Path)) };
                    }
                });
        }

        /// <summary>One observation cycle: fresh catalog objects and a fresh LocalTrack for the SAME downloaded bytes (same tags).</summary>
        private LocalAlbumRelease Cycle()
        {
            var release = Mocker.Resolve<IReleaseService>().GetRelease(_releaseId);
            var album = Mocker.Resolve<IAlbumService>().GetAlbum(_album.Id);
            album.ArtistMetadata = _metadata;
            release.Album = album;

            var local = new LocalTrack
            {
                Path = _downloadPath,
                Size = 31000000,
                Modified = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
                FileTrackInfo = Tags(Added),
                Quality = new QualityModel(Quality.FLAC),
            };

            var config = new ImportDecisionMakerConfig { Filter = FilterFilesType.None, NewDownload = true, SingleRelease = true, IncludeExisting = true, AddNewArtists = false };
            var identified = Mocker.Resolve<IdentificationService>()
                .Identify(new List<LocalTrack> { local }, new IdentificationOverrides { Artist = _artist, Album = album, AlbumRelease = release }, config);
            Assert.That(identified, Has.Count.EqualTo(1));
            var result = identified[0];
            result.NewDownload = true;   // exactly as ImportDecisionMaker (and Crescendarr) before the album specifications
            return result;
        }

        private static string Fingerprint(LocalAlbumRelease r) =>
            $"release={r.AlbumRelease.Id} existing=[{string.Join(",", r.ExistingTracks.Select(t => Path.GetFileName(t.Path)).OrderBy(p => p, StringComparer.Ordinal))}] " +
            $"mapping=[{string.Join(",", r.TrackMapping.Mapping.Select(m => Path.GetFileName(m.Key.Path) + "->" + m.Value.Item1.AbsoluteTrackNumber).OrderBy(p => p, StringComparer.Ordinal))}] " +
            $"missing=[{string.Join(",", r.TrackMapping.MBExtra.Select(t => t.AbsoluteTrackNumber))}] unmatched={r.TrackMapping.LocalExtra.Count} dist={r.Distance.NormalizedDistance():R}";

        [Test]
        public void without_fingerprinting_stock_identification_is_deterministic_across_cycles()
        {
            // Release selection, existing-file inclusion, track mapping and distance: five cycles, one answer.
            SeedLibrary(13, 13);
            GivenFingerprinting(AllowFingerprinting.Never, answered: true);
            var spec = Mocker.Resolve<CloseAlbumMatchSpecification>();
            var first = Cycle();
            TestContext.WriteLine("NEVER_CYCLE " + Fingerprint(first));
            Assert.That(first.AlbumRelease.Id, Is.EqualTo(_releaseId), "the forced monitored release is the only candidate");
            Assert.That(first.ExistingTracks, Has.Count.EqualTo(11), "all 11 owned files are included (IncludeExisting)");
            Assert.That(first.TrackMapping.MBExtra.Select(t => t.AbsoluteTrackNumber), Is.EqualTo(new[] { 13 }), "exactly the still-missing track is missing");
            Assert.That(spec.IsSatisfiedBy(first, null).Accepted, Is.True);
            for (var i = 0; i < 4; i++)
            {
                var again = Cycle();
                Assert.That(Fingerprint(again), Is.EqualTo(Fingerprint(first)), "unchanged bytes and library: identical identification");
                Assert.That(spec.IsSatisfiedBy(again, null).Accepted, Is.True);
            }

            Mocker.GetMock<IFingerprintingService>().Verify(x => x.Lookup(It.IsAny<List<LocalTrack>>(), It.IsAny<double>()), Times.Never());
        }

        [TestCase(AllowFingerprinting.NewFiles)]
        [TestCase(AllowFingerprinting.AllFiles)]   // the production setting
        public void partial_set_stock_fingerprint_outcome_alone_flips_close_album_match(AllowFingerprinting allow)
        {
            SeedLibrary(13, 13);
            AssertFlip(allow, "PARTIAL");
        }

        [TestCase(AllowFingerprinting.NewFiles)]
        [TestCase(AllowFingerprinting.AllFiles)]
        public void completing_set_with_clean_tags_is_never_fingerprinted_and_stable(AllowFingerprinting allow)
        {
            // 12 tracks, 11 owned, the one missing track downloaded, every tag clean: stock's ShouldFingerprint is false, so
            // the verdict cannot depend on AcoustID. A production flip in this shape requires an imperfect match.
            SeedLibrary(12, null);
            var spec = Mocker.Resolve<CloseAlbumMatchSpecification>();
            GivenFingerprinting(allow, answered: false);
            var failed = Cycle();
            GivenFingerprinting(allow, answered: true);
            var answered = Cycle();
            TestContext.WriteLine($"COMPLETING_CLEAN_{allow} " + Fingerprint(answered));
            Mocker.GetMock<IFingerprintingService>().Verify(x => x.Lookup(It.IsAny<List<LocalTrack>>(), It.IsAny<double>()), Times.Never(), "a clean complete match is not fingerprinted");
            Assert.That(answered.TrackMapping.MBExtra, Is.Empty);
            Assert.That(Fingerprint(answered), Is.EqualTo(Fingerprint(failed)));
            Assert.That(spec.IsSatisfiedBy(failed, null).Accepted && spec.IsSatisfiedBy(answered, null).Accepted, Is.True);
        }

        [TestCase(AllowFingerprinting.NewFiles)]
        [TestCase(AllowFingerprinting.AllFiles)]
        public void completing_set_with_an_imperfect_library_match_flips_on_the_fingerprint_outcome(AllowFingerprinting allow)
        {
            // The reported album's shape, with owned files tagged from another pressing (release MBID, remaster year): the
            // match is accepted but above stock's 0.15 fingerprint trigger, so the lookup outcome decides the verdict.
            SeedLibrary(12, null, remasterTaggedLibrary: true);
            AssertFlip(allow, "COMPLETING_IMPERFECT");
        }

        private void AssertFlip(AllowFingerprinting allow, string label)
        {
            var spec = Mocker.Resolve<CloseAlbumMatchSpecification>();

            // Cycle 1: stock decides to fingerprint, the lookup fails (timeout, HTTP error, rate limit): logged and ignored.
            GivenFingerprinting(allow, answered: false);
            var ready = Cycle();
            var readyVerdict = spec.IsSatisfiedBy(ready, null);
            TestContext.WriteLine($"{label}_{allow}_LOOKUP_FAILED " + Fingerprint(ready) + " accepted=" + readyVerdict.Accepted);
            Mocker.GetMock<IFingerprintingService>().Verify(x => x.Lookup(It.IsAny<List<LocalTrack>>(), It.IsAny<double>()), Times.AtLeastOnce(),
                "stock attempts fingerprinting for this NEW download");
            Assert.That(readyVerdict.Accepted, Is.True, "lookup failed: CloseAlbumMatch accepts (Ready)");
            Assert.That(ready.LocalTracks.Concat(ready.ExistingTracks).All(t => t.AcoustIdResults == null), Is.True, "a failed lookup leaves no acoustic evidence on any file");

            // Cycle 2: same bytes, same library, same catalog; the lookup answers with recordings other than the catalog's.
            GivenFingerprinting(allow, answered: true);
            var blocked = Cycle();
            var blockedVerdict = spec.IsSatisfiedBy(blocked, null);
            TestContext.WriteLine($"{label}_{allow}_LOOKUP_ANSWERED " + Fingerprint(blocked) + " accepted=" + blockedVerdict.Accepted + " reason=" + blockedVerdict.Reason);
            Assert.That(blockedVerdict.Accepted, Is.False, "lookup answered: CloseAlbumMatch rejects (Blocked)");
            Assert.That(blockedVerdict.Reason, Does.StartWith("Album match is not close enough"));
            Assert.That(blocked.LocalTracks.Concat(blocked.ExistingTracks).All(t => t.AcoustIdResults != null), Is.True, "the owned files were fingerprinted too");

            // Everything except the fingerprint outcome is identical: release, existing files, mapping, missing tracks.
            static string Shape(string fingerprint) => fingerprint.Substring(0, fingerprint.IndexOf(" dist=", StringComparison.Ordinal));
            Assert.That(Shape(Fingerprint(blocked)), Is.EqualTo(Shape(Fingerprint(ready))));
            Assert.That(blocked.Distance.NormalizedDistance(), Is.GreaterThan(ready.Distance.NormalizedDistance()));

            // Cycle 3: the lookup fails again: Ready again. Ready -> Blocked -> Ready on unchanged inputs.
            GivenFingerprinting(allow, answered: false);
            var readyAgain = Cycle();
            Assert.That(spec.IsSatisfiedBy(readyAgain, null).Accepted, Is.True, "lookup failed again: Ready again");
            Assert.That(Fingerprint(readyAgain), Is.EqualTo(Fingerprint(ready)));
        }
    }
}
