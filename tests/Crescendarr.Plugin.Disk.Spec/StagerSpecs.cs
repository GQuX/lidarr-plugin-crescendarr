using System.Diagnostics;
using System.Text;
using Crescendarr.Core.Recordings;
using NzbDrone.Core.Plugins.Crescendarr;

// M31b-2b.2: bounded staging and its ledger. Synthetic files and disposable folders only; "SMB" behaviour (never
// returning, returning late, changing underneath) is simulated with the stager's read/stat seams on the REAL bounded
// worker. Kernel CIFS staging belongs to the disposable CIFS lane. Linux only.
internal static class StagerSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("M31b-2b.2 staging: a WAV prefix is staged, recorded before creation, 0600 in a 0700 folder; the real fpcalc fingerprints it in run mode", EndToEnd),
        ("M31b-2b.2 staging: large FLAC artwork and ID3 tags are walked; oversized metadata, MP4 over 256 MiB and unsupported formats refused", Formats),
        ("M31b-2b.2 staging: an MP4 with an external data reference is refused after staging and removed", Mp4External),
        ("M31b-2b.2 staging: a read that never returns latches the worker; nothing new starts; a late completion frees it", NeverReturns),
        ("M31b-2b.2 staging: size or modification time changing during staging, and an early EOF, discard the attempt", ChangesDuringStaging),
        ("M31b-2b.2 staging: the byte budget is admitted before each read; abandoned and discarded bytes are counted", Budget),
        ("M31b-2b.2 staging: retained space (unknown files included) cannot be exceeded and unknown files are never deleted", RetainedQuota),
        ("M31b-2b.2 staging: a failed ledger write creates no file", LedgerFailure),
        ("M31b-2b.2 staging: a staging folder that is a separate or non-local mount is refused before it is touched; retained files stay recorded", StagingMount),
        ("M31b-2b.2 cleanup: files held open (this or another process), symlinks and concurrent releases are handled conservatively", Cleanup),
        ("M31b-2b.2 recovery: crashes before/after ownership publication, live or unverifiable owners, reboot, corrupt ledger", Recovery),
        ("M31b-2b.2 unverifiable host: a same-uid process with unreadable descriptors (e.g. systemd's sd-pam) means nothing is deleted", UnverifiableHost),
        ("M31b-2b.2 offline recovery keeps the staging ledger: the latch clears, files are deleted only where their ownership is verifiable", RecoveryKeepsLedger),
        ("M31b-2b.2 staging: each opened source handle must match Lidarr's size and time; a read that fails part-way counts in full; cleanup never touches a non-local folder; the quota fails closed", HandleAndAccounting),
    };

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static bool Linux(string why)
    {
        if (OperatingSystem.IsLinux()) return true;
        Console.WriteLine($"  ({why}: Linux CI only)");
        return false;
    }

    private sealed class Env : IDisposable
    {
        public Env(ISlotStore? store = null, IProcView? view = null)
        {
            Root = Path.Combine(Path.GetTempPath(), "crescendarr-stager-" + Guid.NewGuid().ToString("N"));
            Fingerprint = Path.Combine(Root, "fingerprint");
            Library = Path.Combine(Root, "library");
            Directory.CreateDirectory(Fingerprint);
            Directory.CreateDirectory(Library);
            Store = store ?? new InMemorySlotStore();
            View = view ?? LinuxProcView.Instance;
            Slot = new FingerprintSlot(Store, View, rec => AudioStager.ReleaseRetained(rec, Fingerprint, View));
        }

        public string Root { get; }
        public string Fingerprint { get; }
        public string Library { get; }
        public ISlotStore Store { get; }
        public IProcView View { get; }
        public FingerprintSlot Slot { get; }
        public BoundedProbe Worker { get; } = new(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available);

        public AudioStager Stager(Func<string, long, int, byte[]>? read = null, Func<string, LibraryStat?>? stat = null, Func<string, string?>? mount = null) =>
            new(Worker, Slot, Fingerprint, read, stat, mount);

        public Reservation Run()
        {
            var decision = Slot.TryBeginRun(Exe);
            Check(decision.MayLaunch, "run reservation: " + decision.Reason);
            return decision.Reservation!;
        }

        public StagingCandidate Candidate(string name, byte[] bytes, long durationMs)
        {
            var path = Path.Combine(Library, name);
            File.WriteAllBytes(path, bytes);
            var info = new FileInfo(path);
            return new StagingCandidate(1, path, info.Length, info.LastWriteTimeUtc.Ticks, durationMs);
        }

        public string Staging => Path.Combine(Fingerprint, AudioStager.FolderName);

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static readonly ValidatedExecutable Exe = new("/opt/lidarr/fpcalc", new string('a', 64), new FpcalcPin("test", false));
    private static readonly TimeSpan PerChunk = TimeSpan.FromSeconds(2);
    private static Func<TimeSpan> Forever => () => TimeSpan.FromMinutes(5);

    private static byte[] Wave(int seconds)
    {
        const int rate = 44100;
        var samples = rate * seconds;
        using var memory = new MemoryStream();
        using var w = new BinaryWriter(memory, Encoding.ASCII);
        w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + samples * 2); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data")); w.Write(samples * 2);
        for (var i = 0; i < samples; i++)
        {
            var t = i / (double)rate;
            var note = 220.0 * Math.Pow(2, ((int)(t * 2) % 12) / 12.0);
            w.Write((short)((0.3 * Math.Sin(2 * Math.PI * note * t) + 0.2 * Math.Sin(2 * Math.PI * 330 * t)) * 30000));
        }

        w.Flush();
        return memory.ToArray();
    }

    private static byte[] FlacWithPicture(int picture, int audioBytes)
    {
        var bytes = new List<byte>(Encoding.ASCII.GetBytes("fLaC"));
        foreach (var (type, length, last) in new[] { (0, 34, false), (6, picture, true) })
        {
            bytes.Add((byte)((last ? 0x80 : 0) | type));
            bytes.Add((byte)(length >> 16));
            bytes.Add((byte)(length >> 8));
            bytes.Add((byte)length);
            bytes.AddRange(new byte[length]);
        }

        bytes.AddRange(new byte[] { 0xFF, 0xF8, 0x69, 0x08 });
        bytes.AddRange(Enumerable.Range(0, audioBytes).Select(i => (byte)(i % 251)));
        return bytes.ToArray();
    }

    private static void EndToEnd()
    {
        if (!Verifiable()) return;
        if (!Linux("staging end to end")) return;
        using var env = new Env();
        var run = env.Run();
        var candidate = env.Candidate("track.flac", Wave(240), 240_000);   // a WAV named .flac: content decides
        var budget = new StagingBudget(StagingPolicy.DefaultRunReadBudget);
        var staged = env.Stager().Stage(run, candidate, budget, 0, PerChunk, Forever);
        Check(staged.Status == StagingStatus.Staged && staged.Container!.Container == AudioContainer.Wav && staged.StagedPath!.EndsWith(".wav", StringComparison.Ordinal),
            $"staged as WAV by content ({staged.Status}: {staged.Detail})");
        var expected = AudioContainers.PrefixBytes(staged.Container, candidate.ExpectedSize, 240_000, 120, 0)!.Value;
        Check(staged.BytesStaged == expected && new FileInfo(staged.StagedPath).Length == expected && budget.Read == expected, $"exactly the prefix is read and staged ({staged.BytesStaged}/{expected})");
        Check(File.ReadAllBytes(staged.StagedPath).AsSpan().SequenceEqual(File.ReadAllBytes(candidate.LibraryPath).AsSpan(0, (int)expected)), "the staged bytes are the library prefix");
        Check(File.GetUnixFileMode(staged.StagedPath) == (UnixFileMode.UserRead | UnixFileMode.UserWrite) &&
              File.GetUnixFileMode(env.Staging) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), "0600 file in a 0700 folder");
        var attempt = FingerprintSlot.Deserialize(env.Store.Read().Text!)!.Attempts.Single();
        Check(attempt.State == "Ready" && attempt.Id == staged.AttemptId && attempt.Bytes == expected, "the ledger records it as Ready");

        var dir = Environment.GetEnvironmentVariable("CRESCENDARR_REAL_FPCALC_DIR");
        if (!string.IsNullOrEmpty(dir))
        {
            var locator = new FpcalcLocator(dir, FpcalcPins.Official);
            var real = locator.Locate().Executable!;
            var runner = new FpcalcRunner(locator, env.Staging, env.Slot, env.View, FpcalcLimits.Default);
            env.Slot.UpdateAttempt(run, attempt.Id, "Fingerprinting", attempt.Bytes);
            var print = runner.Fingerprint(real, staged.StagedPath, 120, run, staged.Container.ForcedFormat);
            Check(print.Status == FpcalcStatus.Completed && print.Fingerprint!.Length == 948, $"the real fpcalc fingerprints the staged PREFIX with -format wav: 948 items ({print.Status}: {print.Detail})");
            Check(FingerprintSlot.Deserialize(env.Store.Read().Text!)!.State == "Staging", "after the launch the run record is back in Staging");
            env.Slot.UpdateAttempt(run, attempt.Id, "Ready", attempt.Bytes);
        }
        else
        {
            Console.WriteLine("  (real fpcalc part runs in m31b2a-fpcalc-isolation.yml)");
        }

        Check(env.Stager().Release(run, staged.AttemptId!, env.View) && !File.Exists(staged.StagedPath), "release deletes the file and forgets it");
        Check(env.Slot.Release(run) && env.Store.Read().Status == StoreReadStatus.Empty, "the run releases the slot once no staged file remains");
    }

    private static void Formats()
    {
        if (!Verifiable()) return;
        if (!Linux("formats")) return;
        using var env = new Env();
        var run = env.Run();
        var flac = env.Candidate("art.flac", FlacWithPicture(3 * 1024 * 1024, 2 * 1024 * 1024), 240_000);
        var budget = new StagingBudget(StagingPolicy.DefaultRunReadBudget);
        var staged = env.Stager().Stage(run, flac, budget, 0, PerChunk, Forever);
        Check(staged.Status == StagingStatus.Staged && staged.Container!.Container == AudioContainer.Flac && staged.Container.AudioStart > 3 * 1024 * 1024 &&
              staged.BytesStaged > staged.Container.AudioStart, $"3 MiB of artwork is walked past; the audio prefix follows it ({staged.Detail})");
        env.Stager().Release(run, staged.AttemptId!, env.View);

        var hugeId3 = Encoding.ASCII.GetBytes("ID3").Concat(new byte[] { 4, 0, 0, 0x14, 0, 0, 0 }).Concat(new byte[64]).ToArray();   // claims a 40 MiB tag
        var claimed = new StagingCandidate(2, Path.Combine(env.Library, "x.mp3"), 50L * 1024 * 1024, 1, 240_000);
        var id3 = env.Stager((_, offset, length) => hugeId3.Skip((int)offset).Take(length).Concat(new byte[Math.Max(0, length - (hugeId3.Length - (int)Math.Min(offset, hugeId3.Length)))]).Take(length).ToArray(),
            _ => new LibraryStat(claimed.ExpectedSize, 1)).Stage(run, claimed, new StagingBudget(StagingPolicy.MaxRunReadBudget), 0, PerChunk, Forever);
        Check(id3.Status == StagingStatus.NotInspected, $"metadata over 32 MiB is refused ({id3.Detail})");

        var mp4Header = new byte[] { 0, 0, 0, 0x18 }.Concat(Encoding.ASCII.GetBytes("ftypM4A \0\0\0\0M4A mp42")).Concat(new byte[64]).ToArray();
        var bigMp4 = new StagingCandidate(3, Path.Combine(env.Library, "big.m4a"), 300L * 1024 * 1024, 1, 240_000);
        var budget2 = new StagingBudget(StagingPolicy.DefaultRunReadBudget);
        var mp4 = env.Stager((_, offset, length) => offset == 0 ? mp4Header.Concat(new byte[length - mp4Header.Length]).ToArray() : new byte[length],
            _ => new LibraryStat(bigMp4.ExpectedSize, 1)).Stage(run, bigMp4, budget2, 0, PerChunk, Forever);
        Check(mp4.Status == StagingStatus.NotInspected && budget2.Read <= StagingPolicy.ChunkBytes, $"an MP4 over 256 MiB is refused after reading only its header ({mp4.Detail}, {budget2.Read} bytes)");

        var text = env.Candidate("list.mp3", Encoding.ASCII.GetBytes("#EXTM3U\nhttp://127.0.0.1:9/x.mp3\n" + new string(' ', 200)), 240_000);
        Check(env.Stager().Stage(run, text, new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, PerChunk, Forever).Status == StagingStatus.NotInspected, "a playlist named .mp3 is refused");
        Check(FingerprintSlot.Deserialize(env.Store.Read().Text!)!.Attempts.Count == 0 && !Directory.EnumerateFiles(env.Staging).Any(), "refusals leave no file and no ledger entry");
        Check(env.Stager().Stage(run, flac, budget, 2, PerChunk, Forever).Status == StagingStatus.Refused, "more than one prefix retry is refused");
    }

    private static byte[] Mp4WithDref(uint flags)
    {
        byte[] Box(string kind, byte[] body)
        {
            var b = new byte[8 + body.Length];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b, (uint)b.Length);
            Encoding.ASCII.GetBytes(kind).CopyTo(b, 4);
            body.CopyTo(b, 8);
            return b;
        }

        var entry = new byte[12];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(entry, 12);
        Encoding.ASCII.GetBytes("url ").CopyTo(entry, 4);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(8), flags);
        var drefBody = new byte[8].Concat(entry).ToArray();
        drefBody[7] = 1;
        return Box("ftyp", Encoding.ASCII.GetBytes("M4A \0\0\0\0M4A ")).Concat(Box("mdat", new byte[100_000]))
            .Concat(Box("moov", Box("trak", Box("mdia", Box("minf", Box("dinf", Box("dref", drefBody))))))).ToArray();
    }

    private static void Mp4External()
    {
        if (!Verifiable()) return;
        if (!Linux("mp4 external")) return;
        using var env = new Env();
        var run = env.Run();
        var budget = new StagingBudget(StagingPolicy.DefaultRunReadBudget);
        var ok = env.Stager().Stage(run, env.Candidate("ok.m4a", Mp4WithDref(1), 240_000), budget, 0, PerChunk, Forever);
        Check(ok.Status == StagingStatus.Staged && ok.BytesStaged == new FileInfo(Path.Combine(env.Library, "ok.m4a")).Length, "a self-contained MP4 is staged whole");
        var bad = env.Stager().Stage(run, env.Candidate("bad.m4a", Mp4WithDref(0), 240_000), budget, 0, PerChunk, Forever);
        Check(bad.Status == StagingStatus.NotInspected && bad.Detail.Contains("external", StringComparison.Ordinal), $"an external data reference is refused ({bad.Detail})");
        Check(budget.Discarded > 0 && Directory.EnumerateFiles(env.Staging).Count() == 1, "its staged copy is discarded and counted; only the good one remains");
    }

    private static void NeverReturns()
    {
        if (!Verifiable()) return;
        if (!Linux("never returns")) return;
        using var env = new Env();
        var run = env.Run();
        var candidate = env.Candidate("slow.wav", Wave(60), 60_000);
        using var gate = new ManualResetEventSlim(false);
        var calls = 0;
        byte[] Hanging(string path, long offset, int length)
        {
            Interlocked.Increment(ref calls);
            if (offset >= 2 * StagingPolicy.ChunkBytes) gate.Wait();   // the share freezes after 2 MiB
            using var s = File.OpenRead(path);
            s.Seek(offset, SeekOrigin.Begin);
            var b = new byte[length];
            var n = s.Read(b, 0, length);
            return b[..n];
        }

        var budget = new StagingBudget(StagingPolicy.DefaultRunReadBudget);
        var clock = Stopwatch.StartNew();
        var result = env.Stager(Hanging).Stage(run, candidate, budget, 0, TimeSpan.FromMilliseconds(500), Forever);
        Check(result.Status == StagingStatus.StorageUnavailable && clock.Elapsed < TimeSpan.FromSeconds(3), $"a frozen read ends the attempt within its deadline ({result.Status}, {clock.ElapsedMilliseconds} ms)");
        Check(env.Worker.Stuck && budget.Abandoned == StagingPolicy.ChunkBytes, "the worker is latched stuck and the abandoned chunk counts in full");
        Check(!Directory.EnumerateFiles(env.Staging).Any() && FingerprintSlot.Deserialize(env.Store.Read().Text!)!.Attempts.Count == 0,
            "the staged file (held only by the caller thread) is removed at once and forgotten");
        var before = calls;
        var again = env.Stager(Hanging).Stage(run, candidate, new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, TimeSpan.FromMilliseconds(500), Forever);
        Check(again.Status == StagingStatus.StorageUnavailable && calls == before && env.Worker.ThreadsCreated == 1, "while it is stuck, no read is issued and no worker is added");
        gate.Set();   // the share comes back: the late call completes in the background
        var waited = Stopwatch.StartNew();
        while (env.Worker.Stuck && waited.Elapsed < TimeSpan.FromSeconds(5)) Thread.Sleep(20);
        var later = env.Stager(Hanging).Stage(run, candidate, new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, PerChunk, Forever);
        Check(later.Status == StagingStatus.Staged && env.Worker.ThreadsCreated == 1, $"a timed-out call completing later frees the same worker for the next run ({later.Status})");
    }

    private static void ChangesDuringStaging()
    {
        if (!Verifiable()) return;
        if (!Linux("changes")) return;
        using var env = new Env();
        var run = env.Run();
        var candidate = env.Candidate("changing.wav", Wave(60), 60_000);
        var stats = 0;
        var budget = new StagingBudget(StagingPolicy.DefaultRunReadBudget);
        var touched = env.Stager(stat: _ => new LibraryStat(candidate.ExpectedSize, candidate.ExpectedModifiedTicks + (Interlocked.Increment(ref stats) > 1 ? 1 : 0)))
            .Stage(run, candidate, budget, 0, PerChunk, Forever);
        Check(touched.Status == StagingStatus.Changed && budget.Discarded > 0, $"a modification time changing during staging discards the attempt ({touched.Detail})");
        var before = env.Stager(stat: _ => new LibraryStat(candidate.ExpectedSize + 1, candidate.ExpectedModifiedTicks)).Stage(run, candidate, budget, 0, PerChunk, Forever);
        Check(before.Status == StagingStatus.Changed, "a size that differs from Lidarr's record before staging is refused");
        var gone = env.Stager(stat: _ => null).Stage(run, candidate, budget, 0, PerChunk, Forever);
        Check(gone.Status == StagingStatus.Changed, "a file that is not there is 'changed', never staged");
        var shortRead = env.Stager((p, o, l) => o >= 3 * StagingPolicy.ChunkBytes ? new byte[l / 2] : File.ReadAllBytes(p).Skip((int)o).Take(l).ToArray())
            .Stage(run, candidate, budget, 0, PerChunk, Forever);
        Check(shortRead.Status == StagingStatus.Changed && shortRead.Detail.Contains("ended early", StringComparison.Ordinal), "an early EOF is a change, never a short prefix");
        Check(!Directory.EnumerateFiles(env.Staging).Any() && FingerprintSlot.Deserialize(env.Store.Read().Text!)!.Attempts.Count == 0, "nothing is left behind");
    }

    private static void Budget()
    {
        if (!Verifiable()) return;
        if (!Linux("budget")) return;
        using var env = new Env();
        var run = env.Run();
        var candidate = env.Candidate("big.wav", Wave(120), 120_000);
        var budget = new StagingBudget(3 * StagingPolicy.ChunkBytes);
        var reads = new List<int>();
        var result = env.Stager((p, o, l) => { lock (reads) reads.Add(l); return File.ReadAllBytes(p).Skip((int)o).Take(l).ToArray(); })
            .Stage(run, candidate, budget, 0, PerChunk, Forever);
        Check(result.Status == StagingStatus.NotInspected && result.Detail.Contains("budget", StringComparison.Ordinal), $"the budget stops staging ({result.Detail})");
        Check(reads.Sum() <= 3 * StagingPolicy.ChunkBytes && budget.Read == reads.Sum() && budget.Discarded == budget.Read, "no read was issued beyond the budget; every byte read was counted and discarded");
        Check(!Directory.EnumerateFiles(env.Staging).Any(), "the partial file is removed");
    }

    private static void RetainedQuota()
    {
        if (!Linux("quota")) return;
        using var env = new Env();
        var run = env.Run();
        Directory.CreateDirectory(env.Staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var unknown = Path.Combine(env.Staging, "not-in-any-ledger.bin");
        using (var sparse = new FileStream(unknown, FileMode.CreateNew)) sparse.SetLength(StagingPolicy.RetainedQuotaBytes - 1024);
        var candidate = env.Candidate("t.wav", Wave(30), 30_000);
        var result = env.Stager().Stage(run, candidate, new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, PerChunk, Forever);
        Check(result.Status == StagingStatus.NotInspected && result.Detail.Contains("quota", StringComparison.Ordinal), $"retained space plus this file would exceed the quota ({result.Detail})");
        Check(File.Exists(unknown), "an unknown file is never deleted");
        using (var grow = new FileStream(unknown, FileMode.Open)) grow.SetLength(StagingPolicy.RetainedQuotaBytes);
        var full = env.Stager().Stage(run, candidate, new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, PerChunk, Forever);
        Check(full.Status == StagingStatus.NotInspected && File.Exists(unknown), "at the quota nothing is staged, and nothing is deleted to make room");
    }

    private sealed class FailingReplaceStore : ISlotStore
    {
        private readonly InMemorySlotStore _inner = new();
        public bool Fail { get; set; }
        public StoreRead Read() => _inner.Read();
        public StoreWrite TryCreate(string text) => _inner.TryCreate(text);
        public StoreWrite TryReplace(string version, string text) => Fail ? new StoreWrite(StoreOutcome.Failed, null) : _inner.TryReplace(version, text);
        public StoreOutcome TryDelete(string version) => _inner.TryDelete(version);
    }

    private static void LedgerFailure()
    {
        if (!Linux("ledger failure")) return;
        var store = new FailingReplaceStore();
        using var env = new Env(store);
        var run = env.Run();
        store.Fail = true;
        var result = env.Stager().Stage(run, env.Candidate("t.wav", Wave(30), 30_000), new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, PerChunk, Forever);
        Check(result.Status == StagingStatus.LedgerFailed && !Directory.EnumerateFiles(env.Staging).Any(), "an attempt that cannot be recorded is never created");
    }

    private static void StagingMount()
    {
        if (!Linux("staging mount")) return;
        using var env = new Env();
        var staging = Path.Combine(env.Fingerprint, AudioStager.FolderName);
        var local = Disk.MountIdentity(env.Fingerprint);
        Check(AudioStager.MountProblem(staging, Disk.MountIdentity) == null, "this host's real staging folder (same local mount as its parent) is accepted: " + local);
        foreach (var (mount, why) in new (Func<string, string?>, string)[]
                 {
                     (p => p == staging ? "cifs|//nas/music|" + staging : local, "a NAS share mounted AT the staging folder"),
                     (p => p == staging ? "ext4|/dev/sdb1|" + staging : local, "a different local filesystem mounted at the staging folder"),
                     (_ => "nfs4|nas:/state|/", "a fingerprint folder on network storage"),
                     (_ => null, "an unknown mount"),
                 })
        {
            var run = env.Run();
            var result = env.Stager(mount: mount).Stage(run, env.Candidate("t.wav", Wave(30), 30_000), new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, PerChunk, Forever);
            Check(result.Status == StagingStatus.Refused && result.Detail.Contains("trusted local filesystem", StringComparison.Ordinal), $"{why}: refused ({result.Status}: {result.Detail})");
            Check(!Directory.Exists(staging), $"{why}: the staging folder was never touched or created");
            env.Slot.Release(run);
        }
    }

    private static void Cleanup()
    {
        if (!Verifiable()) return;
        if (!Linux("cleanup")) return;
        using var env = new Env();
        var run = env.Run();
        var stager = env.Stager();
        var staged = stager.Stage(run, env.Candidate("t.wav", Wave(30), 30_000), new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, PerChunk, Forever);
        using (File.OpenRead(staged.StagedPath!))
        {
            Check(AudioStager.OpenHolders(staged.StagedPath!) >= 1, "an open handle in this process is seen");
            Check(!stager.Release(run, staged.AttemptId!, env.View) && File.Exists(staged.StagedPath), "a file still open is never deleted");
        }

        using (var holder = Process.Start(new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", $"exec 3<'{staged.StagedPath}'; exec /bin/sleep 30" }, UseShellExecute = false })!)
        {
            var clock = Stopwatch.StartNew();
            while (AudioStager.OpenHolders(staged.StagedPath!) == 0 && clock.Elapsed < TimeSpan.FromSeconds(5)) Thread.Sleep(20);
            Check(!stager.Release(run, staged.AttemptId!, env.View) && File.Exists(staged.StagedPath), "a file held by ANOTHER process is never deleted");
            holder.Kill();
            holder.WaitForExit();
        }

        var link = Path.Combine(env.Staging, Path.GetFileName(staged.StagedPath!));
        var real = Path.Combine(env.Root, "real-target.wav");
        File.Move(link, real);
        File.CreateSymbolicLink(link, real);
        Check(!stager.Release(run, staged.AttemptId!, env.View) && File.Exists(real), "a staged name replaced by a symlink is never followed or deleted");
        File.Delete(link);
        File.Move(real, link);

        var results = new bool[2];
        Parallel.For(0, 2, i => results[i] = env.Stager().Release(run, staged.AttemptId!, env.View));
        Check(results.Count(r => r) == 1 && !File.Exists(staged.StagedPath), "two concurrent releases: exactly one succeeds, the file is deleted once");
    }

    private static bool? verifiable;

    /// <summary>
    /// Can this host prove a staged file is unheld? Not if a process acting as our user has an unreadable descriptor table
    /// (systemd's non-dumpable "(sd-pam)" on hosts with a user manager, e.g. GitHub runners). Then the deletion-dependent
    /// specs are skipped HERE (they run in the clean containerized lane of m31b2a-fpcalc-isolation.yml, which fails if it
    /// ever reports this) and UnverifiableHost asserts the conservative behaviour instead.
    /// </summary>
    private static bool Verifiable()
    {
        if (verifiable == null)
        {
            if (!OperatingSystem.IsLinux()) return false;
            var probe = Path.Combine(Path.GetTempPath(), "crescendarr-verify-" + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(probe, new byte[1]);
            verifiable = AudioStager.OpenHolders(probe) == 0;
            File.Delete(probe);
            if (verifiable == false) Console.WriteLine("  (CLEANUP_UNVERIFIABLE on this host: " + Diagnose() + ")");
        }

        if (verifiable == false) Console.WriteLine("  (skipped here: cleanup is unverifiable on this host; runs in the containerized lane)");
        return verifiable.Value;
    }

    private static void UnverifiableHost()
    {
        if (!Linux("unverifiable host")) return;
        if (Verifiable())
        {
            Console.WriteLine("  (this host can verify cleanup; the conservative path is covered by the held-open specs)");
            return;
        }

        using var env = new Env();
        var run = env.Run();
        var staged = env.Stager().Stage(run, env.Candidate("t.wav", Wave(30), 30_000), new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, PerChunk, Forever);
        Check(staged.Status == StagingStatus.Staged, "staging itself works");
        Check(!env.Stager().Release(run, staged.AttemptId!, env.View) && File.Exists(staged.StagedPath), "an unverifiable host never deletes a staged file");
        Check(FingerprintSlot.Deserialize(env.Store.Read().Text!)!.Attempts.Count == 1 && !env.Slot.Release(run), "it stays recorded and the run cannot release the slot");
        var refused = env.Stager().Stage(run, env.Candidate("bad.m4a", Mp4WithDref(0), 30_000), new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, PerChunk, Forever);
        Check(refused.Status == StagingStatus.NotInspected && refused.Detail.Contains("kept and recorded", StringComparison.Ordinal) &&
              FingerprintSlot.Deserialize(env.Store.Read().Text!)!.Attempts.Count == 2, "a discarded attempt is kept AND recorded (bounded by the retained quota), never lost");
    }

    /// <summary>Test diagnostics: which same-filesystem-uid processes have unreadable descriptor tables, and why.</summary>
    private static string Diagnose()
    {
        var v = LinuxProcView.Instance.Visibility();
        var found = new List<string> { $"visibility={v.Presence} {v.Why} restricted={(v.Presence == ProcPresence.Present ? v.Value.Restricted : null)} uid={(v.Presence == ProcPresence.Present ? v.Value.Uid : -1)}" };
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
            try
            {
                var status = File.ReadAllLines(Path.Combine(dir, "status"));
                var uid = status.FirstOrDefault(l => l.StartsWith("Uid:", StringComparison.Ordinal)) ?? "?";
                if (uid.Split(new[] { ' ', '	' }, StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(4) != v.Value.Uid.ToString()) continue;
                try { _ = Directory.EnumerateFileSystemEntries(Path.Combine(dir, "fd")).Count(); }
                catch (Exception e) { found.Add($"pid {pid} {status.FirstOrDefault(l => l.StartsWith("Name:"))?.Trim()} {status.FirstOrDefault(l => l.StartsWith("State:"))?.Trim()} {uid.Trim()} -> {e.GetType().Name}"); }
            }
            catch (Exception e) { found.Add($"pid {pid} status -> {e.GetType().Name}"); }
        }

        return string.Join(" | ", found);
    }

    /// <summary>Real /proc, but chosen PIDs are reported absent or unreadable.</summary>
    private sealed class OwnerView : IProcView
    {
        public HashSet<int> Gone { get; } = new();
        public HashSet<int> Unreadable { get; } = new();
        public string? Boot { get; set; }
        public ProcRead<string> BootId() => Boot != null ? ProcRead<string>.Present(Boot) : LinuxProcView.Instance.BootId();
        public string? Ns { get; set; }
        public ProcRead<string> PidNamespace() => Ns != null ? ProcRead<string>.Present(Ns) : LinuxProcView.Instance.PidNamespace();
        public ProcRead<int> SelfPid() => LinuxProcView.Instance.SelfPid();
        public ProcRead<ProcStat> Stat(int pid) => Gone.Contains(pid) ? ProcRead<ProcStat>.Absent("gone") : Unreadable.Contains(pid) ? ProcRead<ProcStat>.Unverifiable("EACCES") : LinuxProcView.Instance.Stat(pid);
        public ProcRead<string> Exe(int pid) => LinuxProcView.Instance.Exe(pid);
        public ProcRead<IReadOnlyList<int>> Children(int pid) => LinuxProcView.Instance.Children(pid);
        public ProcRead<ProcVisibility> Visibility() => LinuxProcView.Instance.Visibility();
    }

    /// <summary>Make a real, separate process the recorded owner of the run (an earlier Lidarr instance).</summary>
    private static Process OldOwner(ISlotStore store)
    {
        var owner = Process.Start(new ProcessStartInfo("/bin/sleep", "60") { UseShellExecute = false })!;
        var read = store.Read();
        var record = FingerprintSlot.Deserialize(read.Text!)!;
        record.Owner = new ProcessId { Pid = owner.Id, StartTicks = LinuxProcView.Instance.Stat(owner.Id).Value.StartTicks };
        Check(store.TryReplace(read.Version!, FingerprintSlot.Serialize(record)).Outcome == StoreOutcome.Ok, "owner reassigned");
        return owner;
    }

    private static void Recovery()
    {
        if (!Verifiable()) return;
        if (!Linux("recovery")) return;

        // 1. Crash AFTER ownership publication and file creation: an earlier Lidarr owns the record and its file.
        var store = new InMemorySlotStore();
        using (var env = new Env(store))
        {
            var run = env.Run();
            var staged = env.Stager().Stage(run, env.Candidate("t.wav", Wave(30), 30_000), new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, PerChunk, Forever);
            Check(staged.Status == StagingStatus.Staged, "staged before the simulated crash");
            using var old = OldOwner(store);
            var view = new OwnerView();
            FingerprintSlot NewInstance() => new(store, view, rec => AudioStager.ReleaseRetained(rec, env.Fingerprint, view));
            Check(!NewInstance().TryBeginRun(Exe).MayLaunch && File.Exists(staged.StagedPath), "while the earlier owner lives (e.g. blocked), its file is kept and the slot stays taken");
            view.Unreadable.Add(old.Id);
            Check(!NewInstance().TryBeginRun(Exe).MayLaunch && File.Exists(staged.StagedPath), "an unverifiable earlier owner keeps everything");
            view.Unreadable.Clear();
            old.Kill();
            old.WaitForExit();
            var after = NewInstance().TryBeginRun(Exe);
            Check(after.MayLaunch && !File.Exists(staged.StagedPath), $"earlier owner confirmed gone: its retained file is released and a new run starts ({after.Reason})");
        }

        // 2. Crash BEFORE the file existed (ledger entry only): released as already absent.
        var store2 = new InMemorySlotStore();
        using (var env = new Env(store2))
        {
            var run = env.Run();
            Check(env.Slot.AddAttempt(run, new StagingAttempt { Id = new string('a', 32), FileName = new string('a', 32) + ".flac" }), "ledger entry published");
            using var old = OldOwner(store2);
            old.Kill();
            old.WaitForExit();
            Check(new FingerprintSlot(store2, LinuxProcView.Instance, rec => AudioStager.ReleaseRetained(rec, env.Fingerprint, LinuxProcView.Instance)).TryBeginRun(Exe).MayLaunch,
                "an attempt whose file was never created is released as absent");
        }

        // 3. A corrupt ledger releases nothing; a verified reboot releases retained files.
        var store3 = new InMemorySlotStore();
        using (var env = new Env(store3))
        {
            var run = env.Run();
            var staged = env.Stager().Stage(run, env.Candidate("t.wav", Wave(30), 30_000), new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, PerChunk, Forever);
            using var old = OldOwner(store3);
            old.Kill();
            old.WaitForExit();
            var corrupt = new InMemorySlotStore();
            corrupt.TryCreate(store3.Read().Text!.Replace("\"Schema\": 4", "\"Schema\": 9", StringComparison.Ordinal));
            Check(!new FingerprintSlot(corrupt, LinuxProcView.Instance, rec => AudioStager.ReleaseRetained(rec, env.Fingerprint, LinuxProcView.Instance)).TryBeginRun(Exe).MayLaunch &&
                  File.Exists(staged.StagedPath), "an unsupported or corrupt ledger releases nothing (no blanket deletion)");
            var reboot = new OwnerView { Boot = "00000000-0000-4000-8000-000000000000" };
            var tampered = store3.Read();
            var record = FingerprintSlot.Deserialize(tampered.Text!)!;
            record.Owner = new ProcessId { Pid = 1, StartTicks = 1 };   // the owner is unknowable, but the boot differs
            store3.TryReplace(tampered.Version!, FingerprintSlot.Serialize(record));
            Check(new FingerprintSlot(store3, reboot, rec => AudioStager.ReleaseRetained(rec, env.Fingerprint, reboot)).TryBeginRun(Exe).MayLaunch && !File.Exists(staged.StagedPath),
                "after a verified reboot the retained file is released");
        }
    }

    private static void RecoveryKeepsLedger()
    {
        if (!Verifiable()) return;
        if (!Linux("recovery keeps the ledger")) return;
        const string attestation = "old container removed; host ps shows no fpcalc and no old Lidarr";

        // 1. A finalized run recorded in ANOTHER PID namespace of this boot (the container was recreated while its fpcalc
        //    may linger) with a retained staged file. Offline recovery clears the latch but keeps the ledger.
        var store = new InMemorySlotStore();
        using (var env = new Env(store))
        {
            var run = env.Run();
            var staged = env.Stager().Stage(run, env.Candidate("t.wav", Wave(30), 30_000), new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, PerChunk, Forever);
            Check(staged.Status == StagingStatus.Staged, "staged: " + staged.Detail);
            var read = store.Read();
            var record = FingerprintSlot.Deserialize(read.Text!)!;
            record.State = "Unresolved";
            record.Fpcalc = new ProcessId { Pid = 999_999, StartTicks = 1 };
            record.PidNamespace = "pid:[1]";
            Check(store.TryReplace(read.Version!, FingerprintSlot.Serialize(record)).Outcome == StoreOutcome.Ok, "record moved to another namespace");

            var view = new OwnerView();
            var inspection = SlotRecovery.Inspect(store, view);
            Check(inspection.Assessment == Liveness.Unverifiable && inspection.RequiresHostAttestation, "another namespace: unverifiable, attestation required");
            var (cleared, why) = SlotRecovery.RecoverOffline(store, view, record.Reservation, inspection.Version!, inspection.ConfirmationPhrase!, attestation, true);
            Check(cleared && why.Contains("stay recorded", StringComparison.Ordinal), "recovery clears the latch: " + why);
            var after = FingerprintSlot.Deserialize(store.Read().Text!)!;
            Check(after.State == "Recovered" && after.Attempts.Count == 1 && after.Attempts[0].Id == staged.AttemptId && after.Reason!.Contains("attestation", StringComparison.Ordinal),
                "the record survives as Recovered with every staging attempt and the attestation");
            Check(File.Exists(staged.StagedPath), "recovery deletes no staged file");

            FingerprintSlot NewInstance(IProcView v) => new(store, v, rec => AudioStager.ReleaseRetained(rec, env.Fingerprint, v));
            var blocked = NewInstance(view).TryBeginRun(Exe);
            Check(!blocked.MayLaunch && blocked.Reason.Contains("retained staging", StringComparison.Ordinal) && File.Exists(staged.StagedPath),
                "the cleared latch does NOT authorize deleting a file whose holders cannot be seen from here: kept, and the slot stays taken: " + blocked.Reason);
            Check(FingerprintSlot.Deserialize(store.Read().Text!)!.Attempts.Count == 1, "and it stays in the ledger (never forgotten)");

            var reboot = new OwnerView { Boot = "00000000-0000-4000-8000-000000000000" };
            var next = NewInstance(reboot).TryBeginRun(Exe);
            Check(next.MayLaunch && !File.Exists(staged.StagedPath), "after a verified reboot the retained file is released and a new run starts: " + next.Reason);
        }

        // 2. An interrupted run in THIS namespace, recovered with an attestation: the file is still deleted only when the
        //    open-file scan shows nobody holds it.
        var store2 = new InMemorySlotStore();
        using (var env = new Env(store2))
        {
            var run = env.Run();
            var staged = env.Stager().Stage(run, env.Candidate("t.wav", Wave(30), 30_000), new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, PerChunk, Forever);
            using (var old = OldOwner(store2))
            {
                var read = store2.Read();
                var record = FingerprintSlot.Deserialize(read.Text!)!;
                record.State = "Running";
                record.Fpcalc = new ProcessId { Pid = 999_999, StartTicks = 1 };
                store2.TryReplace(read.Version!, FingerprintSlot.Serialize(record));
                old.Kill();
                old.WaitForExit();
            }

            var view = new OwnerView();
            var inspection = SlotRecovery.Inspect(store2, view);
            Check(inspection.RequiresHostAttestation, "an interrupted run needs an attestation");
            Check(SlotRecovery.RecoverOffline(store2, view, inspection.Token!, inspection.Version!, inspection.ConfirmationPhrase!, attestation, true).Cleared, "recovered");
            FingerprintSlot NewInstance() => new(store2, view, rec => AudioStager.ReleaseRetained(rec, env.Fingerprint, view));
            using (var holder = File.OpenRead(staged.StagedPath!))
            {
                Check(!NewInstance().TryBeginRun(Exe).MayLaunch && File.Exists(staged.StagedPath), "a staged file still held open is kept even after recovery");
            }

            var next = NewInstance().TryBeginRun(Exe);
            Check(next.MayLaunch && !File.Exists(staged.StagedPath), "once nobody holds it, it is released by its recorded name: " + next.Reason);
        }

        // 3. An invalid record that lists staging files is never cleared (that would lose their only ledger).
        var store3 = new InMemorySlotStore();
        using (var env = new Env(store3))
        {
            var run = env.Run();
            Check(env.Slot.AddAttempt(run, new StagingAttempt { Id = new string('b', 32), FileName = new string('b', 32) + ".flac" }), "ledger entry");
            var read = store3.Read();
            var record = FingerprintSlot.Deserialize(read.Text!)!;
            record.ExecutableSha256 = "not-a-hash";
            store3.TryReplace(read.Version!, FingerprintSlot.Serialize(record));
            var view = new OwnerView();
            var inspection = SlotRecovery.Inspect(store3, view);
            var (cleared, why) = SlotRecovery.RecoverOffline(store3, view, inspection.Token!, inspection.Version!, inspection.ConfirmationPhrase!, attestation, true);
            Check(!cleared && why.Contains("only ledger", StringComparison.Ordinal) && store3.Read().Version == inspection.Version, "an invalid record listing staging files is kept: " + why);
        }
    }

    private static void HandleAndAccounting()
    {
        if (!Verifiable()) return;
        if (!Linux("handle checks and accounting")) return;
        using var env = new Env();
        var run = env.Run();

        // The PATH looks unchanged (the stat seam reports Lidarr's values) but the opened file's own time differs.
        var candidate = env.Candidate("h.wav", Wave(30), 30_000);
        File.SetLastWriteTimeUtc(candidate.LibraryPath, new DateTime(candidate.ExpectedModifiedTicks, DateTimeKind.Utc).AddMinutes(-5));
        var lying = new LibraryStat(candidate.ExpectedSize, candidate.ExpectedModifiedTicks);
        var budget = new StagingBudget(StagingPolicy.DefaultRunReadBudget);
        var changed = env.Stager(stat: _ => lying).Stage(run, candidate, budget, 0, PerChunk, Forever);
        Check(changed.Status == StagingStatus.Changed && changed.Detail.Contains("opened library file", StringComparison.Ordinal), $"a handle whose time differs is refused ({changed.Status}: {changed.Detail})");
        Check(budget.Abandoned > 0 && (!Directory.Exists(env.Staging) || !Directory.EnumerateFiles(env.Staging).Any()), "its request is counted and nothing is staged");
        File.WriteAllBytes(candidate.LibraryPath, File.ReadAllBytes(candidate.LibraryPath).Append((byte)0).ToArray());
        File.SetLastWriteTimeUtc(candidate.LibraryPath, new DateTime(candidate.ExpectedModifiedTicks, DateTimeKind.Utc));
        var grown = env.Stager(stat: _ => lying).Stage(run, candidate, new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, PerChunk, Forever);
        Check(grown.Status == StagingStatus.Changed, $"a handle whose size differs is refused ({grown.Status}: {grown.Detail})");

        // A read that returns some bytes and then throws: its whole request counts (bytes may have been transferred).
        var source = env.Candidate("p.wav", Wave(60), 60_000);
        var calls = 0;
        var partial = new StagingBudget(StagingPolicy.DefaultRunReadBudget);
        var failed = env.Stager((p, o, l) =>
        {
            if (Interlocked.Increment(ref calls) > 1) throw new IOException("connection reset after a partial read");
            return File.ReadAllBytes(p).Skip((int)o).Take(l).ToArray();
        }).Stage(run, source, partial, 0, PerChunk, Forever);
        Check(failed.Status == StagingStatus.StorageUnavailable, $"the failing read ends staging ({failed.Status}: {failed.Detail})");
        Check(partial.Read == StagingPolicy.ChunkBytes && partial.Abandoned == StagingPolicy.ChunkBytes && partial.Remaining == partial.Limit - 2 * StagingPolicy.ChunkBytes,
            $"the completed chunk is read, the failed one counted in full (read {partial.Read}, abandoned {partial.Abandoned})");

        // Release of our own attempt never touches a staging folder that is now on another mount.
        var good = env.Stager().Stage(run, env.Candidate("r.wav", Wave(30), 30_000), new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, PerChunk, Forever);
        Check(good.Status == StagingStatus.Staged, "staged: " + good.Detail);
        var cifs = env.Stager(mount: p => "cifs|//nas/x|" + p);
        Check(!cifs.Release(run, good.AttemptId!, env.View) && File.Exists(good.StagedPath) && run.Record.Attempts.Any(a => a.Id == good.AttemptId),
            "a release on a non-local mount deletes nothing and keeps the attempt recorded");
        Check(env.Stager().Release(run, good.AttemptId!, env.View) && !File.Exists(good.StagedPath), "on the local mount it is released");

        // The quota fails closed when the folder holds anything it cannot measure (a subfolder could hide bytes).
        Directory.CreateDirectory(Path.Combine(env.Staging, "hidden"));
        var hidden = env.Stager().Stage(run, env.Candidate("q.wav", Wave(30), 30_000), new StagingBudget(StagingPolicy.DefaultRunReadBudget), 0, PerChunk, Forever);
        Check(hidden.Status == StagingStatus.Refused && hidden.Detail.Contains("cannot be measured", StringComparison.Ordinal), $"a subfolder in staging stops staging ({hidden.Status}: {hidden.Detail})");
        Directory.Delete(Path.Combine(env.Staging, "hidden"));
    }
}
