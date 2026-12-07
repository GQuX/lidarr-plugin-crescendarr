// Production-like IDENTITY fixtures (scenario "identity"): ordinary downloads as they really arrive, not idealized ones.
// Test harness only (disposable CI). Catalog rows are inserted directly (MusicBrainz cannot be reached); audio is
// synthetic and tagged with Lidarr's own AudioTag writer.
//
// "Crescendarr Identity Album": monitored 10-track digital release; a 12-track DELUXE sibling edition shares recordings
// 1-10 (own release-track IDs) and adds two bonus recordings. Track 9's recording has a merged (old) MusicBrainz ID.
// Owned: tracks 1-5 (MP3-192). Missing: 6-10.
// "Crescendarr Multidisc Album": monitored 2 x 4-track release. Owned: disc 1. Missing: disc 2.
using NLog;
using NzbDrone.Core.Extras.Files;
using NzbDrone.Core.Extras.Lyrics;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Music;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Profiles.Metadata;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.RootFolders;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Threading;
using System;

namespace NzbDrone.Core.Plugins.CrescendarrFixtureSeeder
{
    public sealed partial class CrescendarrSeedFixtureExecutor
    {
        public const string IdentityAlbumTitle = "Crescendarr Identity Album";
        public const string IdentityDeluxeTitle = "Crescendarr Identity Album (Deluxe)";
        public const string IdentityGroupMbid = "a1f0c3d2-1111-4a5b-9c8d-000000000001";
        public const string IdentityReleaseMbid = "a1f0c3d2-1111-4a5b-9c8d-000000000002";
        public const string IdentityDeluxeMbid = "a1f0c3d2-1111-4a5b-9c8d-000000000003";
        public const string MultidiscTitle = "Crescendarr Multidisc Album";
        public const string MultidiscGroupMbid = "a1f0c3d2-2222-4a5b-9c8d-000000000001";
        public const string MultidiscReleaseMbid = "a1f0c3d2-2222-4a5b-9c8d-000000000002";

        private static readonly string[] IdentityTitles =
            { "Amber Signal", "Copper Hollow", "Northern Static", "Glass Meridian", "Paper Lanterns", "Quiet Engine", "Silver Thread", "Harbor Lights", "Velvet Circuit", "Last Orbit" };
        private static readonly string[] BonusTitles = { "Hidden Frequency", "Afterglow (Demo)" };
        // Production condition (sanitized): a monitored release whose recording appears TWICE (a reprise with the same
        // recording and title), two near-identical interludes, and a live version of a studio track.
        public const string DupTitle = "Crescendarr Duplicate Recording Album";
        public const string DupGroupMbid = "a1f0c3d2-3333-4a5b-9c8d-000000000001";
        public const string DupReleaseMbid = "a1f0c3d2-3333-4a5b-9c8d-000000000002";
        private static readonly string[] DupTitles = { "Opening Bell", "Signal Fire", "Interlude (Part 1)", "Interlude (Part 2)", "Signal Fire (Live)", "Signal Fire" };
        private static readonly double[] DupSeconds = { 27, 33, 30, 30, 45, 33 };
        private static readonly int[] DupRecording = { 1, 2, 3, 4, 5, 2 };   // track 6 is the SAME recording as track 2

        private static readonly string[] DiscTitles = { "Opening Tide", "Lantern Road", "Iron Garden", "Slow Comet", "Second Dawn", "Mirror Lake", "Dust Choir", "Final Bell" };

        private static double IdentitySeconds(int i) => 24 + 3 * i;

        private sealed record Spec(string File, string Title, int Track, int Disc, int DiscCount, double Seconds, bool Flac,
            string Recording = null, string ReleaseTrack = null, string Release = null, string Artist = null, string Album = null);

