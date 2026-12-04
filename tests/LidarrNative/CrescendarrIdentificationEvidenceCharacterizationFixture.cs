// M29, source-pinned characterization (Lidarr v3.1.6.5079). It runs STOCK CloseAlbumMatchSpecification on synthetic
// distances shaped like the production cases and feeds stock's REAL rejection text to Crescendarr's diagnosis parser,
// so the parser is proven against the host's own wording and number formatting, not against strings we typed.
// It also runs Crescendarr's real StockQualityPolicy source against stock's QualityModelComparer for Unknown quality.
using System.Collections.Generic;
using System.Linq;
using Crescendarr.Core.Policies;
using Crescendarr.Core.Preview;
using NUnit.Framework;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.MediaFiles.TrackImport;
using NzbDrone.Core.MediaFiles.TrackImport.Identification;
using NzbDrone.Core.MediaFiles.TrackImport.Specifications;
using NzbDrone.Core.Music;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Plugins.Crescendarr;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.MediaFiles
{
    [TestFixture]
    public class CrescendarrIdentificationEvidenceCharacterizationFixture : CoreTest<CloseAlbumMatchSpecification>
    {
        private const string Release = "813c4748-d6a5-4e9d-aedb-054b4a0cc776";

        private static LocalAlbumRelease Album(Distance album, params Distance[] tracks)
        {
            return new LocalAlbumRelease
            {
                NewDownload = true,
                Distance = album,
                AlbumRelease = new AlbumRelease { ForeignReleaseId = Release },
                LocalTracks = tracks.Select((d, i) => new LocalTrack { Path = $"/downloads/synthetic/{i + 1:00}.mp3", Distance = d }).ToList(),
            };
        }

        private static Distance CleanTrack()
        {
            var d = new Distance();
            d.AddString("track_title", "Sprinter", "Sprinter");
            return d;
        }

        [Test]
        public void sprinter_shaped_rejection_is_parsed_as_weak_host_match_on_the_same_release()
        {
            // Collaborative tag credit vs the single library artist, plus country and label disagreement (as reported: 72% vs 80%).
            var album = new Distance();
            album.AddString("artist", "Dave X Central Cee", "Dave");
            album.AddString("album", "Sprinter", "Sprinter");
            album.AddEquality("country", "United Kingdom", new List<string> { "[Worldwide]" });
            album.AddEquality("label", "Some Label", new List<string> { "Live Yours" });
            var decision = Subject.IsSatisfiedBy(Album(album, CleanTrack()), null);

            Assert.That(decision.Accepted, Is.False, "stock rejects this album match");
            TestContext.WriteLine("STOCK_REJECTION " + decision.Reason);
            Assert.That(IdentificationDiagnoser.IsIdentificationRejection(decision.Reason), Is.True);
            var diagnosis = IdentificationDiagnoser.Diagnose(Release, Release, "Sprinter", new[] { decision.Reason });
            Assert.That(diagnosis.Category, Is.EqualTo(IdentificationCategory.WeakHostMatch));
            Assert.That(diagnosis.EditionDiffers, Is.False);
            Assert.That(diagnosis.DifferingComponents, Is.EquivalentTo(new[] { "artist", "country", "label" }));
            Assert.That(diagnosis.AlbumMatchRequiredPercent, Is.EqualTo(80));
            Assert.That(diagnosis.AlbumMatchPercent, Is.EqualTo((1 - album.NormalizedDistance()) * 100).Within(0.06));
        }

        [Test]
        public void interlude_shaped_worst_track_rejection_is_parsed()
        {
            var album = new Distance();
            album.AddString("album", "Everyday Life", "Everyday Life");
            var interlude = new Distance();
            interlude.AddString("track_title", "G", "Sunrise/Sunset Interlude #1");
            var decision = Subject.IsSatisfiedBy(Album(album, CleanTrack(), interlude), null);

            Assert.That(decision.Accepted, Is.False, "stock rejects the worst track");
            TestContext.WriteLine("STOCK_REJECTION " + decision.Reason);
            var diagnosis = IdentificationDiagnoser.Diagnose("a51b5f7c-7023-42c6-b4ef-538821ea841a", "549cc3b6-b57e-4b4c-8ed8-5442cdb37c79", "Everyday Life", new[] { decision.Reason });
            Assert.That(diagnosis.Category, Is.EqualTo(IdentificationCategory.WeakHostMatch));
            Assert.That(diagnosis.EditionDiffers, Is.True);
            Assert.That(diagnosis.WorstTrackRequiredPercent, Is.EqualTo(60));
            Assert.That(diagnosis.WorstTrackMatchPercent, Is.EqualTo((1 - interlude.NormalizedDistance()) * 100).Within(0.06));
            Assert.That(diagnosis.DifferingComponents, Does.Contain("track title"));
        }

        [Test]
        public void accepted_match_produces_no_identification_rejection()
        {
            var album = new Distance();
            album.AddString("album", "Toxicity", "Toxicity");
            var decision = Subject.IsSatisfiedBy(Album(album, CleanTrack()), null);
            Assert.That(decision.Accepted, Is.True);
            Assert.That(IdentificationDiagnoser.Diagnose(Release, Release, null, new string[0]).Category, Is.EqualTo(IdentificationCategory.Identified));
        }

        [Test]
        public void stock_import_decision_is_approved_exactly_when_it_has_no_rejection()
        {
            // M29 review: Crescendarr's positive-acceptance rule relies on stock never producing an unapproved decision
            // without a rejection. Pin that invariant on the real type.
            var clean = new ImportDecision<LocalTrack>(new LocalTrack());
            Assert.That(clean.Approved, Is.True);
            Assert.That(clean.Rejections, Is.Empty);

            var qualityOnly = new ImportDecision<LocalTrack>(new LocalTrack(), new Rejection(HostAdapterPrefix));
            Assert.That(qualityOnly.Approved, Is.False, "a quality-only rejection is still a rejection: Crescendarr's exception is explicit");
            Assert.That(qualityOnly.Rejections, Has.Count.EqualTo(1));

            var later = new ImportDecision<LocalTrack>(new LocalTrack());
            later.Reject(new Rejection("Album match is not close enough: 33.3 % vs 80 %"));
            Assert.That(later.Approved, Is.False);

            var setter = typeof(ImportDecision<LocalTrack>).GetProperty(nameof(ImportDecision<LocalTrack>.Rejections)).GetSetMethod(nonPublic: false);
            Assert.That(setter, Is.Null, "the rejection list cannot be replaced from outside");
        }

        // Exact stock UpgradeSpecification prefix, mirrored from HostAdapter.StockNotAnUpgrade (that file is not staged here).
        private const string HostAdapterPrefix = "Not an upgrade for existing track file(s)";

        [Test]
        public void stock_ranks_unknown_quality_lowest_but_crescendarr_never_compares_it()
        {
            var profile = new QualityProfile
            {
                UpgradeAllowed = true,
                Cutoff = Quality.FLAC.Id,
                Items = new List<QualityProfileQualityItem>
                {
                    new QualityProfileQualityItem { Quality = Quality.Unknown, Allowed = true },
                    new QualityProfileQualityItem { Quality = Quality.MP3_256, Allowed = true },
                    new QualityProfileQualityItem { Quality = Quality.MP3_320, Allowed = true },
                    new QualityProfileQualityItem { Quality = Quality.FLAC, Allowed = true },
                },
            };
            var unknown = new QualityModel(Quality.Unknown);
            var mp3 = new QualityModel(Quality.MP3_320);
            var lower = new QualityModel(Quality.MP3_256);

            // Stock alone would call MP3-320 an upgrade over a file whose quality it does not know.
            Assert.That(new QualityModelComparer(profile).Compare(mp3, unknown), Is.GreaterThan(0));

            var tokens = new[] { unknown, mp3, lower }.ToDictionary(StockQualityPolicy.Token);
            var policy = new StockQualityPolicy(profile, tokens);
            Assert.That(policy.Compare(1, StockQualityPolicy.Token(mp3), StockQualityPolicy.Token(unknown)), Is.EqualTo(IncomingQuality.Incomparable));
            Assert.That(policy.Compare(1, StockQualityPolicy.Token(unknown), StockQualityPolicy.Token(mp3)), Is.EqualTo(IncomingQuality.Incomparable));
            Assert.That(policy.Compare(1, StockQualityPolicy.Token(mp3), StockQualityPolicy.Token(lower)), Is.EqualTo(IncomingQuality.StrictlyPreferred), "control");
        }
    }
}
