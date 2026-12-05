// M31a, source-pinned characterization (Lidarr v3.1.6.5079), disposable SQLite DbTest and synthetic rows only.
// 1. Pins the design §4 claim that ONE stock deletion of a TrackFile shared by an album track and a single track detaches
//    BOTH tracks (stock TrackRepository.DetachTrackFile is global): sharing one file across releases is not durable.
// 2. Runs Crescendarr's real ProfileRanking source against stock's QualityModelComparer and a stock default profile.
// 3. Compiles and runs the pure recording inventory inside Lidarr's own test project with that ranking.
// No filesystem audio, daemon, NAS, downloader or production library is touched.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Crescendarr.Core.Policies;
using Crescendarr.Core.Recordings;
using FizzWare.NBuilder;
using NUnit.Framework;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Music;
using NzbDrone.Core.Plugins.Crescendarr;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.MediaFiles
{
    [TestFixture]
    public class CrescendarrRecordingInventoryCharacterizationFixture : DbTest
    {
        private const string Recording = "00000001-0000-4000-8000-000000000001";

        [Test]
        public void one_stock_detach_of_a_shared_trackfile_unlinks_the_album_and_the_single_track()
        {
            var metadata = Builder<ArtistMetadata>.CreateNew().With(x => x.Id = 0).With(x => x.Name = "Crescendarr M31 Artist")
                .With(x => x.ForeignArtistId = "e3831092-5f8a-474f-81ce-c674c198ed42").Build();
            Db.Insert(metadata);

            AlbumRelease Release(string album, string release, string type)
            {
                var a = Builder<Album>.CreateNew().With(x => x.Id = 0).With(x => x.ArtistMetadataId = metadata.Id).With(x => x.ForeignAlbumId = album)
                    .With(x => x.Title = type).With(x => x.CleanTitle = type.ToLowerInvariant()).With(x => x.AlbumType = type)
                    .With(x => x.SecondaryTypes = new List<SecondaryAlbumType>()).With(x => x.Genres = new List<string>())
                    .With(x => x.Images = new List<MediaCover.MediaCover>()).With(x => x.Links = new List<Links>())
                    .With(x => x.OldForeignAlbumIds = new List<string>()).With(x => x.Monitored = true).Build();
                Db.Insert(a);
                var r = Builder<AlbumRelease>.CreateNew().With(x => x.Id = 0).With(x => x.AlbumId = a.Id).With(x => x.ForeignReleaseId = release)
                    .With(x => x.Monitored = true).With(x => x.OldForeignReleaseIds = new List<string>()).With(x => x.Label = new List<string>())
                    .With(x => x.Country = new List<string>()).With(x => x.Media = new List<Medium>()).Build();
                Db.Insert(r);
                return r;
            }

            var album = Release("ab00b892-e938-44a8-963e-1ca9b447f110", "d492bb80-c3ed-4c32-86c0-f14b05809ae4", "Album");
            var single = Release("a8e6e7cc-36c1-43b1-b102-24b16df04507", "07d63f6a-4650-4c3b-9de2-c3cd00b36425", "Single");
            var file = Builder<TrackFile>.CreateNew().With(x => x.Id = 0).With(x => x.AlbumId = album.AlbumId)
                .With(x => x.Path = Path.Combine(TestFolderInfo.AppDataFolder, "crescendarr-m31", "01.flac")).With(x => x.Quality = new QualityModel(Quality.FLAC)).Build();
            Db.Insert(file);

            Track Insert(AlbumRelease release, string foreignTrack)
            {
                var t = Builder<Track>.CreateNew().With(x => x.Id = 0).With(x => x.AlbumReleaseId = release.Id).With(x => x.ArtistMetadataId = metadata.Id)
                    .With(x => x.ForeignRecordingId = Recording).With(x => x.ForeignTrackId = foreignTrack).With(x => x.OldForeignRecordingIds = new List<string>())
                    .With(x => x.OldForeignTrackIds = new List<string>()).With(x => x.TrackFileId = file.Id).With(x => x.MediumNumber = 1).Build();
                Db.Insert(t);
                return t;
            }

            var albumTrack = Insert(album, "10000000-0000-4000-8000-000000000001");
            var singleTrack = Insert(single, "10000000-0000-4000-8000-000000000002");
            var tracks = Mocker.Resolve<TrackRepository>();
            Assert.That(tracks.GetTracksByFileId(file.Id).Select(t => t.Id), Is.EquivalentTo(new[] { albumTrack.Id, singleTrack.Id }), "one file, two releases");

            tracks.DetachTrackFile(file.Id);   // what stock runs on TrackFileDeletedEvent (e.g. an upgrade of EITHER release)

            var after = tracks.Get(new[] { albumTrack.Id, singleTrack.Id }).ToList();
            TestContext.WriteLine("M31_SHARED_FILE_DETACH " + string.Join(",", after.Select(t => $"{t.Id}:{t.TrackFileId}")));
            Assert.That(after.All(t => t.TrackFileId == 0), Is.True, "stock detaches BOTH releases' tracks: one shared file is not a durable dedup mechanism");
        }

        [Test]
        public void profile_ranking_uses_stock_comparer_and_never_ranks_unknown_or_out_of_profile_quality()
        {
            var profile = new QualityProfile
            {
                Name = "Crescendarr M31 synthetic",
                UpgradeAllowed = false,   // ranking copies must not depend on the upgrade switch
                Cutoff = Quality.FLAC.Id,
                Items = new List<QualityProfileQualityItem>
                {
                    new QualityProfileQualityItem { Quality = Quality.MP3_192, Allowed = true },
                    new QualityProfileQualityItem { Quality = Quality.MP3_320, Allowed = true },
                    new QualityProfileQualityItem { Quality = Quality.FLAC, Allowed = true },
                    new QualityProfileQualityItem { Quality = Quality.FLAC_24, Allowed = true },
                },
            };
            var models = new[] { Quality.MP3_192, Quality.MP3_320, Quality.FLAC, Quality.FLAC_24, Quality.Unknown, Quality.MP3_256 }
                .Select(q => new QualityModel(q)).ToList();
            var tokens = models.ToDictionary(StockQualityPolicy.Token);
            string T(Quality q) => StockQualityPolicy.Token(models.Single(m => m.Quality == q));
            var ranking = new ProfileRanking(new Dictionary<string, QualityProfile> { ["p"] = profile }, tokens);

            Assert.That(ranking.Compare("p", T(Quality.FLAC), T(Quality.MP3_320)), Is.EqualTo(IncomingQuality.StrictlyPreferred));
            Assert.That(ranking.Compare("p", T(Quality.MP3_320), T(Quality.FLAC)), Is.EqualTo(IncomingQuality.Inferior));
            Assert.That(ranking.Compare("p", T(Quality.FLAC_24), T(Quality.FLAC)), Is.EqualTo(IncomingQuality.StrictlyPreferred), "the profile ranks 24-bit higher");
            Assert.That(ranking.Compare("p", T(Quality.FLAC), T(Quality.FLAC)), Is.EqualTo(IncomingQuality.Equal));
            Assert.That(ranking.Compare("p", T(Quality.Unknown), T(Quality.MP3_192)), Is.EqualTo(IncomingQuality.Incomparable), "Unknown is never ranked");
            Assert.That(ranking.Compare("p", T(Quality.MP3_256), T(Quality.MP3_192)), Is.EqualTo(IncomingQuality.Incomparable), "a quality outside the profile is never ranked");
            Assert.That(ranking.Compare("missing", T(Quality.FLAC), T(Quality.MP3_192)), Is.EqualTo(IncomingQuality.Incomparable));

            // The pure inventory, compiled inside Lidarr's test project, with the stock-backed ranking.
            var input = new InventoryInput(
                ImmutableArray.Create(
                    new CatalogAlbum(1, 1, "A", "Album", "a", "Album", ImmutableArray<string>.Empty, true, 10, "r1", "p"),
                    new CatalogAlbum(2, 1, "A", "Single", "s", "Single", ImmutableArray<string>.Empty, true, 20, "r2", "p")),
                ImmutableArray.Create(
                    new CatalogTrack(1, 1, 10, true, Recording, ImmutableArray<string>.Empty, "Song", 1, 1, 200000, 101),
                    new CatalogTrack(2, 2, 20, true, Recording, ImmutableArray<string>.Empty, "Song", 1, 1, 200000, 102)),
                ImmutableArray.Create(
                    new CatalogFile(101, 1, "/m/a/01.flac", 30, "FLAC", T(Quality.FLAC), new DateTime(2024, 1, 1), false),
                    new CatalogFile(102, 2, "/m/s/01.mp3", 10, "MP3-320", T(Quality.MP3_320), new DateTime(2024, 1, 1), false)),
                new Dictionary<int, Availability> { [101] = Availability.Available, [102] = Availability.Available });
            var result = RecordingInventory.Build(input, ranking);
            Assert.That(result.Releases.Single(r => r.AlbumId == 2).Verdict, Is.EqualTo(ReleaseVerdict.CatalogRedundantWithCopies));
            Assert.That(result.Groups.Single().PreferredFileId, Is.EqualTo(101));
            Assert.That(result.Space.TheoreticalBytes, Is.EqualTo(10));
            Assert.That(result.Space.TagVerifiedCandidateBytes, Is.EqualTo(0));
        }
    }
}
