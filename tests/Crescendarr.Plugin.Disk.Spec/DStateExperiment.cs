using System.Text.Json;
using Crescendarr.Core.Recordings;
using NzbDrone.Core.Plugins.Crescendarr;

// M31b-2 Phase 7: driver modes for the GENUINE kernel D-state experiment (tools/experiments/dstate_experiment.py,
// m31b2-dstate-experiment.yml). Run ONLY on a fresh, disposable GitHub-hosted VM with a real kernel CIFS HARD mount from
// a loopback Samba server: the experiment deliberately puts a staged file on the share (production never does) so a
// real fpcalc process blocks in uninterruptible sleep. Each mode runs in its own process ("restarts").
internal static class DStateExperiment
{
    public static int Run(string[] args)
    {
        try
        {
            return args[1] switch
            {
                "launch" => Launch(args[2], args[3], args[4], args[5], args[6]),
                "check" => Check(args[2], args[3]),
                "stage" => Stage(args[2], args[3]),
                _ => 2,
            };
        }
        catch (Exception error)
        {
            Console.WriteLine("RESULT error " + error.GetType().Name + ": " + error.Message);
            return 1;
        }
    }

    private static (FileSlotStore Store, ValidatedExecutable Exe, FpcalcLocator Locator) Setup(string fpcalcDir, string storeDir)
    {
        var store = OpenOrInitialize(storeDir);
        var locator = new FpcalcLocator(fpcalcDir, FpcalcPins.Official);
        var exe = locator.Locate().Executable ?? throw new InvalidOperationException("fpcalc not validated: " + locator.Locate().Unavailable);
        return (store, exe, locator);
    }

    /// <summary>
    /// The first process of an experiment initializes the store in an existing state folder; every later process (a
    /// "restart") REOPENS it, as a restarted Lidarr would (#81: reopening never creates).
    /// </summary>
    private static FileSlotStore OpenOrInitialize(string storeDir)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(storeDir).TrimEnd('/'))!);
        var (store, refusal) = Directory.Exists(storeDir) ? FileSlotStore.Open(storeDir, null) : FileSlotStore.Initialize(storeDir);
        return store ?? throw new InvalidOperationException("store: " + refusal);
    }

    /// <summary>Run the REAL runner on a staged file that lives on the CIFS mount (whole file, so the read lasts).</summary>
    private static int Launch(string fpcalcDir, string cifsStaging, string storeDir, string stagedName, string goFile)
    {
        var (store, exe, locator) = Setup(fpcalcDir, storeDir);
        var runner = new FpcalcRunner(locator, cifsStaging, new FingerprintSlot(store, LinuxProcView.Instance), LinuxProcView.Instance,
            new FpcalcLimits(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(4), 512 * 1024, 16 * 1024)) { AllowNetworkStagingForExperiment = true };
        // After every pre-launch check (which touches the share), hand over to the experiment so it can freeze the server
        // BEFORE fpcalc opens the file: its first read then blocks in the kernel deterministically.
        runner.BeforeStartForTests = () =>
        {
            Console.WriteLine("READY_TO_FREEZE");
            Console.Out.Flush();
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (!File.Exists(goFile) && waited.Elapsed < TimeSpan.FromSeconds(60)) Thread.Sleep(20);
        };
        Console.WriteLine("LAUNCHING");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = runner.Fingerprint(exe, Path.Combine(cifsStaging, stagedName), 0);
        var record = store.Read();
        Console.WriteLine("RESULT " + JsonSerializer.Serialize(new { Status = result.Status.ToString(), result.Detail, seconds = clock.Elapsed.TotalSeconds, record = record.Text }));
        return 0;
    }

    /// <summary>A NEW process (a restart): may another fingerprint start?</summary>
    private static int Check(string fpcalcDir, string storeDir)
    {
        var (store, exe, _) = Setup(fpcalcDir, storeDir);
        var inspection = SlotRecovery.Inspect(store, LinuxProcView.Instance);   // before reserving: the earlier record as found
        var decision = new FingerprintSlot(store, LinuxProcView.Instance).TryBegin(exe);
        if (decision.MayLaunch) new FingerprintSlot(store, LinuxProcView.Instance).Release(decision.Reservation!);
        Console.WriteLine("RESULT " + JsonSerializer.Serialize(new { decision.MayLaunch, decision.Reason, Assessment = inspection.Assessment.ToString(), inspection.AssessmentWhy }));
        return 0;
    }

    /// <summary>The stager reading a library file on the (frozen) share through the bounded worker.</summary>
    private static int Stage(string cifsFile, string stateDir)
    {
        var fingerprint = Path.Combine(stateDir, "fingerprint");
        var store = OpenOrInitialize(fingerprint);
        var slot = new FingerprintSlot(store, LinuxProcView.Instance);
        var run = slot.TryBeginRun(new ValidatedExecutable("/opt/x/fpcalc", new string('a', 64), new FpcalcPin("experiment", false))).Reservation
                  ?? throw new InvalidOperationException("no run reservation");
        var worker = new BoundedProbe(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available);
        var stager = new AudioStager(worker, slot, fingerprint);
        Console.WriteLine("STAGING");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var info = new { size = 0L };
        var candidate = new StagingCandidate(1, cifsFile, long.Parse(Environment.GetEnvironmentVariable("EXPERIMENT_SIZE")!),
            long.Parse(Environment.GetEnvironmentVariable("EXPERIMENT_MTIME_TICKS")!), 1_500_000);
        var budget = new StagingBudget(StagingPolicy.DefaultRunReadBudget);
        var first = stager.Stage(run, candidate, budget, 0, TimeSpan.FromSeconds(3), () => TimeSpan.FromSeconds(60));
        var firstSeconds = clock.Elapsed.TotalSeconds;
        var stuck = worker.Stuck;
        var second = stager.Stage(run, candidate, new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, TimeSpan.FromSeconds(3), () => TimeSpan.FromSeconds(60));
        Console.WriteLine("RESULT " + JsonSerializer.Serialize(new
        {
            first = first.Status.ToString(), firstDetail = first.Detail, firstSeconds, stuck, abandoned = budget.Abandoned, threads = worker.ThreadsCreated,
            second = second.Status.ToString(), secondDetail = second.Detail, stagedFiles = Directory.Exists(stager.Folder) ? Directory.EnumerateFiles(stager.Folder).Count() : 0,
            attempts = FingerprintSlot.Deserialize(store.Read().Text!)!.Attempts.Count,
        }));
        Console.Out.Flush();
        Environment.Exit(0);   // a thread is still blocked in the kernel; exit without waiting for it
        return 0;
    }
}
