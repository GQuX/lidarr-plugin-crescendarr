using NzbDrone.Core.Plugins.Crescendarr;

// #72: the storage gate. Local behaviour on real folders, and SINGLE-OWNER concurrency with a simulated blocked probe
// (simultaneous callers, timeout, latch, late completion, refused replacement workers). The frozen-share behaviour itself
// is exercised on a real kernel CIFS mount by the #93 daemon lanes.
internal static class StorageGateSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("#72 storage gate: a reachable folder answers; missing folders and files are refused without latching", Local),
        ("#72 storage gate: single owner under simultaneous callers; timeout latches; no replacement worker; late completion releases", SingleOwner),
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Local()
    {
        var folder = Path.Combine(Path.GetTempPath(), "crescendarr-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Check(StorageGate.Responsive(folder, TimeSpan.FromSeconds(10), out var why) && why.Length == 0, "an empty reachable folder answers: " + why);
            File.WriteAllText(Path.Combine(folder, "a.flac"), "x");
            Check(StorageGate.Responsive(folder, TimeSpan.FromSeconds(10), out _), "a folder with entries answers");
            Check(!StorageGate.Responsive(Path.Combine(folder, "missing"), TimeSpan.FromSeconds(10), out var missing) &&
                  (missing.Contains("FileNotFound", StringComparison.Ordinal) || missing.Contains("DirectoryNotFound", StringComparison.Ordinal)), "a missing folder is refused: " + missing);
            Check(!StorageGate.Responsive(Path.Combine(folder, "a.flac"), TimeSpan.FromSeconds(10), out var file) && file.Contains("not a directory", StringComparison.Ordinal), "a file is refused: " + file);
            Check(StorageGate.Latched == null, "no latch after probes that answered (even with errors)");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void SingleOwner()
    {
        using var release = new ManualResetEventSlim(false);
        using var entered = new CountdownEvent(1);
        var calls = 0;
        StorageGate.ProbeOverride = _ =>
        {
            Interlocked.Increment(ref calls);
            if (entered.CurrentCount > 0) entered.Signal();
            release.Wait();            // a frozen share: blocks until released
            return null;
        };
        try
        {
            var workersBefore = StorageGate.StartedWorkers;
            // 1. Simultaneous callers: exactly one owns the gate, all others are refused without starting a worker.
            var results = new (bool Ok, string Why)[16];
            var start = new Barrier(results.Length);
            var threads = Enumerable.Range(0, results.Length).Select(i => new Thread(() =>
            {
                start.SignalAndWait();
                var ok = StorageGate.Responsive("/frozen", TimeSpan.FromMilliseconds(400), out var why);
                results[i] = (ok, why);
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
            Check(Volatile.Read(ref calls) == 1 && StorageGate.StartedWorkers - workersBefore == 1, $"one probe worker for 16 simultaneous callers (started {StorageGate.StartedWorkers - workersBefore}, probe calls {calls})");
            var timedOut = results.Count(r => r.Why.Contains("did not answer", StringComparison.Ordinal));
            var refused = results.Count(r => r.Why.Contains("in progress", StringComparison.Ordinal) || r.Why.Contains("has been blocked", StringComparison.Ordinal));
            Check(results.All(r => !r.Ok) && timedOut == 1 && refused == results.Length - 1, $"the owner timed out ({timedOut}), every other caller was refused ({refused})");

            // 2. The timed-out probe holds the latch; further callers never start a replacement worker.
            Check(StorageGate.Latched != null, "a probe that missed its deadline latches the gate");
            for (var i = 0; i < 5; i++)
                Check(!StorageGate.Responsive("/elsewhere", TimeSpan.FromSeconds(5), out var w) && w.Contains("has been blocked", StringComparison.Ordinal), "latched callers are refused: " + w);
            Check(StorageGate.StartedWorkers - workersBefore == 1 && Volatile.Read(ref calls) == 1, "no replacement worker while the stuck probe exists");

            // 3. Late completion releases the latch; the next caller starts a fresh probe that answers.
            release.Set();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (StorageGate.Latched != null && DateTime.UtcNow < deadline) Thread.Sleep(10);
            Check(StorageGate.Latched == null, "the late completion released the latch");
            Check(StorageGate.Responsive("/thawed", TimeSpan.FromSeconds(5), out var after) && after.Length == 0, "after release a fresh probe answers: " + after);
            Check(StorageGate.StartedWorkers - workersBefore == 2, "exactly one more worker for the fresh probe");
        }
        finally
        {
            release.Set();
            StorageGate.ProbeOverride = null;
        }
    }
}
