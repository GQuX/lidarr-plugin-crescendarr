#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

// M31b-2a: the ONE place the audit DLL may start a process (design §2.2-§2.4, §4, §9). Every System.Diagnostics.Process
// call lives inside FpcalcRunner.Launch (and its local functions); the audit scan fails the build otherwise, and also
// fails if anything but the future manual-scan handler can reach FpcalcRunner. In this increment NOTHING calls it.
//
// What is and is not bounded here (design §9): waits, kill confirmation and output draining share ONE monotonic
// deadline (timeout + cleanup allowance). Process.Start (fork/exec), the pre-launch hash of fpcalc, /proc reads and the
// slot store are not interruptible by managed code; the integration (M31b-2b) must call the runner on a dedicated
// worker with a caller-side deadline, with fpcalc and the staging folder on local storage.
namespace NzbDrone.Core.Plugins.Crescendarr
{
    public enum FpcalcStatus
    {
        Completed,
        Refused,
        SlotBusy,
        NonZeroExit,
        Crashed,
        MalformedOutput,
        OutputTooLarge,
        TimedOut,
        UnexpectedDescendant,
        OutputHeldOpen,
        Unresolved,
        LaunchFailed,
    }

    /// <summary>How an output pipe ended. Only Eof proves no process still holds it.</summary>
    public enum DrainOutcome { Eof, Cancelled, Failed }

    public sealed record FpcalcResult(FpcalcStatus Status, string Detail, int ExitCode = -1, uint[]? Fingerprint = null, double? ReportedDuration = null,
        string? Version = null, TimeSpan Elapsed = default);

