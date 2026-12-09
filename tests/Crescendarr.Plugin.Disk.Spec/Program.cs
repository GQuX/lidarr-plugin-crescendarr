using System.Security.Cryptography;
using NzbDrone.Core.Plugins.Crescendarr;

// Specs for the bounded-memory verified I/O introduced by the post-M23 cleanup (PR #60). They pin the integrity rules
// the M13-M23 journal and recovery depend on: a bad source never touches the destination tree, a copy never
// overwrites, a failed write leaves no visible or partial file, and the streaming hash equals a whole-buffer hash.
internal static class Program
{
    private static string root = string.Empty;

    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--w1-child") return JournalRootSpecs.ChildMain(args);
        if (args.Length > 0 && args[0] == "--reservation-child") return WriterReservationSpecs.ChildMain(args);
        var specs = new (string Name, Action Test)[]
        {
            ("Streaming Sha equals whole-buffer SHA-256 on a multi-chunk file", StreamingSha),
            ("CopyVerified places identical bytes and leaves no partial file", CopySucceeds),
            ("CopyVerified with a mismatched source creates no destination directory", MismatchCreatesNothing),
            ("CopyVerified never overwrites an existing destination and cleans its temp", NoOverwrite),
            ("CopyVerified of an empty file", EmptyFile),
            ("WriteDurable without replace keeps the original and leaves no partial", DurableNoReplace),
            ("WriteDurable with replace swaps content atomically", DurableReplace),
            ("WriteDurable refuses to write over a dangling symlink", DanglingLink),
            ("Probe distinguishes absent, file and directory", ProbeStates),
            ("M31a bounded probe: available files, one worker thread", BoundedAvailable),
            ("M31a bounded probe: an unreachable root makes its files unknown without per-file calls", BoundedRootDown),
            ("Beta 2 bounded probe: every root is checked per run; unreachable, frozen and stuck roots are never reported available", BoundedRootStates),
            ("Beta 2 rotation: a root available at the pre-check but unavailable at the window probe suppresses history OUTSIDE the window", RootFailsSecondCheck),
            ("M31a bounded probe: a frozen call returns within the deadline, latches stuck, never spawns a second thread", BoundedFrozen),
            ("M31a bounded probe: per-run stat budget and total deadline leave the rest NotProbed (unknown)", BoundedBudget),
            ("M31a bounded probe: real files on disk (missing, size mismatch, symlink, available)", BoundedRealFiles),
            ("M31b inspector: second run answers from the cache after a stat, without reading tags", InspectCacheHit),
            ("M31b inspector: size or modification-time change invalidates exactly that entry", InspectInvalidation),
            ("M31b inspector: read budget per run; cached files do not count; the rest stay not inspected", InspectBudget),
            ("M31b inspector: a frozen read stops inspection within its deadline, latches the worker, never retries", InspectFrozen),
            ("M31b inspector: corrupt files are cached as unreadable; a vanished file is evicted; reader exceptions are contained", InspectCorruptAndMissing),
            ("M31b inspector: an interrupted run keeps prior cache entries; a policy change invalidates everything", InspectInterruptedAndPolicy),
            ("M31b-1.1: a size differing from Lidarr's record is never read or answered from the cache; availability is downgraded", InspectSizeDiffersFromRecord),
            ("M31b-1.1: a file changed, grown, retouched or deleted WHILE being read keeps no evidence and is not cached", InspectChangedDuringRead),
            ("M31b-1.1 (review fix): only a CONFIRMED absence is Missing; unreachable, empty or erroring folders are unknown storage", InspectMissingVersusUnknown),
            ("M31b inspector (review fix): the run's total deadline bounds every wait; a budget cut is not 'storage unavailable' and queues nothing", InspectTotalDeadline),
        }.Concat(FpcalcSpecs.All).Concat(JournalRootSpecs.All).Concat(StorageGateSpecs.All).Concat(WriterReservationSpecs.All).Concat(AddOnlyRulesSpecs.All).Concat(StagingOwnershipSpecs.All).Concat(NativeCheckpointSpecs.All).ToArray();
        var failed = 0;
        foreach (var (name, test) in specs)
        {
            root = Path.Combine(Path.GetTempPath(), "crescendarr-disk-spec-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                test();
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception error)
            {
                failed++;
                Console.WriteLine($"FAIL {name}: {error.GetType().Name}: {error.Message}");
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        Console.WriteLine(failed == 0 ? $"ALL {specs.Length} DISK SPECS PASSED" : $"{failed} DISK SPEC(S) FAILED");
        return failed == 0 ? 0 : 1;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static byte[] Payload(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string[] Partials() => Directory.GetFiles(root, "*.partial-*", SearchOption.AllDirectories);

    private static void StreamingSha()
    {
        var bytes = Payload((3 * 1024 * 1024) + 12345, 1);
        Check(Disk.Sha(Write("big.flac", bytes)) == Hex(bytes), "streaming hash differs from buffer hash");
        Check(Disk.Sha(bytes) == Hex(bytes), "buffer overload differs");
    }

    private static void CopySucceeds()
    {
        var bytes = Payload((2 * 1024 * 1024) + 7, 2);
        var source = Write("source/a.flac", bytes);
        var destination = Path.Combine(root, "library", "artist", "a.flac");
        Disk.CopyVerified(source, destination, Hex(bytes));
        Check(File.ReadAllBytes(destination).AsSpan().SequenceEqual(bytes), "placed bytes differ");
        Check(File.ReadAllBytes(source).AsSpan().SequenceEqual(bytes), "source was altered");
        Check(Partials().Length == 0, "partial file left behind");
    }

    private static void MismatchCreatesNothing()
    {
        var source = Write("source/a.lrc", Payload(4096, 3));
        var destinationDirectory = Path.Combine(root, "library", "new-artist");
        var threw = false;
        try { Disk.CopyVerified(source, Path.Combine(destinationDirectory, "a.lrc"), Hex(Payload(4096, 99))); }
        catch (CrescendarrGuardException) { threw = true; }
        Check(threw, "a mismatched source was copied");
        Check(!Directory.Exists(destinationDirectory), "destination directory was created for a mismatched source");
        Check(Partials().Length == 0, "partial file left behind");
    }

    private static void NoOverwrite()
    {
        var bytes = Payload(300_000, 4);
        var source = Write("source/a.mp3", bytes);
        var original = Payload(1000, 5);
        var destination = Write("library/a.mp3", original);
        var threw = false;
        try { Disk.CopyVerified(source, destination, Hex(bytes)); }
        catch (IOException) { threw = true; }
        Check(threw, "an existing destination was overwritten or no error raised");
        Check(File.ReadAllBytes(destination).AsSpan().SequenceEqual(original), "existing destination changed");
        Check(Partials().Length == 0, "partial file left behind after the refused rename");
    }

    private static void EmptyFile()
    {
        var source = Write("source/empty.lrc", Array.Empty<byte>());
        var destination = Path.Combine(root, "library", "empty.lrc");
        Disk.CopyVerified(source, destination, Hex(Array.Empty<byte>()));
        Check(new FileInfo(destination).Length == 0, "empty copy not placed");
    }

    private static void DurableNoReplace()
    {
        var path = Write("ops/journal.json", Payload(100, 6));
        var before = File.ReadAllBytes(path);
        var threw = false;
        try { Disk.WriteDurable(path, "{}", replace: false); }
        catch (IOException) { threw = true; }
        Check(threw, "no-replace write over an existing file did not fail");
        Check(File.ReadAllBytes(path).AsSpan().SequenceEqual(before), "original changed");
        Check(Partials().Length == 0, "partial file left behind");
    }

    private static void DurableReplace()
    {
        var path = Write("ops/journal.json", Payload(100, 7));
        Disk.WriteDurable(path, "{\"v\":4}", replace: true);
        Check(File.ReadAllText(path) == "{\"v\":4}", "replacement not visible");
        Check(Partials().Length == 0, "partial file left behind");
    }

    private static void DanglingLink()
    {
        if (OperatingSystem.IsWindows())
        {
            Console.WriteLine("  (symlink case runs on Linux CI only)");
            return;
        }

        var link = Path.Combine(root, "library", "a.lrc");
        Directory.CreateDirectory(Path.GetDirectoryName(link));
        File.CreateSymbolicLink(link, Path.Combine(root, "elsewhere", "missing.lrc"));
        var threw = false;
        try { Disk.WriteDurable(link, "x", replace: false); }
        catch (CrescendarrGuardException) { threw = true; }
        Check(threw, "wrote through a dangling symlink");
        Check(!Directory.Exists(Path.Combine(root, "elsewhere")), "link target tree was created");
    }

    private static void ProbeStates()
    {
        var file = Write("x/file.mp3", Payload(10, 8));
        Check(Disk.Probe(file) == Disk.PathState.File, "file not reported as File");
        Check(Disk.Probe(Path.GetDirectoryName(file)) == Disk.PathState.Directory, "dir not reported as Directory");
        Check(Disk.Probe(Path.Combine(root, "nope", "missing.mp3")) == Disk.PathState.Absent, "missing not reported as Absent");
    }

    private static List<ProbeRequest> Requests(string rootPath, int count) =>
        Enumerable.Range(1, count).Select(i => new ProbeRequest(i, $"{rootPath}/f{i}.flac", 10, rootPath)).ToList();

    private static void BoundedAvailable()
    {
        var probe = new BoundedProbe(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available);
        var report = probe.Run(Requests("/lib", 5), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), 100);
        Check(report.Answers.Values.All(a => a == ProbeAnswer.Available) && report.Performed == 5 && probe.ThreadsCreated == 1, "five available, one thread");
    }

    private static void BoundedRootDown()
    {
        var fileCalls = 0;
        var probe = new BoundedProbe(_ => ProbeAnswer.Unavailable, _ => { Interlocked.Increment(ref fileCalls); return ProbeAnswer.Available; });
        var report = probe.Run(Requests("/nas", 4), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), 100);
        Check(report.Answers.Values.All(a => a == ProbeAnswer.Unavailable) && fileCalls == 0, "root down: every copy unknown, no file stat issued");
        Check(report.Notes.Any(n => n.Contains("never treated as absent", StringComparison.Ordinal)), "the note says unknown, not absent");
    }

    private static void BoundedRootStates()
    {
        using var frozen = new ManualResetEventSlim(false);
        var probe = new BoundedProbe(root => root switch
        {
            "/up" => ProbeAnswer.Available,
            "/wfrozen" => frozen.Wait(TimeSpan.FromSeconds(10)) ? ProbeAnswer.Available : ProbeAnswer.Available,
            _ => ProbeAnswer.Unavailable,
        }, _ => ProbeAnswer.Available);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var states = probe.ProbeRoots(new[] { "/up", "/down", "/up", "/wfrozen", "/zlast" }, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(20));
        Check(clock.Elapsed < TimeSpan.FromSeconds(3), $"bounded ({clock.ElapsedMilliseconds} ms)");
        // Roots are checked in ordinal order; a stuck worker makes every later root unknown (see below).
        Check(states.Count == 4 && states["/up"] == ProbeAnswer.Available && states["/down"] == ProbeAnswer.Unavailable,
            "each distinct root is checked once; a root that does not answer as available is not available");
        Check(states["/wfrozen"] == ProbeAnswer.Unavailable && probe.Stuck && states["/zlast"] == ProbeAnswer.Unavailable,
            "a frozen root times out as unavailable, latches the worker, and later roots are unavailable without any call");
        frozen.Set();
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (probe.Stuck && waited.Elapsed < TimeSpan.FromSeconds(5)) Thread.Sleep(20);
        Check(probe.ProbeRoots(new[] { "/up" }, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5))["/up"] == ProbeAnswer.Available && probe.ThreadsCreated == 1,
            "once the call returns, the same single worker answers again");
    }

