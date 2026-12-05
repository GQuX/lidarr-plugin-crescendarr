using System.Security.Cryptography;
using System.Text;
using Crescendarr.Core.Recordings;
using NzbDrone.Core.Plugins.Crescendarr;

// M31b-2d: the manual-scan orchestration foundation with a SYNTHETIC fingerprint provider (the real fpcalc runner stays
// disconnected). Uses the real persistent FileSlotStore, the real stager and the real bounded worker; synthetic files
// in disposable folders only. Linux only.
internal static class OrchestratorSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("M31b-2d orchestration: default off; uncalibrated provider refused; out-of-range budgets refused; nothing read", Refusals),
        ("M31b-2d orchestration: same audio Supports (advisory), different audio under one ID Challenges; reservation released", Verdicts),
        ("M31b-2d orchestration: cache reuse without staging; a modification time change invalidates; failures persist nothing", Cache),
        ("M31b-2d orchestration: an insufficient prefix retries once; budget, time and storage limits stop cleanly", Limits),
        ("M31b-2d orchestration: a provider failure keeps the staged file recorded and the reservation held", ProviderFailure),
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private const string Rec = "00000001-0000-4000-8000-000000000001";

    /// <summary>Deterministic synthetic "fingerprint": derived from the staged bytes, so equal audio gives equal items.</summary>
    private sealed class SyntheticProvider : IFingerprintProvider
    {
        public string Sha256 { get; init; } = AcousticCalibration.CalibratedSha256;
        public string Version => "synthetic";
        public int Calls { get; private set; }
        public Func<int, int>? ItemsForCall { get; init; }
        public bool Throw { get; init; }

        public FingerprintOutcome Fingerprint(Reservation run, StagingResult staged)
        {
            Calls++;
            if (Throw) throw new InvalidOperationException("synthetic provider failure");
            var bytes = File.ReadAllBytes(staged.StagedPath!);
            var count = ItemsForCall?.Invoke(Calls) ?? 948;
            var items = new uint[count];
            for (var i = 0; i < count; i++)
            {
                var slice = bytes.AsSpan((int)((long)i * bytes.Length / count), Math.Max(1, bytes.Length / count));
                items[i] = BitConverter.ToUInt32(SHA256.HashData(slice), 0);
            }

            return new FingerprintOutcome(true, items, $"{count} synthetic items");
        }
    }

    private sealed class Env : IDisposable
    {
        public Env()
        {
            Root = Path.Combine(Path.GetTempPath(), "crescendarr-orch-" + Guid.NewGuid().ToString("N"));
            State = Path.Combine(Root, "crescendarr-audit", "fingerprint");
            Library = Path.Combine(Root, "library");
            Directory.CreateDirectory(Library);
            Directory.CreateDirectory(Path.GetDirectoryName(State)!);   // Crescendarr's AppData state folder exists first
            var (store, refusal) = FileSlotStore.Initialize(State);
            Check(store != null, "store: " + refusal);
            Store = store!;
        }

        public string Root { get; }
        public string State { get; }
        public string Library { get; }
        public FileSlotStore Store { get; }
        public BoundedProbe Worker { get; } = new(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available);

        public FingerprintScanOrchestrator Orchestrator(IFingerprintProvider provider, Func<string, long, int, byte[]>? read = null, string? executableSha256 = null) =>
            new(Store, LinuxProcView.Instance, Worker, State, provider, new ValidatedExecutable("/opt/lidarr/fpcalc", executableSha256 ?? AcousticCalibration.CalibratedSha256,
                new FpcalcPin("calibrated test", true)), read);

        public ScanCandidate File(int id, string name, byte[] bytes, bool preferred, string recording = Rec)
        {
            var path = Path.Combine(Library, name);
            System.IO.File.WriteAllBytes(path, bytes);
            return new ScanCandidate(id, recording, path, bytes.Length, 240_000, preferred);
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static byte[] Wave(int seconds, double freq)
    {
        const int rate = 8000;
        var samples = rate * seconds;
        using var memory = new MemoryStream();
        using var w = new BinaryWriter(memory, Encoding.ASCII);
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + samples * 2); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data")); w.Write(samples * 2);
        for (var i = 0; i < samples; i++) w.Write((short)(Math.Sin(2 * Math.PI * freq * i / rate * (1 + 0.001 * (i % 97))) * 20000));
        w.Flush();
        return memory.ToArray();
    }

    private static readonly ScanSettings On = new(true, 10, StagingPolicy.DefaultRunReadBudget);
    private static Func<TimeSpan> Forever => () => TimeSpan.FromMinutes(5);
    private static bool Ready() => OperatingSystem.IsLinux() && AudioStager.OpenHolders(Path.GetTempFileName()) == 0;

    private static void Refusals()
    {
        if (!Ready()) { Console.WriteLine("  (skipped here: needs Linux with verifiable cleanup; runs in the containerized lane)"); return; }
        using var env = new Env();
        var a = env.File(1, "a.wav", Wave(240, 440), true);
        var b = env.File(2, "b.wav", Wave(240, 440), false);
        var selection = new ScanSelection(new[] { a, b }, Array.Empty<ScanSkip>());
        var provider = new SyntheticProvider();
        var off = env.Orchestrator(provider).Run(On with { Enabled = false }, selection, new Dictionary<int, FingerprintCacheEntry>(), Forever);
        Check(off.Status.Contains("off", StringComparison.Ordinal) && off.BytesRead == 0 && provider.Calls == 0, "fingerprinting is off by default: nothing read, nothing launched");
        var arm = env.Orchestrator(new SyntheticProvider { Sha256 = "bfcdd59a9b78a3cb99cff5b32e95b7423f6c3e1dba92984702a0626e0af38ed6" })
            .Run(On, selection, new Dictionary<int, FingerprintCacheEntry>(), Forever);
        Check(arm.Status.Contains("not the calibrated build", StringComparison.Ordinal) && arm.BytesRead == 0, "an uncalibrated binary produces no evidence and reads nothing");
        var mismatch = env.Orchestrator(provider, executableSha256: new string('c', 64)).Run(On, selection, new(), Forever);
        Check(mismatch.Status.Contains("not the validated executable", StringComparison.Ordinal) && mismatch.BytesRead == 0 && provider.Calls == 0,
            "a provider whose binary differs from the reserved executable is refused before anything is read");
        var otherFolder = Path.Combine(env.Root, "crescendarr-audit", "elsewhere");
        var foreign = new FingerprintScanOrchestrator(env.Store, LinuxProcView.Instance, env.Worker, otherFolder, provider,
            new ValidatedExecutable("/opt/lidarr/fpcalc", AcousticCalibration.CalibratedSha256, new FpcalcPin("calibrated test", true))).Run(On, selection, new(), Forever);
        Check(foreign.Status.Contains("not the writable store of this fingerprint folder", StringComparison.Ordinal) && foreign.BytesRead == 0 && provider.Calls == 0,
            "a store from another folder is refused: reservation, ledger and staging must share one fingerprint folder");
        var (reader, _) = FileSlotStore.OpenReadOnly(env.State);
        var readOnly = new FingerprintScanOrchestrator(reader!, LinuxProcView.Instance, env.Worker, env.State, provider,
            new ValidatedExecutable("/opt/lidarr/fpcalc", AcousticCalibration.CalibratedSha256, new FpcalcPin("calibrated test", true))).Run(On, selection, new(), Forever);
        Check(readOnly.Status.Contains("not the writable store", StringComparison.Ordinal) && readOnly.BytesRead == 0, "a read-only (inspection) store never reserves");
        Check(env.Orchestrator(provider).Run(On with { FilesPerRun = 26 }, selection, new(), Forever).BytesRead == 0, "more than 25 files per run is refused");
        Check(env.Orchestrator(provider).Run(On with { ReadBudgetBytes = 3L * 1024 * 1024 * 1024 }, selection, new(), Forever).BytesRead == 0, "a budget over 2 GiB is refused");
        Check(env.Store.Read().Status == StoreReadStatus.Empty, "no reservation was taken");
    }

    private static void Verdicts()
    {
        if (!Ready()) { Console.WriteLine("  (skipped here: needs Linux with verifiable cleanup; runs in the containerized lane)"); return; }
        using var env = new Env();
        var reference = env.File(1, "ref.wav", Wave(240, 440), true);
        var same = env.File(2, "same.wav", Wave(240, 440), false);
        var other = env.File(3, "other.wav", Wave(240, 660), false);
        var report = env.Orchestrator(new SyntheticProvider()).Run(On, new ScanSelection(new[] { reference, same, other }, Array.Empty<ScanSkip>()), new(), Forever);
        var byFile = report.Files.ToDictionary(f => f.TrackFileId);
        Check(byFile[2].Verdict == AcousticVerdict.Supports, $"identical audio under one ID: Supports ({byFile[2].Verdict}: {byFile[2].VerdictReason})");
        Check(byFile[3].Verdict == AcousticVerdict.Challenges, $"different audio under one ID: Challenges ({byFile[3].Verdict}: {byFile[3].VerdictReason})");
        Check(byFile[1].Verdict == null, "the reference copy itself carries no verdict");
        Check(report.BytesRead > 0 && report.StagingAttempts == 3 && report.RetainedStagedFiles == 0 && env.Store.Read().Status == StoreReadStatus.Empty,
            "bytes are accounted, every staged file was released, and the reservation was released");
        Check(!Directory.EnumerateFiles(Path.Combine(env.State, AudioStager.FolderName)).Any(), "no staged file remains");
    }

    private static void Cache()
    {
        if (!Ready()) { Console.WriteLine("  (skipped here: needs Linux with verifiable cleanup; runs in the containerized lane)"); return; }
        using var env = new Env();
        var a = env.File(1, "a.wav", Wave(240, 440), true);
        var b = env.File(2, "b.wav", Wave(240, 440), false);
        var selection = new ScanSelection(new[] { a, b }, Array.Empty<ScanSkip>());
        var cache = new Dictionary<int, FingerprintCacheEntry>();
        var provider = new SyntheticProvider();
        env.Orchestrator(provider).Run(On, selection, cache, Forever);
        Check(cache.Count == 2 && provider.Calls == 2, "a complete inspection persists evidence");
        var second = env.Orchestrator(provider).Run(On, selection, cache, Forever);
        Check(second.Files.All(f => f.FromCache) && second.BytesRead == 0 && provider.Calls == 2 && second.Files.Single(f => f.TrackFileId == 2).Verdict == AcousticVerdict.Supports,
            "an unchanged library is answered from the cache: nothing staged, the verdict recomputed");
        File.SetLastWriteTimeUtc(b.Path, DateTime.UtcNow.AddMinutes(1));
        var third = env.Orchestrator(provider).Run(On, selection, cache, Forever);
        Check(third.Files.Single(f => f.TrackFileId == 2).FromCache == false && provider.Calls == 3, "a modification-time change invalidates exactly that entry");
        var before = cache.Count;
        var failing = new Dictionary<int, FingerprintCacheEntry>();
        var unreadable = env.Orchestrator(provider, (p, o, l) => throw new IOException("share gone")).Run(On, selection, failing, Forever);
        Check(failing.Count == 0 && unreadable.Files.All(f => f.Outcome is "StorageUnavailable"), "a failed inspection persists no evidence");
    }

    private static void Limits()
    {
        if (!Ready()) { Console.WriteLine("  (skipped here: needs Linux with verifiable cleanup; runs in the containerized lane)"); return; }
        using var env = new Env();
        var a = env.File(1, "a.wav", Wave(240, 440), true);
        var b = env.File(2, "b.wav", Wave(240, 440), false);
        var selection = new ScanSelection(new[] { a, b }, Array.Empty<ScanSkip>());
        var shortFirst = new SyntheticProvider { ItemsForCall = call => call % 2 == 1 ? 600 : 948 };
        var retried = env.Orchestrator(shortFirst).Run(On, selection, new(), Forever);
        Check(retried.Retries == 2 && retried.Files.All(f => f.Outcome == "Fingerprinted"), $"an insufficient prefix is retried once with a doubled prefix (retries {retried.Retries})");
        var alwaysShort = env.Orchestrator(new SyntheticProvider { ItemsForCall = _ => 600 }).Run(On, selection, new(), Forever);
        Check(alwaysShort.Files.All(f => f.Outcome == "NotCompared" && f.Detail.Contains("insufficient", StringComparison.Ordinal)) &&
              alwaysShort.Files.Single(f => f.TrackFileId == 2).Verdict == AcousticVerdict.NotCompared, "still insufficient after the retry: NotCompared, never Challenges");
        var tiny = env.Orchestrator(new SyntheticProvider()).Run(On with { ReadBudgetBytes = 2 * StagingPolicy.ChunkBytes }, selection, new(), Forever);
        Check(tiny.Files.All(f => f.Outcome == "NotInspected") && tiny.BytesRead <= 2 * StagingPolicy.ChunkBytes, "the read budget stops staging cleanly");
        var expired = env.Orchestrator(new SyntheticProvider()).Run(On, selection, new(), () => TimeSpan.Zero);
        Check(expired.Files.All(f => f.Outcome == "NotInspected") && expired.BytesRead == 0, "an exhausted run deadline inspects nothing");
        Check(env.Store.Read().Status == StoreReadStatus.Empty, "every run released its reservation");
    }

    private static void ProviderFailure()
    {
        if (!Ready()) { Console.WriteLine("  (skipped here: needs Linux with verifiable cleanup; runs in the containerized lane)"); return; }
        using var env = new Env();
        var a = env.File(1, "a.wav", Wave(240, 440), true);
        var b = env.File(2, "b.wav", Wave(240, 440), false);
        var report = env.Orchestrator(new SyntheticProvider { Throw = true }).Run(On, new ScanSelection(new[] { a, b }, Array.Empty<ScanSkip>()), new(), Forever);
        Check(report.Files.All(f => f.Outcome == "Failed"), "provider failures are reported");
        Check(report.RetainedStagedFiles == 2 && env.Store.Read().Status == StoreReadStatus.Present, "uncertain: the staged files stay recorded and the reservation is held");
        var next = env.Orchestrator(new SyntheticProvider()).Run(On, new ScanSelection(new[] { a, b }, Array.Empty<ScanSkip>()), new(), Forever);
        Check(next.Status.Contains("not available", StringComparison.Ordinal), "the next run in this live process is refused (the earlier run is not proven finished)");
    }
}