        private object SeedIdentity(Artist artist, ArtistMetadata metadata, QualityProfile profile, string prepared)
        {
            // ---------------------------------------------------------------- catalog: identity album (+ deluxe sibling)
            var album = InsertAlbum(metadata, IdentityGroupMbid, IdentityAlbumTitle);
            var durations = Enumerable.Range(1, 12).ToDictionary(i => i, i => { SyntheticFlac(IdentitySeconds(i), out var ms); return ms; });
            var main = InsertRelease(album, IdentityReleaseMbid, IdentityAlbumTitle, true, 1, 10, durations.Where(d => d.Key <= 10).Sum(d => d.Value));
            var deluxe = InsertRelease(album, IdentityDeluxeMbid, IdentityDeluxeTitle, false, 1, 12, durations.Values.Sum());
            Track T(AlbumRelease r, int i, string trackId, string recording, string title, int medium, int position, int duration, List<string> old = null) => new Track
            {
                ForeignTrackId = trackId, OldForeignTrackIds = new List<string>(), ForeignRecordingId = recording, OldForeignRecordingIds = old ?? new List<string>(),
                AlbumReleaseId = r.Id, ArtistMetadataId = metadata.Id, TrackNumber = position.ToString(), AbsoluteTrackNumber = position, Title = title,
                Duration = duration, Explicit = false, Ratings = new Ratings(), MediumNumber = medium, TrackFileId = 0
            };
            string Rec(int i) => i <= 10 ? Uuid(30, i) : Uuid(33, i);
            _tracks.InsertMany(Enumerable.Range(1, 10).Select(i => T(main, i, Uuid(31, i), Rec(i), IdentityTitles[i - 1], 1, i, durations[i],
                i == 9 ? new List<string> { Uuid(39, 9) } : null)).ToList());
            _tracks.InsertMany(Enumerable.Range(1, 12).Select(i => T(deluxe, i, Uuid(32, i), Rec(i), i <= 10 ? IdentityTitles[i - 1] : BonusTitles[i - 11], 1, i, durations[i])).ToList());
            var mainTracks = _tracks.GetTracksByRelease(main.Id).OrderBy(t => t.AbsoluteTrackNumber).ToList();
            var owned = new List<object>();
            album.Artist = artist;
            main.Album = album;
            foreach (var track in mainTracks.Where(t => t.AbsoluteTrackNumber <= 5))
            {
                owned.Add(Own(artist, album, main, track, new Spec(null, track.Title, track.AbsoluteTrackNumber, 1, 1, IdentitySeconds(track.AbsoluteTrackNumber), false,
                    track.ForeignRecordingId, track.ForeignTrackId, IdentityReleaseMbid, ArtistMbid, IdentityAlbumTitle)));
            }

            // ---------------------------------------------------------------- catalog: two-disc album
            var disc = InsertAlbum(metadata, MultidiscGroupMbid, MultidiscTitle);
            var discDurations = Enumerable.Range(1, 8).ToDictionary(i => i, i => { SyntheticFlac(IdentitySeconds(i) + 1, out var ms); return ms; });
            var discRelease = InsertRelease(disc, MultidiscReleaseMbid, MultidiscTitle, true, 2, 8, discDurations.Values.Sum());
            _tracks.InsertMany(Enumerable.Range(1, 8).Select(i => T(discRelease, i, Uuid(41, i), Uuid(40, i), DiscTitles[i - 1], i <= 4 ? 1 : 2, i <= 4 ? i : i - 4, discDurations[i])).ToList());
            var discTracks = _tracks.GetTracksByRelease(discRelease.Id).OrderBy(t => t.MediumNumber).ThenBy(t => t.AbsoluteTrackNumber).ToList();
            disc.Artist = artist;
            discRelease.Album = disc;
            foreach (var track in discTracks.Where(t => t.MediumNumber == 1))
            {
                var n = track.AbsoluteTrackNumber;
                owned.Add(Own(artist, disc, discRelease, track, new Spec(null, track.Title, n, 1, 2, IdentitySeconds(n) + 1, false,
                    track.ForeignRecordingId, track.ForeignTrackId, MultidiscReleaseMbid, ArtistMbid, MultidiscTitle)));
            }

            // ---------------------------------------------------------------- catalog: duplicated recording on the monitored release
            var dup = InsertAlbum(metadata, DupGroupMbid, DupTitle);
            var dupDurations = Enumerable.Range(1, 6).ToDictionary(i => i, i => { SyntheticFlac(DupSeconds[i - 1], out var ms); return ms; });
            var dupRelease = InsertRelease(dup, DupReleaseMbid, DupTitle, true, 1, 6, dupDurations.Values.Sum());
            _tracks.InsertMany(Enumerable.Range(1, 6).Select(i => T(dupRelease, i, Uuid(51, i), Uuid(50, DupRecording[i - 1]), DupTitles[i - 1], 1, i, dupDurations[i])).ToList());
            var dupTracks = _tracks.GetTracksByRelease(dupRelease.Id).OrderBy(t => t.AbsoluteTrackNumber).ToList();
            dup.Artist = artist;
            dupRelease.Album = dup;
            foreach (var track in dupTracks.Where(t => t.AbsoluteTrackNumber <= 2))
            {
                var n = track.AbsoluteTrackNumber;
                owned.Add(Own(artist, dup, dupRelease, track, new Spec(null, track.Title, n, 1, 1, DupSeconds[n - 1], false,
                    track.ForeignRecordingId, track.ForeignTrackId, DupReleaseMbid, ArtistMbid, DupTitle)));
            }

