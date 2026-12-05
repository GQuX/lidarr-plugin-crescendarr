using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using NzbDrone.Core.Plugins.Crescendarr;

// M31b-2a: process-isolation specs for the fpcalc runner. Linux only (the runner refuses other hosts). Fake "fpcalc"
// executables are tiny sh scripts whose hashes the TEST locator pins (internal constructor, test-only); production pins
// are the frozen FpcalcPins.Official. With CRESCENDARR_REAL_FPCALC_DIR set (CI, pinned official tarball), the real
// bundled fpcalc is also exercised. Synthetic and disposable only.
internal static class FpcalcSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("M31b-2a pins: frozen official pins; only x64 calibrated; production never accepts a missing or unpinned fpcalc", Pins),
        ("M31b-2a validation: symlinks (file or ancestor), writable file/folder/ancestor, FIFO, unknown hash, substitution", Validation),
        ("M31b-2a /proc: present, CONFIRMED absent and unverifiable are distinct; malformed stat is never 'absent'", ProcAnswers),
        ("M31b-2a records: invalid or incomplete records never clear; only absence, reboot or PID reuse do; exe changes do not", RecordAssessment),
        ("M31b-2a reservation: concurrent instances get exactly one reservation (atomic create-if-absent)", ConcurrentReservations),
        ("M31b-2a reservation: overlapping Lidarr instances and interrupted launches never clear an unpublished launch", OverlappingInstances),
        ("M31b-2a reservation: failures before and after PID publication preserve the reservation", PublicationFailures),
        ("M31b-2a runner: ArgumentList verbatim, child environment cleared, Lidarr's environment untouched, below-normal priority", ArgumentsEnvironmentPriority),
        ("M31b-2a runner: parsing rejects malformed JSON, empty fingerprints and invalid durations; exits and crashes distinct", OutcomesAndParsing),
        ("M31b-2a runner: stdout and stderr floods are capped and killed promptly", OutputFloods),
        ("M31b-2a runner: timeouts kill the whole tree, also a process ignoring SIGTERM", Timeouts),
        ("M31b-2a descendants: stubborn and late grandchildren are killed AND confirmed gone; escaped ones fail closed", StubbornChildren),
        ("M31b-2a descendants: one that survives SIGKILL but closed its output keeps the slot blocked until confirmed gone", DescendantSurvivesKill),
        ("M31b-2a descendants: a descendant-inspection failure fails closed", DescendantInspectionFailure),
        ("M31b-2a bounds: one shared cleanup deadline for many unresolved descendants; no drain tasks accumulate", SharedDeadline),
        ("M31b-2a runner: only generated files directly inside the staging folder are accepted", StagedInputs),
        ("M31b-2a lifecycle: a crash after descendant discovery, or a failed unresolved write, never lets a later instance clear the run", InterruptedLifecycle),
        ("M31b-2a drains: only genuine EOF on both pipes is containment; a failed read never yields evidence and keeps the reservation", DrainOutcomes),
        ("M31b-2a procfs: this host's visibility is readable and recorded with the reservation", ProcfsVisibility),
        ("M31b-2a runner: a process that exits (and is reaped) before it can be identified is judged by its pipes, not blocked forever", FastExit),
        ("M31b-2a slot: an fpcalc that does not exit after SIGKILL blocks every later launch until proven gone", UnresolvedBlocks),
        ("M31b-2a slot: restart recovery against real live owner and fpcalc processes", RestartRecovery),
        ("M31b-2b.2 zombies: an exited but unreaped process is terminated, and holds no files", Zombies),
        ("M31b-2b.2 zombie leader: a Z leader whose other threads run is ALIVE and its files are found per task", ZombieLeader),
        ("M31b-2a real fpcalc (pinned official build): version and a 948-item fingerprint", RealFpcalc),
    };

    private static readonly FpcalcLimits Fast = new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), 4096, 1024);
    private const string GoodJson = "printf '{\"duration\":12.5,\"fingerprint\":[1,2,4294967295,-1]}'";
    private const string Boot = "6f1b2c3d-1111-4222-8333-444455556666";
    private const string Ns = "pid:[4026531836]";
    private const string Sha = "085a1adf67b4a71a2e57b7b05bc425c1ea21b371b2b43049fc8ba37b53cb472b";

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

    private static int ReadPid(string path) => int.Parse(File.ReadAllText(path).Trim(), System.Globalization.CultureInfo.InvariantCulture);

    private static void KillQuietly(int pid)
    {
        try { Process.GetProcessById(pid).Kill(true); }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }

    private sealed class Sandbox : IDisposable
    {
        public const UnixFileMode Rx = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead |
                                       UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

        public Sandbox()
        {
            Root = Path.Combine(Path.GetTempPath(), "crescendarr-fpcalc-" + Guid.NewGuid().ToString("N"));
            Install = Path.Combine(Root, "lidarr");
            Staging = Path.Combine(Root, "staging");
            Directory.CreateDirectory(Install);
            Directory.CreateDirectory(Staging);
            foreach (var dir in new[] { Root, Install, Staging }) File.SetUnixFileMode(dir, Rx);
        }

        public string Root { get; }
        public string Install { get; }
        public string Staging { get; }
        public string Fpcalc => Path.Combine(Install, "fpcalc");
        public InMemorySlotStore Store { get; } = new();
        public Dictionary<string, FpcalcPin> Pins { get; } = new(StringComparer.Ordinal);

        public string? SlotText => Store.Read().Text;

        public void Fake(string body, string shebang = "#!/bin/sh")
        {
            // The runner starts fpcalc in "/" (never the staging folder), so fakes get the staging path written in.
            body = body.Replace("$PWD", Staging, StringComparison.Ordinal);
            File.WriteAllText(Fpcalc, shebang + "\n" + body + "\n");
            File.SetUnixFileMode(Fpcalc, Rx);
            Pins[Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Fpcalc))).ToLowerInvariant()] = new FpcalcPin("test fake", false);
        }

        public FpcalcLocator Locator() => new(Install, Pins);

        public FingerprintSlot Slot(IProcView? view = null, ISlotStore? store = null) => new(store ?? Store, view ?? LinuxProcView.Instance);

        public FpcalcRunner Runner(FingerprintSlot? slot = null, FpcalcLimits? limits = null, IProcView? view = null) =>
            new(Locator(), Staging, slot ?? Slot(view), view ?? LinuxProcView.Instance, limits ?? Fast);

        public ValidatedExecutable Validated()
        {
            var located = Locator().Locate();
            Check(located.Executable != null, "fake should validate: " + located.Unavailable);
            return located.Executable!;
        }

        public string Staged(string extension = "wav", int bytes = 64)
        {
            var path = Path.Combine(Staging, Guid.NewGuid().ToString("N") + "." + extension);
            File.WriteAllBytes(path, new byte[bytes]);
            return path;
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>A fully scripted /proc (pure tests).</summary>
    private sealed class ScriptedView : IProcView
    {
        public ProcRead<string> BootAnswer { get; set; } = ProcRead<string>.Present(Boot);
        public ProcRead<string> NsAnswer { get; set; } = ProcRead<string>.Present(Ns);
        public int Self { get; set; } = 100;
        public Dictionary<int, ProcRead<ProcStat>> Processes { get; } = new();
        public ProcRead<string> BootId() => BootAnswer;
        public ProcRead<string> PidNamespace() => NsAnswer;
        public ProcRead<int> SelfPid() => ProcRead<int>.Present(Self);
        public ProcRead<ProcStat> Stat(int pid) => Processes.TryGetValue(pid, out var p) ? p : ProcRead<ProcStat>.Absent("no such pid");
        public ProcRead<string> Exe(int pid) => ProcRead<string>.Present("/somewhere/else/after/exec");
        public ProcRead<IReadOnlyList<int>> Children(int pid) => ProcRead<IReadOnlyList<int>>.Present(Array.Empty<int>());
        public ProcRead<ProcVisibility> VisibilityAnswer { get; set; } = ProcRead<ProcVisibility>.Present(new ProcVisibility(false, 1000, "rw"));
        public ProcRead<ProcVisibility> Visibility() => VisibilityAnswer;
        public void Alive(int pid, long ticks) => Processes[pid] = ProcRead<ProcStat>.Present(new ProcStat('S', ticks));
    }

    /// <summary>Real /proc, except chosen PIDs "survive" (stuck) and chosen PIDs' children are unreadable.</summary>
    private sealed class StuckView : IProcView
    {
        public HashSet<int> Stuck { get; } = new();
        public HashSet<int> ChildrenFail { get; } = new();
        public Func<int, bool>? StatFails { get; set; }
        private readonly Dictionary<int, long> _remembered = new();
        public ProcRead<string> BootId() => LinuxProcView.Instance.BootId();
        public ProcRead<string> PidNamespace() => LinuxProcView.Instance.PidNamespace();
        public ProcRead<int> SelfPid() => LinuxProcView.Instance.SelfPid();

        public ProcRead<ProcStat> Stat(int pid)
        {
            if (StatFails != null && StatFails(pid)) return ProcRead<ProcStat>.Unverifiable("simulated permission failure");
            if (Hidden.Contains(pid)) return ProcRead<ProcStat>.Absent("simulated: process gone");
            var real = LinuxProcView.Instance.Stat(pid);
            lock (_remembered)
            {
                if (real.Presence == ProcPresence.Present && !_remembered.ContainsKey(pid)) _remembered[pid] = real.Value.StartTicks;
                if (Stuck.Contains(pid) && _remembered.TryGetValue(pid, out var ticks)) return ProcRead<ProcStat>.Present(new ProcStat('D', ticks));
            }

            return real;
        }

        public ProcRead<string> Exe(int pid) => LinuxProcView.Instance.Exe(pid);
        public ProcRead<ProcVisibility> Visibility() => LinuxProcView.Instance.Visibility();
        public HashSet<int> Hidden { get; } = new();

        public ProcRead<IReadOnlyList<int>> Children(int pid) =>
            ChildrenFail.Contains(pid) ? ProcRead<IReadOnlyList<int>>.Unverifiable("simulated unreadable children") : LinuxProcView.Instance.Children(pid);
    }

    /// <summary>A store whose operations can be made to fail (store errors and lost writes).</summary>
    private sealed class FlakyStore : ISlotStore
    {
        private readonly InMemorySlotStore _inner = new();
        public bool FailReplace { get; set; }
        public int ReplacesBeforeFailing { get; set; } = int.MaxValue;
        public bool FailDelete { get; set; }
        public List<string> Snapshots { get; } = new();
        public StoreRead Read() => _inner.Read();
        public StoreWrite TryCreate(string text) => _inner.TryCreate(text);

        public StoreWrite TryReplace(string version, string text)
        {
            if (FailReplace || ReplacesBeforeFailing-- <= 0) return new StoreWrite(StoreOutcome.Failed, null);
            var written = _inner.TryReplace(version, text);
            if (written.Outcome == StoreOutcome.Ok) Snapshots.Add(text);
            return written;
        }

        public StoreOutcome TryDelete(string version) => FailDelete ? StoreOutcome.Failed : _inner.TryDelete(version);
    }

    private static SlotRecord Record(Action<SlotRecord>? change = null)
    {
        var r = new SlotRecord
        {
            State = "Unresolved", BootId = Boot, PidNamespace = Ns, Uid = 1000, Owner = new ProcessId { Pid = 100, StartTicks = 50 }, Fpcalc = new ProcessId { Pid = 4242, StartTicks = 1000 },
            ExecutablePath = "/opt/lidarr/fpcalc", ExecutableSha256 = Sha, Reservation = "abc", SinceUtc = DateTime.UtcNow,
        };
        change?.Invoke(r);
        return r;
    }

    private static void Pins()
    {
        Check(FpcalcPins.Official.Count == 3 && FpcalcPins.Official.Keys.All(k => k.Length == 64), "three official pins (x64, arm64, arm)");
        Check(FpcalcPins.Official.Values.Count(p => p.CalibratedForComparison) == 1 &&
              FpcalcPins.Official.Single(p => p.Value.CalibratedForComparison).Value.Build.Contains("x64", StringComparison.Ordinal), "only the measured x64 build is calibrated");
        var mutated = false;
        try { ((IDictionary<string, FpcalcPin>)FpcalcPins.Official).Add(new string('0', 64), new FpcalcPin("attacker", true)); mutated = true; }
        catch (NotSupportedException) { }
        Check(!mutated && FpcalcPins.Official.Count == 3, "the official pins are immutable");
        var located = FpcalcLocator.ForLidarrInstall().Locate();
        Check(located.Executable == null, "the spec host has no pinned fpcalc next to it, so production validation refuses");
        if (!OperatingSystem.IsLinux()) Check(located.Unavailable!.Contains("Linux", StringComparison.Ordinal), "non-Linux hosts are refused");
    }

    private static void Validation()
    {
        if (!Linux("validation")) return;
        using var box = new Sandbox();
        box.Fake(GoodJson);
        var validated = box.Validated();
        Check(!validated.CalibratedForComparison, "an uncalibrated pin is never usable for comparisons");

        var original = File.ReadAllBytes(box.Fpcalc);
        File.WriteAllText(box.Fpcalc, "#!/bin/sh\nprintf 'substituted'\n");
        var runner = box.Runner();
        var swapped = runner.Fingerprint(validated, box.Staged(), 120);
        Check(swapped.Status == FpcalcStatus.Refused && swapped.Detail.Contains("no longer passes validation", StringComparison.Ordinal) && runner.Launches == 0,
            $"bytes substituted after validation: refused before launch ({swapped.Status}: {swapped.Detail})");
        Check(box.SlotText == null, "a refused launch releases the reservation (nothing was started)");
        File.WriteAllBytes(box.Fpcalc, original);
        var restored = runner.Fingerprint(validated, box.Staged(), 120);
        Check(restored.Status == FpcalcStatus.Completed && runner.Launches == 1, $"restored bytes run again ({restored.Status}: {restored.Detail}; launches {runner.Launches})");

        string Why() => box.Locator().Locate().Unavailable ?? "(validated)";
        File.SetUnixFileMode(box.Fpcalc, Sandbox.Rx | UnixFileMode.GroupWrite);
        Check(Why().Contains("fpcalc is group- or world-writable", StringComparison.Ordinal), "group-writable fpcalc refused: " + Why());
        File.SetUnixFileMode(box.Fpcalc, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Check(Why().Contains("not executable", StringComparison.Ordinal), "non-executable fpcalc refused");
        File.SetUnixFileMode(box.Fpcalc, Sandbox.Rx);
        File.SetUnixFileMode(box.Install, Sandbox.Rx | UnixFileMode.OtherWrite);
        Check(Why().Contains("group- or world-writable without the sticky bit", StringComparison.Ordinal), "world-writable install folder refused: " + Why());
        File.SetUnixFileMode(box.Install, Sandbox.Rx);
        File.SetUnixFileMode(box.Root, Sandbox.Rx | UnixFileMode.GroupWrite);
        Check(Why().Contains(box.Root, StringComparison.Ordinal), "a group-writable ANCESTOR folder is refused: " + Why());
        File.SetUnixFileMode(box.Root, Sandbox.Rx | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite | UnixFileMode.StickyBit);
        Check(box.Locator().Locate().Executable != null, "a sticky world-writable ancestor (like /tmp) is accepted: " + Why());
        File.SetUnixFileMode(box.Root, Sandbox.Rx);

        var linkedInstall = Path.Combine(box.Root, "linked-lidarr");
        Directory.CreateSymbolicLink(linkedInstall, box.Install);
        var viaLink = new FpcalcLocator(linkedInstall, box.Pins).Locate();
        Check(viaLink.Executable == null && viaLink.Unavailable!.Contains("symlink", StringComparison.Ordinal), "an install path through a symlinked folder is refused: " + viaLink.Unavailable);

        var real = Path.Combine(box.Root, "elsewhere");
        File.Move(box.Fpcalc, real);
        File.CreateSymbolicLink(box.Fpcalc, real);
        Check(Why().Contains("symlink", StringComparison.Ordinal), "a symlinked fpcalc is refused even when its target is pinned");
        File.Delete(box.Fpcalc);

        using (var fifo = Process.Start(new ProcessStartInfo("/usr/bin/mkfifo", box.Fpcalc) { UseShellExecute = false })!) fifo.WaitForExit();
        File.SetUnixFileMode(box.Fpcalc, Sandbox.Rx);
        var clock = Stopwatch.StartNew();
        Check(Why().Contains("size", StringComparison.Ordinal) && clock.Elapsed < TimeSpan.FromSeconds(2), "a FIFO named fpcalc is refused without ever being opened: " + Why());
        File.Delete(box.Fpcalc);

        File.Move(real, box.Fpcalc);
        File.AppendAllText(box.Fpcalc, "# one more byte\n");
        Check(Why().Contains("not a pinned official build", StringComparison.Ordinal), "an unpinned hash is never executed");
        File.Delete(box.Fpcalc);
        Check(Why().Contains("not found", StringComparison.Ordinal), "a missing fpcalc is unavailable");
    }

    private static void ProcAnswers()
    {
        var parse = LinuxProcView.ParseStat;
        Check(parse("123 (fp calc) S 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 777 20").Value?.StartTicks == 777, "a command name with spaces parses");
        Check(parse("123 (a) b) R 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 778 20").Value?.StartTicks == 778, "a command name with ')' parses");
        foreach (var (text, why) in new[] { ("garbage", "no terminator"), ("1 (x) S 1 2", "too few fields"), ("1 (x) Q 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 5 20", "unknown state"),
                     ("1 (x) S 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 -5 20", "negative start time"), ("1 (x) S 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 0 20", "zero start time") })
            Check(parse(text).Presence == ProcPresence.Unverifiable, $"malformed stat ({why}) is unverifiable, never absent");
        if (!Linux("/proc reads")) return;
        var view = LinuxProcView.Instance;
        var self = view.SelfPid();
        Check(self.Presence == ProcPresence.Present && view.Stat(self.Value).Presence == ProcPresence.Present, "our own process is present");
        Check(view.Stat(int.MaxValue - 7).Presence == ProcPresence.Absent, "a PID that does not exist is CONFIRMED absent");
        Check(view.Stat(0).Presence == ProcPresence.Unverifiable, "an invalid PID is unverifiable");
        Check(view.BootId().Presence == ProcPresence.Present && view.PidNamespace().Presence == ProcPresence.Present, "boot and namespace identities are readable");
    }

    private static void RecordAssessment()
    {
        var view = new ScriptedView();
        view.Alive(100, 50);
        view.Alive(4242, 1000);
        Liveness Of(SlotRecord r) => ProcessIdentity.Assess(r, view).Liveness;
        Check(Of(Record()) == Liveness.Alive, "same boot, namespace, PID and start time: alive");
        Check(Of(Record(r => r.BootId = "00000000-0000-4000-8000-000000000000")) == Liveness.Gone, "a verified different boot: gone");
        Check(Of(Record(r => r.PidNamespace = "pid:[4026532999]")) == Liveness.Unverifiable, "another PID namespace: fail closed");
        view.Processes[4242] = ProcRead<ProcStat>.Unverifiable("EACCES");
        Check(Of(Record()) == Liveness.Unverifiable, "an unreadable /proc entry is NOT termination");
        view.Processes[4242] = ProcRead<ProcStat>.Present(new ProcStat('S', 999));
        Check(Of(Record()) == Liveness.Gone, "verified PID reuse (different start time): gone");
        view.Processes.Remove(4242);
        Check(Of(Record()) == Liveness.Gone, "confirmed absence: gone");
        view.Alive(4242, 1000);
        Check(Of(Record()) == Liveness.Alive, "an executable path that changed (exec/rename/deletion) proves nothing: still alive");

        view.BootAnswer = ProcRead<string>.Unverifiable("unreadable");
        Check(Of(Record()) == Liveness.Unverifiable, "current boot unknown: fail closed");
        view.BootAnswer = ProcRead<string>.Present(Boot);
        view.NsAnswer = ProcRead<string>.Unverifiable("unknown");
        Check(Of(Record()) == Liveness.Unverifiable, "current namespace unknown: fail closed");
        view.NsAnswer = ProcRead<string>.Present(Ns);

        foreach (var (change, why) in new (Action<SlotRecord>, string)[]
                 {
                     (r => r.Schema = 2, "old schema"), (r => r.State = "Done", "unsupported state"), (r => r.BootId = "", "missing boot"),
                     (r => r.PidNamespace = "unknown", "unknown namespace"), (r => r.Uid = -1, "missing UID"), (r => r.Owner = null, "missing owner"), (r => r.Owner!.StartTicks = 0, "incomplete owner"),
                     (r => r.ExecutableSha256 = "x", "bad executable hash"), (r => r.Reservation = "", "missing reservation"),
                     (r => { r.State = "Running"; r.Fpcalc = null; }, "Running without fpcalc"), (r => r.Fpcalc!.StartTicks = 0, "incomplete fpcalc"),
                     (r => r.Descendants.Add(new ProcessId { Pid = 7 }), "incomplete descendant"),
                 })
        {
            view.Processes.Clear();   // everything "gone": only validation can stop the clear
            Check(Of(Record(change)) == Liveness.Unverifiable, $"invalid record ({why}) never clears automatically");
        }

        Check(ProcessIdentity.Assess(FingerprintSlot.Deserialize("{ corrupt"), view).Liveness == Liveness.Unverifiable, "a corrupt record never clears");
        view.Alive(100, 50);
        Check(Of(Record(r => { r.State = "Launching"; r.Fpcalc = null; })) == Liveness.Alive, "launching, owner alive: in progress");
        view.Processes.Remove(100);
        Check(Of(Record(r => { r.State = "Launching"; r.Fpcalc = null; })) == Liveness.Unverifiable, "launching, owner gone, fpcalc never identified: fail closed (manual recovery)");
        Check(Of(Record(r => { r.State = "Running"; })) == Liveness.Unverifiable, "running, owner and fpcalc gone: an INTERRUPTED lifecycle, never cleared automatically");
        view.Alive(100, 50);
        Check(Of(Record(r => { r.State = "Running"; })) == Liveness.Alive, "running, owner still alive: it may still be finishing; not cleared");
        Check(Of(Record(r => r.UnknownDescendant = true)) == Liveness.Unverifiable, "an unidentified descendant: fail closed");
        Check(Of(Record(r => { r.UnknownDescendant = true; r.BootId = "00000000-0000-4000-8000-000000000000"; })) == Liveness.Gone, "... until a verified reboot");
        view.Alive(4300, 5);
        Check(Of(Record(r => r.Descendants.Add(new ProcessId { Pid = 4300, StartTicks = 5 }))) == Liveness.Alive, "a recorded descendant still alive keeps the slot");

        // Procfs visibility: absence is genuine only where /proc can show the recorded processes.
        view.Processes.Clear();
        Check(Of(Record()) == Liveness.Gone, "finalized record, unrestricted /proc, everything absent: gone");
        view.VisibilityAnswer = ProcRead<ProcVisibility>.Present(new ProcVisibility(true, 1000, "rw,hidepid=invisible"));
        Check(Of(Record()) == Liveness.Unverifiable, "any hidepid mode is unsupported: even a same-UID process can be hidden (ptrace/dumpability/LSM), so absence is not trusted");
        view.VisibilityAnswer = ProcRead<ProcVisibility>.Present(new ProcVisibility(true, 1000, "rw,hidepid=ptraceable"));
        Check(Of(Record()) == Liveness.Unverifiable, "hidepid=ptraceable (4): absence is not trusted either");
        view.VisibilityAnswer = ProcRead<ProcVisibility>.Present(new ProcVisibility(true, 1001, "rw,hidepid=2"));
        Check(Of(Record()) == Liveness.Unverifiable, "hidepid and a different user (e.g. PUID changed): absence cannot be established");
        view.VisibilityAnswer = ProcRead<ProcVisibility>.Unverifiable("no proc mount");
        Check(Of(Record()) == Liveness.Unverifiable, "unknown procfs visibility: fail closed");
        view.VisibilityAnswer = ProcRead<ProcVisibility>.Present(new ProcVisibility(true, 1001, "rw,hidepid=2"));
        view.Processes[4242] = ProcRead<ProcStat>.Present(new ProcStat('S', 999));
        Check(Of(Record()) == Liveness.Gone, "verified PID reuse stays valid evidence under hidepid (the PID is visibly someone else)");
        view.VisibilityAnswer = ProcRead<ProcVisibility>.Present(new ProcVisibility(false, 1000, "rw"));
    }

    private static void ConcurrentReservations()
    {
        var store = new InMemorySlotStore();
        var exe = FakeValidated();
        for (var round = 0; round < 20; round++)
        {
            var winners = 0;
            Parallel.For(0, 16, i =>
            {
                var view = new ScriptedView { Self = 1000 + i };
                view.Alive(1000 + i, 77);
                if (new FingerprintSlot(store, view).TryBegin(exe).MayLaunch) Interlocked.Increment(ref winners);
            });
            Check(winners == 1, $"round {round}: exactly one of 16 concurrent instances reserves (got {winners})");
            var record = FingerprintSlot.Deserialize(store.Read().Text!)!;
            Check(record.State == "Launching" && record.Owner!.Valid, "the reservation carries its owner's full identity");
            store.TryDelete(store.Read().Version!);
        }
    }

    private static ValidatedExecutable FakeValidated()
    {
        if (!OperatingSystem.IsLinux())
        {
            // Pure path for non-Linux developer machines: construct via the internal constructor (test-only).
            return new ValidatedExecutable("/opt/lidarr/fpcalc", Sha, new FpcalcPin("test", false));
        }

        using var box = new Sandbox();
        box.Fake(GoodJson);
        return box.Validated();
    }

    private static void OverlappingInstances()
    {
        var store = new InMemorySlotStore();
        var exe = FakeValidated();
        var a = new ScriptedView { Self = 500 };
        a.Alive(500, 11);
        var b = new ScriptedView { Self = 600 };
        b.Alive(600, 22);
        b.Alive(500, 11);   // instance B sees instance A alive
        var first = new FingerprintSlot(store, a).TryBegin(exe);
        Check(first.MayLaunch, "instance A reserves");
        var second = new FingerprintSlot(store, b).TryBegin(exe);
        Check(!second.MayLaunch && second.Reason.Contains("launch is in progress", StringComparison.Ordinal), "instance B cannot take a reservation while A's launch is in progress: " + second.Reason);
        b.Processes.Remove(500);   // A disappears before publishing fpcalc (crash, or a restart beside a stuck old process)
        var third = new FingerprintSlot(store, b).TryBegin(exe);
        Check(!third.MayLaunch && third.Reason.Contains("interrupted before fpcalc was identified", StringComparison.Ordinal),
            "an interrupted launch is never cleared just because no fpcalc is visible: " + third.Reason);
        Check(FingerprintSlot.Deserialize(store.Read().Text!)!.Owner!.Pid == 500, "A's reservation is still in place");
        var rebooted = new ScriptedView { Self = 700, BootAnswer = ProcRead<string>.Present("00000000-0000-4000-8000-000000000000") };
        rebooted.Alive(700, 1);
        Check(new FingerprintSlot(store, rebooted).TryBegin(exe).MayLaunch, "only a verified reboot clears it automatically");
    }

    private static void PublicationFailures()
    {
        if (!Linux("publication failures")) return;
        using var box = new Sandbox();
        box.Fake("exec /bin/sleep 299.4711");

        // Before publication: the store cannot record fpcalc's identity.
        var flaky = new FlakyStore { FailReplace = true };
        var runner = box.Runner(box.Slot(store: flaky));
        var result = runner.Fingerprint(box.Validated(), box.Staged(), 120);
        Check(result.Status == FpcalcStatus.Unresolved && result.Detail.Contains("could not be persisted", StringComparison.Ordinal), $"publish failure: unresolved ({result.Status}: {result.Detail})");
        Check(WaitNoProcessWith("299.4711"), "the started process was still killed");
        var kept = FingerprintSlot.Deserialize(flaky.Read().Text!)!;
        Check(kept.State == "Launching" && kept.Fpcalc == null, "the reservation stays as an unpublished launch");
        Check(ProcessIdentity.Assess(kept, LinuxProcView.Instance).Liveness != Liveness.Gone && !box.Runner(box.Slot(store: flaky)).Version(box.Validated()).Status.Equals(FpcalcStatus.Completed),
            "and it never clears automatically, even though the process is gone");

        // fpcalc's identity cannot be captured (permission-like failure on its /proc entry).
        var store2 = new InMemorySlotStore();
        var self = LinuxProcView.Instance.SelfPid().Value;
        var view = new StuckView { StatFails = p => p != self };
        var blind = box.Runner(box.Slot(view, store2), view: view);
        var unidentified = blind.Fingerprint(box.Validated(), box.Staged(), 120);
        Check(unidentified.Status == FpcalcStatus.Unresolved && unidentified.Detail.Contains("could not be identified", StringComparison.Ordinal),
            $"identity capture failure: unresolved ({unidentified.Status}: {unidentified.Detail})");
        Check(WaitNoProcessWith("299.4711"), "the unidentified process was still killed");
        Check(store2.Read().Status == StoreReadStatus.Present, "the reservation is preserved");

        // After everything ended: the release itself fails. The slot stays reserved and nothing else starts.
        box.Fake(GoodJson);
        var flaky3 = new FlakyStore { FailDelete = true };
        var slot3 = box.Slot(store: flaky3);
        var runner3 = box.Runner(slot3);
        var done = runner3.Fingerprint(box.Validated(), box.Staged(), 120);
        Check(done.Status == FpcalcStatus.Completed && done.Detail.Length > 0 && flaky3.Read().Status == StoreReadStatus.Present, "completed, but the record could not be removed");
        flaky3.FailDelete = false;
        Check(runner3.Fingerprint(box.Validated(), box.Staged(), 120).Status == FpcalcStatus.SlotBusy, "a record this live Lidarr owns is not cleared behind its back");

        // exec failure (bad interpreter) is a clean LaunchFailed: nothing ran, reservation released.
        box.Fake(GoodJson, "#!/nonexistent/interpreter");
        var failed = box.Runner().Fingerprint(box.Validated(), box.Staged(), 120);
        Check(failed.Status == FpcalcStatus.LaunchFailed && box.SlotText == null, $"exec failure releases the reservation ({failed.Status}: {failed.Detail})");
    }

    private static int ReadPidEventually(string path)
    {
        var clock = Stopwatch.StartNew();
        while (!File.Exists(path) || File.ReadAllText(path).Trim().Length == 0)
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(3)) throw new InvalidOperationException("pid file never appeared: " + path);
            Thread.Sleep(20);
        }

        return ReadPid(path);
    }

    /// <summary>No live (non-zombie) process whose command line contains the marker (a unique sleep length) remains.</summary>
    private static bool WaitNoProcessWith(string marker)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(3))
        {
            var found = false;
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
                try
                {
                    if (File.ReadAllText(Path.Combine(dir, "cmdline")).Contains(marker, StringComparison.Ordinal) &&
                        LinuxProcView.Instance.Stat(pid) is { Presence: ProcPresence.Present } stat && stat.Value.State != 'Z')
                        found = true;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            if (!found) return true;
            Thread.Sleep(20);
        }

        return false;
    }

    private static bool WaitGone(int pid)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(3))
        {
            if (Terminated(pid)) return true;
            Thread.Sleep(20);
        }

        return false;
    }

    /// <summary>
    /// Exited: absent, or a zombie/dead task (the same rule as ProcessIdentity.Probe). Containers without a reaping init
    /// leave killed orphans as zombies; a zombie has exited and its files are closed. A live process (any other state) is NOT.
    /// </summary>
    private static bool Terminated(int pid)
    {
        var stat = LinuxProcView.Instance.Stat(pid);
        return stat.Presence == ProcPresence.Absent || (stat.Presence == ProcPresence.Present && stat.Value.State is 'Z' or 'X');
    }

    private static void ArgumentsEnvironmentPriority()
    {
        if (!Linux("arguments")) return;
        using var box = new Sandbox();
        box.Fake("for a in \"$@\"; do printf '%s\\n' \"$a\"; done > \"$PWD/args.txt\"\n/usr/bin/env > \"$PWD/env.txt\"\n/bin/sleep 0.3\n/bin/cat /proc/$$/stat > \"$PWD/stat.txt\"\n/bin/readlink /proc/$$/cwd > \"$PWD/cwd.txt\"\n" + GoodJson);
        Environment.SetEnvironmentVariable("CRESCENDARR_SPEC_MARKER", "lidarr-secret");
        try
        {
            var staged = box.Staged("flac");
            var result = box.Runner().Fingerprint(box.Validated(), staged, 120);
            Check(result.Status == FpcalcStatus.Completed, $"completed ({result.Status}: {result.Detail})");
            var args = File.ReadAllLines(Path.Combine(box.Staging, "args.txt"));
            Check(args.SequenceEqual(new[] { "-raw", "-json", "-algorithm", "2", "-length", "120", "-ignore-errors", staged }), "arguments arrive verbatim: " + string.Join(" | ", args));
            var env = File.ReadAllLines(Path.Combine(box.Staging, "env.txt")).Where(l => !l.StartsWith("PWD=", StringComparison.Ordinal)).ToList();
            Check(env.SequenceEqual(new[] { "LC_ALL=C" }), "the child sees only LC_ALL=C: " + string.Join(", ", env));
            Check(Environment.GetEnvironmentVariable("CRESCENDARR_SPEC_MARKER") == "lidarr-secret" && Environment.GetEnvironmentVariable("PATH") != null, "Lidarr's own environment is untouched");
            var stat = File.ReadAllText(Path.Combine(box.Staging, "stat.txt"));
            var nice = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries)[16];
            Check(nice == "10", "the child runs at below-normal priority (nice 10), got " + nice);
            Check(File.ReadAllText(Path.Combine(box.Staging, "cwd.txt")).Trim() == "/", "the child starts in \"/\", never the staging folder (vfork + chdir hazard)");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CRESCENDARR_SPEC_MARKER", null);
        }
    }

    private static void OutcomesAndParsing()
    {
        FpcalcResult P(string json) => FpcalcRunner.Parse(new FpcalcResult(FpcalcStatus.Completed, json));
        var good = P("{\"duration\":12.5,\"fingerprint\":[1,2,4294967295,-1]}");
        Check(good.Status == FpcalcStatus.Completed && good.Fingerprint!.SequenceEqual(new uint[] { 1, 2, uint.MaxValue, uint.MaxValue }) && good.ReportedDuration == 12.5, "valid JSON parses");
        foreach (var (json, why) in new[]
                 {
                     ("not json", "plain text"), ("{\"duration\":1}", "no fingerprint"), ("{\"duration\":1,\"fingerprint\":[\"x\"]}", "non-numeric item"),
                     ("{\"duration\":1,\"fingerprint\":[99999999999]}", "out-of-range item"), ("[[[[[[1]]]]]]", "deep nesting"),
                     ("{\"duration\":1,\"fingerprint\":[]}", "EMPTY fingerprint"), ("{\"duration\":0,\"fingerprint\":[1]}", "zero duration"),
                     ("{\"duration\":-3,\"fingerprint\":[1]}", "negative duration"), ("{\"duration\":1e300,\"fingerprint\":[1]}", "absurd duration"),
                     ("{\"duration\":\"12\",\"fingerprint\":[1]}", "string duration"),
                 })
            Check(P(json).Status == FpcalcStatus.MalformedOutput, $"{why} is malformed");

        if (!Linux("exit outcomes")) return;
        using var box = new Sandbox();
        FpcalcResult Run(string body)
        {
            box.Fake(body);
            return box.Runner().Fingerprint(box.Validated(), box.Staged(), 120);
        }

        var failed = Run("echo 'ERROR: could not open' >&2; exit 3");
        Check(failed.Status == FpcalcStatus.NonZeroExit && failed.ExitCode == 3 && failed.Detail.Contains("could not open", StringComparison.Ordinal), "non-zero exit keeps a stderr tail");
        var crashed = Run("kill -SEGV $$");
        Check(crashed.Status == FpcalcStatus.Crashed && crashed.Detail.Contains("signal 11", StringComparison.Ordinal), $"a crash is reported as a signal ({crashed.Status}: {crashed.Detail})");
        box.Fake("echo 'fpcalc version 1.5.1 (FFmpeg Lavc58.134.100)'");
        Check(box.Runner().Version(box.Validated()).Version!.StartsWith("fpcalc version 1.5.1", StringComparison.Ordinal), "version check");
        box.Fake("echo 'fpcalc version 1.4.0'");
        Check(box.Runner().Version(box.Validated()).Status == FpcalcStatus.MalformedOutput, "an unexpected version is refused");
        Check(box.SlotText == null, "every completed or failed run frees the slot");
    }

    private static void OutputFloods()
    {
        if (!Linux("floods")) return;
        using var box = new Sandbox();
        foreach (var (body, stream) in new[] { ("exec /bin/cat /dev/zero", "stdout"), ("exec /bin/cat /dev/zero >&2", "stderr") })
        {
            box.Fake(body);
            var clock = Stopwatch.StartNew();
            var result = box.Runner().Fingerprint(box.Validated(), box.Staged(), 120);
            Check(result.Status == FpcalcStatus.OutputTooLarge && result.Detail.Contains(stream, StringComparison.Ordinal), $"{stream} flood capped ({result.Status}: {result.Detail})");
            Check(clock.Elapsed < TimeSpan.FromSeconds(2), $"{stream} flood killed promptly, not at the timeout ({clock.ElapsedMilliseconds} ms)");
        }

        Check(box.SlotText == null, "slot free after floods");
    }

    private static void Timeouts()
    {
        if (!Linux("timeouts")) return;
        using var box = new Sandbox();
        foreach (var body in new[] { "exec /bin/sleep 300", "trap '' TERM\n/bin/sleep 300 &\necho $! > \"$PWD/child.pid\"\nwait" })
        {
            box.Fake(body);
            var clock = Stopwatch.StartNew();
            var result = box.Runner().Fingerprint(box.Validated(), box.Staged(), 120);
            Check(result.Status is FpcalcStatus.TimedOut or FpcalcStatus.UnexpectedDescendant, $"timed out ({result.Status}: {result.Detail})");
            Check(clock.Elapsed < Fast.Timeout + Fast.CleanupAllowance + TimeSpan.FromSeconds(1), $"bounded by timeout + cleanup ({clock.ElapsedMilliseconds} ms)");
        }

        Check(WaitGone(ReadPid(Path.Combine(box.Staging, "child.pid"))), "the SIGTERM-ignoring script's child was killed with the tree");
        Check(box.SlotText == null, "slot free after timeouts");
    }

    private static void StubbornChildren()
    {
        if (!Linux("stubborn children")) return;
        using var box = new Sandbox();
        box.Fake("/bin/sleep 300 &\necho $! > \"$PWD/child.pid\"\n/bin/sleep 0.5\n" + GoodJson);
        var result = box.Runner().Fingerprint(box.Validated(), box.Staged(), 120);
        Check(result.Status == FpcalcStatus.UnexpectedDescendant && result.Detail.Contains("confirmed gone", StringComparison.Ordinal),
            $"a child that outlives fpcalc is reported, never Completed ({result.Status}: {result.Detail})");
        Check(Terminated(ReadPid(Path.Combine(box.Staging, "child.pid"))) && box.SlotText == null,
            "it was killed, termination confirmed, slot free");

        // A grandchild that appears only AFTER the first discovery pass.
        box.Fake("( /bin/sleep 0.4; /bin/sleep 300 & echo $! > \"$PWD/grandchild.pid\"; wait ) &\n/bin/sleep 1\n" + GoodJson);
        var late = box.Runner().Fingerprint(box.Validated(), box.Staged(), 120);
        Check(late.Status == FpcalcStatus.UnexpectedDescendant, $"late grandchild reported ({late.Status}: {late.Detail})");
        Check(Terminated(ReadPid(Path.Combine(box.Staging, "grandchild.pid"))), "the late grandchild was killed too");

        // Escaped: a subshell double-forks a sleep that holds stdout and exits at once. Caught and killed, or fail closed.
        box.Fake("( /bin/sleep 300 & echo $! > \"$PWD/escaped.pid\" ) &\nexit 0");
        var runner = box.Runner();
        var clock = Stopwatch.StartNew();
        var escaped = runner.Fingerprint(box.Validated(), box.Staged(), 120);
        var escapedPid = ReadPidEventually(Path.Combine(box.Staging, "escaped.pid"));
        try
        {
            Check(escaped.Status is FpcalcStatus.UnexpectedDescendant or FpcalcStatus.OutputHeldOpen, $"escaped descendant: never Completed ({escaped.Status}: {escaped.Detail})");
            Check(clock.Elapsed < Fast.Timeout + Fast.CleanupAllowance + TimeSpan.FromSeconds(2), $"bounded ({clock.ElapsedMilliseconds} ms)");
            if (escaped.Status == FpcalcStatus.OutputHeldOpen)
            {
                Check(box.SlotText!.Contains("\"UnknownDescendant\": true", StringComparison.Ordinal), "held open by an unknown process: recorded");
                Check(runner.Fingerprint(box.Validated(), box.Staged(), 120).Status == FpcalcStatus.SlotBusy && runner.Launches == 1, "no later fpcalc starts (fail closed)");
            }
        }
        finally
        {
            KillQuietly(escapedPid);
        }

        Check(FpcalcRunner.ActiveDrains == 0, $"no output-drain task is left behind ({FpcalcRunner.ActiveDrains})");
    }

    private static void DescendantSurvivesKill()
    {
        if (!Linux("surviving descendant")) return;
        using var box = new Sandbox();
        box.Fake("( exec >/dev/null 2>&1 </dev/null; exec /bin/sleep 300 ) &\necho $! > \"$PWD/child.pid\"\n/bin/sleep 0.4\n" + GoodJson);
        var view = new StuckView();
        var slot = box.Slot(view);
        var runner = box.Runner(slot, view: view);
        var childPidPath = Path.Combine(box.Staging, "child.pid");
        // Mark the child as surviving SIGKILL once it exists (its output is already closed, so draining completes).
        var marker = Task.Run(() => view.Stuck.Add(ReadPidEventually(childPidPath)));
        var clock = Stopwatch.StartNew();
        var result = runner.Fingerprint(box.Validated(), box.Staged(), 120);
        marker.Wait();
        var child = ReadPid(childPidPath);
        Check(result.Status == FpcalcStatus.Unresolved && result.Detail.Contains("not confirmed terminated", StringComparison.Ordinal),
            $"a kill request is not termination ({result.Status}: {result.Detail})");
        Check(clock.Elapsed < Fast.Timeout + Fast.CleanupAllowance + TimeSpan.FromSeconds(1), $"bounded by the shared deadline ({clock.ElapsedMilliseconds} ms)");
        var record = FingerprintSlot.Deserialize(box.SlotText!)!;
        Check(record.State == "Unresolved" && record.Descendants.Any(d => d.Pid == child), "the surviving descendant's identity is persisted");
        Check(runner.Fingerprint(box.Validated(), box.Staged(), 120).Status == FpcalcStatus.SlotBusy && runner.Launches == 1, "the slot stays blocked");
        view.Stuck.Clear();
        box.Fake(GoodJson);
        Check(box.Runner(box.Slot(view), view: view).Fingerprint(box.Validated(), box.Staged(), 120).Status == FpcalcStatus.Completed, "once confirmed gone, the slot clears");
    }

    private static void DescendantInspectionFailure()
    {
        if (!Linux("inspection failure")) return;
        using var box = new Sandbox();
        box.Fake("echo $$ > \"$PWD/fpcalc.pid\"\n/bin/sleep 0.3\n" + GoodJson);
        var view = new StuckView();
        var slot = box.Slot(view);
        var runner = box.Runner(slot, view: view);
        var pidPath = Path.Combine(box.Staging, "fpcalc.pid");
        var marker = Task.Run(() => view.ChildrenFail.Add(ReadPidEventually(pidPath)));
        var result = runner.Fingerprint(box.Validated(), box.Staged(), 120);
        marker.Wait();
        Check(result.Status == FpcalcStatus.Unresolved && result.Detail.Contains("descendant discovery failed", StringComparison.Ordinal),
            $"unreadable children: never Completed ({result.Status}: {result.Detail})");
        Check(FingerprintSlot.Deserialize(box.SlotText!)!.UnknownDescendant, "recorded as an unknown descendant (fail closed)");
        Check(runner.Fingerprint(box.Validated(), box.Staged(), 120).Status == FpcalcStatus.SlotBusy, "no later launch");
    }

    private static void SharedDeadline()
    {
        if (!Linux("shared deadline")) return;
        using var box = new Sandbox();
        box.Fake("for i in 1 2 3 4 5 6; do ( exec >/dev/null 2>&1 </dev/null; exec /bin/sleep 300 ) & echo $! >> \"$PWD/children.pid\"; done\n/bin/sleep 0.4\n" + GoodJson);
        var view = new StuckView();
        var runner = box.Runner(box.Slot(view), view: view);
        var path = Path.Combine(box.Staging, "children.pid");
        var marker = Task.Run(() =>
        {
            var clock0 = Stopwatch.StartNew();
            while (clock0.Elapsed < TimeSpan.FromSeconds(3))
            {
                if (File.Exists(path)) foreach (var line in File.ReadAllLines(path)) if (int.TryParse(line, out var p)) view.Stuck.Add(p);
                if (view.Stuck.Count >= 6) return;
                Thread.Sleep(20);
            }
        });
        var clock = Stopwatch.StartNew();
        var result = runner.Fingerprint(box.Validated(), box.Staged(), 120);
        marker.Wait();
        Check(result.Status == FpcalcStatus.Unresolved, $"six surviving descendants: unresolved ({result.Status}: {result.Detail})");
        Check(clock.Elapsed < Fast.Timeout + Fast.CleanupAllowance + TimeSpan.FromSeconds(1),
            $"one shared cleanup deadline, not a grace period per descendant ({clock.ElapsedMilliseconds} ms for 6)");
        Check(FpcalcRunner.ActiveDrains == 0, "no drain tasks accumulate");
    }

    private static void FastExit()
    {
        if (!Linux("fast exit")) return;
        using var box = new Sandbox();
        box.Fake("echo 'fpcalc version 1.5.1'");
        var runner = box.Runner();
        for (var i = 0; i < 200; i++)
        {
            var result = runner.Version(box.Validated());
            Check(result.Status == FpcalcStatus.Completed && box.SlotText == null, $"run {i}: an instantly exiting process completes and frees the slot ({result.Status}: {result.Detail})");
        }

        Check(runner.Launches == 200 && FpcalcRunner.ActiveDrains == 0, "two hundred launches, nothing left behind");
    }

    private static void InterruptedLifecycle()
    {
        if (!Linux("interrupted lifecycle")) return;
        using var box = new Sandbox();
        box.Fake("( exec >/dev/null 2>&1 </dev/null; exec /bin/sleep 300 ) &\necho $! > \"$PWD/child.pid\"\n/bin/sleep 0.4\n" + GoodJson);
        var view = new StuckView();
        var flaky = new FlakyStore { ReplacesBeforeFailing = 1 };   // publication succeeds; the final unresolved write fails
        var runner = box.Runner(box.Slot(view, flaky), view: view);
        var childPath = Path.Combine(box.Staging, "child.pid");
        var marker = Task.Run(() => view.Stuck.Add(ReadPidEventually(childPath)));
        var result = runner.Fingerprint(box.Validated(), box.Staged(), 120);
        marker.Wait();
        var child = ReadPid(childPath);
        try
        {
            Check(result.Status == FpcalcStatus.Unresolved, $"a surviving descendant: unresolved ({result.Status}: {result.Detail})");
            var persisted = FingerprintSlot.Deserialize(flaky.Read().Text!)!;
            Check(persisted.State == "Running" && persisted.Descendants.Count == 0, "the failed write left a Running record WITHOUT the descendant");
            var self = LinuxProcView.Instance.SelfPid().Value;
            view.Hidden.Add(self);   // the owning Lidarr terminates (simulated): fpcalc is gone too
            var (liveness, why) = ProcessIdentity.Assess(persisted, view);
            Check(liveness == Liveness.Unverifiable && why.Contains("interrupted run", StringComparison.Ordinal), "owner and fpcalc gone, descendant unrecorded: never cleared: " + why);

            // A crash right after publication persists exactly the publication snapshot.
            var crashed = FingerprintSlot.Deserialize(flaky.Snapshots.Single())!;
            Check(crashed.State == "Running" && crashed.Fpcalc != null && ProcessIdentity.Assess(crashed, view).Liveness == Liveness.Unverifiable,
                "the state a crash after descendant discovery leaves behind is never cleared automatically");
        }
        finally
        {
            view.Stuck.Clear();
            KillQuietly(child);
        }
    }

    /// <summary>Wraps a pipe stream and fails the second read (an I/O error mid-stream).</summary>
    private sealed class FailingStream : Stream
    {
        private readonly Stream _inner;
        private readonly Exception _error;
        private int _reads;

        public FailingStream(Stream inner, Exception error)
        {
            _inner = inner;
            _error = error;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw _error;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++_reads > 1) throw _error;
            return await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void DrainOutcomes()
    {
        if (!Linux("drain outcomes")) return;
        using var box = new Sandbox();
        foreach (var error in new Exception[] { new IOException("simulated pipe error"), new ObjectDisposedException("pipe") })
        {
            box.Fake(GoodJson + "\n/bin/sleep 0.2");
            var store = new InMemorySlotStore();
            var runner = box.Runner(box.Slot(store: store));
            runner.OutputStreamForTests = s => new FailingStream(s, error);
            var result = runner.Fingerprint(box.Validated(), box.Staged(), 120);
            Check(result.Status == FpcalcStatus.Unresolved && result.Fingerprint == null && result.Detail.Contains("did not reach end-of-file", StringComparison.Ordinal),
                $"{error.GetType().Name} while draining: no evidence, unresolved ({result.Status}: {result.Detail})");
            var record = FingerprintSlot.Deserialize(store.Read().Text!)!;
            Check(record.State == "Unresolved" && record.UnknownDescendant, "containment unproven: the reservation is preserved, fail closed");
            Check(runner.Fingerprint(box.Validated(), box.Staged(), 120).Status == FpcalcStatus.SlotBusy, "and no later launch");
        }

        box.Fake(GoodJson);
        var clean = box.Runner().Fingerprint(box.Validated(), box.Staged(), 120);
        Check(clean.Status == FpcalcStatus.Completed && box.SlotText == null, "genuine EOF on both pipes completes and frees the slot");
        Check(FpcalcRunner.ActiveDrains == 0, "no drain task left behind");
    }

    private static void ProcfsVisibility()
    {
        if (!Linux("procfs visibility")) return;
        var visibility = LinuxProcView.Instance.Visibility();
        Check(visibility.Presence == ProcPresence.Present && visibility.Value.Uid >= 0, "procfs mount options and own UID are readable: " + visibility.Why);
        Console.WriteLine($"  (this host: /proc options '{visibility.Value.Options}', restricted={visibility.Value.Restricted}, uid={visibility.Value.Uid})");
        using var box = new Sandbox();
        box.Fake(GoodJson);
        var reservation = box.Slot().TryBegin(box.Validated());
        Check(reservation.MayLaunch && FingerprintSlot.Deserialize(box.SlotText!)!.Uid == visibility.Value.Uid, "the reservation records the owner's UID");
    }

    private static void StagedInputs()
    {
        if (!Linux("staged inputs")) return;
        using var box = new Sandbox();
        box.Fake(GoodJson);
        var runner = box.Runner();
        var exe = box.Validated();
        var outside = Path.Combine(box.Root, Guid.NewGuid().ToString("N") + ".wav");
        File.WriteAllBytes(outside, new byte[8]);
        var nested = Path.Combine(box.Staging, "sub");
        Directory.CreateDirectory(nested);
        var inSub = Path.Combine(nested, Guid.NewGuid().ToString("N") + ".wav");
        File.WriteAllBytes(inSub, new byte[8]);
        var badName = Path.Combine(box.Staging, "-rf.wav");
        File.WriteAllBytes(badName, new byte[8]);
        var link = Path.Combine(box.Staging, Guid.NewGuid().ToString("N") + ".wav");
        File.CreateSymbolicLink(link, outside);
        var empty = box.Staged(bytes: 0);
        var missing = Path.Combine(box.Staging, Guid.NewGuid().ToString("N") + ".wav");
        foreach (var (path, why) in new[] { (outside, "outside the staging folder"), (inSub, "in a subfolder"), (badName, "a name the stager never makes"),
                     (link, "a symlink"), (empty, "empty"), (missing, "missing"), (box.Staging + "/../staging/" + Path.GetFileName(empty), "a relative escape") })
            Check(runner.Fingerprint(exe, path, 120).Status == FpcalcStatus.Refused, $"{why}: refused");
        Check(runner.Fingerprint(exe, box.Staged(), -1).Status == FpcalcStatus.Refused, "a negative length is refused");
        Check(runner.Launches == 0 && box.SlotText == null, "no input problem ever starts a process or takes the slot");
    }

    private static void UnresolvedBlocks()
    {
        if (!Linux("unresolved")) return;
        using var box = new Sandbox();
        box.Fake("echo $$ > \"$PWD/fpcalc.pid\"\nexec /bin/sleep 300");
        var view = new StuckView();
        var runner = box.Runner(box.Slot(view), view: view);
        runner.ExitConfirmationForTests = (_, _) => false;   // SIGKILL was sent, but the process "does not exit" (simulated D state)
        var marker = Task.Run(() => view.Stuck.Add(ReadPidEventually(Path.Combine(box.Staging, "fpcalc.pid"))));
        var first = runner.Fingerprint(box.Validated(), box.Staged(), 120);
        marker.Wait();
        var pid = ReadPid(Path.Combine(box.Staging, "fpcalc.pid"));
        Check(first.Status == FpcalcStatus.Unresolved && first.Detail.Contains("did not exit after SIGKILL", StringComparison.Ordinal), $"unresolved ({first.Status}: {first.Detail})");
        var record = FingerprintSlot.Deserialize(box.SlotText!)!;
        Check(record.State == "Unresolved" && record.Fpcalc!.Pid == pid, "persisted with fpcalc's identity");

        runner.ExitConfirmationForTests = null;
        for (var i = 0; i < 3; i++)
        {
            var again = runner.Fingerprint(box.Validated(), box.Staged(), 120);
            Check(again.Status == FpcalcStatus.SlotBusy && again.Detail.Contains("state D", StringComparison.Ordinal), $"no replacement while unresolved ({again.Status}: {again.Detail})");
        }

        var restarted = box.Runner(box.Slot(view), view: view);
        Check(restarted.Fingerprint(box.Validated(), box.Staged(), 120).Status == FpcalcStatus.SlotBusy && restarted.Launches == 0, "a new runner (restart) is blocked too");
        Check(runner.Launches == 1, "exactly one process was ever started");
        view.Stuck.Remove(pid);
        box.Fake(GoodJson);
        var freed = box.Runner(box.Slot(view), view: view).Fingerprint(box.Validated(), box.Staged(), 120);
        Check(freed.Status == FpcalcStatus.Completed && box.SlotText == null, $"once proven gone, the slot clears ({freed.Status}: {freed.Detail})");
    }

    private static void RestartRecovery()
    {
        if (!Linux("restart recovery")) return;
        using var box = new Sandbox();
        box.Fake("echo 'fpcalc version 1.5.1'");
        using var oldLidarr = Process.Start(new ProcessStartInfo("/bin/sleep", "60") { UseShellExecute = false })!;
        using var oldFpcalc = Process.Start(new ProcessStartInfo("/bin/sleep", "60") { UseShellExecute = false })!;
        var view = LinuxProcView.Instance;
        ProcessId Id(Process p) => new() { Pid = p.Id, StartTicks = view.Stat(p.Id).Value.StartTicks };
        var record = new SlotRecord
        {
            State = "Unresolved", BootId = view.BootId().Value, PidNamespace = view.PidNamespace().Value, Uid = view.Visibility().Value.Uid, Owner = Id(oldLidarr),
            Fpcalc = Id(oldFpcalc), ExecutablePath = box.Fpcalc, ExecutableSha256 = Sha, Reservation = "old", SinceUtc = DateTime.UtcNow,
        };
        box.Store.TryCreate(FingerprintSlot.Serialize(record));
        var afterRestart = box.Runner();
        Check(afterRestart.Version(box.Validated()).Status == FpcalcStatus.SlotBusy && afterRestart.Launches == 0, "a finalized record whose fpcalc is still alive blocks after a restart");
        oldLidarr.Kill();
        oldLidarr.WaitForExit();
        Check(box.Runner().Version(box.Validated()).Status == FpcalcStatus.SlotBusy, "the old Lidarr gone is not enough: its fpcalc is still alive");
        oldFpcalc.Kill();
        oldFpcalc.WaitForExit();
        var resumed = box.Runner().Version(box.Validated());
        Check(resumed.Status == FpcalcStatus.Completed && box.SlotText == null, $"a FINALIZED record clears once everything is confirmed gone ({resumed.Status}: {resumed.Detail})");

        // The same identities in a Running (never finalized) record: an interrupted lifecycle, never cleared automatically.
        record.State = "Running";
        box.Store.TryCreate(FingerprintSlot.Serialize(record));
        var interrupted = box.Runner().Version(box.Validated());
        Check(interrupted.Status == FpcalcStatus.SlotBusy && interrupted.Detail.Contains("interrupted run", StringComparison.Ordinal),
            $"an interrupted Running record stays even with owner and fpcalc gone ({interrupted.Status}: {interrupted.Detail})");
    }

    private static void ZombieLeader()
    {
        if (!Linux("zombie leader")) return;
        // Model: a zombie LEADER whose other threads still run is a live process.
        var fake = new ScriptedView();
        fake.Processes[4300] = ProcRead<ProcStat>.Present(new ProcStat('Z', 77, 3));
        Check(ProcessIdentity.Probe(new ProcessId { Pid = 4300, StartTicks = 77 }, fake).Item1 != Liveness.Gone, "a zombie leader with 3 threads is NOT gone");
        Check(LinuxProcView.ParseStat("1 (x) Z" + string.Concat(Enumerable.Repeat(" 0", 14)) + " 20 0 3 0 77 0").Value?.Threads == 3, "num_threads is parsed");
        // A thread group being torn down reports 0 threads while Z or X: exited, never "malformed" (a CI race, 2026-12-05).
        var reaping = LinuxProcView.ParseStat("1 (x) X" + string.Concat(Enumerable.Repeat(" 0", 14)) + " 20 0 0 0 77 0");
        Check(reaping.Presence == ProcPresence.Present && reaping.Value.Threads == 0, "0 threads while exiting is parsed");
        fake.Processes[4301] = reaping;
        Check(ProcessIdentity.Probe(new ProcessId { Pid = 4301, StartTicks = 77 }, fake).Item1 == Liveness.Gone, "and an exiting process with 0 threads is gone");
        Check(LinuxProcView.ParseStat("1 (x) S" + string.Concat(Enumerable.Repeat(" 0", 14)) + " 20 0 0 0 77 0").Presence == ProcPresence.Unverifiable, "a RUNNING process claiming 0 threads is malformed");

        // Real: python's main thread calls pthread_exit while a second thread keeps the probe file open.
        if (!File.Exists("/usr/bin/python3"))
        {
            Console.WriteLine("  (python3 unavailable: the real zombie-leader case runs on the CI host lane)");
            return;
        }

        var probe = Path.Combine(Path.GetTempPath(), "crescendarr-leader-" + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(probe, new byte[1]);
        var baseline = AudioStager.OpenHolders(probe);
        const string script = "import ctypes, sys, threading, time\nf = open(sys.argv[1], 'rb')\nthreading.Thread(target=time.sleep, args=(6,)).start()\nctypes.CDLL(None).pthread_exit(None)\n";
        using var process = Process.Start(new ProcessStartInfo("/usr/bin/python3") { ArgumentList = { "-c", script, probe }, UseShellExecute = false })!;
        try
        {
            ProcRead<ProcStat> stat = default!;
            var clock = Stopwatch.StartNew();
            do
            {
                Thread.Sleep(20);
                stat = LinuxProcView.Instance.Stat(process.Id);
            }
            while (!(stat.Presence == ProcPresence.Present && stat.Value.State == 'Z' && stat.Value.Threads >= 2) && clock.Elapsed < TimeSpan.FromSeconds(4));
            Check(stat.Presence == ProcPresence.Present && stat.Value.State == 'Z' && stat.Value.Threads >= 2,
                $"a real zombie leader with a live thread exists ({stat.Presence} {(stat.Presence == ProcPresence.Present ? stat.Value : null)})");
            var (liveness, why) = ProcessIdentity.Probe(new ProcessId { Pid = process.Id, StartTicks = stat.Value.StartTicks }, LinuxProcView.Instance);
            Check(liveness != Liveness.Gone, "the identity probe does NOT call a zombie leader with live threads gone: " + why);
            var holders = AudioStager.OpenHolders(probe);
            Check(holders != 0, "the open-file scan never reports a file held by a zombie leader's live thread as free");
            if (baseline >= 0) Check(holders >= 1, $"on a verifiable host the live thread's descriptor is found ({holders})");
            Console.WriteLine("ZOMBIE_LEADER_REAL_OK");
        }
        finally
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
            process.WaitForExit(5000);
            File.Delete(probe);
        }
    }

    private static void Zombies()
    {
        if (!Linux("zombies")) return;
        // Baseline BEFORE the zombie exists: a host may already be unverifiable for another reason (systemd's sd-pam).
        var baselineProbe = Path.Combine(Path.GetTempPath(), "crescendarr-zombie-base-" + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(baselineProbe, new byte[1]);
        var baseline = AudioStager.OpenHolders(baselineProbe);
        File.Delete(baselineProbe);
        // The exec'd 'sleep 5' never waits for its finished child 'sleep 0', which therefore stays a zombie for 5 s.
        using var parent = Process.Start(new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", "/bin/sleep 0 & exec /bin/sleep 5" }, UseShellExecute = false })!;
        int zombie = -1;
        var clock = Stopwatch.StartNew();
        while (zombie < 0 && clock.Elapsed < TimeSpan.FromSeconds(4))
        {
            var children = LinuxProcView.Instance.Children(parent.Id);
            if (children.Presence == ProcPresence.Present)
                foreach (var c in children.Value)
                    if (LinuxProcView.Instance.Stat(c) is { Presence: ProcPresence.Present } s && s.Value.State == 'Z') zombie = c;
            Thread.Sleep(20);
        }

        Check(zombie > 0, "a real zombie exists for the test");
        var ticks = LinuxProcView.Instance.Stat(zombie).Value.StartTicks;
        var (liveness, why) = ProcessIdentity.Probe(new ProcessId { Pid = zombie, StartTicks = ticks }, LinuxProcView.Instance);
        Check(liveness == Liveness.Gone && why.Contains("zombie", StringComparison.Ordinal), "a zombie with the recorded identity has exited: " + why);
        var probe = Path.Combine(Path.GetTempPath(), "crescendarr-zombie-" + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(probe, new byte[1]);
        try
        {
            if (baseline >= 0) Check(AudioStager.OpenHolders(probe) >= 0, "a zombie's unreadable descriptor table does not make the open-file scan unverifiable");
            else Console.WriteLine("  (this host's scan is already unverifiable without the zombie; the zombie part of the scan check runs in the containerized lane)");
        }
        finally
        {
            File.Delete(probe);
            parent.Kill();
        }
    }

    private static void RealFpcalc()
    {
        var dir = Environment.GetEnvironmentVariable("CRESCENDARR_REAL_FPCALC_DIR");
        if (string.IsNullOrEmpty(dir) || !OperatingSystem.IsLinux())
        {
            Console.WriteLine("  (real fpcalc case runs in m31b2a-fpcalc-isolation.yml with the pinned official tarball)");
            return;
        }

        var locator = new FpcalcLocator(dir, FpcalcPins.Official);
        var located = locator.Locate();
        Check(located.Executable != null && located.Executable.Build.Contains("x64", StringComparison.Ordinal) && located.Executable.CalibratedForComparison,
            "the official x64 fpcalc validates against the production pins and is the calibrated build: " + located.Unavailable);
        using var box = new Sandbox();
        var runner = new FpcalcRunner(locator, box.Staging, box.Slot(), LinuxProcView.Instance, FpcalcLimits.Default);
        var version = runner.Version(located.Executable!);
        Check(version.Status == FpcalcStatus.Completed && version.Version!.StartsWith(FpcalcPins.ExpectedVersion, StringComparison.Ordinal), $"real version ({version.Status}: {version.Detail})");
        var wav = Path.Combine(box.Staging, Guid.NewGuid().ToString("N") + ".wav");
        File.WriteAllBytes(wav, Wave(130));
        var print = runner.Fingerprint(located.Executable!, wav, 120);
        Check(print.Status == FpcalcStatus.Completed && print.Fingerprint!.Length == 948, $"130 s of audio, 120 s window: 948 items as calibrated ({print.Status}: {print.Detail})");
        var junk = Path.Combine(box.Staging, Guid.NewGuid().ToString("N") + ".mp3");
        File.WriteAllBytes(junk, Enumerable.Range(0, 65536).Select(i => (byte)(i * 31 % 251)).ToArray());
        var bad = runner.Fingerprint(located.Executable!, junk, 120);
        Check(bad.Status != FpcalcStatus.Completed || bad.Fingerprint!.Length < 100, $"garbage never yields a full fingerprint ({bad.Status}: {bad.Detail})");
        Check(runner.Launches == 3 && box.SlotText == null, "three launches, slot free");
    }

    /// <summary>A mono 16-bit 44.1 kHz WAV of a chord with a slow melody (enough structure for Chromaprint).</summary>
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
            var v = 0.3 * Math.Sin(2 * Math.PI * note * t) + 0.2 * Math.Sin(2 * Math.PI * 330 * t) + 0.1 * Math.Sin(2 * Math.PI * 440 * t * (1 + 0.01 * Math.Sin(t)));
            w.Write((short)(v * 30000));
        }

        w.Flush();
        return memory.ToArray();
    }
}