    private static void RootFailsSecondCheck()
    {
        // "/nas" answers the FIRST root check (ProbeRoots) as available and the SECOND one (the window probe's own root check)
        // as unavailable, immediately and without latching the worker. "/up" is always fine.
        var nasCalls = 0;
        var probe = new BoundedProbe(root => root == "/nas" && Interlocked.Increment(ref nasCalls) > 1 ? ProbeAnswer.Unavailable : ProbeAnswer.Available,
            _ => ProbeAnswer.Available);
        var day0 = new DateTime(2026, 12, 1, 3, 0, 0, DateTimeKind.Utc);
        var day1 = day0.AddDays(1);
        static Crescendarr.Core.Recordings.RotationGroup G(string key, int id, string root) =>
            new(key, System.Collections.Immutable.ImmutableArray.Create(new Crescendarr.Core.Recordings.RotationCopy(id, $"{root}/f{id}.flac", 100 + id)));
        var groups = Crescendarr.Core.Recordings.AvailabilityRotation.Normalize(new[] { G("a-up", 1, "/up"), G("b-nas", 2, "/nas"), G("c-nas", 3, "/nas") });
        var rootOf = new Dictionary<int, string> { [1] = "/up", [2] = "/nas", [3] = "/nas" };
        // Day 0: every copy observed Available.
        var state = new Crescendarr.Core.Recordings.AvailabilityRotationState();
        var plan0 = Crescendarr.Core.Recordings.AvailabilityRotation.Plan(groups, state, 3);
        state = Crescendarr.Core.Recordings.AvailabilityRotation.Apply(plan0, groups, state,
            plan0.Requests.ToDictionary(c => c.TrackFileId, _ => Crescendarr.Core.Recordings.Availability.Available), day0).State;

        // Day 1: the window holds two groups (a-up, b-nas); c-nas lies OUTSIDE it.
        var plan = Crescendarr.Core.Recordings.AvailabilityRotation.Plan(groups, state, 2);
        Check(plan.Window.Select(g => g.Key).SequenceEqual(new[] { "a-up", "b-nas" }), "day 1 window: a-up and b-nas; c-nas is outside it");
        var pre = probe.ProbeRoots(rootOf.Values, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
        Check(pre["/nas"] == ProbeAnswer.Available, "first root check: /nas answered available");
        var window = probe.Run(plan.Requests.Select(c => new ProbeRequest(c.TrackFileId, c.Path, c.Size, rootOf[c.TrackFileId])).ToList(), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), 100);
        Check(window.Roots!["/nas"] == ProbeAnswer.Unavailable && !window.WorkerStuck && !probe.Stuck, "second root check: /nas unavailable, worker NOT latched");
        var unavailable = BoundedProbe.UnavailableRoots(rootOf.Values, pre, window);
        Check(unavailable.SetEquals(new[] { "/nas" }), $"the combined snapshot marks /nas unavailable ({string.Join(",", unavailable)})");
        var outcome = Crescendarr.Core.Recordings.AvailabilityRotation.Apply(plan, groups, state,
            window.Answers.ToDictionary(a => a.Key, a => Enum.Parse<Crescendarr.Core.Recordings.Availability>(a.Value.ToString())), day1,
            rootOf.Where(p => unavailable.Contains(p.Value)).Select(p => p.Key).ToHashSet());
        Check(outcome.Availability[3] == Crescendarr.Core.Recordings.Availability.Unavailable && outcome.ObservedUtc[3] == day1,
            "c-nas (outside the window, day-0 history Available) is Unavailable for day 1: its history cannot support the decision");
        Check(outcome.Availability[2] == Crescendarr.Core.Recordings.Availability.Unavailable, "b-nas (in the window) is judged by its own unavailable answer");
        Check(outcome.Availability[1] == Crescendarr.Core.Recordings.Availability.Available && outcome.ObservedUtc[1] == day1, "a-up is confirmed today");
        Check(outcome.State.Observations[3].Answer == Crescendarr.Core.Recordings.Availability.Available && outcome.State.Observations[3].ObservedUtc == day0,
            "c-nas's stored history stays dated day 0 for when /nas answers again");
        // Control: with only the first check (the defect), c-nas would have used its day-0 history.
        var onlyFirst = rootOf.Where(p => pre[p.Value] != ProbeAnswer.Available).Select(p => p.Key).ToHashSet();
        Check(onlyFirst.Count == 0, "control: the first check alone suppresses nothing, which is exactly the defect being fixed");
    }