            // ---------------------------------------------------------------- downloads (as they really arrive)
            var cases = new Dictionary<string, List<Spec>>(StringComparer.Ordinal);
            List<Spec> Album10(Func<int, Spec> make) => Enumerable.Range(1, 10).Select(make).ToList();
            Spec Plain(int i, bool flac = true) => new($"{i:D2} - {IdentityTitles[i - 1]}.{(flac ? "flac" : "mp3")}", IdentityTitles[i - 1], i, 1, 1, IdentitySeconds(i), flac, Album: IdentityAlbumTitle);
            Spec Full(int i) => Plain(i, false) with { Recording = Rec(i), ReleaseTrack = Uuid(31, i), Release = IdentityReleaseMbid, Artist = ArtistMbid };

            cases["untagged flac"] = Album10(i => Plain(i));                                                 // Toxicity-like
            cases["recording ids only"] = Album10(i => Plain(i, false) with { Recording = Rec(i) });          // partially tagged
            cases["full tags"] = Album10(Full);                                                                // control: strict
            cases["wrong ids"] = Album10(i => i == 6 ? Full(6) with { Recording = Rec(7), ReleaseTrack = Uuid(31, 7) }
                                                 : i == 7 ? Full(7) with { Recording = Rec(6), ReleaseTrack = Uuid(31, 6) } : Full(i));
            cases["merged id"] = Album10(i => i == 9 ? Plain(9) with { Recording = Uuid(39, 9) } : Plain(i));
            cases["deluxe tagged"] = Enumerable.Range(1, 12).Select(i => new Spec($"{i:D2} - {(i <= 10 ? IdentityTitles[i - 1] : BonusTitles[i - 11])}.flac",
                i <= 10 ? IdentityTitles[i - 1] : BonusTitles[i - 11], i, 1, 1, IdentitySeconds(i), true, Rec(i), Uuid(32, i), IdentityDeluxeMbid, ArtistMbid, IdentityDeluxeTitle)).ToList();
            cases["deluxe untagged"] = cases["deluxe tagged"].Select(s => s with { Recording = null, ReleaseTrack = null, Release = null, Artist = null }).ToList();
            // The title exists ONLY in the file name (no title tag): stock fills it from the name; it is not embedded evidence.
            cases["filename only"] = Album10(i => Plain(i) with { Title = null });
            // Sibling edition with release-track IDs that do not belong to the recording they claim (6 and 7 swapped).
            cases["deluxe wrong track ids"] = cases["deluxe tagged"].Select(s => s.Track == 6 ? s with { ReleaseTrack = Uuid(32, 7) }
                                                                         : s.Track == 7 ? s with { ReleaseTrack = Uuid(32, 6) } : s).ToList();
            cases["incomplete"] = Enumerable.Range(6, 3).Select(i => Plain(i)).ToList();
            cases["remix"] = Album10(i => Plain(i) with { File = $"{i:D2} - {IdentityTitles[i - 1]} (Club Remix).flac", Title = IdentityTitles[i - 1] + " (Club Remix)", Seconds = IdentitySeconds(i) + 40 });
            cases["duplicate"] = Album10(i => Plain(i)).Append(Plain(7) with { File = "07 - Silver Thread (alternate take).flac" }).ToList();
            cases["multidisc per-disc"] = Enumerable.Range(1, 8).Select(i => new Spec($"{(i <= 4 ? 1 : 2)}-{(i <= 4 ? i : i - 4):D2} - {DiscTitles[i - 1]}.flac", DiscTitles[i - 1],
                i <= 4 ? i : i - 4, i <= 4 ? 1 : 2, 2, IdentitySeconds(i) + 1, true, Album: MultidiscTitle)).ToList();
            cases["multidisc absolute"] = Enumerable.Range(1, 8).Select(i => new Spec($"{i:D2} - {DiscTitles[i - 1]}.flac", DiscTitles[i - 1], i, 0, 0, IdentitySeconds(i) + 1, true, Album: MultidiscTitle)).ToList();

            // Untagged; file 4 carries no track number (excluded, and plausibly track 3 OR 4: both are contested).
            cases["duplicate recording"] = Enumerable.Range(1, 6).Select(i => new Spec($"{i:D2} - {DupTitles[i - 1]}.flac", DupTitles[i - 1],
                i == 4 ? 0 : i, 1, 1, DupSeconds[i - 1], true, Album: DupTitle)).ToList();

