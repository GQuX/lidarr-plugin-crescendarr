using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using NzbDrone.Core.Plugins.Crescendarr;

// M31b-2a: process-isolation specs for the fpcalc runner. Linux only (the runner refuses other hosts). Fake "fpcalc"
// executables are tiny sh scripts whose hashes the TEST locator pins; production pins are FpcalcPins.Allowed.
// With CRESCENDARR_REAL_FPCALC_DIR set (CI, pinned official tarball), the real bundled fpcalc is also exercised.
internal static class FpcalcSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("M31b-2a pins: the production locator never accepts a missing, unpinned or non-Linux fpcalc", ProductionLocator),
        ("M31b-2a validation: symlink, writable file or folder, not executable, unknown hash and substitution are refused", Validation),
        ("M31b-2a runner: ArgumentList passed verbatim, child environment cleared, Lidarr's own environment untouched", ArgumentsAndEnvironment),
        ("M31b-2a runner: valid JSON parses; malformed JSON, non-zero exit and crashes are distinct failures", OutcomesAndParsing),
        ("M31b-2a runner: stdout and stderr floods are capped and killed promptly", OutputFloods),
        ("M31b-2a runner: timeouts kill the whole tree, also a process ignoring SIGTERM", Timeouts),
        ("M31b-2a runner: a stubborn child holding the output is killed; an escaped one fails closed", StubbornChildren),
        ("M31b-2a runner: only generated files directly inside the staging folder are accepted", StagedInputs),
        ("M31b-2a slot: an unresolved process blocks every later launch until proven gone", UnresolvedBlocks),
        ("M31b-2a slot: stale PID records (reboot, namespace, reuse, exe, launching, corrupt)", StaleRecords),
        ("M31b-2a slot: restart recovery against a real live process, then after it exits", RestartRecovery),
        ("M31b-2a real fpcalc (pinned official build): version and a 948-item fingerprint", RealFpcalc),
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

    private sealed class Sandbox : IDisposable
    {
        public Sandbox()
        {
            Root = Path.Combine(Path.GetTempPath(), "crescendarr-fpcalc-" + Guid.NewGuid().ToString("N"));
            Install = Path.Combine(Root, "lidarr");
            Staging = Path.Combine(Root, "staging");
            Directory.CreateDirectory(Install);
            Directory.CreateDirectory(Staging);
            foreach (var dir in new[] { Root, Install, Staging })
                File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        public string Root { get; }
        public string Install { get; }
        public string Staging { get; }
        public string Fpcalc => Path.Combine(Install, "fpcalc");
        public string? SlotText { get; set; }
        public Dictionary<string, string> Pins { get; } = new(StringComparer.Ordinal);

        /// <summary>Install a fake fpcalc (sh script) and pin its hash.</summary>
        public void Fake(string body)
        {
            File.WriteAllText(Fpcalc, "#!/bin/sh\n" + body + "\n");
            File.SetUnixFileMode(Fpcalc, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            Pins[Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Fpcalc))).ToLowerInvariant()] = "test fake";
        }

        public FpcalcLocator Locator() => new(Install, Pins);

        public FingerprintSlot Slot(IProcView? view = null) => new(() => SlotText, text => SlotText = text, view ?? LinuxProcView.Instance);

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

    private static readonly FpcalcLimits Fast = new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), 4096, 1024);
    private const string GoodJson = "printf '{\"duration\":12.5,\"fingerprint\":[1,2,4294967295,-1]}'";

    private static void ProductionLocator()
    {
        var located = FpcalcLocator.ForLidarrInstall().Locate();
        Check(located.Executable == null, "the spec host has no pinned fpcalc next to it, so production validation must refuse");
        Check(FpcalcPins.Allowed.Count == 3 && FpcalcPins.Allowed.Keys.All(k => k.Length == 64), "three official pins (x64, arm64, arm)");
        if (!OperatingSystem.IsLinux()) Check(located.Unavailable!.Contains("Linux", StringComparison.Ordinal), "non-Linux hosts are refused");
    }

    private static void Validation()
    {
        if (!Linux("validation")) return;
        using var box = new Sandbox();
        box.Fake(GoodJson);
        var validated = box.Validated();

        var original = File.ReadAllBytes(box.Fpcalc);
        File.WriteAllText(box.Fpcalc, "#!/bin/sh\nprintf 'substituted'\n");
        var runner = box.Runner();
        var swapped = runner.Fingerprint(validated, box.Staged(), 120);
        Check(swapped.Status == FpcalcStatus.Refused && swapped.Detail.Contains("no longer passes validation", StringComparison.Ordinal) && runner.Launches == 0,
            $"bytes substituted after validation: refused before launch ({swapped.Status}: {swapped.Detail})");
        Check(box.SlotText == null, "a refused launch leaves the slot free");
        File.WriteAllBytes(box.Fpcalc, original);
        Check(runner.Fingerprint(validated, box.Staged(), 120).Status == FpcalcStatus.Completed && runner.Launches == 1, "restored bytes run again");

        var rx = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        File.SetUnixFileMode(box.Fpcalc, rx | UnixFileMode.GroupWrite);
        Check(box.Locator().Locate().Unavailable!.Contains("group- or world-writable", StringComparison.Ordinal), "group-writable fpcalc refused");
        File.SetUnixFileMode(box.Fpcalc, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Check(box.Locator().Locate().Unavailable!.Contains("not executable", StringComparison.Ordinal), "non-executable fpcalc refused");
        File.SetUnixFileMode(box.Fpcalc, rx);
        File.SetUnixFileMode(box.Install, rx | UnixFileMode.OtherWrite);
        Check(box.Locator().Locate().Unavailable!.Contains("install folder is group- or world-writable", StringComparison.Ordinal), "world-writable install folder refused");
        File.SetUnixFileMode(box.Install, rx);

        var real = Path.Combine(box.Root, "elsewhere");
        File.Move(box.Fpcalc, real);
        File.CreateSymbolicLink(box.Fpcalc, real);
        Check(box.Locator().Locate().Unavailable!.Contains("symlink", StringComparison.Ordinal), "a symlinked fpcalc is refused even when its target is pinned");
        File.Delete(box.Fpcalc);
        File.Move(real, box.Fpcalc);

        File.AppendAllText(box.Fpcalc, "# one more byte\n");
        Check(box.Locator().Locate().Unavailable!.Contains("not a pinned official build", StringComparison.Ordinal), "an unpinned hash is never executed");
        File.Delete(box.Fpcalc);
        Check(box.Locator().Locate().Unavailable!.Contains("not found", StringComparison.Ordinal), "a missing fpcalc is unavailable");
    }

    private static void ArgumentsAndEnvironment()
    {
        if (!Linux("arguments")) return;
        using var box = new Sandbox();
        box.Fake("for a in \"$@\"; do printf '%s\\n' \"$a\"; done > \"$PWD/args.txt\"\n/usr/bin/env > \"$PWD/env.txt\"\n" + GoodJson);
        Environment.SetEnvironmentVariable("CRESCENDARR_SPEC_MARKER", "lidarr-secret");
        try
        {
            var staged = box.Staged("flac");
            var result = box.Runner().Fingerprint(box.Validated(), staged, 120);
            Check(result.Status == FpcalcStatus.Completed, $"completed ({result.Status}: {result.Detail})");
            var args = File.ReadAllLines(Path.Combine(box.Staging, "args.txt"));
            Check(args.SequenceEqual(new[] { "-raw", "-json", "-algorithm", "2", "-length", "120", "-ignore-errors", staged }), "arguments arrive verbatim, one per element: " + string.Join(" | ", args));
            var env = File.ReadAllLines(Path.Combine(box.Staging, "env.txt")).Where(l => !l.StartsWith("PWD=", StringComparison.Ordinal)).ToList();
            Check(env.SequenceEqual(new[] { "LC_ALL=C" }), "the child sees only LC_ALL=C: " + string.Join(", ", env));
            Check(Environment.GetEnvironmentVariable("CRESCENDARR_SPEC_MARKER") == "lidarr-secret" && Environment.GetEnvironmentVariable("PATH") != null,
                "Lidarr's own process environment is untouched");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CRESCENDARR_SPEC_MARKER", null);
        }
    }

    private static void OutcomesAndParsing()
    {
        if (!Linux("outcomes")) return;
        using var box = new Sandbox();
        FpcalcResult Run(string body)
        {
            box.Fake(body);
            return box.Runner().Fingerprint(box.Validated(), box.Staged(), 120);
        }

        var good = Run(GoodJson);
        Check(good.Status == FpcalcStatus.Completed && good.Fingerprint!.SequenceEqual(new uint[] { 1, 2, uint.MaxValue, uint.MaxValue }) && good.ReportedDuration == 12.5,
            "valid JSON: items (signed -1 maps to 0xFFFFFFFF) and duration");
        Check(Run("echo 'not json'").Status == FpcalcStatus.MalformedOutput, "plain text is malformed");
        Check(Run("printf '{\"duration\":1}'").Status == FpcalcStatus.MalformedOutput, "JSON without fingerprint is malformed");
        Check(Run("printf '{\"duration\":1,\"fingerprint\":[\"x\"]}'").Status == FpcalcStatus.MalformedOutput, "non-numeric items are malformed");
        Check(Run("printf '{\"duration\":1,\"fingerprint\":[99999999999]}'").Status == FpcalcStatus.MalformedOutput, "out-of-range items are malformed");
        Check(Run("printf '[[[[[[1]]]]]]'").Status == FpcalcStatus.MalformedOutput, "deeply nested JSON is malformed");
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
            Check(result.Status == FpcalcStatus.TimedOut, $"timed out ({result.Status}: {result.Detail})");
            Check(clock.Elapsed < Fast.Timeout + TimeSpan.FromSeconds(2), $"bounded by timeout + grace ({clock.ElapsedMilliseconds} ms)");
        }

        var child = int.Parse(File.ReadAllText(Path.Combine(box.Staging, "child.pid")).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Check(LinuxProcView.Instance.StartTicks(child) == null, "the SIGTERM-ignoring script's child was killed with the tree");
        Check(box.SlotText == null, "slot free after timeouts");
    }

    private static void StubbornChildren()
    {
        if (!Linux("stubborn children")) return;
        using var box = new Sandbox();
        box.Fake("/bin/sleep 300 &\necho $! > \"$PWD/child.pid\"\n/bin/sleep 0.5\n" + GoodJson);
        var clock = Stopwatch.StartNew();
        var result = box.Runner().Fingerprint(box.Validated(), box.Staged(), 120);
        var child = int.Parse(File.ReadAllText(Path.Combine(box.Staging, "child.pid")).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Check(result.Status == FpcalcStatus.UnexpectedDescendant, $"a child that outlives fpcalc is reported, never Completed ({result.Status}: {result.Detail})");
        Check(LinuxProcView.Instance.StartTicks(child) == null, "and it was killed");
        Check(clock.Elapsed < TimeSpan.FromSeconds(5) && box.SlotText == null, "bounded; slot free (the descendant is proven gone)");

        // Escaped: a subshell double-forks a sleep that holds stdout and exits at once, so the sleep may be reparented
        // before it is ever seen. Either it is caught and killed, or the runner fails closed. Never Completed, never hangs.
        box.Fake("( /bin/sleep 300 & echo $! > \"$PWD/escaped.pid\" ) &\nexit 0");
        var runner = box.Runner();
        clock.Restart();
        var escaped = runner.Fingerprint(box.Validated(), box.Staged(), 120);
        var escapedPid = int.Parse(File.ReadAllText(Path.Combine(box.Staging, "escaped.pid")).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            Check(escaped.Status is FpcalcStatus.UnexpectedDescendant or FpcalcStatus.OutputHeldOpen, $"escaped descendant: never Completed ({escaped.Status}: {escaped.Detail})");
            Check(clock.Elapsed < TimeSpan.FromSeconds(8), $"bounded ({clock.ElapsedMilliseconds} ms)");
            if (escaped.Status == FpcalcStatus.OutputHeldOpen)
            {
                Check(box.SlotText!.Contains("\"UnknownDescendant\": true", StringComparison.Ordinal), "held open by an unknown process: recorded");
                var next = runner.Fingerprint(box.Validated(), box.Staged(), 120);
                Check(next.Status == FpcalcStatus.SlotBusy && runner.Launches == 1, "and no later fpcalc starts (fail closed until reboot or manual clear)");
            }
        }
        finally
        {
            try { Process.GetProcessById(escapedPid).Kill(); }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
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
        {
            var result = runner.Fingerprint(exe, path, 120);
            Check(result.Status == FpcalcStatus.Refused, $"{why}: refused ({result.Status}: {result.Detail})");
        }

        Check(runner.Fingerprint(exe, box.Staged(), -1).Status == FpcalcStatus.Refused, "a negative length is refused");
        Check(runner.Launches == 0, "no input problem ever starts a process");
    }

    private sealed class ScriptedView : IProcView
    {
        public string Boot { get; set; } = "boot-a";
        public string Namespace { get; set; } = "pid:[4026531836]";
        public Dictionary<int, (long Ticks, string Exe, string State)> Processes { get; } = new();
        public string BootId() => Boot;
        public string PidNamespace() => Namespace;
        public long? StartTicks(int pid) => Processes.TryGetValue(pid, out var p) ? p.Ticks : null;
        public string? State(int pid) => Processes.TryGetValue(pid, out var p) ? p.State : null;
        public string? Exe(int pid) => Processes.TryGetValue(pid, out var p) ? p.Exe : null;
        public IEnumerable<int> Children(int pid) => Array.Empty<int>();
        public IEnumerable<int> AllPids() => Processes.Keys;
    }

    /// <summary>Real /proc for everything, except that chosen PIDs are reported as still alive in D state.</summary>
    private sealed class StuckView : IProcView
    {
        public HashSet<int> Stuck { get; } = new();
        public Dictionary<int, (long Ticks, string Exe)> Remembered { get; } = new();
        public string BootId() => LinuxProcView.Instance.BootId();
        public string PidNamespace() => LinuxProcView.Instance.PidNamespace();

        public long? StartTicks(int pid)
        {
            var real = LinuxProcView.Instance.StartTicks(pid);
            if (real != null && !Remembered.ContainsKey(pid) && LinuxProcView.Instance.Exe(pid) is string exe) Remembered[pid] = (real.Value, exe);
            return Stuck.Contains(pid) && Remembered.TryGetValue(pid, out var r) ? r.Ticks : real;
        }

        public string? State(int pid) => Stuck.Contains(pid) ? "D" : LinuxProcView.Instance.State(pid);

        public string? Exe(int pid)
        {
            var real = LinuxProcView.Instance.Exe(pid);
            if (real != null) return real;
            return Stuck.Contains(pid) && Remembered.TryGetValue(pid, out var r) ? r.Exe : null;
        }

        public IEnumerable<int> Children(int pid) => LinuxProcView.Instance.Children(pid);
        public IEnumerable<int> AllPids() => LinuxProcView.Instance.AllPids();
    }

    private static void UnresolvedBlocks()
    {
        if (!Linux("unresolved")) return;
        using var box = new Sandbox();
        box.Fake("echo $$ > \"$PWD/fpcalc.pid\"\nexec /bin/sleep 300");
        var view = new StuckView();
        var slot = box.Slot(view);
        var runner = box.Runner(slot, view: view);
        runner.ExitConfirmationForTests = (_, _) => false;   // SIGKILL was sent, but the process "does not exit" (simulated D state)
        var first = runner.Fingerprint(box.Validated(), box.Staged(), 120);
        var pid = int.Parse(File.ReadAllText(Path.Combine(box.Staging, "fpcalc.pid")).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        view.Stuck.Add(pid);
        Check(first.Status == FpcalcStatus.Unresolved && first.Detail.Contains("did not exit after SIGKILL", StringComparison.Ordinal), $"unresolved ({first.Status}: {first.Detail})");
        Check(box.SlotText!.Contains("\"State\": \"Unresolved\"", StringComparison.Ordinal) && box.SlotText.Contains($"\"Pid\": {pid}", StringComparison.Ordinal), "persisted with its identity");

        runner.ExitConfirmationForTests = null;
        for (var i = 0; i < 3; i++)
        {
            var again = runner.Fingerprint(box.Validated(), box.Staged(), 120);
            Check(again.Status == FpcalcStatus.SlotBusy && again.Detail.Contains("state D", StringComparison.Ordinal), $"no replacement while unresolved ({again.Status}: {again.Detail})");
        }

        var restarted = box.Runner(box.Slot(view), view: view);
        Check(restarted.Fingerprint(box.Validated(), box.Staged(), 120).Status == FpcalcStatus.SlotBusy && restarted.Launches == 0, "a new runner (restart) is blocked too");
        Check(runner.Launches == 1, "exactly one process was ever started");

        view.Stuck.Remove(pid);   // the kernel finally lets it go: /proc no longer has it
        box.Fake(GoodJson);
        var freed = box.Runner(box.Slot(view), view: view).Fingerprint(box.Validated(), box.Staged(), 120);
        Check(freed.Status == FpcalcStatus.Completed && box.SlotText == null, $"once proven gone, the slot clears and a launch works ({freed.Status}: {freed.Detail})");
    }

    private static void StaleRecords()
    {
        var view = new ScriptedView();
        view.Processes[4242] = (1000, "/opt/lidarr/fpcalc", "D");
        ProcessRecord Rec(Action<ProcessRecord>? change = null)
        {
            var r = new ProcessRecord { State = "Unresolved", Pid = 4242, StartTicks = 1000, BootId = "boot-a", PidNamespace = "pid:[4026531836]", Exe = "/opt/lidarr/fpcalc" };
            change?.Invoke(r);
            return r;
        }

        Liveness Of(ProcessRecord r) => ProcessIdentity.Assess(r, view).Liveness;
        Check(Of(Rec()) == Liveness.Alive, "same boot, namespace, PID, start time and exe: still alive");
        Check(Of(Rec(r => r.BootId = "boot-old")) == Liveness.Gone, "another boot: gone");
        Check(Of(Rec(r => r.PidNamespace = "pid:[4026532999]")) == Liveness.Unverifiable, "another PID namespace: cannot be checked, fail closed");
        Check(Of(Rec(r => r.Pid = 5555)) == Liveness.Gone, "PID absent: gone");
        Check(Of(Rec(r => r.StartTicks = 999)) == Liveness.Gone, "PID reused (other start time): gone");
        Check(Of(Rec(r => r.Exe = "/usr/bin/other")) == Liveness.Gone, "PID reused (other executable): gone");
        Check(Of(Rec(r => { r.Pid = 0; r.State = "Launching"; })) == Liveness.Unverifiable, "unrecorded launch while the executable runs: fail closed");
        view.Processes.Clear();
        Check(Of(Rec(r => { r.Pid = 0; r.State = "Launching"; })) == Liveness.Gone, "unrecorded launch, nothing runs the executable: gone");
        Check(Of(Rec(r => r.UnknownDescendant = true)) == Liveness.Unverifiable, "an unidentified descendant: only a reboot proves it gone");
        Check(Of(Rec(r => { r.UnknownDescendant = true; r.BootId = "boot-old"; })) == Liveness.Gone, "... and a reboot does");

        string? text = "{ not json";
        var corrupt = new FingerprintSlot(() => text, t => text = t, view);
        Check(!corrupt.TryBegin("/opt/lidarr/fpcalc").MayLaunch && text == "{ not json", "an unreadable slot record blocks launches and is left for the operator");
    }

    private static void RestartRecovery()
    {
        if (!Linux("restart recovery")) return;
        using var box = new Sandbox();
        box.Fake("echo 'fpcalc version 1.5.1'");
        using var survivor = Process.Start(new ProcessStartInfo("/bin/sleep", "60") { UseShellExecute = false })!;
        var view = LinuxProcView.Instance;
        var record = new ProcessRecord
        {
            State = "Running", Pid = survivor.Id, StartTicks = view.StartTicks(survivor.Id)!.Value, BootId = view.BootId(), PidNamespace = view.PidNamespace(),
            Exe = view.Exe(survivor.Id)!, SinceUtc = DateTime.UtcNow,
        };
        box.SlotText = System.Text.Json.JsonSerializer.Serialize(record);
        var afterRestart = box.Runner();
        var blocked = afterRestart.Version(box.Validated());
        Check(blocked.Status == FpcalcStatus.SlotBusy && afterRestart.Launches == 0, $"a persisted record of a live process blocks after a restart ({blocked.Status}: {blocked.Detail})");
        survivor.Kill();
        survivor.WaitForExit();
        var resumed = box.Runner().Version(box.Validated());
        Check(resumed.Status == FpcalcStatus.Completed && box.SlotText == null, $"once that process has exited, the record clears ({resumed.Status}: {resumed.Detail})");
    }

    private static void RealFpcalc()
    {
        var dir = Environment.GetEnvironmentVariable("CRESCENDARR_REAL_FPCALC_DIR");
        if (string.IsNullOrEmpty(dir) || !OperatingSystem.IsLinux())
        {
            Console.WriteLine("  (real fpcalc case runs in m31b2a-fpcalc-isolation.yml with the pinned official tarball)");
            return;
        }

        var located = new FpcalcLocator(dir, FpcalcPins.Allowed).Locate();
        Check(located.Executable != null && located.Executable.Build.Contains("x64", StringComparison.Ordinal), "the official x64 fpcalc validates against the production pins: " + located.Unavailable);
        using var box = new Sandbox();
        var runner = new FpcalcRunner(new FpcalcLocator(dir, FpcalcPins.Allowed), box.Staging, box.Slot(), LinuxProcView.Instance, FpcalcLimits.Default);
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