    private static void BoundedFrozen()
    {
        using var frozen = new ManualResetEventSlim(false);
        var calls = 0;
        var probe = new BoundedProbe(_ => ProbeAnswer.Available, r =>
        {
            Interlocked.Increment(ref calls);
            if (r.Id == 2) frozen.Wait();          // a kernel CIFS call against a SIGSTOPped server
            return ProbeAnswer.Available;
        });

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var first = probe.Run(Requests("/nas", 5), TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(30), 100);
        clock.Stop();
        Check(clock.Elapsed < TimeSpan.FromSeconds(3), $"the run returned within its deadline ({clock.ElapsedMilliseconds} ms)");
        Check(first.Answers[1] == ProbeAnswer.Available && first.Answers[2] == ProbeAnswer.Unavailable &&
              first.Answers[3] == ProbeAnswer.Unavailable && first.Answers[5] == ProbeAnswer.Unavailable, "frozen call and everything after it are unknown");
        Check(first.WorkerStuck && probe.Stuck, "the worker is latched stuck");

        var second = probe.Run(Requests("/nas", 3), TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(30), 100);
        Check(second.Answers.Values.All(a => a == ProbeAnswer.Unavailable) && second.Performed == 0, "while stuck, a later run answers unknown at once");
        Check(probe.ThreadsCreated == 1 && calls == 2, $"no second thread and no further storage calls while stuck (threads={probe.ThreadsCreated}, calls={calls})");

        frozen.Set();                                  // the share thaws; the stuck call finally returns
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (probe.Stuck && waited.Elapsed < TimeSpan.FromSeconds(5)) Thread.Sleep(20);
        var third = probe.Run(Requests("/nas", 3), TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(30), 100);
        Check(!probe.Stuck && third.Answers.Values.All(a => a == ProbeAnswer.Available) && probe.ThreadsCreated == 1, "after the call returns, the same worker resumes");
    }

