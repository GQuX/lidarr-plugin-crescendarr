using System.Collections.Immutable;
using System.Text.Json;
using Crescendarr.Core.Policies;
using Crescendarr.Core.Recordings;

// M31a: recording-first inventory. Catalog shapes are MODELLED on public MusicBrainz data (The Cars, The Police, Nirvana,
// Duran Duran, Radiohead) and the operator's library; files are synthetic. They prove how Crescendarr reasons about
// such catalogs, not what any real file contains.
internal static class RecordingSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("Q01 The Cars: one studio recording on album/single/deluxe is one group; live, demo and near-duplicate IDs stay separate", Cars),
        ("Q02 The Police: a recording repeated across deluxe discs is an internal duplicate; its extra copy is blocked while monitored", Police),
        ("Q03 Nirvana: live, demo and alternate takes are never consolidated", Nirvana),
        ("Q04 Duran Duran: album version, single edit and Night Version are different recordings; the edit single keeps exclusive content", Duran),
        ("Q05 Radiohead: KID A MNESIA contains Kid A and Amnesiac; disc 3 is exclusive; the better Kid A copy is preferred", Radiohead),
        ("Q06 single with an exclusive B-side must stay monitored; its title-track copy is not reclaimable", ExclusiveBSide),
        ("Q07 EPs are treated like singles: covered EP is catalog-redundant, one undecided recording protects it", Eps),
        ("Q08 preferred owner: quality first, then Album > EP > Compilation/Soundtrack > Single; compilations may own", PreferredOrder),
        ("Q09 unavailable or unprobed storage makes the group undecided; missing copies are excluded, never 'redundant'", Storage),
        ("Q10 different artist quality profiles are an explicit uncertainty", Profiles),
        ("Q11 Unknown or incomparable quality is never ranked", UnknownQuality),
        ("Q12 a TrackFile shared by several tracks is never reclaimable; a multi-recording file makes groups undecided", SharedFiles),
        ("Q13 merged (old) MusicBrainz recording IDs join the same group", MergedIds),
        ("Q14 lyrics: preferred among equals; a lyric only on a lower copy keeps that copy out of every space figure", Lyrics),
        ("Q15 catalog-only: no file anywhere yet -> CatalogRedundantCatalogOnly (prevents a download, claims no space)", CatalogOnly),
        ("Q16 a single holding the only copy holds the preferred copy", HoldsPreferred),
        ("Q17 deterministic: shuffled input gives byte-identical output", Deterministic),
        ("Q18 same recording, two masterings (FLAC vs FLAC 24-bit): one group, the profile decides, no mastering claim", Masterings),
        ("Q19 different recording IDs with near-identical length are neighbours for review, never merged", Neighbours),
        ("Q20 SAFETY: nothing is ever action-eligible and verified-actionable space is 0 without verified audio", NeverEligible),
        ("Q21 space figures are separated and never double counted", SpaceSeparation),
        ("Q23 a single copy on its only release needs no storage check; a single copy other releases depend on does", SingleCopyProbeScope),
        ("Q22 scale: 5,000 albums / 50,000 tracks / 25,000 files inventory well under 60 s with no I/O", Scale),
    };

    // ---------- builders ----------
    private static string R(long i) => $"{i:x8}-0000-4000-8000-000000000000";
    private static readonly DateTime T0 = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private sealed class Ranks : IRecordingQualityComparer
    {
        private static readonly Dictionary<string, int> Rank = new() { ["MP3-192"] = 1, ["MP3-256"] = 2, ["MP3-320"] = 3, ["FLAC"] = 4, ["FLAC-24"] = 5 };
        public IncomingQuality Compare(string profileKey, string a, string b)
        {
            if (!Rank.TryGetValue(a, out var x) || !Rank.TryGetValue(b, out var y)) return IncomingQuality.Incomparable;
            return x > y ? IncomingQuality.StrictlyPreferred : x == y ? IncomingQuality.Equal : IncomingQuality.Inferior;
        }
    }

    private sealed class Lib
    {
        public readonly List<CatalogAlbum> Albums = new();
        public readonly List<CatalogTrack> Tracks = new();
        public readonly List<CatalogFile> Files = new();
        public readonly Dictionary<int, Availability> Availability = new();
        private int _track, _file;

        public int Album(int id, string title, string type = "Album", string[]? secondary = null, bool monitored = true, string profile = "p1", int artist = 1)
        {
            Albums.Add(new CatalogAlbum(id, artist, "Artist " + artist, title, $"{id:x8}-1111-4000-8000-000000000000", type,
                (secondary ?? Array.Empty<string>()).ToImmutableArray(), monitored, id * 10, $"{id:x8}-2222-4000-8000-000000000000", profile));
            return id;
        }

        /// <summary>A track; with <paramref name="quality"/> it also gets its own file.</summary>
        public int Track(int album, long recording, string title, int seconds, string? quality = null, int medium = 1, int position = 0, bool lyric = false,
            long size = 1000, int addedDay = 0, string[]? old = null, int? fileId = null)
        {
            var trackId = ++_track;
            var file = fileId ?? 0;
            if (quality != null && fileId == null)
            {
                file = 1000 + ++_file;
                Files.Add(new CatalogFile(file, album, $"/music/a{album}/{trackId}.audio", size, quality, quality, T0.AddDays(addedDay), lyric));
                Availability[file] = global::Crescendarr.Core.Recordings.Availability.Available;
            }

            Tracks.Add(new CatalogTrack(trackId, album, album * 10, true, R(recording), (old ?? Array.Empty<string>()).ToImmutableArray(), title, medium,
                position == 0 ? Tracks.Count(t => t.AlbumId == album) + 1 : position, seconds * 1000, file));
            return file;
        }

        public InventoryResult Build() =>
            RecordingInventory.Build(new InventoryInput(Albums.ToImmutableArray(), Tracks.ToImmutableArray(), Files.ToImmutableArray(), Availability), new Ranks());
    }

    private static void Expect(bool condition, string why) { if (!condition) throw new Exception(why); }

    private static ReleaseFinding Rel(InventoryResult r, int album) => r.Releases.Single(x => x.AlbumId == album);

    private static RecordingGroup Group(InventoryResult r, long recording) => r.Groups.Single(g => g.Key == R(recording));

    private static void Verdict(InventoryResult r, int album, ReleaseVerdict v) =>
        Expect(Rel(r, album).Verdict == v, $"album {album}: expected {v}, got {Rel(r, album).Verdict} [{string.Join("; ", Rel(r, album).Tracks.Select(t => t.Title + "=" + t.Coverage))}]");

    // ---------- cases ----------
    private static void Cars()
    {
        var l = new Lib();
        var album = l.Album(1, "The Cars");
        var single = l.Album(2, "Just What I Needed", "Single");
        var deluxe = l.Album(3, "The Cars (Expanded)");
        var live = l.Album(4, "Live at the Agora", "Album", new[] { "Live" });
        l.Track(album, 0x377add36, "Just What I Needed", 225, "FLAC");
        l.Track(single, 0x377add36, "Just What I Needed", 225, "MP3-320");
        l.Track(deluxe, 0x377add36, "Just What I Needed", 225);
        l.Track(deluxe, 0x948ff630, "Just What I Needed (demo)", 208);
        l.Track(live, 0x30fbf124, "Just What I Needed", 245);
        l.Track(single, 0x2b357d5d, "Just What I Needed", 223);      // an undisambiguated near-duplicate recording ID (catalog reality)
        var r = l.Build();
        Expect(Group(r, 0x377add36).Copies.Length == 2 && Group(r, 0x377add36).Appearances.Length == 3, "studio recording: one group, two copies, three appearances");
        Expect(Group(r, 0x377add36).Copies.Single(c => c.Role == "Preferred").AlbumId == album, "the album FLAC is preferred");
        Verdict(r, live, ReleaseVerdict.ContainsExclusive);
        Verdict(r, deluxe, ReleaseVerdict.ContainsExclusive);
        Expect(r.Groups.Count(g => g.Title.StartsWith("Just What I Needed", StringComparison.Ordinal)) == 4, "studio, demo, live and the near-duplicate ID are four separate groups");
        Expect(r.Neighbours.Any(n => n.BaseTitle == "justwhatineeded" && n.CatalogReviewHint), "near-identical lengths flagged for catalog review");
    }

    private static void Police()
    {
        var l = new Lib();
        var album = l.Album(1, "Synchronicity");
        var deluxe = l.Album(2, "Synchronicity (Super Deluxe)");
        l.Track(album, 0x50, "Every Breath You Take", 253, "FLAC");
        l.Track(deluxe, 0x50, "Every Breath You Take", 253, "FLAC", medium: 1);
        l.Track(deluxe, 0x50, "Every Breath You Take", 253, "FLAC", medium: 3, position: 1);
        l.Track(deluxe, 0x51, "Every Breath You Take (Remix)", 300, "MP3-320", medium: 4, position: 1);
        var r = l.Build();
        Expect(Rel(r, deluxe).InternalDuplicateRecordings == 1, "the recording repeated across deluxe discs is counted");
        Expect(Group(r, 0x50).Copies.Length == 3 && Group(r, 0x50).Copies.Single(c => c.Role == "Preferred").AlbumId == album, "one group of three copies; equal quality -> earlier album wins");
        Verdict(r, deluxe, ReleaseVerdict.ContainsExclusive);
        Expect(r.Space.BlockedWhileMonitoredCopies == 2, "both deluxe copies are blocked: the deluxe must stay monitored for its remix");
    }

    private static void Nirvana()
    {
        var l = new Lib();
        var album = l.Album(1, "Nevermind");
        var live = l.Album(2, "MTV Unplugged in New York", "Album", new[] { "Live" });
        var box = l.Album(3, "With the Lights Out", "Album", new[] { "Compilation" });
        l.Track(album, 0x60, "Polly", 177, "FLAC");
        l.Track(live, 0x61, "Polly", 196, "FLAC");
        l.Track(box, 0x62, "Polly (demo)", 162, "FLAC");
        l.Track(box, 0x63, "Polly (alternate take)", 180, "FLAC");
        var r = l.Build();
        Expect(r.Groups.Length == 4 && r.Groups.All(g => g.Copies.Length == 1), "four distinct recordings, never consolidated");
        Verdict(r, live, ReleaseVerdict.ContainsExclusive);
        Verdict(r, box, ReleaseVerdict.ContainsExclusive);
        Expect(r.Space.TheoreticalCopies == 0, "nothing is redundant");
    }

    private static void Duran()
    {
        var l = new Lib();
        var album = l.Album(1, "Rio");
        var single = l.Album(2, "Hungry Like the Wolf", "Single");
        var night = l.Album(3, "Carnival", "EP", new[] { "Remix" });
        l.Track(album, 0x70, "Hungry Like the Wolf", 220, "FLAC");
        l.Track(single, 0x71, "Hungry Like the Wolf (single version)", 203, "MP3-320");
        l.Track(single, 0x72, "Careless Memories (live)", 250, "MP3-320");
        l.Track(night, 0x73, "Hungry Like the Wolf (Night Version)", 314, "FLAC");
        var r = l.Build();
        Verdict(r, single, ReleaseVerdict.ContainsExclusive);
        Verdict(r, night, ReleaseVerdict.ContainsExclusive);
        var n = r.Neighbours.Single(x => x.BaseTitle == "hungrylikethewolf");
        Expect(n.Variants.Length == 3 && !n.CatalogReviewHint, "three mixes kept separate; lengths far apart, so no near-duplicate hint");
    }

    private static void Radiohead()
    {
        var l = new Lib();
        var kidA = l.Album(1, "Kid A");
        var amnesiac = l.Album(2, "Amnesiac");
        var kam = l.Album(3, "KID A MNESIA", "Album", new[] { "Compilation" });
        for (var i = 1; i <= 10; i++) { l.Track(kidA, 0x100 + i, $"KA{i}", 250, "FLAC"); l.Track(kam, 0x100 + i, $"KA{i}", 250, "MP3-320", medium: 1, position: i); }
        for (var i = 1; i <= 11; i++) { l.Track(amnesiac, 0x200 + i, $"AM{i}", 240); l.Track(kam, 0x200 + i, $"AM{i}", 240, medium: 2, position: i); }
        for (var i = 1; i <= 17; i++) l.Track(kam, 0x300 + i, $"KAM-EXTRA{i}", 200, medium: 3, position: i);
        var r = l.Build();
        Expect(r.Overlaps.Any(o => o.AlbumA == kidA && o.AlbumB == kam && o.AContainedInB && o.Shared == 10), "Kid A fully contained in KID A MNESIA");
        Expect(r.Overlaps.Any(o => o.AlbumA == amnesiac && o.AlbumB == kam && o.AContainedInB && o.Shared == 11), "Amnesiac fully contained in KID A MNESIA");
        Verdict(r, kam, ReleaseVerdict.ContainsExclusive);
        Verdict(r, kidA, ReleaseVerdict.HoldsPreferredCopy);
        Verdict(r, amnesiac, ReleaseVerdict.CatalogRedundantCatalogOnly);
        Expect(Enumerable.Range(1, 10).All(i => Group(r, 0x100 + i).Copies.Single(c => c.Role == "Preferred").AlbumId == kidA), "Kid A's FLAC copies preferred over the MP3 compilation");
        Expect(r.Space.TheoreticalCopies == 10 && r.Space.BlockedWhileMonitoredCopies == 10, "the 10 KAM MP3 copies are redundant but blocked (KAM keeps exclusive disc 3)");
    }

    private static void ExclusiveBSide()
    {
        var l = new Lib();
        var album = l.Album(1, "Album");
        var single = l.Album(2, "Hit", "Single");
        l.Track(album, 0x10, "Hit", 200, "FLAC");
        l.Track(single, 0x10, "Hit", 200, "MP3-320");
        l.Track(single, 0x11, "B-Side", 180, "MP3-320");
        var r = l.Build();
        Verdict(r, single, ReleaseVerdict.ContainsExclusive);
        Expect(Rel(r, single).BlockingReasons[0].Contains("must stay monitored", StringComparison.Ordinal), "reason says why");
        Expect(r.Space.TheoreticalCopies == 1 && r.Space.BlockedWhileMonitoredCopies == 1, "the title-track copy is redundant but blocked");
    }

    private static void Eps()
    {
        var l = new Lib();
        var album = l.Album(1, "Album");
        var ep = l.Album(2, "EP", "EP");
        var ep2 = l.Album(3, "EP 2", "EP");
        l.Track(album, 0x20, "One", 200, "FLAC");
        l.Track(album, 0x21, "Two", 200, "FLAC");
        l.Track(ep, 0x20, "One", 200, "MP3-320");
        l.Track(ep, 0x21, "Two", 200, "MP3-320");
        l.Track(ep2, 0x20, "One", 200, "MP3-320");
        var unsure = l.Track(album, 0x22, "Three", 200, "FLAC");
        l.Track(ep2, 0x22, "Three", 200, "FLAC");
        l.Availability[unsure] = Availability.Unavailable;
        var r = l.Build();
        Verdict(r, ep, ReleaseVerdict.CatalogRedundantWithCopies);
        Verdict(r, ep2, ReleaseVerdict.CatalogUnknown);
        Expect(r.Counters["redundantSinglesAndEps"] == 1, "EPs count with singles");
    }

    private static void PreferredOrder()
    {
        var l = new Lib();
        var album = l.Album(1, "Album");
        var comp = l.Album(2, "Hits", "Album", new[] { "Compilation" });
        var single = l.Album(3, "Single", "Single");
        var soundtrack = l.Album(4, "OST", "Album", new[] { "Soundtrack" });
        l.Track(album, 0x30, "Better On Comp", 200, "MP3-320");
        l.Track(comp, 0x30, "Better On Comp", 200, "FLAC");
        l.Track(album, 0x31, "Equal", 200, "FLAC");
        l.Track(comp, 0x31, "Equal", 200, "FLAC");
        l.Track(single, 0x32, "Comp Or Single", 200, "FLAC");
        l.Track(soundtrack, 0x32, "Comp Or Single", 200, "FLAC");
        var r = l.Build();
        Expect(Group(r, 0x30).Copies.Single(c => c.Role == "Preferred").AlbumId == comp, "a better compilation copy wins over an inferior album copy");
        Expect(Group(r, 0x31).Copies.Single(c => c.Role == "Preferred").AlbumId == album, "equal quality: Album before Compilation");
        Expect(Group(r, 0x32).Copies.Single(c => c.Role == "Preferred").AlbumId == soundtrack, "equal quality: Compilation/Soundtrack before Single");
    }

    private static void Storage()
    {
        var l = new Lib();
        var album = l.Album(1, "Album");
        var single = l.Album(2, "Single", "Single");
        var single2 = l.Album(3, "Single 2", "Single");
        var albumCopy = l.Track(album, 0x40, "Song", 200, "FLAC");
        l.Track(single, 0x40, "Song", 200, "MP3-320");
        l.Availability[albumCopy] = Availability.Unavailable;
        var gone = l.Track(album, 0x41, "Other", 200, "FLAC");
        var kept = l.Track(single2, 0x41, "Other", 200, "MP3-320");
        l.Availability[gone] = Availability.Missing;
        var notProbed = l.Track(album, 0x42, "Third", 200, "FLAC");
        l.Track(single2, 0x42, "Third", 200, "MP3-320");
        l.Availability.Remove(notProbed);
        var r = l.Build();
        Expect(Group(r, 0x40).Decision == GroupDecision.Undecided && Group(r, 0x40).Reasons[0].Contains("storage not confirmed", StringComparison.Ordinal), "unavailable copy -> undecided");
        Verdict(r, single, ReleaseVerdict.CatalogUnknown);
        Expect(Group(r, 0x42).Decision == GroupDecision.Undecided, "a copy outside the probe budget is unknown, not absent");
        Expect(Group(r, 0x41).Decision == GroupDecision.Decided && Group(r, 0x41).Copies.Single(c => c.Role == "Preferred").AlbumId == single2,
            "a Missing copy is excluded: the available single copy is preferred");
        Verdict(r, single2, ReleaseVerdict.CatalogUnknown);
        Expect(r.Space.TheoreticalCopies == 0, "no space is claimed while storage is unknown");
        _ = kept;
        var l2 = new Lib();
        var a2 = l2.Album(1, "Album");
        var s2 = l2.Album(2, "Single", "Single");
        var missing = l2.Track(a2, 0x43, "Song", 200, "FLAC");
        l2.Track(s2, 0x43, "Song", 200, "MP3-320");
        l2.Availability[missing] = Availability.Missing;
        var r2 = l2.Build();
        Expect(Group(r2, 0x43).Copies.Single(c => c.Role == "Preferred").AlbumId == s2, "a missing file is never preferred; the available copy is");
        Verdict(r2, s2, ReleaseVerdict.HoldsPreferredCopy);
    }

    private static void Profiles()
    {
        var l = new Lib();
        var a = l.Album(1, "Album", profile: "lossless", artist: 1);
        var va = l.Album(2, "Various Hits", "Album", new[] { "Compilation" }, profile: "any", artist: 2);
        l.Track(a, 0x45, "Song", 200, "FLAC");
        l.Track(va, 0x45, "Song", 200, "MP3-320");
        var r = l.Build();
        Expect(Group(r, 0x45).Decision == GroupDecision.Undecided && Group(r, 0x45).Reasons[0].Contains("profiles differ", StringComparison.Ordinal), "profiles differ -> undecided");
    }

    private static void UnknownQuality()
    {
        var l = new Lib();
        var a = l.Album(1, "Album");
        var s = l.Album(2, "Single", "Single");
        l.Track(a, 0x46, "Song", 200, "Unknown");
        l.Track(s, 0x46, "Song", 200, "MP3-320");
        var r = l.Build();
        Expect(Group(r, 0x46).Decision == GroupDecision.Undecided && Group(r, 0x46).Reasons[0].Contains("not comparable", StringComparison.Ordinal), "Unknown quality is never ranked");
    }

    private static void SharedFiles()
    {
        var l = new Lib();
        var a = l.Album(1, "Album");
        var s = l.Album(2, "Single", "Single");
        var s2 = l.Album(3, "Single 2", "Single");
        var shared = l.Track(a, 0x47, "Song", 200, "MP3-320");
        l.Track(s, 0x47, "Song", 200, fileId: shared);                 // M15 cross-album sharing of one TrackFile
        l.Track(s2, 0x47, "Song", 200, "FLAC");
        var r = l.Build();
        var copy = Group(r, 0x47).Copies.Single(c => c.TrackFileId == shared);
        Expect(copy.LinkedTracks == 2 && copy.Role == "Redundant" && copy.Note!.StartsWith("SharedTrackFile", StringComparison.Ordinal), "shared file flagged");
        Expect(r.Space.TheoreticalCopies == 0, "a shared file is never counted as reclaimable");

        var m = new Lib();
        var ma = m.Album(1, "Gapless");
        var ms = m.Album(2, "Single", "Single");
        var medley = m.Track(ma, 0x48, "Part 1", 200, "FLAC");
        m.Track(ma, 0x49, "Part 2", 200, fileId: medley);               // one file holds two recordings
        m.Track(ms, 0x48, "Part 1", 200, "MP3-320");
        var mr = m.Build();
        Expect(Group(mr, 0x48).Decision == GroupDecision.Undecided && Group(mr, 0x48).Reasons[0].Contains("multi-recording", StringComparison.Ordinal), "multi-recording file -> undecided");
    }

    private static void MergedIds()
    {
        var l = new Lib();
        var a = l.Album(1, "Album");
        var s = l.Album(2, "Single", "Single");
        l.Track(a, 0x50, "Song", 200, "FLAC", old: new[] { R(0x5f) });
        l.Track(s, 0x5f, "Song", 200, "MP3-320");                        // catalog still uses the merged (old) ID here
        var r = l.Build();
        Expect(r.Groups.Length == 1 && r.Groups[0].RecordingIds.Length == 2 && r.Groups[0].Copies.Length == 2, "merged IDs form one group");
        Verdict(r, s, ReleaseVerdict.CatalogRedundantWithCopies);
    }

    private static void Lyrics()
    {
        var l = new Lib();
        var a = l.Album(1, "Album");
        var s = l.Album(2, "Single", "Single");
        var withLyric = l.Track(s, 0x55, "Song", 200, "FLAC", lyric: true);
        l.Track(a, 0x55, "Song", 200, "FLAC");
        var r = l.Build();
        Expect(Group(r, 0x55).PreferredFileId == withLyric, "among equal quality, the copy with the lyric is preferred (before release category)");

        var l2 = new Lib();
        var a2 = l2.Album(1, "Album");
        var s2 = l2.Album(2, "Single", "Single");
        l2.Track(a2, 0x56, "Song", 200, "FLAC");
        var lowWithLyric = l2.Track(s2, 0x56, "Song", 200, "MP3-320", lyric: true);
        var r2 = l2.Build();
        var c = Group(r2, 0x56).Copies.Single(x => x.TrackFileId == lowWithLyric);
        Expect(c.Role == "Redundant" && c.Note!.StartsWith("LyricOnlyOnThisCopy", StringComparison.Ordinal) && r2.Space.TheoreticalCopies == 0,
            "a lyric only on the lower copy keeps it out of every space figure");
    }

    private static void CatalogOnly()
    {
        var l = new Lib();
        var a = l.Album(1, "Album");
        var s = l.Album(2, "Single", "Single");
        l.Track(a, 0x57, "Song", 200);
        l.Track(s, 0x57, "Song", 200);
        var r = l.Build();
        Verdict(r, s, ReleaseVerdict.CatalogRedundantCatalogOnly);
        Expect(r.Space.TheoreticalCopies == 0, "no space claimed");
    }

    private static void HoldsPreferred()
    {
        var l = new Lib();
        var a = l.Album(1, "Album");
        var s = l.Album(2, "Single", "Single");
        l.Track(a, 0x58, "Song", 200);
        l.Track(s, 0x58, "Song", 200, "MP3-320");
        var r = l.Build();
        Verdict(r, s, ReleaseVerdict.HoldsPreferredCopy);
        Verdict(r, a, ReleaseVerdict.CatalogRedundantWithCopies);
    }

    private static void Deterministic()
    {
        var l = new Lib();
        foreach (var id in new[] { 1, 2, 3 }) l.Album(id, "A" + id, id == 3 ? "Single" : "Album");
        foreach (var (album, rec, q) in new[] { (1, 0x90, "FLAC"), (2, 0x90, "FLAC"), (3, 0x90, "MP3-320"), (2, 0x91, "FLAC"), (3, 0x92, "FLAC") })
            l.Track(album, rec, "S" + rec, 200, q);
        var options = new JsonSerializerOptions { WriteIndented = false };
        var a = l.Build();
        var b = RecordingInventory.Build(new InventoryInput(Enumerable.Reverse(l.Albums).ToImmutableArray(), Enumerable.Reverse(l.Tracks).ToImmutableArray(),
            Enumerable.Reverse(l.Files).ToImmutableArray(), l.Availability.Reverse().ToDictionary(p => p.Key, p => p.Value)), new Ranks());
        string Shape(InventoryResult r) => JsonSerializer.Serialize(new
        {
            groups = r.Groups.Select(g => new { g.Key, g.Decision, copies = g.Copies.Select(c => (c.AlbumId, c.Role)).OrderBy(x => x.AlbumId) }),
            releases = r.Releases.Select(x => new { x.AlbumId, x.Verdict }),
            r.Overlaps, r.Counters,
        }, options);
        Expect(Shape(a) == Shape(b), "same catalog in a different order -> identical result");
    }

    private static void Masterings()
    {
        var l = new Lib();
        var a = l.Album(1, "Album");
        var remaster = l.Album(2, "Album (2011 Remaster)");
        l.Track(a, 0x60, "Song", 200, "FLAC");
        var hi = l.Track(remaster, 0x60, "Song", 200, "FLAC-24");
        var r = l.Build();
        var g = Group(r, 0x60);
        Expect(r.Groups.Length == 1 && g.PreferredFileId == hi, "one group; the profile ranks FLAC 24-bit higher, so that copy is preferred");
        Expect(g.Reasons.Any(x => x.Contains("under the profile", StringComparison.Ordinal)) && !g.Reasons.Any(x => x.Contains("master", StringComparison.OrdinalIgnoreCase)),
            "the reason is the profile ranking, never a claim about mastering");
    }

    private static void Neighbours()
    {
        var l = new Lib();
        var a = l.Album(1, "Album");
        var s = l.Album(2, "Single", "Single");
        l.Track(a, 0x377add36, "Just What I Needed", 225, "FLAC");
        l.Track(s, 0x2ca6bf5c, "Just What I Needed", 223, "FLAC");
        var r = l.Build();
        Expect(r.Groups.Length == 2, "different recording IDs are never merged, however similar");
        Verdict(r, s, ReleaseVerdict.ContainsExclusive);
        Expect(r.Neighbours.Single().CatalogReviewHint, "flagged for catalog review");
    }

    private static void NeverEligible()
    {
        var l = new Lib();
        var a = l.Album(1, "Album");
        var s = l.Album(2, "Single", "Single");
        l.Track(a, 0x70, "Song", 200, "FLAC");
        l.Track(s, 0x70, "Song", 200, "MP3-320");
        var r = l.Build();
        Verdict(r, s, ReleaseVerdict.CatalogRedundantWithCopies);
        Expect(r.Releases.All(x => x.ActionEligibility == "NotEligible" && x.AudioEvidence == AudioEvidence.NotRead), "every release NotEligible, audio NotRead");
        Expect(r.Counters["actionEligible"] == 0 && r.Space.TagVerifiedCandidateCopies == 0 && r.Space.TheoreticalCopies == 1, "theoretical 1, verified actionable 0");
        Expect(r.Space.TagVerifiedCandidateNote.Contains("not a statement that nothing can be reclaimed", StringComparison.Ordinal), "the zero is explained");
        Expect(Rel(r, s).BlockingReasons.Any(b => b.Contains("audio identity not read", StringComparison.Ordinal)), "blocking reasons name the missing audio evidence");
    }

    private static void SpaceSeparation()
    {
        var l = new Lib();
        var a = l.Album(1, "Album");
        var s = l.Album(2, "Single", "Single");
        var sb = l.Album(3, "Single B", "Single");
        var su = l.Album(4, "Single U", "Single");
        l.Track(a, 0x80, "Free", 200, "FLAC", size: 50);
        l.Track(s, 0x80, "Free", 200, "MP3-320", size: 10);
        l.Track(a, 0x81, "Blocked", 200, "FLAC", size: 50);
        l.Track(sb, 0x81, "Blocked", 200, "MP3-320", size: 20);
        l.Track(sb, 0x82, "Exclusive", 200, "MP3-320", size: 30);
        var u = l.Track(a, 0x83, "Unknown", 200, "FLAC", size: 50);
        l.Track(su, 0x83, "Unknown", 200, "MP3-320", size: 40);
        l.Availability[u] = Availability.Unavailable;
        var r = l.Build();
        Expect(r.Space.TheoreticalBytes == 30 && r.Space.TheoreticalCopies == 2, $"theoretical = 10 + 20 ({r.Space.TheoreticalBytes})");
        Expect(r.Space.BlockedWhileMonitoredBytes == 20, "single B keeps its exclusive track, so its 20 bytes are blocked");
        Expect(r.Space.UndecidedBytes == 90 && r.Space.UndecidedCopies == 2, "undecided copies kept apart (50 + 40)");
        Expect(r.Space.TagVerifiedCandidateBytes == 0, "never verified in M31a");
    }

    private static void Scale()
    {
        var l = new Lib();
        for (var artist = 1; artist <= 500; artist++)
        for (var n = 0; n < 10; n++)
        {
            var id = artist * 100 + n;
            l.Album(id, $"A{id}", n < 6 ? "Album" : n < 8 ? "EP" : "Single", artist: artist);
            for (var k = 1; k <= 10; k++)
            {
                // Each artist has 40 recordings spread over its 10 releases, so many are shared (deluxe/single overlap).
                var rec = artist * 1000 + (n * 7 + k) % 40;
                l.Track(id, rec, $"Song {rec}", 200, k % 2 == 0 ? (n % 3 == 0 ? "FLAC" : "MP3-320") : null);
            }
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var r = l.Build();
        clock.Stop();
        Expect(l.Tracks.Count == 50_000 && l.Files.Count == 25_000, "fixture size");
        Expect(clock.Elapsed < TimeSpan.FromSeconds(60), $"inventory took {clock.Elapsed.TotalSeconds:0.0} s");
        Console.WriteLine($"  Q22 inventory of 50,000 tracks: {clock.Elapsed.TotalSeconds:0.00} s, groups={r.Groups.Length}, overlaps={r.Overlaps.Length}");
    }

    private static void SingleCopyProbeScope()
    {
        var l = new Lib();
        var album = l.Album(1, "Album");
        var single = l.Album(2, "Single", "Single");
        var lonely = l.Track(album, 0xA0, "Only Here", 200, "FLAC");
        var shared = l.Track(single, 0xA1, "Also On Album", 200, "MP3-320");
        l.Track(album, 0xA1, "Also On Album", 200);
        l.Availability.Remove(lonely);    // not probed: the host never stats it
        l.Availability.Remove(shared);    // not probed (in the real host it IS probed because the album depends on it)
        var r = l.Build();
        Expect(Group(r, 0xA0).Decision == GroupDecision.Decided && r.Counters["undecidedRecordings"] == 1, "the lonely copy is not 'undecided'; only the shared one is");
        Expect(Group(r, 0xA1).Decision == GroupDecision.Undecided, "an unprobed copy that another release depends on stays undecided");
        Verdict(r, album, ReleaseVerdict.ContainsExclusive);
        Expect(r.Space.TheoreticalCopies == 0 && r.Space.UndecidedCopies == 1, "nothing reclaimable; only the shared copy counts as undecided");
    }
}