    /// <summary>
    /// Timeout: the process's own run time. CleanupAllowance: ONE shared budget for killing, confirming termination of
    /// fpcalc and every descendant, and draining output; never a fresh grace period per process.
    /// </summary>
    public sealed record FpcalcLimits(TimeSpan Timeout, TimeSpan CleanupAllowance, int MaxStdout, int MaxStderr)
    {
        /// <summary>Design §2.2/§2.3: 30 s per process, 5 s cleanup in total, 512 KiB stdout, 16 KiB stderr.</summary>
        public static readonly FpcalcLimits Default = new FpcalcLimits(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5), 512 * 1024, 16 * 1024);
    }

    public sealed class FpcalcRunner
    {
        public const long MaximumStagedSize = 256L * 1024 * 1024;
        public const int MaximumTrackedDescendants = 64;
        public const double MaximumDurationSeconds = 24 * 3600;
        private static readonly Regex StagedName = new Regex("^[0-9a-f]{32}\\.(flac|mp3|ogg|opus|wav|aiff|m4a)$", RegexOptions.CultureInvariant);
        private static int activeDrains;
        private readonly FpcalcLocator _locator;
        private readonly string _stagingRoot;
        private readonly FingerprintSlot _slot;
        private readonly IProcView _view;
        private readonly FpcalcLimits _limits;
        private int _launches;

        /// <summary>
        /// The production constructor: fpcalc reads ONLY from the stager's own validated local folder (the same
        /// fingerprint folder and slot as the stager), so no other staging root can be supplied.
        /// </summary>
        public FpcalcRunner(FpcalcLocator locator, AudioStager stager, FingerprintSlot slot, IProcView view, FpcalcLimits limits)
            : this(locator, stager.Folder, slot, view, limits)
        {
        }

        /// <summary>Tests only: an explicit staging root (still re-checked for a trusted local mount before every launch).</summary>
        internal FpcalcRunner(FpcalcLocator locator, string stagingRoot, FingerprintSlot slot, IProcView view, FpcalcLimits limits)
        {
            _locator = locator;
            _stagingRoot = Path.GetFullPath(stagingRoot).TrimEnd(Path.DirectorySeparatorChar);
            _slot = slot;
            _view = view;
            _limits = limits;
        }

        /// <summary>Processes actually started by this runner (tests assert "no launch" with it).</summary>
        public int Launches => Volatile.Read(ref _launches);

        /// <summary>Output-draining tasks still running in this process (must return to 0: nothing accumulates).</summary>
        public static int ActiveDrains => Volatile.Read(ref activeDrains);

        /// <summary>
        /// Test seam ONLY: simulates a process that does not exit after SIGKILL (a kernel D-state stall cannot be made in
        /// user space). Null in production. Returns whether the process exited within the given time.
        /// </summary>
        internal Func<Process, TimeSpan, bool>? ExitConfirmationForTests { get; set; }

#if CRESCENDARR_TEST_HOOKS
        // Experiment hooks (#87 only). They are compiled ONLY into the disposable spec program, which defines
        // CRESCENDARR_TEST_HOOKS; the plugin build never defines it, so neither member nor call exists in the plugin DLL.

        /// <summary>
        /// Experiment hook: called after every pre-launch check, immediately before the process is created, so the
        /// D-state experiment can freeze a share deterministically.
        /// </summary>
        internal Action? BeforeStartForTests { get; set; }

        /// <summary>
        /// Experiment hook: let the runner read from a staging root on a NETWORK mount (the D-state experiment deliberately
        /// puts fpcalc's input on a frozen CIFS share). Production code always refuses such a root.
        /// </summary>
        internal bool AllowNetworkStagingForExperiment { get; set; }
#endif

        /// <summary>Test seam ONLY: wraps fpcalc's output streams (to inject read failures). Null in production.</summary>
        internal Func<Stream, Stream>? OutputStreamForTests { get; set; }

        public FpcalcResult Version(ValidatedExecutable executable)
        {
            var result = Launch(executable, new[] { "-version" }, null);
            if (result.Status != FpcalcStatus.Completed) return result;
            var text = result.Detail.Trim();
            return text.StartsWith(FpcalcPins.ExpectedVersion, StringComparison.Ordinal)
                ? result with { Version = text }
                : result with { Status = FpcalcStatus.MalformedOutput, Detail = "unexpected version output: " + Truncate(text, 120) };
        }

        private static readonly string[] ForcedFormats = { "flac", "mp3", "wav", "ogg", "mov" };

        /// <summary>
        /// Fingerprint one STAGED local file (generated name, directly inside the staging root, no symlink, bounded size).
        /// <paramref name="run"/>: the manual run's reservation (Staging -> Launching -> Running -> Staging); null = a
        /// reservation of its own. <paramref name="forcedFormat"/>: the demuxer chosen from the identified container
        /// (decoder isolation mitigation 1); anything else is refused.
        /// </summary>
        public FpcalcResult Fingerprint(ValidatedExecutable executable, string stagedFile, int lengthSeconds, Reservation? run = null, string? forcedFormat = null)
        {
            var refusal = CheckStaged(stagedFile);
            if (refusal != null) return new FpcalcResult(FpcalcStatus.Refused, refusal);
            if (lengthSeconds < 0 || lengthSeconds > 3600) return new FpcalcResult(FpcalcStatus.Refused, "analysis length out of range");
            if (forcedFormat != null && !ForcedFormats.Contains(forcedFormat, StringComparer.Ordinal)) return new FpcalcResult(FpcalcStatus.Refused, "unsupported forced format");
            var args = new List<string> { "-raw", "-json", "-algorithm", "2", "-length", lengthSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), "-ignore-errors" };
            if (forcedFormat != null) args.AddRange(new[] { "-format", forcedFormat });
            args.Add(Path.GetFullPath(stagedFile));
            var result = Launch(executable, args, run);
            return result.Status == FpcalcStatus.Completed ? Parse(result) : result;
        }

        private string? CheckStaged(string stagedFile)
        {
            try
            {
                var full = Path.GetFullPath(stagedFile);
                if (!string.Equals(Path.GetDirectoryName(full), _stagingRoot, StringComparison.Ordinal)) return "the input is not directly inside the staging folder";
                if (!StagedName.IsMatch(Path.GetFileName(full))) return "the input name was not generated by the stager";
                // Before touching the folder: it must be on the fingerprint folder's own trusted local mount.
                var mount = AudioStager.MountProblem(_stagingRoot, Disk.MountIdentity);
#if CRESCENDARR_TEST_HOOKS
                if (AllowNetworkStagingForExperiment) mount = null;
#endif
                if (mount != null) return mount;
                var root = new DirectoryInfo(_stagingRoot);
                if (!root.Exists || root.LinkTarget != null) return "the staging folder is missing or a symlink";
                var file = new FileInfo(full);
                if (file.LinkTarget != null) return "the input is a symlink";
                if (!file.Exists) return "the input does not exist";
                if (file.Length <= 0 || file.Length > MaximumStagedSize) return "the input is empty or larger than 256 MiB";
                return null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return "the input could not be checked: " + error.GetType().Name;
            }
        }

        internal static FpcalcResult Parse(FpcalcResult raw)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw.Detail, new JsonDocumentOptions { MaxDepth = 4 });
                var rootElement = doc.RootElement;
                if (rootElement.ValueKind != JsonValueKind.Object ||
                    !rootElement.TryGetProperty("duration", out var duration) || duration.ValueKind != JsonValueKind.Number ||
                    !rootElement.TryGetProperty("fingerprint", out var items) || items.ValueKind != JsonValueKind.Array)
                    return raw with { Status = FpcalcStatus.MalformedOutput, Detail = "JSON without a numeric duration and a fingerprint array" };
                if (!duration.TryGetDouble(out var seconds) || !double.IsFinite(seconds) || seconds <= 0 || seconds > MaximumDurationSeconds)
                    return raw with { Status = FpcalcStatus.MalformedOutput, Detail = "duration is not a finite positive number of seconds" };
                if (items.GetArrayLength() == 0) return raw with { Status = FpcalcStatus.MalformedOutput, Detail = "empty fingerprint" };
                var values = new List<uint>(items.GetArrayLength());
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Number) return raw with { Status = FpcalcStatus.MalformedOutput, Detail = "a fingerprint item is not a number" };
                    if (item.TryGetUInt32(out var u)) values.Add(u);
                    else if (item.TryGetInt32(out var s)) values.Add(unchecked((uint)s));
                    else return raw with { Status = FpcalcStatus.MalformedOutput, Detail = "a fingerprint item is out of range" };
                }

                return raw with { Fingerprint = values.ToArray(), ReportedDuration = seconds, Detail = $"{values.Count} items" };
            }
            catch (JsonException)
            {
                return raw with { Status = FpcalcStatus.MalformedOutput, Detail = "output is not valid JSON" };
            }
        }

        private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "...";

        /// <summary>
        /// THE process site. Exact validated executable, ArgumentList only, no shell, a cleared CHILD environment (Lidarr's
        /// own environment is untouched), stdin closed, below-normal priority, bounded stdout/stderr, one monotonic deadline,
        /// SIGKILL of the whole tree, CONFIRMED termination of every tracked descendant, and a preserved reservation whenever
        /// anything after process creation is uncertain.
        /// </summary>
        private FpcalcResult Launch(ValidatedExecutable executable, IReadOnlyList<string> arguments, Reservation? run)
        {
            var clock = Stopwatch.StartNew();
            var runEnd = _limits.Timeout;
            var cleanupEnd = _limits.Timeout + _limits.CleanupAllowance;
            Reservation reservation;
            if (run != null)
            {
                // The run already holds the slot: persist Launching BEFORE any process can exist.
                if (!_slot.BeginLaunch(run)) return new FpcalcResult(FpcalcStatus.SlotBusy, "the run's reservation could not enter the launch state");
                reservation = run;
            }
            else
            {
                var decision = _slot.TryBegin(executable);
                if (!decision.MayLaunch) return new FpcalcResult(FpcalcStatus.SlotBusy, decision.Reason);
                reservation = decision.Reservation!;
            }

            // Before any process exists: failures release the reservation (nothing can survive).
            ProcessStartInfo start;
            try
            {
                var substitution = _locator.Recheck(executable);
                if (substitution != null) return NotStarted(FpcalcStatus.Refused, substitution);
                start = new ProcessStartInfo
                {
                    FileName = executable.Path,
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    // "/" (always local), never the staging folder: .NET starts processes with vfork, and the child's chdir
                    // runs BEFORE exec while the calling thread is suspended. The genuine D-state experiment showed a chdir
                    // into a frozen CIFS mount freezing the caller indefinitely. fpcalc gets the absolute input path, so any
                    // storage stall now happens only inside fpcalc's own process, after exec.
                    WorkingDirectory = "/",
                };
                foreach (var argument in arguments) start.ArgumentList.Add(argument);
                start.Environment.Clear();
                start.Environment["LC_ALL"] = "C";
            }
            catch (Exception error)
            {
                return NotStarted(FpcalcStatus.LaunchFailed, "launch preparation failed: " + error.GetType().Name);
            }

#if CRESCENDARR_TEST_HOOKS
            BeforeStartForTests?.Invoke();
#endif
            var process = new Process { StartInfo = start };
            try
            {
                if (!process.Start())
                {
                    process.Dispose();
                    return NotStarted(FpcalcStatus.LaunchFailed, "the process did not start");
                }
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                // .NET reports exec failure this way; the forked child has already exited without running anything.
                process.Dispose();
                return NotStarted(FpcalcStatus.LaunchFailed, "the process could not be started: " + error.Message);
            }
            catch (Exception error)
            {
                // A process may or may not exist, and it was never identified: keep the reservation (fail closed).
                process.Dispose();
                _slot.MarkUnresolved(reservation, "launch outcome unknown: " + error.GetType().Name, Array.Empty<ProcessId>(), unknownDescendant: false);
                return new FpcalcResult(FpcalcStatus.Unresolved, "launch outcome unknown (" + error.GetType().Name + "); the reservation is preserved");
            }

            Interlocked.Increment(ref _launches);
            var descendants = new Dictionary<int, long>();
            var discoveryFailures = new List<string>();
            using var cancelDrains = new CancellationTokenSource();
            var overflow = new ManualResetEventSlim(false);
            Task<(byte[] Data, bool Overflow, DrainOutcome Outcome, string Why)>? stdout = null;
            Task<(byte[] Data, bool Overflow, DrainOutcome Outcome, string Why)>? stderr = null;
            var pid = -1;
            try
            {
                pid = process.Id;
                var (publishStatus, publishWhy) = _slot.Publish(reservation, pid);
                // ExitedBeforeIdentified: confirmed absent already. Containment is then judged like any escaped descendant:
                // its output pipes must reach EOF within the shared deadline, or the run fails closed below.
                if (publishStatus == PublishStatus.Failed)
                {
                    // Kill what we started, but keep the reservation: the record cannot prove what happened.
                    TryKillTree();
                    _slot.MarkUnresolved(reservation, publishWhy, Array.Empty<ProcessId>(), unknownDescendant: false);
                    return Done(FpcalcStatus.Unresolved, publishWhy + "; the reservation is preserved");
                }

                try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    // Exited already, or not permitted: priority is best effort and never blocks safety handling.
                }

                try { process.StandardInput.Close(); }
                catch (Exception error) when (error is IOException or ObjectDisposedException) { }

                stdout = Drain(Wrap(process.StandardOutput.BaseStream), _limits.MaxStdout);
                stderr = Drain(Wrap(process.StandardError.BaseStream), _limits.MaxStderr);

                var timedOut = false;
                while (true)
                {
                    Track(pid, 0);
                    if (process.WaitForExit(50)) break;
                    if (overflow.IsSet) break;
                    if (clock.Elapsed >= runEnd)
                    {
                        timedOut = true;
                        break;
                    }
                }

                foreach (var known in new List<int>(descendants.Keys)) Track(known, 1);   // late grandchildren
                var killedByUs = !SafeHasExited() && TryKillTree();
                var exited = ConfirmExit();
                var (survivors, outlived) = KillAndConfirmDescendants();

                if (!exited || survivors.Count > 0 || discoveryFailures.Count > 0)
                {
                    var reason = !exited ? $"fpcalc (pid {pid}, state {StateOf(pid)}) did not exit after SIGKILL"
                        : survivors.Count > 0 ? $"{survivors.Count} descendant(s) not confirmed terminated: {string.Join(", ", survivors)}"
                        : "descendant discovery failed: " + string.Join("; ", discoveryFailures);
                    _slot.MarkUnresolved(reservation, reason, survivors, unknownDescendant: discoveryFailures.Count > 0);
                    return Done(FpcalcStatus.Unresolved, reason + "; no further fpcalc will start until everything is proven gone");
                }

                var remaining = cleanupEnd - clock.Elapsed;
                var drained = remaining > TimeSpan.Zero && Task.WaitAll(new Task[] { stdout, stderr }, remaining);
                if (!drained)
                {
                    _slot.MarkUnresolved(reservation, "an unidentified process held fpcalc's output open after it and every tracked descendant ended",
                        Array.Empty<ProcessId>(), unknownDescendant: true);
                    return Done(FpcalcStatus.OutputHeldOpen, "fpcalc's output stayed open after it exited (an escaped descendant); fail closed");
                }

                // Containment requires GENUINE end-of-file on both pipes. A failed or cancelled read proves nothing about who
                // may still hold the pipe, and never yields fingerprint evidence: the reservation is preserved.
                var (outBytes, outOver, outEnd, outWhy) = stdout.Result;
                var (errBytes, errOver, errEnd, errWhy) = stderr.Result;
                if (outEnd != DrainOutcome.Eof || errEnd != DrainOutcome.Eof)
                {
                    var why = $"output pipes did not reach end-of-file (stdout {outEnd}{outWhy}, stderr {errEnd}{errWhy})";
                    _slot.MarkUnresolved(reservation, why + ": containment unproven", Array.Empty<ProcessId>(), unknownDescendant: true);
                    return Done(FpcalcStatus.Unresolved, why + "; containment unproven, the reservation is preserved");
                }

                var exitCode = process.ExitCode;
                var released = run != null ? _slot.EndLaunch(reservation) : _slot.Release(reservation);
                var note = released ? string.Empty : " (the slot could not be released and stays reserved)";
                var errText = Encoding.UTF8.GetString(errBytes);
                if (outOver || errOver)
                    return Done(FpcalcStatus.OutputTooLarge, $"output exceeded {(outOver ? _limits.MaxStdout : _limits.MaxStderr)} bytes on {(outOver ? "stdout" : "stderr")}; killed{note}", exitCode);
                if (timedOut) return Done(FpcalcStatus.TimedOut, $"killed after {_limits.Timeout.TotalSeconds:0} s{note}", exitCode);
                if (outlived > 0) return Done(FpcalcStatus.UnexpectedDescendant, $"{outlived} descendant process(es) outlived fpcalc and were killed and confirmed gone (fpcalc never forks){note}", exitCode);
                if (killedByUs) return Done(FpcalcStatus.TimedOut, "killed" + note, exitCode);
                if (exitCode >= 128) return Done(FpcalcStatus.Crashed, $"terminated by signal {exitCode - 128}: {Truncate(errText, 200)}{note}", exitCode);
                if (exitCode != 0) return Done(FpcalcStatus.NonZeroExit, $"exit code {exitCode}: {Truncate(errText, 200)}{note}", exitCode);
                return Done(FpcalcStatus.Completed, Encoding.UTF8.GetString(outBytes), exitCode);
            }
            catch (Exception error)
            {
                // Anything unexpected after creation: kill what we can and preserve the reservation.
                TryKillTree();
                _slot.MarkUnresolved(reservation, "unexpected failure after launch: " + error.GetType().Name, Survivors(), unknownDescendant: true);
                return Done(FpcalcStatus.Unresolved, "unexpected failure after launch (" + error.GetType().Name + "); the reservation is preserved");
            }
            finally
            {
                // Never leave drains behind: cancel them (cancellation completes pending pipe reads), then release handles.
                cancelDrains.Cancel();
                try
                {
                    var pending = new List<Task>();
                    if (stdout != null) pending.Add(stdout);
                    if (stderr != null) pending.Add(stderr);
                    Task.WaitAll(pending.ToArray(), TimeSpan.FromSeconds(1));
                }
                catch (AggregateException) { }

                process.Dispose();
            }

            FpcalcResult NotStarted(FpcalcStatus status, string detail)
            {
                var released = run != null ? _slot.EndLaunch(reservation) : _slot.Release(reservation);
                return new FpcalcResult(status, released ? detail : detail + " (the reservation could not be released and stays in place)", Elapsed: clock.Elapsed);
            }

            FpcalcResult Done(FpcalcStatus status, string detail, int exitCode = -1) => new FpcalcResult(status, detail, exitCode, Elapsed: clock.Elapsed);

            bool SafeHasExited()
            {
                try { return process.HasExited; }
                catch (InvalidOperationException) { return true; }
            }

            bool TryKillTree()
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    return true;
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    return false;
                }
            }

            bool ConfirmExit()
            {
                var remaining = cleanupEnd - clock.Elapsed;
                if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
                try
                {
                    return ExitConfirmationForTests != null ? ExitConfirmationForTests(process, remaining) : process.WaitForExit((int)remaining.TotalMilliseconds);
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    return false;
                }
            }

            string StateOf(int target)
            {
                var stat = _view.Stat(target);
                return stat.Presence == ProcPresence.Present ? stat.Value.State.ToString() : stat.Presence.ToString();
            }

            void Track(int parent, int depth)
            {
                if (depth > 16) { discoveryFailures.Add("descendant tree deeper than 16 levels"); return; }
                var children = _view.Children(parent);
                if (children.Presence == ProcPresence.Absent) return;
                if (children.Presence == ProcPresence.Unverifiable)
                {
                    discoveryFailures.Add($"children of pid {parent}: {children.Why}");
                    return;
                }

                foreach (var child in children.Value)
                {
                    if (!descendants.ContainsKey(child))
                    {
                        if (descendants.Count >= MaximumTrackedDescendants) { discoveryFailures.Add("too many descendants"); return; }
                        var id = ProcessIdentity.Capture(_view, child);
                        if (id.Presence == ProcPresence.Unverifiable) { discoveryFailures.Add($"descendant {child}: {id.Why}"); continue; }
                        if (id.Presence == ProcPresence.Absent) continue;
                        descendants[child] = id.Value.StartTicks;
                    }

                    Track(child, depth + 1);
                }
            }

            List<ProcessId> Survivors()
            {
                var list = new List<ProcessId>();
                foreach (var (child, ticks) in descendants)
                {
                    var (liveness, _) = ProcessIdentity.Probe(new ProcessId { Pid = child, StartTicks = ticks }, _view);
                    if (liveness != Liveness.Gone) list.Add(new ProcessId { Pid = child, StartTicks = ticks });
                }

                return list;
            }

            // Kill each tracked descendant that is still the SAME process, then confirm termination through /proc within the
            // shared cleanup deadline. A kill request is never counted as termination.
            (List<ProcessId> Survivors, int Outlived) KillAndConfirmDescendants()
            {
                var outlived = 0;
                foreach (var (child, ticks) in descendants)
                {
                    var stat = _view.Stat(child);
                    if (stat.Presence != ProcPresence.Present || stat.Value.StartTicks != ticks) continue;
                    outlived++;
                    try
                    {
                        using var stray = Process.GetProcessById(child);
                        stray.Kill(entireProcessTree: true);
                    }
                    catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                    {
                        // Gone already, or not killable: confirmation below decides.
                    }
                }

                while (true)
                {
                    var survivors = Survivors();
                    if (survivors.Count == 0 || clock.Elapsed >= cleanupEnd) return (survivors, outlived);
                    Thread.Sleep(20);
                }
            }

            Stream Wrap(Stream stream) => OutputStreamForTests != null ? OutputStreamForTests(stream) : stream;

            async Task<(byte[] Data, bool Overflow, DrainOutcome Outcome, string Why)> Drain(Stream stream, int cap)
            {
                Interlocked.Increment(ref activeDrains);
                var kept = new MemoryStream();
                var buffer = new byte[16 * 1024];
                var over = false;
                try
                {
                    while (true)
                    {
                        var read = await stream.ReadAsync(buffer.AsMemory(), cancelDrains.Token).ConfigureAwait(false);
                        if (read == 0) return (kept.ToArray(), over, DrainOutcome.Eof, string.Empty);
                        if (kept.Length + read > cap)
                        {
                            over = true;
                            overflow.Set();
                            continue;   // keep draining (discarding) so the child is not blocked before it is killed
                        }

                        kept.Write(buffer, 0, read);
                    }
                }
                catch (OperationCanceledException)
                {
                    return (kept.ToArray(), over, DrainOutcome.Cancelled, string.Empty);
                }
                catch (Exception error) when (error is IOException or ObjectDisposedException)
                {
                    return (kept.ToArray(), over, DrainOutcome.Failed, ": " + error.GetType().Name);
                }
                finally
                {
                    Interlocked.Decrement(ref activeDrains);
                }
            }
        }
    }
}