    private static void BoundedBudget()
    {
        var probe = new BoundedProbe(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available);
        var report = probe.Run(Requests("/lib", 5), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), 2);
        Check(report.Performed == 2 && report.Answers.Values.Count(a => a == ProbeAnswer.NotProbed) == 3, "budget of 2 stats: 3 not probed");
        var started = 0;
        var slow = new BoundedProbe(_ => ProbeAnswer.Available, _ => { Interlocked.Increment(ref started); Thread.Sleep(150); return ProbeAnswer.Available; });
        var timed = slow.Run(Requests("/lib", 20), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(400), 100);
        Thread.Sleep(400);   // let any abandoned probe finish, then count what the worker really started
        Check(timed.Answers.Values.Any(a => a == ProbeAnswer.NotProbed) && timed.Performed < 20, $"total deadline stops probing ({timed.Performed} performed)");
        Check(started <= timed.Performed + 1, $"no I/O is queued beyond the deadline (started {started}, completed {timed.Performed})");
    }

    private static void BoundedRealFiles()
    {
        var lib = Path.Combine(root, "lib");
        Directory.CreateDirectory(lib);
        File.WriteAllBytes(Path.Combine(lib, "ok.flac"), new byte[10]);
        File.WriteAllBytes(Path.Combine(lib, "short.flac"), new byte[3]);
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllBytes(Path.Combine(outside, "real.flac"), new byte[10]);
        var requests = new List<ProbeRequest>
        {
            new(1, Path.Combine(lib, "ok.flac"), 10, lib),
            new(2, Path.Combine(lib, "gone.flac"), 10, lib),
            new(3, Path.Combine(lib, "short.flac"), 10, lib),
        };
        if (OperatingSystem.IsLinux())
        {
            Directory.CreateSymbolicLink(Path.Combine(lib, "linked"), outside);
            requests.Add(new(4, Path.Combine(lib, "linked", "real.flac"), 10, lib));
        }
        else
        {
            Console.WriteLine("  (symlink case runs on Linux CI only)");
        }

        var report = BoundedProbe.Shared.Run(requests, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), 100);
        Check(report.Answers[1] == ProbeAnswer.Available && report.Answers[2] == ProbeAnswer.Missing &&
              report.Answers[3] == ProbeAnswer.SizeMismatch && (!report.Answers.ContainsKey(4) || report.Answers[4] == ProbeAnswer.ReachedThroughLink),
            $"real states: {string.Join(",", report.Answers.OrderBy(a => a.Key).Select(a => a.Value))}");
    }

    // ---------- M31b inspector ----------
    private static readonly Crescendarr.Core.Recordings.TagReading GoodTags =
        new(Crescendarr.Core.Recordings.InspectionStatus.Read, "00000001-0000-4000-8000-000000000001", null, "Song", "Band", 200_000, false, null);

    private static (List<InspectionCandidate> Candidates, string Dir) AudioFiles(int count)
    {
        var dir = Path.Combine(root, "music");
        Directory.CreateDirectory(dir);
        var list = new List<InspectionCandidate>();
        for (var i = 1; i <= count; i++)
        {
            var path = Path.Combine(dir, $"{i:00}.flac");
            File.WriteAllBytes(path, new byte[100 + i]);
            list.Add(new InspectionCandidate(i, path, 100 + i));
        }

        return (list, dir);
    }

    private static void InspectCacheHit()
    {
        var (files, _) = AudioFiles(3);
        var reads = 0;
        var inspector = new AudioEvidenceInspector(new BoundedProbe(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available), _ => { Interlocked.Increment(ref reads); return GoodTags; });
        var cache = new AudioEvidenceInspector.CacheFile();
        var first = inspector.Inspect(files, cache, 100, TimeSpan.FromSeconds(30));
        var second = inspector.Inspect(files, cache, 100, TimeSpan.FromSeconds(30));
        Check(first.Reads == 3 && first.CacheHits == 0 && second.Reads == 0 && second.CacheHits == 3 && reads == 3, $"3 reads, then 3 cache hits (reads={reads})");
        Check(second.Readings.Values.All(r => r.FromCache && r.RecordingId == GoodTags.RecordingId), "cached readings carry the evidence and say they are cached");
        var reloaded = AudioEvidenceInspector.LoadCache(Path.Combine(root, "none.json"));
        Check(reloaded.Entries.Count == 0, "a missing cache file starts empty");
        var path = Path.Combine(root, "cache.json");
        File.WriteAllText(path, AudioEvidenceInspector.Serialize(cache));
        Check(AudioEvidenceInspector.LoadCache(path).Entries.Count == 3, "the cache round-trips through its file");
    }

    private static void InspectInvalidation()
    {
        var (files, _) = AudioFiles(3);
        var reads = 0;
        var inspector = new AudioEvidenceInspector(new BoundedProbe(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available), _ => { Interlocked.Increment(ref reads); return GoodTags; });
        var cache = new AudioEvidenceInspector.CacheFile();
        inspector.Inspect(files, cache, 100, TimeSpan.FromSeconds(30));
        File.SetLastWriteTimeUtc(files[0].Path, DateTime.UtcNow.AddMinutes(5));       // retagged elsewhere
        File.WriteAllBytes(files[1].Path, new byte[999]);                               // replaced, and Lidarr rescanned it (record now 999)
        files[1] = files[1] with { ExpectedSize = 999 };
        var again = inspector.Inspect(files, cache, 100, TimeSpan.FromSeconds(30));
        Check(again.Reads == 2 && again.CacheHits == 1 && reads == 5, $"exactly the two changed files are re-read (reads={again.Reads}, hits={again.CacheHits})");
    }

    private static void InspectBudget()
    {
        var (files, _) = AudioFiles(5);
        var inspector = new AudioEvidenceInspector(new BoundedProbe(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available), _ => GoodTags);
        var cache = new AudioEvidenceInspector.CacheFile();
        var first = inspector.Inspect(files, cache, 2, TimeSpan.FromSeconds(30));
        Check(first.Reads == 2 && first.BudgetExhausted && first.Readings.Count == 2, "budget 2: two read, three left not inspected");
        var second = inspector.Inspect(files, cache, 2, TimeSpan.FromSeconds(30));
        Check(second.CacheHits == 2 && second.Reads == 2 && second.Readings.Count == 4, "next run: 2 cached (free) + 2 new reads");
    }

    private static void InspectFrozen()
    {
        var (files, _) = AudioFiles(4);
        using var frozen = new ManualResetEventSlim(false);
        var calls = 0;
        var worker = new BoundedProbe(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available);
        var inspector = new AudioEvidenceInspector(worker, path =>
        {
            Interlocked.Increment(ref calls);
            if (path.EndsWith("02.flac", StringComparison.Ordinal)) frozen.Wait();      // tag read against a SIGSTOPped server
            return GoodTags;
        });
        var cache = new AudioEvidenceInspector.CacheFile();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var report = inspector.Inspect(files, cache, 100, TimeSpan.FromSeconds(60));
        clock.Stop();
        Check(clock.Elapsed < AudioEvidenceInspector.PerFile + TimeSpan.FromSeconds(3), $"returned within one per-file deadline ({clock.ElapsedMilliseconds} ms)");
        Check(report.Readings[2].Status == Crescendarr.Core.Recordings.InspectionStatus.StorageUnavailable && report.WorkerStuck && !report.Readings.ContainsKey(3),
            "the frozen file is 'storage unavailable' and inspection stopped");
        Check(calls == 2 && !cache.Entries.ContainsKey("2"), "no further reads and nothing cached for the frozen file");
        var again = inspector.Inspect(files, cache, 100, TimeSpan.FromSeconds(60));
        Check(again.Readings.Count == 0 && calls == 2 && worker.ThreadsCreated == 1, "while stuck, a new run issues no storage call at all");
        frozen.Set();
    }

    private static void InspectCorruptAndMissing()
    {
        var (files, _) = AudioFiles(3);
        var reads = 0;
        var unreadable = new Crescendarr.Core.Recordings.TagReading(Crescendarr.Core.Recordings.InspectionStatus.Unreadable, null, null, null, null, 0, false, "header not found");
        var inspector = new AudioEvidenceInspector(new BoundedProbe(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available), path =>
        {
            Interlocked.Increment(ref reads);
            if (path.EndsWith("03.flac", StringComparison.Ordinal)) throw new InvalidDataException("parser bug");
            return path.EndsWith("01.flac", StringComparison.Ordinal) ? unreadable : GoodTags;
        });
        var cache = new AudioEvidenceInspector.CacheFile();
        var first = inspector.Inspect(files, cache, 100, TimeSpan.FromSeconds(30));
        Check(first.Readings[1].Status == Crescendarr.Core.Recordings.InspectionStatus.Unreadable && cache.Entries.ContainsKey("1"), "corrupt: unreadable and cached");
        Check(first.Readings[3].Status == Crescendarr.Core.Recordings.InspectionStatus.Unreadable && first.Failures == 2, "a reader exception is contained as unreadable");
        var second = inspector.Inspect(files, cache, 100, TimeSpan.FromSeconds(30));
        Check(second.Readings[1].FromCache, "the corrupt file is not re-read every run");
        File.Delete(files[1].Path);
        var third = inspector.Inspect(files, cache, 100, TimeSpan.FromSeconds(30));
        Check(third.Readings[2].Status == Crescendarr.Core.Recordings.InspectionStatus.Changed && !cache.Entries.ContainsKey("2") &&
              third.AvailabilityChanges[2] == Crescendarr.Core.Recordings.Availability.Missing, "a vanished file is reported as changed (now Missing) and evicted");
    }

    private static void InspectInterruptedAndPolicy()
    {
        var (files, dir) = AudioFiles(3);
        var inspector = new AudioEvidenceInspector(new BoundedProbe(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available), _ => GoodTags);
        var cache = new AudioEvidenceInspector.CacheFile();
        inspector.Inspect(files.Take(2).ToList(), cache, 100, TimeSpan.FromSeconds(30));
        var path = Path.Combine(root, "cache.json");
        File.WriteAllText(path, AudioEvidenceInspector.Serialize(cache));
        // A crash mid-run never rewrites the file: the next run starts from the last completed cache.
        var resumed = AudioEvidenceInspector.LoadCache(path);
        var next = inspector.Inspect(files, resumed, 100, TimeSpan.FromSeconds(30));
        Check(next.CacheHits == 2 && next.Reads == 1, "after an interruption only the unfinished file is read");
        File.WriteAllText(path, AudioEvidenceInspector.Serialize(resumed).Replace(AudioEvidenceInspector.CachePolicy, "embedded-tags-v0", StringComparison.Ordinal));
        Check(AudioEvidenceInspector.LoadCache(path).Entries.Count == 0, "an older cache policy is discarded");
        File.WriteAllText(path, "{ not json");
        Check(AudioEvidenceInspector.LoadCache(path).Entries.Count == 0, "an unreadable cache starts empty");
        _ = dir;
    }

    private static void InspectTotalDeadline()
    {
        // A slow (not frozen) share: each read takes 600 ms, the run may take 1.5 s, the per-file limit is 10 s.
        var (files, _) = AudioFiles(6);
        var slowWorker = new BoundedProbe(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available);
        var slow = new AudioEvidenceInspector(slowWorker, _ => { Thread.Sleep(600); return GoodTags; });
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var report = slow.Inspect(files, new AudioEvidenceInspector.CacheFile(), 100, TimeSpan.FromMilliseconds(1500));
        clock.Stop();
        Check(clock.Elapsed < TimeSpan.FromMilliseconds(1500) + TimeSpan.FromMilliseconds(400), $"the run respects its total deadline ({clock.ElapsedMilliseconds} ms, per-file limit 10 s)");
        Check(report.Readings.Values.All(r => r.Status == Crescendarr.Core.Recordings.InspectionStatus.Read) && report.BudgetExhausted && !report.WorkerStuck,
            $"files cut by the time budget are 'not inspected', never 'storage unavailable'; the worker is not latched ({report.Readings.Count} read)");

        // A single read that blocks past the run's budget (but has not overrun the 10 s per-file limit).
        using var hold = new ManualResetEventSlim(false);
        var calls = 0;
        var worker = new BoundedProbe(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available);
        var blocked = new AudioEvidenceInspector(worker, _ => { Interlocked.Increment(ref calls); hold.Wait(); return GoodTags; });
        clock.Restart();
        var cut = blocked.Inspect(files, new AudioEvidenceInspector.CacheFile(), 100, TimeSpan.FromSeconds(1));
        clock.Stop();
        Check(clock.Elapsed < TimeSpan.FromMilliseconds(1600), $"a blocking read cannot hold the run past its total deadline ({clock.ElapsedMilliseconds} ms, not 10 s)");
        Check(cut.Readings.Count == 0 && cut.BudgetExhausted && calls == 1, "nothing is reported for the cut file and nothing else was started");
        var meanwhile = blocked.Inspect(files, new AudioEvidenceInspector.CacheFile(), 100, TimeSpan.FromSeconds(1));
        Check(meanwhile.Readings.Count == 0 && calls == 1 && worker.ThreadsCreated == 1, "while that call is unresolved, a new run issues no storage call and starts no thread");
        hold.Set();
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (waited.Elapsed < TimeSpan.FromSeconds(5))
        {
            var again = blocked.Inspect(files.Take(1).ToList(), new AudioEvidenceInspector.CacheFile(), 100, TimeSpan.FromSeconds(5));
            if (again.Readings.Count == 1) break;
            Thread.Sleep(50);
        }

        Check(calls >= 2 && worker.ThreadsCreated == 1, "once the call returns, the same single worker resumes");
    }

    private static void InspectSizeDiffersFromRecord()
    {
        var (files, _) = AudioFiles(3);
        var reads = 0;
        var inspector = new AudioEvidenceInspector(new BoundedProbe(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available), _ => { Interlocked.Increment(ref reads); return GoodTags; });
        var cache = new AudioEvidenceInspector.CacheFile();
        inspector.Inspect(files, cache, 100, TimeSpan.FromSeconds(30));
        Check(reads == 3 && cache.Entries.Count == 3, "baseline: three files read and cached");

        // 1. The file grew after M31a probed it (Lidarr's record, and so the candidate, still says the old size).
        using (var grow = new FileStream(files[0].Path, FileMode.Append)) grow.Write(new byte[64]);
        // 2. Lidarr's record changed but the file on disk did not (the cache entry matches the disk, not the record).
        var lying = files.Select((c, i) => i == 1 ? c with { ExpectedSize = c.ExpectedSize + 7 } : c).ToList();
        var report = inspector.Inspect(lying, cache, 100, TimeSpan.FromSeconds(30));
        var changed = Crescendarr.Core.Recordings.InspectionStatus.Changed;
        Check(report.Readings[1].Status == changed && report.Readings[1].Detail!.Contains("differs from Lidarr's record", StringComparison.Ordinal),
            "grown after the probe: Changed, with the reason");
        Check(report.Readings[2].Status == changed && !report.Readings[2].FromCache, "record differs from disk: the cache is NOT used to answer");
        Check(reads == 3, $"neither changed file was opened for tags (reads={reads})");
        Check(report.AvailabilityChanges[1] == Crescendarr.Core.Recordings.Availability.SizeMismatch &&
              report.AvailabilityChanges[2] == Crescendarr.Core.Recordings.Availability.SizeMismatch && !report.AvailabilityChanges.ContainsKey(3),
            "both are downgraded from Available to SizeMismatch; the unchanged file is not");
        Check(!cache.Entries.ContainsKey("1") && !cache.Entries.ContainsKey("2") && cache.Entries.ContainsKey("3") && report.Readings[3].FromCache,
            "stale cache entries are evicted; the unchanged file is still a cache hit");
        Check(report.Changed == 2 && report.Failures == 2 && report.Notes.Any(n => n.Contains("changed since Lidarr's record", StringComparison.Ordinal)), "counted and noted");
    }

    private static void InspectChangedDuringRead()
    {
        var (files, _) = AudioFiles(4);
        var inspector = new AudioEvidenceInspector(new BoundedProbe(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available), path =>
        {
            // The reader itself simulates a concurrent writer acting during the tag read.
            if (path.EndsWith("01.flac", StringComparison.Ordinal)) using (var s = new FileStream(path, FileMode.Append)) s.Write(new byte[10]);
            if (path.EndsWith("02.flac", StringComparison.Ordinal)) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(3));
            if (path.EndsWith("03.flac", StringComparison.Ordinal)) File.Delete(path);
            return GoodTags;
        });
        var cache = new AudioEvidenceInspector.CacheFile();
        var report = inspector.Inspect(files, cache, 100, TimeSpan.FromSeconds(30));
        var changed = Crescendarr.Core.Recordings.InspectionStatus.Changed;
        Check(new[] { 1, 2, 3 }.All(i => report.Readings[i].Status == changed && report.Readings[i].RecordingId == null),
            "grown, retouched or deleted during the read: Changed, and the tags read are discarded");
        Check(report.AvailabilityChanges[1] == Crescendarr.Core.Recordings.Availability.SizeMismatch, "grown during the read: SizeMismatch");
        Check(report.AvailabilityChanges[2] == Crescendarr.Core.Recordings.Availability.Unavailable, "same size, new modification time: Unavailable (not confirmed)");
        Check(report.AvailabilityChanges[3] == Crescendarr.Core.Recordings.Availability.Missing, "deleted during the read: Missing");
        Check(report.Readings[4].Status == Crescendarr.Core.Recordings.InspectionStatus.Read && report.AvailabilityChanges.Count == 3, "the untouched file reads normally");
        Check(cache.Entries.Keys.SequenceEqual(new[] { "4" }), "nothing read from a changing file is cached");
    }

    private static void InspectMissingVersusUnknown()
    {
        var dir = Path.Combine(root, "uncertain-" + Guid.NewGuid().ToString("N"));
        string Album(string name, int tracks)
        {
            var folder = Path.Combine(dir, name);
            Directory.CreateDirectory(folder);
            for (var i = 1; i <= tracks; i++) File.WriteAllBytes(Path.Combine(folder, $"{i:00}.flac"), new byte[100 + i]);
            return folder;
        }

        var siblings = Album("siblings", 2);          // 01 deleted, 02 stays: a confirmed absence
        var lonely = Album("lonely", 1);              // its only file gone: empty folder, maybe an unmounted share
        var vanished = Album("vanished", 1);          // the whole folder gone: parent unreachable
        var during = Album("during", 2);              // the folder disappears while the file is being read
        var candidates = new List<InspectionCandidate>
        {
            new(1, Path.Combine(siblings, "01.flac"), 101), new(2, Path.Combine(lonely, "01.flac"), 101),
            new(3, Path.Combine(vanished, "01.flac"), 101), new(4, Path.Combine(during, "01.flac"), 101),
        };
        var cache = new AudioEvidenceInspector.CacheFile();
        var setup = new AudioEvidenceInspector(new BoundedProbe(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available), _ => GoodTags);
        setup.Inspect(candidates, cache, 100, TimeSpan.FromSeconds(30));
        Check(cache.Entries.Count == 4, "baseline: four files read and cached");

        File.Delete(Path.Combine(siblings, "01.flac"));
        File.Delete(Path.Combine(lonely, "01.flac"));
        Directory.Delete(vanished, recursive: true);
        var inspector = new AudioEvidenceInspector(new BoundedProbe(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available), path =>
        {
            if (path.StartsWith(during, StringComparison.Ordinal)) Directory.Delete(during, recursive: true);
            return GoodTags;
        });
        File.SetLastWriteTimeUtc(Path.Combine(during, "01.flac"), DateTime.UtcNow.AddMinutes(1));   // forces a real read for file 4
        var report = inspector.Inspect(candidates, cache, 100, TimeSpan.FromSeconds(30));

        var unknown = Crescendarr.Core.Recordings.InspectionStatus.StorageUnavailable;
        Check(report.Readings[1].Status == Crescendarr.Core.Recordings.InspectionStatus.Changed &&
              report.AvailabilityChanges[1] == Crescendarr.Core.Recordings.Availability.Missing, "not found while its folder lists other files: confirmed Missing");
        Check(report.Readings[2].Status == unknown && report.AvailabilityChanges[2] == Crescendarr.Core.Recordings.Availability.Unavailable,
            $"not found in an EMPTY folder (possibly an unmounted share): unknown, never Missing ({report.Readings[2].Detail})");
        Check(report.Readings[3].Status == unknown && report.AvailabilityChanges[3] == Crescendarr.Core.Recordings.Availability.Unavailable,
            $"its folder is gone (parent unreachable): unknown, never Missing ({report.Readings[3].Detail})");
        Check(report.Readings[4].Status == unknown && report.AvailabilityChanges[4] == Crescendarr.Core.Recordings.Availability.Unavailable &&
              report.Readings[4].RecordingId == null, $"the folder vanished DURING the read: unknown, tags discarded ({report.Readings[4].Detail})");
        Check(!cache.Entries.ContainsKey("1") && cache.Entries.ContainsKey("2") && cache.Entries.ContainsKey("3"),
            "a confirmed absence is evicted; unknown storage keeps its cache entry (nothing is known to have changed)");
        Check(report.Changed == 1 && report.Failures == 4 && report.Notes.Any(n => n.Contains("never treated as missing", StringComparison.Ordinal)), "counted and noted");

        if (OperatingSystem.IsLinux() && Environment.UserName != "root")
        {
            var locked = Album("locked", 2);
            var target = new InspectionCandidate(5, Path.Combine(locked, "01.flac"), 101);
            File.SetUnixFileMode(locked, UnixFileMode.None);                                  // access denied (EACCES)
            try
            {
                var denied = inspector.Inspect(new List<InspectionCandidate> { target }, new AudioEvidenceInspector.CacheFile(), 100, TimeSpan.FromSeconds(30));
                Check(denied.Readings[5].Status == unknown && denied.AvailabilityChanges[5] == Crescendarr.Core.Recordings.Availability.Unavailable,
                    $"access denied: unknown storage, never Missing ({denied.Readings[5].Detail})");
            }
            finally
            {
                File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        else
        {
            Console.WriteLine("  (access-denied case runs on Linux CI as a non-root user only)");
        }
    }
}
