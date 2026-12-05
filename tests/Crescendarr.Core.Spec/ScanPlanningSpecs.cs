using System.Collections.Immutable;
using Crescendarr.Core.Policies;
using Crescendarr.Core.Recordings;

// M31b-2d: pure planning for the manual fingerprint scan (cache identity and candidate selection).
internal static class ScanPlanningSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("K01 cache: reusable only when EVERY key field matches; invalid, oversized, future or mismatched entries are never trusted", Cache),
        ("K02 candidates: whole recordings only, tag prerequisites, availability, durations, per-run limit, preferred copy first", Candidates),
    };

    private static void Expect(bool condition, string why) { if (!condition) throw new Exception(why); }

    private const string Rec = "00000001-0000-4000-8000-000000000001";

    private static FingerprintKey Key() => new(7, "/music/a.flac", 1000, 1000, 638000000000000000, AcousticCalibration.CalibratedSha256, "fpcalc version 1.5.1",
        2, 120, AcousticCalibration.Policy, StagingPolicy.PolicyVersion);

    private static FingerprintCacheEntry Entry(FingerprintKey? key = null, uint[]? items = null) =>
        new(FingerprintScanPolicy.CacheSchema, key ?? Key(), Rec, 240_000, items ?? Enumerable.Range(1, 948).Select(i => (uint)i).ToArray(), DateTime.UtcNow);

    private static void Cache()
    {
        var key = Key();
        Expect(FingerprintCache.Reusable(Entry(), key, Rec), "an exact match is reusable");
        foreach (var (changed, why) in new (FingerprintKey, string)[]
                 {
                     (key with { TrackFileId = 8 }, "track file"), (key with { Path = "/music/b.flac" }, "path"), (key with { ExpectedSize = 1001, ObservedSize = 1001 }, "size"),
                     (key with { ModifiedTicks = key.ModifiedTicks + 1 }, "modification time"), (key with { FpcalcSha256 = new string('b', 64) }, "binary hash"),
                     (key with { FpcalcVersion = "fpcalc version 1.5.2" }, "binary version"), (key with { Algorithm = 1 }, "algorithm"), (key with { WindowSeconds = 0 }, "window"),
                     (key with { CalibrationPolicy = "other" }, "calibration policy"), (key with { StagingPolicy = "staging-v2" }, "staging policy"),
                 })
            Expect(!FingerprintCache.Reusable(Entry(), changed, Rec), $"a different {why} invalidates the entry");
        Expect(!FingerprintCache.Reusable(Entry(), key, "00000001-0000-4000-8000-000000000002"), "a different recording ID invalidates it");
        Expect(FingerprintCache.Validate(Entry(key with { ObservedSize = 999 })) != null, "observed size differing from expected is invalid");
        Expect(FingerprintCache.Validate(Entry(items: Array.Empty<uint>())) != null && FingerprintCache.Validate(Entry(items: new uint[5000])) != null, "empty or oversized fingerprints are invalid");
        Expect(FingerprintCache.Validate(Entry() with { Schema = 2 }) != null, "an unknown schema is invalid");
        Expect(FingerprintCache.Validate(Entry() with { CapturedUtc = DateTime.UtcNow.AddDays(1) }) != null, "a capture time in the future is invalid");
        Expect(FingerprintCache.Validate(Entry() with { CapturedUtc = DateTime.Now }) != null || DateTime.Now.Kind == DateTimeKind.Utc, "local-time captures are invalid");
        Expect(!FingerprintCache.Reusable(null, key, Rec), "a missing entry is not reusable");
    }

    private static InventoryResult Inventory(params (string Key, int Preferred, (int File, AudioIdentityState State, Availability Availability, bool Multi)[] Copies)[] groups)
    {
        var built = groups.Select(g => new RecordingGroup(g.Key, ImmutableArray.Create(g.Key), "Song", ImmutableArray<AppearanceView>.Empty,
            g.Copies.Select(c => new CopyView(c.File, c.File, $"/m/{c.File}.flac", 1000 + c.File, "FLAC", ReleaseCategory.Album, true, c.Availability, AudioEvidence.Verified, 1,
                c.Multi, false, "Copy", null, c.State)).ToImmutableArray(), GroupDecision.Decided, g.Preferred, ImmutableArray<string>.Empty)).ToImmutableArray();
        return new InventoryResult(built, ImmutableArray<ReleaseFinding>.Empty, ImmutableArray<EditionOverlap>.Empty, ImmutableArray<VersionNeighbours>.Empty,
            new SpaceFigures(0, 0, 0, 0, 0, 0, "", 0, 0), new Dictionary<string, int>());
    }

    private static void Candidates()
    {
        var ok = AudioIdentityState.Agrees;
        var result = Inventory(
            ("r1", 2, new[] { (1, ok, Availability.Available, false), (2, AudioIdentityState.Incomplete, Availability.Available, false) }),
            ("r2", 3, new[] { (3, ok, Availability.Available, false), (4, AudioIdentityState.Contradicts, Availability.Available, false) }),
            ("r3", 5, new[] { (5, ok, Availability.Available, false), (6, ok, Availability.Unavailable, false) }),
            ("r4", 7, new[] { (7, ok, Availability.Available, true), (8, ok, Availability.Available, false) }),
            ("r5", 9, new[] { (9, ok, Availability.Available, false), (10, ok, Availability.Available, false) }),
            ("r6", 11, new[] { (11, ok, Availability.Available, false), (12, ok, Availability.Available, false) }),
            ("solo", 13, new[] { (13, ok, Availability.Available, false) }));
        var durations = Enumerable.Range(1, 13).Where(i => i != 10).ToDictionary(i => i, _ => 240_000L);
        var selection = FingerprintCandidates.Select(result, durations, 3);
        Expect(selection.Selected.Select(c => c.TrackFileId).SequenceEqual(new[] { 2, 1 }), "r1 selected whole, preferred copy first: " + string.Join(",", selection.Selected.Select(c => c.TrackFileId)));
        string Why(int file) => selection.Skipped.Single(s => s.TrackFileId == file).Reason;
        Expect(Why(4).Contains("tags first", StringComparison.Ordinal) && Why(3) == Why(4), "a contradicting copy excludes its whole recording (tags first)");
        Expect(Why(6).Contains("available", StringComparison.Ordinal), "an unavailable copy excludes the recording");
        Expect(Why(7).Contains("several recordings", StringComparison.Ordinal), "a multi-recording file excludes the recording");
        Expect(Why(10).Contains("duration", StringComparison.Ordinal), "a missing catalog duration excludes the recording");
        Expect(Why(11).Contains("limit", StringComparison.Ordinal) && Why(12).Contains("limit", StringComparison.Ordinal), "a recording that does not fit the per-run limit is skipped whole");
        Expect(!selection.Selected.Any(c => c.TrackFileId == 13) && !selection.Skipped.Any(s => s.TrackFileId == 13), "single-copy recordings are not candidates at all");
        Expect(FingerprintCandidates.Select(result, durations, 1000).Selected.Count <= FingerprintScanPolicy.MaxFilesPerRun, "the per-run limit is capped at 25");
    }
}