            var downloads = new List<object>();
            foreach (var (name, specs) in cases)
            {
                var folder = Path.Combine(prepared, $"{(name.StartsWith("multidisc", StringComparison.Ordinal) ? MultidiscTitle : name == "duplicate recording" ? DupTitle : IdentityAlbumTitle)} [{name}]");
                Directory.CreateDirectory(folder);
                foreach (var spec in specs) WriteAudio(Path.Combine(folder, spec.File), spec);
                downloads.Add(new { name, folder = Path.GetFileName(folder), files = specs.Count });
            }

            return new { albumId = album.Id, releaseId = main.Id, deluxeId = deluxe.Id, multidiscAlbumId = disc.Id, multidiscReleaseId = discRelease.Id, dupAlbumId = dup.Id, owned, downloads };
        }

        private Album InsertAlbum(ArtistMetadata metadata, string groupMbid, string title) => _albums.Insert(new Album
        {
            ArtistMetadataId = metadata.Id, ForeignAlbumId = groupMbid, OldForeignAlbumIds = new List<string>(), Title = title, Overview = string.Empty,
            Disambiguation = string.Empty, ReleaseDate = new DateTime(2021, 1, 1), Images = new List<MediaCover.MediaCover>(), Links = new List<Links>(),
            Genres = new List<string>(), AlbumType = "Album", SecondaryTypes = new List<SecondaryAlbumType>(), Ratings = new Ratings(),
            CleanTitle = new string(title.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray()), Monitored = true, AnyReleaseOk = false,
            LastInfoSync = DateTime.UtcNow, Added = DateTime.UtcNow
        });

        private AlbumRelease InsertRelease(Album album, string mbid, string title, bool monitored, int media, int trackCount, int duration) => _releases.Insert(new AlbumRelease
        {
            AlbumId = album.Id, ForeignReleaseId = mbid, OldForeignReleaseIds = new List<string>(), Title = title, Status = "Official", Duration = duration,
            Label = new List<string>(), Disambiguation = monitored ? string.Empty : "deluxe", Country = new List<string>(), ReleaseDate = new DateTime(2021, 1, 1),
            Media = Enumerable.Range(1, media).Select(n => new Medium { Number = n, Name = string.Empty, Format = monitored ? "Digital Media" : "CD" }).ToList(),
            TrackCount = trackCount, Monitored = monitored
        });

        private object Own(Artist artist, Album album, AlbumRelease release, Track track, Spec spec)
        {
            track.AlbumRelease = release;
            var nominal = new TrackFile { Path = Path.Combine(artist.Path, spec.Title + ".mp3") };
            var path = _fileNames.BuildTrackFilePath(new List<Track> { track }, artist, album, nominal, ".mp3");
            WriteAudio(path, spec);
            var tag = new AudioTag(path);
            var info = new FileInfo(path);
            info.LastWriteTimeUtc = StableMtime(info);
            var file = new TrackFile
            {
                Path = path, AlbumId = album.Id, Size = info.Length, Modified = info.LastWriteTimeUtc, DateAdded = DateTime.UtcNow,
                Quality = new QualityModel(Quality.MP3_192), MediaInfo = tag.MediaInfo
            };
            _mediaFiles.Add(file);
            track.TrackFileId = file.Id;
            _tracks.SetFileId(new List<Track> { track });
            return new { album = album.Title, medium = track.MediumNumber, position = track.AbsoluteTrackNumber, trackId = track.Id, trackFileId = file.Id, path, sha = Sha(path) };
        }

        private static void WriteAudio(string path, Spec spec)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, spec.Flac ? SyntheticFlac(spec.Seconds, out _) : SilentMp3(spec.File == null ? 192 : 256, spec.Seconds, out _));
            new AudioTag
            {
                Title = spec.Title, Performers = new[] { ArtistName }, AlbumArtists = new[] { ArtistName }, Album = spec.Album, Track = (uint)spec.Track,
                Disc = (uint)spec.Disc, DiscCount = (uint)spec.DiscCount, Year = 2021,
                MusicBrainzTrackId = spec.Recording, MusicBrainzReleaseTrackId = spec.ReleaseTrack, MusicBrainzReleaseId = spec.Release,
                MusicBrainzArtistId = spec.Artist, MusicBrainzReleaseArtistId = spec.Artist,
                MusicBrainzReleaseGroupId = spec.Release == null ? null : (spec.Album == MultidiscTitle ? MultidiscGroupMbid : IdentityGroupMbid)
            }.Write(path);
            var check = new AudioTag(path);
            if (!check.IsValid || (check.Title ?? string.Empty) != (spec.Title ?? string.Empty))
                throw new CommandFailedException($"Identity fixture {path} unreadable by stock AudioTag.");
        }
    }
}
