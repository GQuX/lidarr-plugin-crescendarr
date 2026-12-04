using System.Collections.Immutable;
using Crescendarr.Core.Domain;
using Crescendarr.Core.Planning;
using Crescendarr.Core.Policies;
using Crescendarr.Core.Preview;

// M29: two-tier identity (Verified / Provisional), the identification diagnosis and the MP3 diagnosis.
// Production cases are MODELLED from the facts reported by the operator and the public MusicBrainz tracklists
// (titles, positions, lengths, editions, stock rejection texts). They are synthetic: they prove how Crescendarr reasons
// about such facts, NOT what the real downloaded files contain.
internal static class ProvisionalSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("P01 Toxicity: 15 tagless FLACs Lidarr accepted on the monitored release -> Provisional, 15 tentative Add, verified plan untouched", Toxicity),
        ("P02 Coltrane: 33% compilation guess on another Soultrane edition -> weak host match, never provisional", Coltrane),
        ("P03 Sprinter: 72% rejection on the SAME release, collaborative credit, Unknown current quality -> never provisional, no Upgrade", Sprinter),
        ("P04 Everyday Life: 50% worst-track rejection, 8 one-letter interlude tracks + bonus on the monitored JP edition -> no provisional", EverydayLife),
        ("P05 Talk: remix single vs radio-edit single at 71.4% -> weak match; remix vs original title/length never provisional", Talk),
        ("P06 Rolling Stones / WE PRAY MP3 shapes: still refused; diagnosis separates trailing data from a mid-stream hole", Mp3Diagnosis),
        ("P07 partially tagged FLAC (agreeing release ID) -> Provisional with that evidence", PartiallyTagged),
        ("P08 merged (old) MusicBrainz recording ID -> Provisional, never Verified; unknown ID -> conflict", MergedIds),
        ("P09 conflicting or malformed embedded IDs -> Unverified (artist, release, recording)", ConflictingIds),
        ("P10 duplicate recordings: same recording twice on the release, two files for one track", DuplicateRecordings),
        ("P11 partial download: only present tracks are tentative; extra files block the album", PartialDownloads),
        ("P12 multi-disc without disc tags, wrong track numbers, missing tags, short tracks", PositionAndLength),
        ("P13 host acceptance must be positive: any non-quality stock rejection blocks provisional", HostAcceptance),
        ("P14 strict Verified rule unchanged and reported as Verified", StrictlyVerified),
        ("P15 projection reuses every planner rule: unknown quality, unverified existing file, lyrics, edition", ProjectionRules),
        ("P16 SAFETY: no input combination makes an unverified file a verified Add/Upgrade or a plan Ready", NeverAuthorizes),
        ("P17 SAFETY: projection never changes the verified plan, its ID or disposition; own fingerprint namespace", ProjectionIsolated),
        ("P18 identification diagnosis: alternate edition vs weak match vs identified, culture-tolerant parsing", Diagnosis),
        ("P19 title normalization: case/accents/punctuation only; scripts kept; symbol-only titles carry nothing", Titles),
        ("P20 Rocks Off EXACT trailer (operator-verified bytes): Lyrics3 v2 block + ID3v1 after a complete chain; refused in M29, diagnosed as Lyrics3", RocksOffTrailer),
        ("P26 the MP3 diagnosis search is bounded on large malformed files and never changes acceptance", BoundedDiagnosis),
        ("P21 Gorillaz: same release, worst track shown 60% vs 60% -> weak match, rounding explained, never provisional", Gorillaz),
        ("P22 Slipknot / Smash Mouth / Walrus: other edition (reissue, standard vs bonus) -> alternate edition, never provisional", OtherEditions),
        ("P23 aliases and collaborations (Ye vs Kanye West, joint credits) are never interchangeable", Aliases),
        ("P24 remix singles (Get Lucky remix) never match the original recording", RemixSingle),
        ("P25 absent artist folder: never-created vs moved vs disconnected share are worded apart (outcome unchanged)", AbsentFolder),
    };

    // ---------- builders ----------
    private const string Monitored = "549cc3b6-b57e-4b4c-8ed8-5442cdb37c79";
    private const string Other = "a51b5f7c-7023-42c6-b4ef-538821ea841a";
    private const string Artist = "cc197bad-dc9c-440d-a5b5-d52ba2e14234";

    private static string Id(int kind, int i) => $"{kind:x8}-0000-4000-8000-{i:x12}";

    private static CatalogRelease Release(string album, string artist, (string Title, int Ms)[] tracks, int mediums = 1, string releaseId = Monitored,
        Func<int, string>? recording = null) =>
        new(releaseId, ImmutableArray<string>.Empty, album, album, Artist, artist, mediums,
            tracks.Select((t, i) => new CatalogTrack(recording?.Invoke(i + 1) ?? Id(1, i + 1), ImmutableArray<string>.Empty, Id(2, i + 1), ImmutableArray<string>.Empty,
                t.Title, mediums > 1 ? i / (tracks.Length / mediums) + 1 : 1, mediums > 1 ? i % (tracks.Length / mediums) + 1 : i + 1, t.Ms)).ToImmutableArray());

    private static EmbeddedTags TagsFor(CatalogRelease r, CatalogTrack t, int lengthDelta = 300) =>
        new(null, null, null, null, t.Title, t.Position, t.MediumNumber, t.DurationMs + lengthDelta, r.AlbumTitle, r.ArtistName);

    private static CandidateEvidence File(CatalogRelease r, int n, Func<EmbeddedTags, EmbeddedTags>? tags = null, bool accepted = true,
        string[]? rejections = null, double? match = 97.5, string? mappedTo = null, bool verified = false)
    {
        var t = r.Tracks[n - 1];
        return new CandidateEvidence($"{n:00}.flac", verified, new HostMatch(accepted, (rejections ?? Array.Empty<string>()).ToImmutableArray(), match),
            ImmutableArray.Create(mappedTo ?? t.RecordingId), (tags ?? (x => x))(TagsFor(r, t)));
    }

    private static ImmutableArray<IdentityAssessment> Assess(CatalogRelease r, bool monitored, params CandidateEvidence[] files) =>
        ProvisionalIdentity.Assess(new DownloadEvidence(monitored, r, files.ToImmutableArray()));

    private static void Expect(bool condition, string why) { if (!condition) throw new Exception(why); }

    private static void Tier(IdentityAssessment a, IdentityTier tier, string why) =>
        Expect(a.Tier == tier, $"{why}: expected {tier}, got {a.Tier} [{string.Join(",", a.Uncertainty)}]");

    private static void Has(IdentityAssessment a, string code) =>
        Expect(a.Uncertainty.Contains(code), $"{a.CandidateKey} should carry {code}, has [{string.Join(",", a.Uncertainty)}]");

    private static (DownloadSnapshot, AlbumSnapshot) Snapshots(CatalogRelease r, IEnumerable<int> incoming, IEnumerable<(int N, string Q, bool Lrc)> existing,
        string quality = "H", Func<int, bool>? verified = null, string? edition = null) =>
        (new DownloadSnapshot("dl", 7, edition ?? r.ReleaseId, "inv",
            incoming.Select(n => new IncomingFile($"{n:00}.flac", ImmutableArray.Create(r.Tracks[n - 1].RecordingId), quality, verified?.Invoke(n) ?? false, true, true, false)).ToImmutableArray()),
         new AlbumSnapshot(7, r.ReleaseId, "state",
            existing.Select(e => new ExistingFile(100 + e.N, ImmutableArray.Create(r.Tracks[e.N - 1].RecordingId), e.Q, true, true, e.Lrc)).ToImmutableArray()));

    private static readonly (string, int)[] ToxicityTracks =
    {
        ("Prison Song", 201_500), ("Needles", 193_800), ("Deer Dance", 175_100), ("Jet Pilot", 126_500), ("X", 118_600), ("Chop Suey!", 210_200),
        ("Bounce", 114_200), ("Forest", 240_100), ("ATWA", 176_200), ("Science", 163_100), ("Shimmy", 111_100), ("Toxicity", 218_900),
        ("Psycho", 225_900), ("Aerials", 241_000), ("Arto", 125_000),
    };

    // ---------- production cases ----------
    private static void Toxicity()
    {
        // 15-track vinyl release (A1..B7 display numbers; MusicBrainz positions 1..15), tags without any MusicBrainz ID.
        var r = Release("Toxicity", "System of a Down", ToxicityTracks, releaseId: "6b78c7e9-75e1-4cc7-bf78-3e08c5ce3bf9");
        var files = Enumerable.Range(1, 15).Select(n => File(r, n)).ToArray();
        var assessed = Assess(r, true, files);
        // Track 5 is titled "X": one letter, but unique on the release and a normal length, so title, position and length still corroborate.
        foreach (var a in assessed) Tier(a, IdentityTier.Provisional, a.CandidateKey);
        Expect(assessed[0].Evidence.Any(e => e.Contains("no embedded MusicBrainz IDs", StringComparison.Ordinal)), "evidence says the IDs are absent");

        var (download, album) = Snapshots(r, Enumerable.Range(1, 15), Array.Empty<(int, string, bool)>());
        var verifiedPlan = new MergePlanner().Plan(download, album, new FakeHostPolicy());
        Expect(verifiedPlan.Disposition == PlanDisposition.NeedsReview && verifiedPlan.Decisions.All(d => d.ReasonCode == ReasonCodes.UnverifiedIdentity),
            "the verified plan is unchanged: every tagless file is UNVERIFIED_IDENTITY and the plan needs review");
        var preview = ProvisionalProjection.Project(download, album, new FakeHostPolicy(), assessed, verifiedPlan.PlanId);
        Expect(preview.Comparisons.Count(c => c.Action == TentativeAction.Add) == 15, $"15 tentative Add (got {preview.Comparisons.Count(c => c.Action == TentativeAction.Add)})");
    }

    private static void Coltrane()
    {
        // Monitored 2006 Soultrane CD; Lidarr's best guess was the 1987 Soultrane CD for an 11-track compilation, at 33%.
        var r = Release("Soultrane", "John Coltrane", new[] { ("Good Bait", 728_100), ("I Want to Talk About You", 653_500), ("You Say You Care", 376_900),
            ("Theme for Ernie", 297_500), ("Russian Lullaby", 333_100) }, releaseId: "e0c3968d-041d-4375-ba63-28c0505a5524");
        var reject = new[] { "Album match is not close enough: 33.3 % vs 80 % [album, album id, tracks, unmatched tracks]" };
        var files = Enumerable.Range(1, 5).Select(n => File(r, n, t => t with { AlbumTitle = "Another Side of John Coltrane" }, accepted: false, rejections: reject)).ToArray();
        foreach (var a in Assess(r, false, files))
        {
            Tier(a, IdentityTier.Unverified, "compilation");
            Has(a, UncertaintyCodes.HostMatchRejected);
            Has(a, UncertaintyCodes.EditionDisagreement);
            Has(a, UncertaintyCodes.AlbumTagMismatch);
        }

        var d = IdentificationDiagnoser.Diagnose("4d635bf1-96c6-4a81-bce4-f3997033b1fa", r.ReleaseId, "Soultrane (1987 CD)", reject);
        Expect(d.Category == IdentificationCategory.WeakHostMatch && d.EditionDiffers && d.AlbumMatchPercent == 33.3 && d.AlbumMatchRequiredPercent == 80,
            $"weak host match with an edition disagreement, not an alternate edition ({d.Category})");
        Expect(d.Summary.Contains("not evidence of an alternate edition", StringComparison.Ordinal), "the summary says the guess is not an edition finding");
    }

    private static void Sprinter()
    {
        var r = Release("Sprinter", "Dave", new[] { ("Sprinter", 229_100) }, releaseId: "813c4748-d6a5-4e9d-aedb-054b4a0cc776");
        var reject = new[] { "Album match is not close enough: 72.0 % vs 80 % [artist, country, label]" };
        var a = Assess(r, true, File(r, 1, t => t with { ArtistName = "Dave X Central Cee" }, accepted: false, rejections: reject)).Single();
        Tier(a, IdentityTier.Unverified, "a release ID equal only by host inference is not enough when Lidarr rejected the match");
        Has(a, UncertaintyCodes.HostMatchRejected);
        Has(a, UncertaintyCodes.CollaborativeCredit);

        // Even with the match accepted, a joint credit is not the library artist: still Unverified.
        var accepted = Assess(r, true, File(r, 1, t => t with { ArtistName = "Dave & Central Cee" })).Single();
        Tier(accepted, IdentityTier.Unverified, "joint credit never interchangeable with Dave");
        Has(accepted, UncertaintyCodes.CollaborativeCredit);

        var d = IdentificationDiagnoser.Diagnose(r.ReleaseId, r.ReleaseId, "Sprinter", reject);
        Expect(d.Category == IdentificationCategory.WeakHostMatch && !d.EditionDiffers && d.DifferingComponents.SequenceEqual(new[] { "artist", "country", "label" }),
            "weak match on the monitored release, components artist/country/label");

        // Unknown current quality: a host policy that cannot rank it yields no Upgrade/Keep, even tentatively.
        var forced = Assess(r, true, File(r, 1)).Single();
        Tier(forced, IdentityTier.Provisional, "control: identical facts with a clean credit and an accepted match");
        var (download, album) = Snapshots(r, new[] { 1 }, new[] { (1, "U", false) });
        var plan = new MergePlanner().Plan(download, album, new FakeHostPolicy());
        var preview = ProvisionalProjection.Project(download, album, new FakeHostPolicy(), ImmutableArray.Create(forced), plan.PlanId);
        Expect(preview.Comparisons.Single().Action == TentativeAction.None && preview.Comparisons.Single().Reason == ReasonCodes.QualityUnknown,
            "Unknown existing quality: no tentative Upgrade or Keep");
    }

    private static void EverydayLife()
    {
        // Monitored JP CD: 8 main tracks, the G-O-D-=-L-O-V-E interlude as 8 tiny tracks, 8 more, bonus "Flags" (25 tracks).
        var main1 = new[] { ("Sunrise", 151_100), ("Church", 230_000), ("Trouble in Town", 278_900), ("BrokEn", 150_200), ("Daddy", 298_300),
            ("WOTW/POTP", 76_900), ("Arabesque", 340_300), ("When I Need a Friend", 155_000) };
        var interlude = new[] { ("G", 4_000), ("O", 4_000), ("D", 4_500), ("=", 4_500), ("L", 4_600), ("O", 9_700), ("V", 4_000), ("E", 4_000) };
        var main2 = new[] { ("Guns", 115_100), ("Orphans", 197_500), ("Èkó", 157_900), ("Cry Cry Cry", 167_300), ("Old Friends", 146_900),
            ("بنی آدم", 194_700), ("Champion of the World", 257_500), ("Everyday Life", 258_500), ("Flags", 216_500) };
        var jp = Release("Everyday Life", "Coldplay", main1.Concat(interlude).Concat(main2).ToArray());
        var reject = new[] { "Worst track match: 50.0 % vs 60 % [track title]" };

        // As reported: candidate = the 22-track digital edition, worst track rejected on title.
        var files = new[] { 1, 2, 3, 17, 18 }.Select(n => File(jp, n, accepted: false, rejections: reject)).ToArray();
        foreach (var a in Assess(jp, false, files)) { Tier(a, IdentityTier.Unverified, "rejected, other edition"); Has(a, UncertaintyCodes.HostMatchRejected); Has(a, UncertaintyCodes.EditionDisagreement); }
        var d = IdentificationDiagnoser.Diagnose(Other, jp.ReleaseId, "Everyday Life (digital)", reject);
        Expect(d.Category == IdentificationCategory.WeakHostMatch && d.WorstTrackMatchPercent == 50 && d.WorstTrackRequiredPercent == 60 && d.EditionDiffers,
            "worst-track rejection is a weak host match, flagged as a different edition");

        // Even if Lidarr HAD accepted the JP edition, the one-letter, repeated, four-second interlude tracks are never provisional.
        var letters = Assess(jp, true, Enumerable.Range(9, 8).Select(n => File(jp, n)).ToArray());
        foreach (var a in letters) { Tier(a, IdentityTier.Unverified, $"interlude {a.CandidateKey}"); Has(a, UncertaintyCodes.ShortTrack); }
        Has(letters.Single(a => a.CandidateKey == "12.flac"), UncertaintyCodes.TitleTooShort);
        Has(letters.Single(a => a.CandidateKey == "10.flac"), UncertaintyCodes.RepeatedTitle);
        Has(letters.Single(a => a.CandidateKey == "14.flac"), UncertaintyCodes.RepeatedTitle);

        // The 6 digital interludes are DIFFERENT recordings: a file mapped to one is not on the monitored edition.
        var stray = Assess(jp, true, File(jp, 9, t => t with { Title = "Sunrise/Sunset Interlude #1" }, mappedTo: "9a0613ac-0000-4000-8000-000000000001")).Single();
        Has(stray, UncertaintyCodes.NotOnMonitoredRelease);
    }

    private static void Talk()
    {
        var remixes = Release("Talk", "Coldplay", new[] { ("Talk (Junkie XL remix)", 703_400), ("Talk (François Kevorkian dub)", 540_600), ("Talk (Thin White Duke remix)", 508_000) },
            releaseId: "2150aac5-239a-40ff-816a-2d5e7ce34751");
        var reject = new[] { "Album match is not close enough: 71.4 % vs 80 % [tracks, unmatched tracks]" };
        var d = IdentificationDiagnoser.Diagnose("c1b1fed5-56fc-46eb-971d-cd271422940a", remixes.ReleaseId, "Talk", reject);
        Expect(d.Category == IdentificationCategory.WeakHostMatch && d.EditionDiffers, "Talk vs Talk: Remixes stays a weak match");

        // A radio edit / original presented as the remix (same song concept, different recording): title and length disagree.
        var a = Assess(remixes, true, File(remixes, 1, t => t with { Title = "Talk", DurationMs = 265_000 })).Single();
        Tier(a, IdentityTier.Unverified, "original vs remix");
        Has(a, UncertaintyCodes.TitleMismatch);
        Has(a, UncertaintyCodes.DurationMismatch);
        // Same title but an edit of different length (alternate version) is still refused.
        Has(Assess(remixes, true, File(remixes, 1, t => t with { DurationMs = 600_000 })).Single(), UncertaintyCodes.DurationMismatch);
    }

    private static byte[] Frames(int kbps, int count)
    {
        var length = 144 * kbps * 1000 / 44100;
        var index = kbps switch { 192 => 11, 256 => 13, 320 => 14, _ => throw new ArgumentException("kbps") };
        var bytes = new byte[length * count];
        for (var f = 0; f < count; f++) { bytes[f * length] = 0xFF; bytes[f * length + 1] = 0xFB; bytes[f * length + 2] = (byte)(index << 4); bytes[f * length + 3] = 0xC4; }
        return bytes;
    }

    private static void Mp3Diagnosis()
    {
        var id3 = new byte[] { (byte)'I', (byte)'D', (byte)'3', 3, 0, 0, 0, 0, 1, 0 }.Concat(new byte[128]).ToArray();
        var v1 = new byte[128]; v1[0] = (byte)'T'; v1[1] = (byte)'A'; v1[2] = (byte)'G';
        var lyrics3 = "LYRICSBEGININD00002"u8.ToArray().Concat("10"u8.ToArray()).Concat("000032LYRICS200"u8.ToArray()).ToArray();

        // Shapes like the two production failures: a complete CBR chain, then bytes the checker does not recognise.
        foreach (var (kbps, frames, name) in new[] { (192, 400, "192k like Rocks Off"), (320, 400, "320k like WE PRAY") })
        {
            var audio = Frames(kbps, frames);
            var withLyrics = id3.Concat(audio).Concat(lyrics3).Concat(v1).ToArray();
            Expect(AudioIntegrity.Mp3Problem(withLyrics) is not null, $"{name}: a trailing Lyrics3 tag is still refused (acceptance unchanged)");
            var dx = AudioIntegrity.Diagnose(withLyrics)!;
            Expect(dx.FramesBeforeBreak == frames && dx.ResyncOffset == null && dx.BytesAtBreak.Contains("Lyrics3", StringComparison.Ordinal),
                $"{name}: diagnosis reports the full chain then a Lyrics3-looking tail ({dx})");
            Expect(dx.ToString().Contains("still refused", StringComparison.Ordinal), "the diagnosis text says the file is still refused");

            var junk = id3.Concat(audio).Concat(new byte[] { 0x13, 0x37, 0x42, 0x99, 0x01 }).ToArray();
            Expect(AudioIntegrity.Diagnose(junk)!.BytesAtBreak.StartsWith("unrecognised bytes 1337429901", StringComparison.Ordinal), $"{name}: unknown tail shown as hex");
        }

        // A mid-stream hole: the chain resumes later, which is reported as missing/damaged audio, never as a tag.
        var audio2 = Frames(192, 400);
        var holed = id3.Concat(audio2).ToArray();
        Array.Clear(holed, id3.Length + 626 * 100, 900);
        var h = AudioIntegrity.Diagnose(holed)!;
        Expect(AudioIntegrity.Mp3Problem(holed) is not null && h.FramesBeforeBreak == 100 && h.ResyncOffset != null && h.BytesAtBreak.Contains("zero", StringComparison.Ordinal),
            $"hole: break after 100 frames, zero bytes, resync found ({h})");
        Expect(h.ToString().Contains("INSIDE the audio", StringComparison.Ordinal), "hole diagnosis says the damage is inside the audio");

        // Clean files have no diagnosis; the M22 acceptance vectors are unchanged (see Mp3Integrity).
        Expect(AudioIntegrity.Diagnose(id3.Concat(audio2).Concat(v1).ToArray()) is null, "no diagnosis for an accepted file");

        // Encoder header frame count is reported, not trusted.
        var xing = Frames(192, 50);
        "Info"u8.CopyTo(xing.AsSpan(36));
        xing[36 + 7] = 1;
        xing[36 + 11] = 60;
        var truncated = xing.Concat(new byte[] { 0xAB, 0xCD, 0xEF, 0x01 }).ToArray();
        Expect(AudioIntegrity.Diagnose(truncated)!.DeclaredFrames == 60, "LAME/Info frame count reported for comparison");
    }

    // ---------- broader coverage ----------
    private static void PartiallyTagged()
    {
        var r = Release("Toxicity", "System of a Down", ToxicityTracks);
        var a = Assess(r, true, File(r, 2, t => t with { ReleaseId = r.ReleaseId })).Single();
        Tier(a, IdentityTier.Provisional, "an agreeing release ID is corroboration, not proof");
        Expect(a.Evidence.Any(e => e.Contains("release ID agrees", StringComparison.Ordinal)), "evidence lists the agreeing release ID");
    }

    private static void MergedIds()
    {
        var baseRelease = Release("Toxicity", "System of a Down", ToxicityTracks);
        var old = "deadbeef-0000-4000-8000-000000000002";
        var r = baseRelease with { Tracks = baseRelease.Tracks.SetItem(1, baseRelease.Tracks[1] with { OldRecordingIds = ImmutableArray.Create(old) }) };
        var merged = Assess(r, true, File(r, 2, t => t with { RecordingId = old })).Single();
        Tier(merged, IdentityTier.Provisional, "a merged old recording ID agrees but is not the strict Verified rule");
        Expect(merged.Evidence.Any(e => e.Contains("merged", StringComparison.Ordinal)), "evidence names the merged ID");
        Has(Assess(r, true, File(r, 2, t => t with { RecordingId = "feedface-0000-4000-8000-000000000002" })).Single(), UncertaintyCodes.ConflictRecording);
    }

    private static void ConflictingIds()
    {
        var r = Release("Toxicity", "System of a Down", ToxicityTracks);
        Has(Assess(r, true, File(r, 3, t => t with { ReleaseArtistId = Id(9, 9) })).Single(), UncertaintyCodes.ConflictArtist);
        Has(Assess(r, true, File(r, 3, t => t with { ReleaseId = Other })).Single(), UncertaintyCodes.ConflictRelease);
        Has(Assess(r, true, File(r, 3, t => t with { ReleaseTrackId = Id(7, 3) })).Single(), UncertaintyCodes.ConflictReleaseTrack);
        Has(Assess(r, true, File(r, 3, t => t with { RecordingId = "not-a-guid" })).Single(), UncertaintyCodes.IdentityTagMalformed);
        Has(Assess(r, true, File(r, 3, t => t with { AlbumTitle = "Steal This Album!" })).Single(), UncertaintyCodes.AlbumTagMismatch);
        Has(Assess(r, true, File(r, 3, t => t with { ArtistName = "Serj Tankian" })).Single(), UncertaintyCodes.ArtistTagMismatch);
        var mixed = Assess(r, true, File(r, 3), File(r, 4, t => t with { AlbumTitle = "Toxicity (Deluxe)" }));
        foreach (var a in mixed) Has(a, UncertaintyCodes.AlbumTagInconsistent);
    }

    private static void DuplicateRecordings()
    {
        var same = Release("Live", "Band", new[] { ("Song", 200_000), ("Song", 200_000), ("Other", 180_000) }, recording: i => i <= 2 ? Id(1, 1) : Id(1, i));
        Has(Assess(same, true, File(same, 1), File(same, 3)).Single(a => a.CandidateKey == "01.flac"), UncertaintyCodes.AmbiguousRecording);
        // Distinct recordings sharing a title (e.g. "Intro" twice) are refused for the repeated title.
        var titled = Release("Live", "Band", new[] { ("Intro", 60_000), ("Song", 200_000), ("Intro", 60_000) });
        Has(Assess(titled, true, File(titled, 1)).Single(), UncertaintyCodes.RepeatedTitle);

        var r = Release("Toxicity", "System of a Down", ToxicityTracks);
        var twin = File(r, 2) with { CandidateKey = "02 (copy).flac" };
        foreach (var a in Assess(r, true, File(r, 2), twin)) Has(a, UncertaintyCodes.DuplicateFileForTrack);
        var none = File(r, 2) with { MappedRecordingIds = ImmutableArray<string>.Empty };
        Has(Assess(r, true, none).Single(), UncertaintyCodes.AmbiguousFileMapping);
        var two = File(r, 2) with { MappedRecordingIds = ImmutableArray.Create(Id(1, 2), Id(1, 3)) };
        Has(Assess(r, true, two).Single(), UncertaintyCodes.AmbiguousFileMapping);
    }

    private static void PartialDownloads()
    {
        var r = Release("Toxicity", "System of a Down", ToxicityTracks);
        var assessed = Assess(r, true, File(r, 1), File(r, 2), File(r, 3));
        Expect(assessed.All(a => a.Tier == IdentityTier.Provisional), "a genuinely partial download: present tracks can be provisional");
        var (download, album) = Snapshots(r, new[] { 1, 2, 3 }, Array.Empty<(int, string, bool)>());
        var preview = ProvisionalProjection.Project(download, album, new FakeHostPolicy(), assessed, "plan");
        Expect(preview.Comparisons.Length == 3 && preview.Comparisons.All(c => c.Action == TentativeAction.Add), "only the three present tracks get a tentative Add");

        var small = Release("EP", "Band", new[] { ("One", 200_000), ("Two", 200_000) });
        var extra = File(small, 2) with { CandidateKey = "03.flac", MappedRecordingIds = ImmutableArray.Create(Id(1, 1)) };
        foreach (var a in Assess(small, true, File(small, 1), File(small, 2), extra)) Has(a, UncertaintyCodes.MoreFilesThanTracks);
    }

    private static void PositionAndLength()
    {
        var two = Release("Double", "Band", Enumerable.Range(1, 4).Select(i => ($"Song {i}", 200_000)).ToArray(), mediums: 2);
        Has(Assess(two, true, File(two, 3, t => t with { DiscNumber = 0 })).Single(), UncertaintyCodes.DiscNumberMissing);
        Has(Assess(two, true, File(two, 3, t => t with { DiscNumber = 1 })).Single(), UncertaintyCodes.DiscNumberMismatch);
        Tier(Assess(two, true, File(two, 3)).Single(), IdentityTier.Provisional, "disc 2 track 1 with both tags");

        var r = Release("Toxicity", "System of a Down", ToxicityTracks);
        Has(Assess(r, true, File(r, 4, t => t with { TrackNumber = 5 })).Single(), UncertaintyCodes.TrackNumberMismatch);
        Has(Assess(r, true, File(r, 4, t => t with { TrackNumber = 0 })).Single(), UncertaintyCodes.TrackNumberMissing);
        Has(Assess(r, true, File(r, 4, t => t with { Title = null })).Single(), UncertaintyCodes.TitleTagMissing);
        Has(Assess(r, true, File(r, 4, t => t with { DurationMs = 0 })).Single(), UncertaintyCodes.DurationUnknown);
        Has(Assess(r, true, File(r, 4, t => t with { DurationMs = 126_500 + 3_500 })).Single(), UncertaintyCodes.DurationMismatch);
        Tier(Assess(r, true, File(r, 4, t => t with { DurationMs = 126_500 + 2_900 })).Single(), IdentityTier.Provisional, "2.9 s is within tolerance");

        var shortRelease = Release("Short", "Band", new[] { ("Interlude One", 9_000), ("Interlude Two", 20_000) });
        Has(Assess(shortRelease, true, File(shortRelease, 1)).Single(), UncertaintyCodes.ShortTrack);
        // 10 % ceiling: 20 s track allows 2 s.
        Has(Assess(shortRelease, true, File(shortRelease, 2, t => t with { DurationMs = 22_500 })).Single(), UncertaintyCodes.DurationMismatch);
    }

    private static void HostAcceptance()
    {
        var r = Release("Toxicity", "System of a Down", ToxicityTracks);
        Has(Assess(r, true, File(r, 1, accepted: false, rejections: new[] { "Album release not requested" })).Single(), UncertaintyCodes.HostMatchRejected);
        Has(Assess(r, true, File(r, 1, match: null)).Single(), UncertaintyCodes.HostTrackMatchUnknown);
        // One rejected file blocks provisional identity for the whole album.
        foreach (var a in Assess(r, true, File(r, 1), File(r, 2, accepted: false, rejections: new[] { "Track match is not close enough: 55.0 % vs 60 %" })))
            Has(a, UncertaintyCodes.HostMatchRejected);
        Has(Assess(r, false, File(r, 1)).Single(), UncertaintyCodes.EditionDisagreement);
    }

    private static void StrictlyVerified()
    {
        var r = Release("Toxicity", "System of a Down", ToxicityTracks);
        var a = Assess(r, true, File(r, 6, verified: true)).Single();
        Tier(a, IdentityTier.Verified, "the unchanged strict rule");
        Expect(a.Uncertainty.IsEmpty, "verified has no uncertainty");
    }

    private static void ProjectionRules()
    {
        var r = Release("Toxicity", "System of a Down", ToxicityTracks);
        var assessed = Assess(r, true, File(r, 1), File(r, 2), File(r, 3), File(r, 4));
        var (download, album) = Snapshots(r, new[] { 1, 2, 3, 4 }, new[] { (1, "L", true), (2, "H", true), (3, "U", false) });
        var withUnverifiedExisting = album with { Files = album.Files.Add(new ExistingFile(104, ImmutableArray.Create(r.Tracks[3].RecordingId), "L", false, true, false)) };
        var p = ProvisionalProjection.Project(download, withUnverifiedExisting, new FakeHostPolicy(), assessed, "plan").Comparisons.ToDictionary(c => c.CandidateKey);
        Expect(p["01.flac"].Action == TentativeAction.Upgrade && p["01.flac"].PreservesExistingLyric, "tentative Upgrade keeps the existing lyric");
        Expect(p["02.flac"].Action == TentativeAction.Keep, "equal quality: tentative Keep");
        Expect(p["03.flac"].Action == TentativeAction.None && p["03.flac"].Reason == ReasonCodes.QualityUnknown, "unknown existing quality: nothing inferred");
        Expect(p["04.flac"].Action == TentativeAction.None && p["04.flac"].Reason == ReasonCodes.ExistingUnverified, "unverified existing file: nothing inferred");

        var (wrongEdition, current) = Snapshots(r, new[] { 1 }, Array.Empty<(int, string, bool)>(), edition: Other);
        var e = ProvisionalProjection.Project(wrongEdition, current, new FakeHostPolicy(), Assess(r, true, File(r, 1)), "plan");
        Expect(e.Comparisons.Single().Action == TentativeAction.None && e.Comparisons.Single().Reason == ReasonCodes.EditionMismatch, "edition mismatch still wins inside the projection");
    }

    private static void NeverAuthorizes()
    {
        // Exhaustive over small combinations: identity flags, tiers, existing state and quality.
        var r = Release("Toxicity", "System of a Down", ToxicityTracks);
        var tiers = new[] { IdentityTier.Verified, IdentityTier.Provisional, IdentityTier.Unverified };
        var existing = new (int, string, bool)[][] { Array.Empty<(int, string, bool)>(), new[] { (1, "L", false) }, new[] { (1, "H", true) }, new[] { (1, "U", false) } };
        var checkedCount = 0;
        foreach (var v1 in new[] { false, true })
        foreach (var v2 in new[] { false, true })
        foreach (var t1 in tiers)
        foreach (var t2 in tiers)
        foreach (var ex in existing)
        foreach (var q in new[] { "H", "L", "U" })
        {
            var (download, album) = Snapshots(r, new[] { 1, 2 }, ex, q, n => n == 1 ? v1 : v2);
            var assessments = ImmutableArray.Create(
                new IdentityAssessment("01.flac", r.Tracks[0].RecordingId, t1, ImmutableArray<string>.Empty, ImmutableArray<string>.Empty),
                new IdentityAssessment("02.flac", r.Tracks[1].RecordingId, t2, ImmutableArray<string>.Empty, ImmutableArray<string>.Empty));
            var before = new MergePlanner().Plan(download, album, new FakeHostPolicy());
            _ = ProvisionalProjection.Project(download, album, new FakeHostPolicy(), assessments, before.PlanId);
            var after = new MergePlanner().Plan(download, album, new FakeHostPolicy());
            Expect(before.PlanId == after.PlanId && before.Disposition == after.Disposition, "the verified plan is unaffected by any projection");
            foreach (var d in after.Decisions)
            {
                var verified = d.CandidateKey == "01.flac" ? v1 : v2;
                Expect(verified || d.Action is not (MergeAction.AddMissing or MergeAction.Upgrade), $"unverified {d.CandidateKey} got verified {d.Action}");
            }

            Expect(!(after.Disposition == PlanDisposition.Ready && !(v1 && v2)), "a plan with an unverified file is never Ready");
            checkedCount++;
        }

        Expect(checkedCount == 2 * 2 * 3 * 3 * 4 * 3, "every combination evaluated");
    }

    private static void ProjectionIsolated()
    {
        var r = Release("Toxicity", "System of a Down", ToxicityTracks);
        var assessed = Assess(r, true, File(r, 1), File(r, 2));
        var (download, album) = Snapshots(r, new[] { 1, 2 }, Array.Empty<(int, string, bool)>());
        var plan = new MergePlanner().Plan(download, album, new FakeHostPolicy());
        var preview = ProvisionalProjection.Project(download, album, new FakeHostPolicy(), assessed, plan.PlanId);
        Expect(download.Files.All(f => !f.IdentityVerified), "the projection never mutates the planner input");
        Expect(preview.Fingerprint.StartsWith("provisional-", StringComparison.Ordinal) && preview.Fingerprint != plan.PlanId, "own fingerprint namespace");
        Expect(ProvisionalProjection.Project(download, album, new FakeHostPolicy(), assessed, plan.PlanId).Fingerprint == preview.Fingerprint, "deterministic fingerprint");
        var unverified = assessed.Select(a => a with { Tier = IdentityTier.Unverified }).ToImmutableArray();
        Expect(ProvisionalProjection.Project(download, album, new FakeHostPolicy(), unverified, plan.PlanId).Comparisons.IsEmpty, "no provisional files, no comparisons");
        Expect(typeof(TentativeComparison).GetProperties().All(p => p.Name is not ("PlanId" or "Disposition" or "ExpectedExistingTrackFileId")),
            "a tentative comparison carries nothing a writer binds to");
    }

    private static void Diagnosis()
    {
        var alt = IdentificationDiagnoser.Diagnose(Other, Monitored, "Everyday Life (digital)", new[] { "Album release not requested" });
        Expect(alt.Category == IdentificationCategory.AlternateEdition && alt.EditionDiffers, "accepted match to another edition = alternate edition");
        Expect(IdentificationDiagnoser.Diagnose(Monitored, Monitored, null, Array.Empty<string>()).Category == IdentificationCategory.Identified, "identified");
        Expect(IdentificationDiagnoser.Diagnose(null, Monitored, null, Array.Empty<string>()).Category == IdentificationCategory.Unidentified, "unidentified");
        var comma = IdentificationDiagnoser.Diagnose(Monitored, Monitored, null, new[] { "Album match is not close enough: 72,0 % vs 80 % [artist]" });
        Expect(comma.AlbumMatchPercent == 72 && comma.Category == IdentificationCategory.WeakHostMatch, "comma decimal culture parsed");
        var tight = IdentificationDiagnoser.Diagnose(Monitored, Monitored, null, new[] { "Album match is not close enough: 72% vs 80%" });
        Expect(tight.AlbumMatchPercent == 72, "no-space percent parsed");
        Expect(IdentificationDiagnoser.Diagnose(Monitored, Monitored, null, new[] { "No tracks matched" }).Category == IdentificationCategory.WeakHostMatch, "no tracks matched");
        Expect(IdentificationDiagnoser.IsIdentificationRejection("Worst track match: 50.0 % vs 60 % [track title]") &&
            !IdentificationDiagnoser.IsIdentificationRejection("Not an upgrade for existing track file(s)"), "rejection classification");
    }

    private static void Titles()
    {
        Expect(ProvisionalIdentity.NormalizeTitle("Chop Suey!") == ProvisionalIdentity.NormalizeTitle("chop suey"), "punctuation and case ignored");
        Expect(ProvisionalIdentity.NormalizeTitle("Èkó") == "eko", "accents folded");
        Expect(ProvisionalIdentity.NormalizeTitle("بنی آدم").Length > 0, "non-Latin scripts kept, not erased");
        Expect(ProvisionalIdentity.NormalizeTitle("=") == string.Empty && ProvisionalIdentity.NormalizeTitle("G") == "g", "a symbol-only title normalizes to nothing");
        Expect(ProvisionalIdentity.NormalizeTitle("Talk (Junkie XL remix)") != ProvisionalIdentity.NormalizeTitle("Talk"), "remix suffix keeps titles distinct");
        Expect(ProvisionalIdentity.NormalizeTitle("Rock & Roll") == ProvisionalIdentity.NormalizeTitle("Rock and Roll"), "ampersand = and");
    }

    // ---------- expanded production dataset (19 downloads) ----------
    private static void RocksOffTrailer()
    {
        // The exact 180 trailing bytes the operator found in the real file at the failure offset: a 52-byte Lyrics3 v2 block
        // (IND + CRC fields, declared size 000037) followed by a 128-byte ID3v1 tag. The audio frames here are synthetic.
        var lyrics3 = "LYRICSBEGININD0000200CRC0000873C14A3C000037LYRICS200"u8.ToArray();
        Expect(lyrics3.Length == 52, "the Lyrics3 block is 52 bytes");
        var v1 = new byte[128]; v1[0] = (byte)'T'; v1[1] = (byte)'A'; v1[2] = (byte)'G';
        var id3 = new byte[] { (byte)'I', (byte)'D', (byte)'3', 3, 0, 0, 0, 0, 1, 0 }.Concat(new byte[128]).ToArray();
        var audio = Frames(192, 300);
        var file = id3.Concat(audio).Concat(lyrics3).Concat(v1).ToArray();
        var problem = AudioIntegrity.Mp3Problem(file);
        Expect(problem != null && problem.StartsWith($"lost MPEG frame sync at byte {id3.Length + audio.Length} after 300 frames", StringComparison.Ordinal),
            $"M29 still refuses it with the production message shape ({problem})");
        var d = AudioIntegrity.Diagnose(file)!;
        Expect(d.FileLength - d.BreakOffset == 180 && d.AudioBytesAfterBreak == 52 && d.ResyncOffset == null && d.BytesAtBreak.Contains("Lyrics3", StringComparison.Ordinal),
            $"diagnosis: 180 trailing bytes, 52 before the ID3v1 tag, no resync, Lyrics3 ({d})");
    }

    private static void BoundedDiagnosis()
    {
        // 100 good frames, then a long run of bytes that look like sync but never chain, then valid frames beyond the budget.
        var good = Frames(192, 100);
        var noise = new byte[AudioIntegrity.ResyncScanBudgetBytes + 300_000];
        for (var i = 0; i < noise.Length; i += 2) { noise[i] = 0xFF; noise[i + 1] = 0xFB; }  // header-like bytes with invalid bitrate 0
        var file = good.Concat(noise).Concat(Frames(192, 50)).ToArray();
        Expect(AudioIntegrity.Mp3Problem(file) is not null, "acceptance: still refused");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var d = AudioIntegrity.Diagnose(file)!;
        watch.Stop();
        Expect(d.ResyncOffset == null && d.ResyncSearchLimitedTo == AudioIntegrity.ResyncScanBudgetBytes, $"the search stops at the budget ({d})");
        Expect(d.ToString().Contains("search bounded", StringComparison.Ordinal) && d.ToString().Contains("still refused", StringComparison.Ordinal), d.ToString());
        Expect(watch.Elapsed < TimeSpan.FromSeconds(5), $"bounded work ({watch.ElapsedMilliseconds} ms)");

        // Within the budget a resync is still found, and a clean file is still accepted with no diagnosis.
        var near = good.Concat(new byte[1000]).Concat(Frames(192, 50)).ToArray();
        Expect(AudioIntegrity.Diagnose(near)!.ResyncOffset == good.Length + 1000, "resync within budget");
        Expect(AudioIntegrity.Mp3Problem(Frames(192, 100)) is null && AudioIntegrity.Diagnose(Frames(192, 100)) is null, "clean file unchanged");
    }

    private static void Gorillaz()
    {
        var r = Release("Gorillaz", "Gorillaz", new[] { ("Re-Hash", 217_000), ("5/4", 159_000), ("Tomorrow Comes Today", 192_000) });
        var reject = new[] { "Worst track match: 60.0 % vs 60 % [track title, track length]", "Album match is not close enough: 78.4 % vs 80 % [tracks, unmatched tracks]" };
        var d = IdentificationDiagnoser.Diagnose(r.ReleaseId, r.ReleaseId, null, reject);
        Expect(d.Category == IdentificationCategory.WeakHostMatch && !d.EditionDiffers && d.WorstTrackMatchPercent == 60 && d.WorstTrackRequiredPercent == 60,
            "same release, rejected on the worst track");
        Expect(d.Summary.Contains("rounded", StringComparison.Ordinal), "a 60% vs 60% display is explained as rounding below the threshold");
        foreach (var a in Assess(r, true, File(r, 1, accepted: false, rejections: reject), File(r, 2, accepted: false, rejections: reject)))
            Has(a, UncertaintyCodes.HostMatchRejected);
        Expect(!IdentificationDiagnoser.Diagnose(r.ReleaseId, r.ReleaseId, null, new[] { "Album match is not close enough: 72.0 % vs 80 % [artist]" }).Summary.Contains("rounded", StringComparison.Ordinal),
            "no rounding note when the score is clearly below");
    }

    private static void OtherEditions()
    {
        // Accepted matches to another edition (24-bit reissue, standard vs bonus-track monitored, isolated single vs album).
        foreach (var (title, why) in new[] { ("All Hope Is Gone", "24-bit reissue"), ("Fush Yu Mang", "standard vs bonus edition"), ("I Am the Walrus", "single vs album edition") })
        {
            var d = IdentificationDiagnoser.Diagnose(Other, Monitored, title + " (other edition)", new[] { "Album release not requested" });
            Expect(d.Category == IdentificationCategory.AlternateEdition && d.EditionDiffers, $"{why}: an alternate edition, not a weak match");
            var r = Release(title, "Band", new[] { ("Song One", 200_000), ("Song Two", 210_000) });
            foreach (var a in Assess(r, false, File(r, 1, accepted: false, rejections: new[] { "Album release not requested" })))
            {
                Has(a, UncertaintyCodes.EditionDisagreement);
                Has(a, UncertaintyCodes.HostMatchRejected);
            }
        }

        // Even a forced provisional tier cannot cross editions inside the projection (Walrus: MP3-320 vs existing FLAC 24-bit).
        var walrus = Release("I Am the Walrus", "The Beatles", new[] { ("I Am the Walrus", 275_000) });
        var (download, album) = Snapshots(walrus, new[] { 1 }, new[] { (1, "H", false) }, quality: "L", edition: Other);
        var forced = ImmutableArray.Create(new IdentityAssessment("01.flac", walrus.Tracks[0].RecordingId, IdentityTier.Provisional, ImmutableArray<string>.Empty, ImmutableArray<string>.Empty));
        var c = ProvisionalProjection.Project(download, album, new FakeHostPolicy(), forced, "plan").Comparisons.Single();
        Expect(c.Action == TentativeAction.None && c.Reason == ReasonCodes.EditionMismatch, "no tentative comparison across editions");
    }

    private static void Aliases()
    {
        var r = Release("Stronger", "Ye", new[] { ("Stronger", 311_000) });
        var alias = Assess(r, true, File(r, 1, t => t with { ArtistName = "Kanye West" })).Single();
        Tier(alias, IdentityTier.Unverified, "an artist alias is not resolved by tag text");
        Has(alias, UncertaintyCodes.ArtistTagMismatch);
        var joint = Assess(r, true, File(r, 1, t => t with { ArtistName = "Ye & Ty Dolla $ign" })).Single();
        Has(joint, UncertaintyCodes.CollaborativeCredit);
        var featured = Assess(r, true, File(r, 1, t => t with { ArtistName = "Ye feat. Dwele" })).Single();
        Has(featured, UncertaintyCodes.CollaborativeCredit);
    }

    private static void RemixSingle()
    {
        var r = Release("Get Lucky", "Daft Punk", new[] { ("Get Lucky", 248_000) });
        var remix = Assess(r, true, File(r, 1, t => t with { Title = "Get Lucky (Daft Punk Remix)", DurationMs = 369_000 })).Single();
        Has(remix, UncertaintyCodes.TitleMismatch);
        Has(remix, UncertaintyCodes.DurationMismatch);
        var edit = Assess(r, true, File(r, 1, t => t with { Title = "Get Lucky (Radio Edit)", DurationMs = 248_000 })).Single();
        Has(edit, UncertaintyCodes.TitleMismatch);
    }

    private static void AbsentFolder()
    {
        var never = LibraryAvailability.ExplainArtistFolder("Absent", true, 0);
        var moved = LibraryAvailability.ExplainArtistFolder("Absent", true, 12);
        var offline = LibraryAvailability.ExplainArtistFolder("Absent", false, 0);
        var denied = LibraryAvailability.ExplainArtistFolder("Error", true, 3);
        Expect(never.Contains("never created", StringComparison.Ordinal) && never.Contains("Nothing is previewed", StringComparison.Ordinal), never);
        Expect(moved.Contains("12 file(s)", StringComparison.Ordinal) && moved.Contains("moved", StringComparison.Ordinal), moved);
        Expect(offline.Contains("disconnected", StringComparison.Ordinal), offline);
        Expect(denied.Contains("permission", StringComparison.Ordinal), denied);
    }
}
