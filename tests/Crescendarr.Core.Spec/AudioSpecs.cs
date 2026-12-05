using System.Collections.Immutable;
using Crescendarr.Core.Policies;
using Crescendarr.Core.Recordings;

// M31b: audio identity evidence from embedded tags, and how it changes (only ever downgrades or corroborates) the M31a
// inventory. Readings are synthetic tag values; real files are covered by the M25 real-daemon lanes.
internal static class AudioSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("A01 embedded recording ID equals the catalog (MP3 or FLAC alike) -> Agrees / Verified", Agrees),
        ("A02 a merged (old) recording ID agrees", MergedAgrees),
        ("A03 a different embedded recording ID contradicts the catalog (wrongly shared / mis-linked)", ContradictsRecording),
        ("A04 release-artist ID is compared with the copy's OWN album artist (compilations carry Various Artists)", ReleaseArtist),
        ("A05 malformed IDs and an agreeing ID with a different length are ambiguous (edit or mis-tag)", Ambiguous),
        ("A06 untagged audio is never assumed wrong: title + length -> Provisional; nothing usable -> NotRead", Untagged),
        ("A07 unreadable files and storage timeouts are 'inspection could not be completed', never missing", Failures),
        ("A08 short tracks: length is not compared and adds no evidence", ShortTracks),
        ("A09 inventory: a contradicting copy sends the recording to review; nothing redundant from it", ContradictionDowngrades),
        ("A10 inventory: verified-actionable needs BOTH the redundant and the preferred copy Verified; still NotEligible", VerifiedNeedsBoth),
        ("A11 inventory: provisional and not-inspected copies keep M31a behaviour; release evidence is the weakest involved", WeakestEvidence),
        ("A12 inspection candidates: only available copies of recordings held more than once (a small fraction)", Candidates),
        ("A13 report wording is truthful per mode: 'no audio opened' only when off; tags described as metadata, never as audio", Wording),
        ("A14 tag-verified potential savings are never action-eligible: a separate always-zero action-eligible figure", NeverEligibleFigure),
        ("A15 M31b-1.1: a file changed since Lidarr's record or during inspection fails inspection, goes to review and claims no space", ChangedFile),
        ("A16 M31b-1.1: unknown storage (filesystem error, unreachable folder) is never Missing: review only, zero eligible or verified space", UnknownStorage),
    };

    private const string Rec = "00000001-0000-4000-8000-000000000001";
    private const string Old = "00000001-0000-4000-8000-0000000000ff";
    private const string Other = "00000002-0000-4000-8000-000000000002";
    private const string Artist = "b8e9bf54-3424-4691-8657-7b7e3ff902e5";
    private const string Various = "89ad4ac3-39f7-470e-963a-56509c546377";

    private static void Expect(bool condition, string why) { if (!condition) throw new Exception(why); }

    private static CopyCatalogFacts Facts(string? artist = Artist, int ms = 200_000) =>
        new(ImmutableArray.Create(Rec, Old), artist, ImmutableArray.Create("Song"), ms);

    private static TagReading Read(string? rec = Rec, string? artist = Artist, string? title = "Song", int ms = 200_500, bool cache = false) =>
        new(InspectionStatus.Read, rec, artist, title, "Band", ms, cache, null);

    private static void State(AudioIdentityResult r, AudioIdentityState s, AudioEvidence e, string why) =>
        Expect(r.State == s && r.Evidence == e, $"{why}: expected {s}/{e}, got {r.State}/{r.Evidence} [{string.Join("; ", r.Reasons)}]");

    private static void Agrees()
    {
        State(AudioIdentity.Assess(Read(), Facts()), AudioIdentityState.Agrees, AudioEvidence.Verified, "MP3 copy");
        State(AudioIdentity.Assess(Read(ms: 199_800), Facts()), AudioIdentityState.Agrees, AudioEvidence.Verified, "FLAC copy of the same recording");
        var cached = AudioIdentity.Assess(Read(cache: true), Facts());
        Expect(cached.Reasons.Any(r => r.Contains("cache", StringComparison.Ordinal)), "a cached reading says so");
        State(AudioIdentity.Assess(Read(ms: 0), Facts()), AudioIdentityState.Agrees, AudioEvidence.Verified, "unknown length: ID decides, length 'not compared'");
    }

    private static void MergedAgrees() =>
        State(AudioIdentity.Assess(Read(rec: Old), Facts()), AudioIdentityState.Agrees, AudioEvidence.Verified, "merged ID");

    private static void ContradictsRecording()
    {
        var r = AudioIdentity.Assess(Read(rec: Other), Facts());
        State(r, AudioIdentityState.Contradicts, AudioEvidence.Unverified, "another recording");
        var sharedPrefix = AudioIdentity.Assess(Read(rec: "00000001-0000-4000-8000-000000000099"), Facts());
        Expect(sharedPrefix.Reasons.Last().Contains("000000000099", StringComparison.Ordinal) && sharedPrefix.Reasons.Last().Contains(Rec, StringComparison.Ordinal),
            "full IDs are reported, so IDs sharing a prefix never look identical");
        Expect(r.RequiresReview, "a contradiction requires review");
    }

    private static void ReleaseArtist()
    {
        State(AudioIdentity.Assess(Read(artist: Various), Facts()), AudioIdentityState.Contradicts, AudioEvidence.Unverified, "foreign release artist");
        State(AudioIdentity.Assess(Read(artist: Various), Facts(artist: Various)), AudioIdentityState.Agrees, AudioEvidence.Verified, "compilation copy under Various Artists");
        State(AudioIdentity.Assess(Read(artist: null), Facts()), AudioIdentityState.Agrees, AudioEvidence.Verified, "no artist tag is not a contradiction");
    }

    private static void Ambiguous()
    {
        State(AudioIdentity.Assess(Read(rec: Rec + "/" + Other), Facts()), AudioIdentityState.Ambiguous, AudioEvidence.Unverified, "two IDs in one tag");
        State(AudioIdentity.Assess(Read(artist: "not-an-id"), Facts()), AudioIdentityState.Ambiguous, AudioEvidence.Unverified, "malformed artist ID");
        var edit = AudioIdentity.Assess(Read(ms: 188_000), Facts());
        State(edit, AudioIdentityState.Ambiguous, AudioEvidence.Unverified, "agreeing ID but 12 s shorter (radio edit tagged as album version?)");
        Expect(edit.Reasons.Last().Contains("12.0 s", StringComparison.Ordinal), "the difference is reported");
    }

    private static void Untagged()
    {
        State(AudioIdentity.Assess(Read(rec: null, artist: null), Facts()), AudioIdentityState.Incomplete, AudioEvidence.Provisional, "title + length agree");
        State(AudioIdentity.Assess(Read(rec: null, artist: null, title: null), Facts()), AudioIdentityState.Incomplete, AudioEvidence.NotRead, "no title tag");
        State(AudioIdentity.Assess(Read(rec: null, artist: null, title: "Song (Remastered 2011)"), Facts()), AudioIdentityState.Incomplete, AudioEvidence.NotRead,
            "a differently labelled title is incomplete evidence, not a contradiction");
        State(AudioIdentity.Assess(Read(rec: null, artist: null, ms: 260_000), Facts()), AudioIdentityState.Ambiguous, AudioEvidence.Unverified,
            "untagged and a minute longer: ambiguous (live? extended?)");
    }

    private static void Failures()
    {
        var corrupt = AudioIdentity.Assess(new TagReading(InspectionStatus.Unreadable, null, null, null, null, 0, false, "header not found"), Facts());
        State(corrupt, AudioIdentityState.InspectionFailed, AudioEvidence.NotRead, "corrupt file");
        var frozen = AudioIdentity.Assess(new TagReading(InspectionStatus.StorageUnavailable, null, null, null, null, 0, false, null), Facts());
        State(frozen, AudioIdentityState.InspectionFailed, AudioEvidence.NotRead, "frozen share");
        Expect(frozen.Reasons[0].Contains("never treated as missing", StringComparison.Ordinal) && frozen.RequiresReview, "unknown, never missing; requires review");
        State(AudioIdentity.Assess(null, Facts()), AudioIdentityState.NotInspected, AudioEvidence.NotRead, "not inspected");
        Expect(!AudioIdentityResult.NotInspected.RequiresReview, "not inspecting is not a doubt");
    }

    private static void ShortTracks()
    {
        State(AudioIdentity.Assess(Read(rec: null, artist: null, ms: 9_000), Facts(ms: 4_000)), AudioIdentityState.Incomplete, AudioEvidence.NotRead,
            "a 4-second interlude: length cannot corroborate");
        State(AudioIdentity.Assess(Read(ms: 9_000), Facts(ms: 4_000)), AudioIdentityState.Agrees, AudioEvidence.Verified, "an agreeing ID still decides");
    }

    // ---------- inventory integration ----------
    private sealed class Ranks : IRecordingQualityComparer
    {
        public IncomingQuality Compare(string profileKey, string a, string b)
        {
            var r = new Dictionary<string, int> { ["MP3"] = 1, ["FLAC"] = 2 };
            return r[a] > r[b] ? IncomingQuality.StrictlyPreferred : r[a] == r[b] ? IncomingQuality.Equal : IncomingQuality.Inferior;
        }
    }

    private static InventoryInput Library(params (int File, int Album, string Type, string Q)[] copies)
    {
        var albums = copies.Select(c => (c.Album, c.Type)).Distinct().Select(a => new CatalogAlbum(a.Album, 1, "Band", "A" + a.Album, "x", a.Type,
            ImmutableArray<string>.Empty, true, a.Album * 10, null, "p", Artist)).ToImmutableArray();
        var tracks = copies.Select((c, i) => new CatalogTrack(i + 1, c.Album, c.Album * 10, true, Rec, ImmutableArray<string>.Empty, "Song", 1, 1, 200_000, c.File)).ToImmutableArray();
        var files = copies.Select(c => new CatalogFile(c.File, c.Album, $"/m/{c.File}", 100, c.Q, c.Q, new DateTime(2024, 1, 1), false)).ToImmutableArray();
        return new InventoryInput(albums, tracks, files, copies.ToDictionary(c => c.File, _ => Availability.Available));
    }

    private static AudioIdentityResult Id(AudioIdentityState s, AudioEvidence e) => new(s, e, ImmutableArray.Create("synthetic"));

    private static void ContradictionDowngrades()
    {
        var input = Library((1, 1, "Album", "FLAC"), (2, 2, "Single", "MP3"));
        var before = RecordingInventory.Build(input, new Ranks());
        Expect(before.Releases.Single(r => r.AlbumId == 2).Verdict == ReleaseVerdict.CatalogRedundantWithCopies, "control: redundant without audio evidence");
        var after = RecordingInventory.Build(input with
        {
            FileIdentity = new Dictionary<int, AudioIdentityResult> { [1] = Id(AudioIdentityState.Agrees, AudioEvidence.Verified), [2] = Id(AudioIdentityState.Contradicts, AudioEvidence.Unverified) },
        }, new Ranks());
        var group = after.Groups.Single();
        Expect(group.Decision == GroupDecision.Undecided && group.Reasons[0].Contains("audio evidence requires review", StringComparison.Ordinal), "contradiction -> review");
        Expect(after.Releases.Single(r => r.AlbumId == 2).Verdict == ReleaseVerdict.CatalogUnknown && after.Space.TheoreticalCopies == 0, "nothing redundant from a contradicted group");
        Expect(after.Counters["copiesContradicting"] == 1, "counted");
        var failed = RecordingInventory.Build(input with { FileIdentity = new Dictionary<int, AudioIdentityResult> { [2] = Id(AudioIdentityState.InspectionFailed, AudioEvidence.NotRead) } }, new Ranks());
        Expect(failed.Groups.Single().Decision == GroupDecision.Undecided, "an incomplete inspection is a doubt too");
    }

    private static void VerifiedNeedsBoth()
    {
        var input = Library((1, 1, "Album", "FLAC"), (2, 2, "Single", "MP3"));
        var onlyRedundant = RecordingInventory.Build(input with { FileIdentity = new Dictionary<int, AudioIdentityResult> { [2] = Id(AudioIdentityState.Agrees, AudioEvidence.Verified) } }, new Ranks());
        Expect(onlyRedundant.Space.TagVerifiedCandidateCopies == 0, "the preferred copy was not verified");
        var both = RecordingInventory.Build(input with
        {
            FileIdentity = new Dictionary<int, AudioIdentityResult> { [1] = Id(AudioIdentityState.Agrees, AudioEvidence.Verified), [2] = Id(AudioIdentityState.Agrees, AudioEvidence.Verified) },
        }, new Ranks());
        Expect(both.Space.TagVerifiedCandidateCopies == 1 && both.Space.TagVerifiedCandidateBytes == 100, "both verified -> verified actionable");
        var single = both.Releases.Single(r => r.AlbumId == 2);
        Expect(single.AudioEvidence == AudioEvidence.Verified && single.ActionEligibility == "NotEligible" && both.Counters["actionEligible"] == 0,
            "verified, yet still NotEligible (recommendation only)");
        Expect(single.BlockingReasons.Any(b => b.Contains("NO-GO", StringComparison.Ordinal)), "the write gate is named");
    }

    private static void WeakestEvidence()
    {
        var input = Library((1, 1, "Album", "FLAC"), (2, 2, "Single", "MP3"));
        var r = RecordingInventory.Build(input with
        {
            FileIdentity = new Dictionary<int, AudioIdentityResult> { [1] = Id(AudioIdentityState.Agrees, AudioEvidence.Verified), [2] = Id(AudioIdentityState.Incomplete, AudioEvidence.Provisional) },
        }, new Ranks());
        Expect(r.Releases.Single(x => x.AlbumId == 2).AudioEvidence == AudioEvidence.Provisional, "weakest involved evidence");
        Expect(r.Space.TagVerifiedCandidateCopies == 0 && r.Space.TheoreticalCopies == 1, "provisional is not verified");
        var none = RecordingInventory.Build(input, new Ranks());
        Expect(none.Releases.All(x => x.AudioEvidence == AudioEvidence.NotRead) && none.Counters["copiesInspected"] == 0, "no inspection -> M31a behaviour");
    }

    private static void Candidates()
    {
        // 1,000 recordings with one copy each, 20 recordings held twice, one of them on unavailable storage.
        var albums = new List<CatalogAlbum>();
        var tracks = new List<CatalogTrack>();
        var files = new List<CatalogFile>();
        var availability = new Dictionary<int, Availability>();
        for (var i = 1; i <= 1000; i++)
        {
            albums.Add(new CatalogAlbum(i, 1, "Band", "A" + i, "x", "Album", ImmutableArray<string>.Empty, true, i * 10, null, "p"));
            tracks.Add(new CatalogTrack(i, i, i * 10, true, $"{i:x8}-0000-4000-8000-000000000000", ImmutableArray<string>.Empty, "S" + i, 1, 1, 200_000, i));
            files.Add(new CatalogFile(i, i, "/m/" + i, 1, "FLAC", "FLAC", new DateTime(2024, 1, 1), false));
            availability[i] = Availability.Available;
        }

        for (var i = 1; i <= 20; i++)
        {
            var id = 5000 + i;
            albums.Add(new CatalogAlbum(id, 1, "Band", "Single" + i, "x", "Single", ImmutableArray<string>.Empty, true, id * 10, null, "p"));
            tracks.Add(new CatalogTrack(id, id, id * 10, true, $"{i:x8}-0000-4000-8000-000000000000", ImmutableArray<string>.Empty, "S" + i, 1, 1, 200_000, id));
            files.Add(new CatalogFile(id, id, "/m/" + id, 1, "MP3", "MP3", new DateTime(2024, 1, 1), false));
            availability[id] = i == 20 ? Availability.Unavailable : Availability.Available;
        }

        var result = RecordingInventory.Build(new InventoryInput(albums.ToImmutableArray(), tracks.ToImmutableArray(), files.ToImmutableArray(), availability), new Ranks());
        var candidates = RecordingInventory.InspectionCandidates(result);
        Expect(candidates.Length == 39, $"19 recordings x 2 available copies + the available half of the 20th = 39 of 1,020 files ({candidates.Length})");
        Expect(candidates.All(c => c.Availability == Availability.Available), "never an unavailable copy");
    }

    private static void Wording()
    {
        var off = InventoryWording.Notice(false);
        var on = InventoryWording.Notice(true);
        Expect(off.Contains("no audio file was opened", StringComparison.Ordinal) && off.Contains("NotRead", StringComparison.Ordinal), "off: says nothing was opened");
        Expect(!on.Contains("no audio file was opened", StringComparison.Ordinal) && !on.Contains("NotRead", StringComparison.Ordinal), "on: never claims nothing was read");
        Expect(on.Contains("EMBEDDED TAGS", StringComparison.Ordinal) && on.Contains("metadata consistency, not the audio itself", StringComparison.Ordinal), "on: tags are metadata");
        Expect(InventoryWording.AudioAxis(false).StartsWith("NotRead", StringComparison.Ordinal) && InventoryWording.AudioAxis(true).Contains("metadata", StringComparison.Ordinal), "axis wording");
        Expect(InventoryWording.MarkdownBanner(false).Contains("no audio file was opened", StringComparison.Ordinal), "off banner");
        Expect(InventoryWording.MarkdownBanner(true).Contains("not that the audio is identical", StringComparison.Ordinal) &&
               !InventoryWording.MarkdownBanner(true).Contains("not read", StringComparison.OrdinalIgnoreCase), "on banner");
        var agrees = AudioIdentity.Assess(Read(), Facts());
        Expect(agrees.Reasons.Any(r => r.Contains("audio itself is not compared", StringComparison.Ordinal)), "an agreeing copy's reason says metadata, not audio");
    }

    private static void NeverEligibleFigure()
    {
        var input = Library((1, 1, "Album", "FLAC"), (2, 2, "Single", "MP3"));
        var both = RecordingInventory.Build(input with
        {
            FileIdentity = new Dictionary<int, AudioIdentityResult> { [1] = Id(AudioIdentityState.Agrees, AudioEvidence.Verified), [2] = Id(AudioIdentityState.Agrees, AudioEvidence.Verified) },
        }, new Ranks());
        Expect(both.Space.TagVerifiedCandidateCopies == 1, "a tag-verified potential saving exists");
        Expect(both.Space.ActionEligibleCopies == 0 && both.Space.ActionEligibleBytes == 0, "yet nothing is action-eligible");
        Expect(both.Space.TagVerifiedCandidateNote.Contains("NOT permission to delete", StringComparison.Ordinal) &&
               both.Space.ActionEligibleNote.Contains("no action is eligible", StringComparison.Ordinal), "both notes say so plainly");
    }

    private static void ChangedFile()
    {
        var changed = AudioIdentity.Assess(new TagReading(InspectionStatus.Changed, Rec, null, "Song", null, 200_000, false, "size 120 bytes differs from Lidarr's record of 100 bytes"), Facts());
        State(changed, AudioIdentityState.InspectionFailed, AudioEvidence.NotRead, "the file changed");
        Expect(changed.RequiresReview, "a changed file sends its recording to review");
        Expect(changed.Reasons.Single().Contains("differs from Lidarr's record", StringComparison.Ordinal), "the reason says why");

        var input = Library((1, 1, "Album", "FLAC"), (2, 2, "Single", "MP3"));
        var baseline = RecordingInventory.Build(input, new Ranks());
        Expect(baseline.Space.TheoreticalCopies == 1, "baseline: the single's copy is theoretically redundant");
        var after = RecordingInventory.Build(input with
        {
            FileAvailability = new Dictionary<int, Availability> { [1] = Availability.Available, [2] = Availability.SizeMismatch },
            FileIdentity = new Dictionary<int, AudioIdentityResult> { [1] = Id(AudioIdentityState.Agrees, AudioEvidence.Verified), [2] = changed },
        }, new Ranks());
        Expect(after.Space.TheoreticalCopies == 0 && after.Space.TagVerifiedCandidateCopies == 0 && after.Space.ActionEligibleCopies == 0,
            "the changed copy claims no space of any kind");
        Expect(after.Groups.Single(g => g.Copies.Length == 2).Decision == GroupDecision.Undecided, "its recording is undecided (review)");
        Expect(after.Counters["copiesChangedDuringInspection"] == 1 && after.Counters["copiesInspectionFailed"] == 1, "counted separately");
    }

    private static void UnknownStorage()
    {
        var unknown = AudioIdentity.Assess(new TagReading(InspectionStatus.StorageUnavailable, null, null, null, null, 0, false, "filesystem error"), Facts());
        State(unknown, AudioIdentityState.InspectionFailed, AudioEvidence.NotRead, "unknown storage");
        Expect(unknown.RequiresReview && unknown.Reasons.Single().Contains("never treated as missing", StringComparison.Ordinal), "review, and says it is not missing");

        var input = Library((1, 1, "Album", "FLAC"), (2, 2, "Single", "MP3"));
        var r = RecordingInventory.Build(input with
        {
            FileAvailability = new Dictionary<int, Availability> { [1] = Availability.Available, [2] = Availability.Unavailable },
            FileIdentity = new Dictionary<int, AudioIdentityResult> { [1] = Id(AudioIdentityState.Agrees, AudioEvidence.Verified), [2] = unknown },
        }, new Ranks());
        var group = r.Groups.Single(g => g.Copies.Length == 2);
        Expect(group.Decision == GroupDecision.Undecided, "the recording is undecided (review), not redundant");
        Expect(!group.Copies.Any(c => c.Availability == Availability.Missing), "no copy is reported Missing");
        Expect(r.Space.TheoreticalCopies == 0 && r.Space.TagVerifiedCandidateCopies == 0 && r.Space.ActionEligibleCopies == 0 && r.Counters["actionEligible"] == 0,
            "zero theoretical, tag-verified and action-eligible space");
        Expect(r.Space.UndecidedCopies >= 1, "the space is reported as undecided instead");
    }
}
