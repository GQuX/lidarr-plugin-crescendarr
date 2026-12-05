#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

// M31b-2a: fpcalc process-isolation FOUNDATION (design docs/architecture/m31b2-acoustic-fingerprinting.md §2, §4, §9).
// Nothing in the plugin calls this yet: no operational fingerprint scan, no staging, no NAS I/O. The audit scan proves
// it structurally (FPCALC_CALLERS 0). No P/Invoke: process identity comes from /proc only, and every /proc answer is
// three-valued (present / absent / unverifiable). Only CONFIRMED absence, a VERIFIED different boot or VERIFIED PID
// reuse (same PID, different start time) ever clears anything automatically.
namespace NzbDrone.Core.Plugins.Crescendarr
{
    /// <summary>An official fpcalc build. Only calibrated builds may ever feed similarity comparisons (design §3.2a).</summary>
    public sealed record FpcalcPin(string Build, bool CalibratedForComparison);

    /// <summary>
    /// fpcalc binaries shipped in OFFICIAL Lidarr tarballs, by SHA-256 (re-derived from all six official 3.1.6.5079 Linux
    /// tarballs in CI). glibc and musl ship the same static fpcalc. Immutable (frozen). Only x64 has been calibrated.
    /// </summary>
    public static class FpcalcPins
    {
        public const string ExpectedVersion = "fpcalc version 1.5.1";

        public static readonly FrozenDictionary<string, FpcalcPin> Official = new Dictionary<string, FpcalcPin>(StringComparer.Ordinal)
        {
            ["085a1adf67b4a71a2e57b7b05bc425c1ea21b371b2b43049fc8ba37b53cb472b"] = new FpcalcPin("Lidarr 3.1.6.5079 linux-core-x64 / linux-musl-core-x64", true),
            ["bfcdd59a9b78a3cb99cff5b32e95b7423f6c3e1dba92984702a0626e0af38ed6"] = new FpcalcPin("Lidarr 3.1.6.5079 linux-core-arm64 / linux-musl-core-arm64", false),
            ["480b716ddcad5ea29bfc38042b030479b8c18976d4efb481a874f6ebe2ffebff"] = new FpcalcPin("Lidarr 3.1.6.5079 linux-core-arm / linux-musl-core-arm", false),
        }.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>
    /// An fpcalc that passed every check. Constructed ONLY by <see cref="FpcalcLocator.Locate"/> (internal constructor; the
    /// audit scan rejects any other construction site in the shipped DLL).
    /// </summary>
    public sealed class ValidatedExecutable
    {
        internal ValidatedExecutable(string path, string sha256, FpcalcPin pin)
        {
            Path = path;
            Sha256 = sha256;
            Build = pin.Build;
            CalibratedForComparison = pin.CalibratedForComparison;
        }

        public string Path { get; }
        public string Sha256 { get; }
        public string Build { get; }

        /// <summary>False for builds whose prefix/item calibration has not been measured: never used for comparisons.</summary>
        public bool CalibratedForComparison { get; }
    }

    public sealed record LocateResult(ValidatedExecutable? Executable, string? Unavailable);

    /// <summary>
    /// Exact-path validation (design §2.1, §9). Production: <see cref="ForLidarrInstall"/> only (Lidarr's own folder, the
    /// frozen official pins). The general constructor is internal and, in the shipped DLL, may be called only from
    /// ForLidarrInstall (audit scan); tests inject their own folder and pins by compiling this source.
    /// Checks: Linux; no symlink anywhere from "/" to the file; no group- or world-writable folder on that path unless it
    /// is sticky; the file is not group- or world-writable, is user-executable, 1 byte to 64 MiB (st_size 0 also excludes
    /// FIFOs, devices and sockets before anything is opened); its SHA-256 is pinned. Rechecked before every launch.
    /// Not checkable without P/Invoke (documented, §9): file owner, link count, file-type bits beyond the size heuristic.
    /// </summary>
    public sealed class FpcalcLocator
    {
        public const long MaximumSize = 64L * 1024 * 1024;
        private readonly string _folder;
        private readonly IReadOnlyDictionary<string, FpcalcPin> _pins;

        internal FpcalcLocator(string installFolder, IReadOnlyDictionary<string, FpcalcPin> pins)
        {
            _folder = System.IO.Path.GetFullPath(installFolder).TrimEnd(System.IO.Path.DirectorySeparatorChar);
            _pins = pins;
        }

        /// <summary>The only production construction: the folder Lidarr runs from, and the frozen official pins.</summary>
        public static FpcalcLocator ForLidarrInstall() => new FpcalcLocator(AppContext.BaseDirectory, FpcalcPins.Official);

        public LocateResult Locate()
        {
            if (!OperatingSystem.IsLinux()) return Unavailable("fingerprinting is supported on Linux hosts only");
            try
            {
                var problem = CheckAncestors(_folder);
                if (problem != null) return Unavailable(problem);
                var path = System.IO.Path.Combine(_folder, "fpcalc");
                var file = new FileInfo(path);
                if (file.LinkTarget != null) return Unavailable("fpcalc is a symlink");
                if (!file.Exists) return Unavailable("fpcalc not found in Lidarr's install folder");
                if ((file.Attributes & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0) return Unavailable("fpcalc is not a regular file");
                if (file.Length <= 0 || file.Length > MaximumSize) return Unavailable($"fpcalc has an implausible size ({file.Length} bytes)");
                var mode = File.GetUnixFileMode(path);
                if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0) return Unavailable("fpcalc is group- or world-writable");
                if ((mode & UnixFileMode.UserExecute) == 0) return Unavailable("fpcalc is not executable");
                var sha = Sha256(path);
                if (!_pins.TryGetValue(sha, out var pin)) return Unavailable($"fpcalc is not a pinned official build (sha256 {sha})");
                var after = new FileInfo(path);
                if (after.LinkTarget != null || after.Length != file.Length) return Unavailable("fpcalc changed while it was being validated");
                return new LocateResult(new ValidatedExecutable(path, sha, pin), null);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return Unavailable("fpcalc could not be validated (" + error.GetType().Name + "): trust not established");
            }
        }

        /// <summary>Immediately before a launch: same path, same pinned bytes, same checks.</summary>
        public string? Recheck(ValidatedExecutable executable)
        {
            var again = Locate();
            if (again.Executable == null) return "fpcalc no longer passes validation: " + again.Unavailable;
            if (!string.Equals(again.Executable.Path, executable.Path, StringComparison.Ordinal) ||
                !string.Equals(again.Executable.Sha256, executable.Sha256, StringComparison.Ordinal))
                return "fpcalc changed since it was validated (substitution)";
            return null;
        }

        /// <summary>Every directory from the install folder up to "/": no symlink, and not group/world-writable unless sticky.</summary>
        [System.Runtime.Versioning.SupportedOSPlatform("linux")]
        private static string? CheckAncestors(string folder)
        {
            var dir = new DirectoryInfo(folder);
            if (!dir.Exists) return "Lidarr's install folder was not found";
            for (var current = dir; current != null; current = current.Parent)
            {
                if (current.LinkTarget != null) return $"{current.FullName} is a symlink (the path to fpcalc must not contain symlinks)";
                var mode = File.GetUnixFileMode(current.FullName);
                var writable = (mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0;
                if (writable && (mode & UnixFileMode.StickyBit) == 0) return $"{current.FullName} is group- or world-writable without the sticky bit";
            }

            return null;
        }

        private static LocateResult Unavailable(string reason) => new LocateResult(null, reason);

        private static string Sha256(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
    }

    public enum ProcPresence { Present, Absent, Unverifiable }

    /// <summary>A /proc answer: present with a value, CONFIRMED absent, or unverifiable (permission, I/O, malformed).</summary>
    public readonly record struct ProcRead<T>(ProcPresence Presence, T Value, string Why)
    {
        public static ProcRead<T> Present(T value) => new(ProcPresence.Present, value, string.Empty);
        public static ProcRead<T> Absent(string why) => new(ProcPresence.Absent, default!, why);
        public static ProcRead<T> Unverifiable(string why) => new(ProcPresence.Unverifiable, default!, why);
    }

    /// <param name="State">The task state letter.</param>
    /// <param name="StartTicks">Start time in clock ticks since boot.</param>
    /// <param name="Threads">num_threads: a zombie LEADER with other live threads is a running process.</param>
    public sealed record ProcStat(char State, long StartTicks, int Threads = 1);

    /// <summary>
    /// What /proc can show this process. Restricted: /proc is mounted with hidepid (1/2/noaccess/invisible/ptraceable),
    /// so other users' processes may be invisible or unreadable. Uid: this process's real UID.
    /// </summary>
    public sealed record ProcVisibility(bool Restricted, int Uid, string Options);

    /// <summary>Read-only view of process identity. Tests substitute stale, foreign or failing views.</summary>
    public interface IProcView
    {
        ProcRead<string> BootId();
        ProcRead<string> PidNamespace();
        ProcRead<int> SelfPid();
        ProcRead<ProcStat> Stat(int pid);
        /// <summary>Informational only: an executable path proves nothing (exec, rename and deletion change it).</summary>
        ProcRead<string> Exe(int pid);
        ProcRead<IReadOnlyList<int>> Children(int pid);
        ProcRead<ProcVisibility> Visibility();
    }

    public sealed class LinuxProcView : IProcView
    {
        public static readonly LinuxProcView Instance = new LinuxProcView();
        private static readonly Regex Uuid = new Regex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.CultureInvariant);
        private static readonly Regex Namespace = new Regex("^pid:\\[[0-9]+\\]$", RegexOptions.CultureInvariant);

        public ProcRead<string> BootId()
        {
            try
            {
                var id = File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();
                return Uuid.IsMatch(id) ? ProcRead<string>.Present(id) : ProcRead<string>.Unverifiable("malformed boot id");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return ProcRead<string>.Unverifiable("boot id unreadable: " + error.GetType().Name);
            }
        }

        public ProcRead<string> PidNamespace()
        {
            try
            {
                var ns = new FileInfo("/proc/self/ns/pid").LinkTarget;
                return ns != null && Namespace.IsMatch(ns) ? ProcRead<string>.Present(ns) : ProcRead<string>.Unverifiable("PID namespace identity unknown");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return ProcRead<string>.Unverifiable("PID namespace unreadable: " + error.GetType().Name);
            }
        }

        public ProcRead<int> SelfPid()
        {
            try
            {
                var target = new FileInfo("/proc/self").LinkTarget;
                return target != null && int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0
                    ? ProcRead<int>.Present(pid) : ProcRead<int>.Unverifiable("own PID unknown");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return ProcRead<int>.Unverifiable("own PID unreadable: " + error.GetType().Name);
            }
        }

        public ProcRead<ProcStat> Stat(int pid)
        {
            if (pid <= 0) return ProcRead<ProcStat>.Unverifiable("invalid PID");
            string text;
            try
            {
                text = File.ReadAllText($"/proc/{pid}/stat");
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                // Absent only if /proc itself is answering (our own entry is readable).
                return File.Exists("/proc/self/stat") ? ProcRead<ProcStat>.Absent($"no /proc/{pid}") : ProcRead<ProcStat>.Unverifiable("/proc is not available");
            }
            catch (IOException error)
            {
                // A process being reaped while its stat is read fails with ESRCH (an IOException). Only a TYPED "not found"
                // for /proc/<pid> itself, while /proc still answers, is a CONFIRMED absence; Directory.Exists would also
                // say false for a permission failure, so it is not used.
                return EntryAbsent(pid) ? ProcRead<ProcStat>.Absent($"/proc/{pid} vanished while being read")
                    : ProcRead<ProcStat>.Unverifiable($"/proc/{pid}/stat unreadable: {error.GetType().Name}");
            }
            catch (UnauthorizedAccessException error)
            {
                return ProcRead<ProcStat>.Unverifiable($"/proc/{pid}/stat unreadable: {error.GetType().Name}");
            }

            return ParseStat(text);
        }

        private static bool EntryAbsent(int pid)
        {
            try
            {
                File.GetAttributes($"/proc/{pid}");
                return false;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                return File.Exists("/proc/self/stat");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>Fields after the ")" closing the command name (which may contain spaces or parentheses).</summary>
        internal static ProcRead<ProcStat> ParseStat(string text)
        {
            var close = text.LastIndexOf(')');
            if (close < 0) return ProcRead<ProcStat>.Unverifiable("malformed stat (no command terminator)");
            var fields = text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 20 || fields[0].Length != 1 || !"RSDZTtWXxKPI".Contains(fields[0][0], StringComparison.Ordinal))
                return ProcRead<ProcStat>.Unverifiable("malformed stat (fields)");
            // num_threads is 0 while an exiting thread group is torn down (seen as Z or X during reaping); otherwise it is >= 1.
            if (!int.TryParse(fields[17], NumberStyles.None, CultureInfo.InvariantCulture, out var threads) || threads < 0 || (threads == 0 && fields[0][0] is not ('Z' or 'X')))
                return ProcRead<ProcStat>.Unverifiable("malformed stat (thread count)");
            return long.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks > 0
                ? ProcRead<ProcStat>.Present(new ProcStat(fields[0][0], ticks, threads))
                : ProcRead<ProcStat>.Unverifiable("malformed stat (start time)");
        }

        public ProcRead<string> Exe(int pid)
        {
            try
            {
                var target = new FileInfo($"/proc/{pid}/exe").LinkTarget;
                return target != null ? ProcRead<string>.Present(target) : ProcRead<string>.Unverifiable("exe link unreadable");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return ProcRead<string>.Unverifiable("exe link unreadable: " + error.GetType().Name);
            }
        }

        public ProcRead<ProcVisibility> Visibility()
        {
            try
            {
                string? options = null;
                foreach (var line in File.ReadLines("/proc/self/mountinfo"))
                {
                    var fields = line.Split(' ');
                    var dash = Array.IndexOf(fields, "-");
                    if (fields.Length < 5 || dash < 0 || dash + 3 >= fields.Length) continue;
                    if (fields[4] == "/proc" && fields[dash + 1] == "proc") options = fields[dash + 3];
                }

                if (options == null) return ProcRead<ProcVisibility>.Unverifiable("no proc filesystem mounted at /proc");
                // The procfs must belong to OUR PID namespace: /proc/self must name this very process.
                var self = SelfPid();
                if (self.Presence != ProcPresence.Present || self.Value != Environment.ProcessId)
                    return ProcRead<ProcVisibility>.Unverifiable("/proc belongs to another PID namespace (/proc/self does not name this process)");
                var uidLine = File.ReadLines("/proc/self/status").FirstOrDefault(l => l.StartsWith("Uid:", StringComparison.Ordinal));
                var parts = uidLine?.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts == null || parts.Length < 2 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var uid))
                    return ProcRead<ProcVisibility>.Unverifiable("own UID unreadable");
                var hidepid = options.Split(',').FirstOrDefault(o => o.StartsWith("hidepid=", StringComparison.Ordinal));
                var restricted = hidepid != null && hidepid is not ("hidepid=0" or "hidepid=off");
                return ProcRead<ProcVisibility>.Present(new ProcVisibility(restricted, uid, options));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return ProcRead<ProcVisibility>.Unverifiable("procfs visibility unreadable: " + error.GetType().Name);
            }
        }

        public ProcRead<IReadOnlyList<int>> Children(int pid)
        {
            var result = new List<int>();
            try
            {
                foreach (var task in Directory.EnumerateDirectories($"/proc/{pid}/task"))
                {
                    var text = File.ReadAllText(System.IO.Path.Combine(task, "children"));
                    foreach (var part in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var child) || child <= 0)
                            return ProcRead<IReadOnlyList<int>>.Unverifiable("malformed children list");
                        result.Add(child);
                    }
                }
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                // The process (or a thread) ended while being read: decide by its stat.
                var stat = Stat(pid);
                return stat.Presence == ProcPresence.Absent
                    ? ProcRead<IReadOnlyList<int>>.Absent("process gone")
                    : ProcRead<IReadOnlyList<int>>.Unverifiable("children list vanished while the process still exists");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return ProcRead<IReadOnlyList<int>>.Unverifiable("children unreadable: " + error.GetType().Name);
            }

            return ProcRead<IReadOnlyList<int>>.Present(result);
        }
    }

    /// <summary>A process identified so that a later check can tell "still that process" from "gone" or "PID reused".</summary>
    public sealed class ProcessId
    {
        public int Pid { get; set; }
        public long StartTicks { get; set; }

        public bool Valid => Pid > 0 && StartTicks > 0;

        public override string ToString() => $"pid {Pid} (start {StartTicks})";
    }

    public enum Liveness { Gone, Alive, Unverifiable }

    /// <summary>
    /// One staged file. Writing: the run's own (caller) thread may hold a write handle. Ready: written and closed.
    /// Fingerprinting: fpcalc may hold it (the record's Launching/Running state covers that process). The library worker
    /// thread never holds a staged file (it only reads the library), so a stuck share never pins a staged file.
    /// </summary>
    public sealed class StagingAttempt
    {
        public static readonly string[] States = { "Writing", "Ready", "Fingerprinting" };
        private static readonly Regex Name = new Regex("^[0-9a-f]{32}\\.(flac|mp3|ogg|wav|m4a)$", RegexOptions.CultureInvariant);

        public string Id { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string State { get; set; } = "Writing";
        public long Bytes { get; set; }
        public string? Reason { get; set; }

        public bool Valid => Id.Length == 32 && Name.IsMatch(FileName ?? string.Empty) && FileName!.StartsWith(Id, StringComparison.Ordinal) &&
                             States.Contains(State, StringComparer.Ordinal) && Bytes >= 0;
    }

    /// <summary>The persisted slot (schema 2). Every identity a later instance needs to decide is recorded before it matters.</summary>
    public sealed class SlotRecord
    {
        public const int CurrentSchema = 4;

        /// <summary>
        /// Staging: a manual run holds the slot, no fpcalc exists. Launching: an fpcalc may be created (persisted BEFORE
        /// creation). Running: fpcalc identified. Unresolved: finalized with everything that may survive. Recovered: the
        /// process latch was cleared by the attested offline recovery, but retained staging files are still recorded here
        /// (recovery never discards the only ledger of files whose ownership may be uncertain).
        /// </summary>
        public static readonly string[] States = { "Staging", "Launching", "Running", "Unresolved", "Recovered" };
        public const int MaxAttempts = 64;

        public int Schema { get; set; } = CurrentSchema;
        public string State { get; set; } = "Launching";
        public string BootId { get; set; } = string.Empty;
        public string PidNamespace { get; set; } = string.Empty;

        /// <summary>Real UID of the reserving Lidarr process (fpcalc and its descendants run as the same user).</summary>
        public int Uid { get; set; } = -1;

        /// <summary>The Lidarr process that reserved the slot, recorded BEFORE any process is created.</summary>
        public ProcessId? Owner { get; set; }

        /// <summary>fpcalc, once its identity was published (null = it may exist without being identified).</summary>
        public ProcessId? Fpcalc { get; set; }

        public List<ProcessId> Descendants { get; set; } = new List<ProcessId>();

        /// <summary>The staging ledger (M31b-2b.2): every staged file of this run, recorded BEFORE the file is created.</summary>
        public List<StagingAttempt> Attempts { get; set; } = new List<StagingAttempt>();
        public bool UnknownDescendant { get; set; }
        public string ExecutablePath { get; set; } = string.Empty;
        public string ExecutableSha256 { get; set; } = string.Empty;
        public string Reservation { get; set; } = string.Empty;
        public DateTime SinceUtc { get; set; }
        public string? Reason { get; set; }
    }

    public static class ProcessIdentity
    {
        private static readonly Regex Uuid = new Regex("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.CultureInvariant);
        private static readonly Regex Namespace = new Regex("^pid:\\[[0-9]+\\]$", RegexOptions.CultureInvariant);
        private static readonly Regex Hash = new Regex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

        /// <summary>Capture a live process's identity, or say why it cannot be captured.</summary>
        public static ProcRead<ProcessId> Capture(IProcView view, int pid)
        {
            var stat = view.Stat(pid);
            return stat.Presence switch
            {
                ProcPresence.Present => ProcRead<ProcessId>.Present(new ProcessId { Pid = pid, StartTicks = stat.Value.StartTicks }),
                ProcPresence.Absent => ProcRead<ProcessId>.Absent(stat.Why),
                _ => ProcRead<ProcessId>.Unverifiable(stat.Why),
            };
        }

        /// <summary>One identity: CONFIRMED absence or a different start time (verified PID reuse) is gone; anything unreadable is unverifiable.</summary>
        public static (Liveness Liveness, string Why) Probe(ProcessId id, IProcView view, bool absenceTrusted = true)
        {
            if (!id.Valid) return (Liveness.Unverifiable, $"incomplete identity ({id})");
            var stat = view.Stat(id.Pid);
            return stat.Presence switch
            {
                ProcPresence.Absent when !absenceTrusted => (Liveness.Unverifiable, $"{id} is not visible, but this procfs may hide it (absence cannot be established)"),
                ProcPresence.Absent => (Liveness.Gone, $"{id} has exited"),
                ProcPresence.Unverifiable => (Liveness.Unverifiable, $"{id} cannot be checked: {stat.Why}"),
                _ when stat.Value.StartTicks != id.StartTicks => (Liveness.Gone, $"PID {id.Pid} now belongs to another process (different start time)"),
                // A zombie (Z) or dead (X) task has EXITED: the kernel closed its files before it became one, and its PID
                // cannot be reused until it is reaped, so its identity is stable. (Containers without a reaping init leave
                // killed orphans as zombies indefinitely; they are terminated, not alive.)
                // ...but ONLY when no other thread remains: a thread-group leader that called pthread_exit shows Z while
                // the process keeps running (and holding files) in its other threads.
                _ when stat.Value.State is 'Z' or 'X' && stat.Value.Threads <= 1 => (Liveness.Gone, $"{id} has exited (zombie, not yet reaped)"),
                // Same PID and start time: the same process, whatever its executable path now says (exec, rename, deletion).
                _ => (Liveness.Alive, $"{id} is still running (state {stat.Value.State})"),
            };
        }

        /// <summary>Structural validation BEFORE any assessment. A record that fails can never be cleared automatically.</summary>
        public static string? Validate(SlotRecord? record)
        {
            if (record == null) return "empty record";
            if (record.Schema != SlotRecord.CurrentSchema) return $"unsupported schema {record.Schema}";
            if (!SlotRecord.States.Contains(record.State, StringComparer.Ordinal)) return $"unsupported state '{record.State}'";
            if (!Uuid.IsMatch(record.BootId ?? string.Empty)) return "missing or malformed boot id";
            if (!Namespace.IsMatch(record.PidNamespace ?? string.Empty)) return "missing or unknown PID namespace identity";
            if (record.Uid < 0) return "missing owner UID";
            if (record.Owner == null || !record.Owner.Valid) return "missing or incomplete owner (Lidarr) identity";
            if (string.IsNullOrEmpty(record.ExecutablePath) || !Hash.IsMatch(record.ExecutableSha256 ?? string.Empty)) return "missing executable identity";
            if (string.IsNullOrEmpty(record.Reservation)) return "missing reservation token";
            if (record.State == "Running" && record.Fpcalc == null) return "a Running record without an fpcalc identity";
            if (record.Fpcalc != null && !record.Fpcalc.Valid) return "incomplete fpcalc identity";
            if (record.Descendants == null || record.Descendants.Any(d => d == null || !d.Valid)) return "missing or incomplete descendant identity";
            if (record.Attempts == null || record.Attempts.Count > SlotRecord.MaxAttempts || record.Attempts.Any(a => a == null || !a.Valid) ||
                record.Attempts.Select(a => a.Id).Distinct(StringComparer.Ordinal).Count() != record.Attempts.Count)
                return "missing, invalid or duplicated staging attempts";
            return null;
        }

        /// <summary>
        /// May this record be cleared automatically? Gone only if: a VERIFIED different boot; or (same boot and namespace)
        /// the fpcalc identity and every recorded descendant are CONFIRMED absent or VERIFIED reused, and (for records the
        /// owner may still be updating) the owner is gone too. A launch that never published fpcalc's identity can only be
        /// cleared by a reboot or a confirmed manual recovery.
        /// </summary>
        public static (Liveness Liveness, string Why) Assess(SlotRecord? record, IProcView view)
        {
            var invalid = Validate(record);
            if (invalid != null) return (Liveness.Unverifiable, "invalid slot record: " + invalid);
            var r = record!;
            // The process latch was cleared by an attested offline recovery. Its retained staging files are NOT thereby
            // released: they are deleted only where their ownership can be verified (AudioStager.ReleaseRetained).
            if (r.State == "Recovered") return (Liveness.Gone, "the process latch was cleared by an attested offline recovery");
            var boot = view.BootId();
            if (boot.Presence != ProcPresence.Present) return (Liveness.Unverifiable, "current boot cannot be identified: " + boot.Why);
            if (!string.Equals(boot.Value, r.BootId, StringComparison.Ordinal)) return (Liveness.Gone, "the host has rebooted since");
            var ns = view.PidNamespace();
            if (ns.Presence != ProcPresence.Present) return (Liveness.Unverifiable, "current PID namespace cannot be identified: " + ns.Why);
            if (!string.Equals(ns.Value, r.PidNamespace, StringComparison.Ordinal))
                return (Liveness.Unverifiable, $"recorded in another PID namespace ({r.PidNamespace}); its processes cannot be checked from here");
            if (r.UnknownDescendant) return (Liveness.Unverifiable, "an unidentified descendant may survive; only a reboot or a confirmed manual recovery clears it");

            // Procfs visibility (supported configuration, design §9, M31b-2b.1): absence is trusted ONLY when /proc is
            // mounted without hidepid. Every hidepid mode (1/2/4, noaccess/invisible/ptraceable) gates visibility on
            // ptrace_may_access, which also depends on dumpability and LSM policy, so even a same-UID process can be
            // hidden; matching UIDs are therefore not enough. Unsupported configurations fail closed.
            var visibility = view.Visibility();
            if (visibility.Presence != ProcPresence.Present) return (Liveness.Unverifiable, "procfs visibility cannot be established: " + visibility.Why);
            var trusted = !visibility.Value.Restricted;
            var owner = Probe(r.Owner!, view, trusted);
            if (r.State == "Staging" && r.Fpcalc == null)
            {
                // No fpcalc exists in this phase (EndLaunch is persisted only after confirmed termination and EOF). The
                // owner's worker never holds staged files, so the owner gone means nothing holds them.
                return owner.Liveness == Liveness.Gone
                    ? (Liveness.Gone, $"a staging-only run whose owner is gone ({owner.Why})")
                    : (owner.Liveness, $"a staging run is in progress or cannot be checked (owner: {owner.Why})");
            }

            if (r.Fpcalc == null)
            {
                return owner.Liveness == Liveness.Alive
                    ? (Liveness.Alive, $"a launch is in progress (owner {owner.Why})")
                    : (Liveness.Unverifiable, $"a launch was interrupted before fpcalc was identified (owner: {owner.Why}); confirm no fpcalc from it survives, then recover manually");
            }

            // Only a POSITIVELY FINALIZED lifecycle may clear: a successful run deletes its record, and an unresolved one is
            // written once, atomically, with every identity it knows. A Running record whose owner is gone is an
            // INTERRUPTED lifecycle (crash, or a failed final write): descendants discovered in memory may never have been
            // recorded, so it needs a reboot or a confirmed manual recovery.
            if (r.State != "Unresolved")
            {
                return owner.Liveness == Liveness.Alive
                    ? (Liveness.Alive, $"the owning Lidarr process may still be finishing this run: {owner.Why}")
                    : (Liveness.Unverifiable, $"an interrupted run (owner: {owner.Why}); descendants may be unrecorded, so only a reboot or a confirmed manual recovery clears it");
            }

            foreach (var id in new[] { r.Fpcalc }.Concat(r.Descendants))
            {
                var (liveness, why) = Probe(id, view, trusted);
                if (liveness != Liveness.Gone) return (liveness, why);
            }

            return (Liveness.Gone, "fpcalc and every recorded descendant are confirmed gone");
        }
    }

    public enum StoreOutcome { Ok, Conflict, Failed }

    public enum StoreReadStatus { Empty, Present, Unreadable }

    public sealed record StoreRead(StoreReadStatus Status, string? Text, string? Version, string? Why);

    /// <summary>A write's outcome and, when Ok, the version it produced (returned atomically, never re-read).</summary>
    public sealed record StoreWrite(StoreOutcome Outcome, string? Version);

    /// <summary>
    /// The atomic persistence contract the slot needs (design §2.4). TryCreate is create-if-absent; TryReplace and
    /// TryDelete are compare-and-swap on the version returned by Read. Implementations must never throw.
    /// <see cref="InMemorySlotStore"/> is the reference implementation (exclusion within ONE process only). The local
    /// AppData file store giving the same guarantees ACROSS processes is a BLOCKING PREREQUISITE of M31b-2b (it needs a
    /// new, reviewed barrier-protected write site); until it exists, no operational fingerprinting may be enabled.
    /// </summary>
    public interface ISlotStore
    {
        StoreRead Read();
        StoreWrite TryCreate(string text);
        StoreWrite TryReplace(string version, string text);
        StoreOutcome TryDelete(string version);
    }

    public sealed class InMemorySlotStore : ISlotStore
    {
        private readonly object _gate = new object();
        private string? _text;
        private long _version;

        public StoreRead Read()
        {
            lock (_gate)
            {
                return _text == null
                    ? new StoreRead(StoreReadStatus.Empty, null, null, null)
                    : new StoreRead(StoreReadStatus.Present, _text, _version.ToString(CultureInfo.InvariantCulture), null);
            }
        }

        public StoreWrite TryCreate(string text)
        {
            lock (_gate)
            {
                if (_text != null) return new StoreWrite(StoreOutcome.Conflict, null);
                _text = text;
                _version++;
                return new StoreWrite(StoreOutcome.Ok, _version.ToString(CultureInfo.InvariantCulture));
            }
        }

        public StoreWrite TryReplace(string version, string text)
        {
            lock (_gate)
            {
                if (_text == null || version != _version.ToString(CultureInfo.InvariantCulture)) return new StoreWrite(StoreOutcome.Conflict, null);
                _text = text;
                _version++;
                return new StoreWrite(StoreOutcome.Ok, _version.ToString(CultureInfo.InvariantCulture));
            }
        }

        public StoreOutcome TryDelete(string version)
        {
            lock (_gate)
            {
                if (_text == null || version != _version.ToString(CultureInfo.InvariantCulture)) return StoreOutcome.Conflict;
                _text = null;
                _version++;
                return StoreOutcome.Ok;
            }
        }
    }

    /// <summary>A held reservation: the record as this instance last wrote it, and the store version to swap against.</summary>
    public sealed class Reservation
    {
        internal Reservation(SlotRecord record, string version)
        {
            Record = record;
            Version = version;
        }

        public SlotRecord Record { get; }
        public string Version { get; internal set; }
    }

    public enum PublishStatus { Published, ExitedBeforeIdentified, Failed }

    public sealed record SlotDecision(Reservation? Reservation, string Reason)
    {
        public bool MayLaunch => Reservation != null;
    }

    /// <summary>
    /// The single fingerprint slot (§2.4) over an atomic <see cref="ISlotStore"/>. The reservation, with the owning Lidarr
    /// process's identity, is persisted BEFORE a process can be created; another instance cannot take it while it may
    /// still matter. Records are cleared only through <see cref="ProcessIdentity.Assess"/> proving everything gone.
    /// </summary>
    public sealed class FingerprintSlot
    {
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { WriteIndented = true };
        private readonly ISlotStore _store;
        private readonly IProcView _view;
        private readonly object _gate = new object();
        private bool _active;

        private readonly Func<SlotRecord, IReadOnlyList<StagingAttempt>>? _releaseRetained;

        /// <param name="store">The atomic slot store (the production store is the persistent FileSlotStore).</param>
        /// <param name="view">Read-only process identity view.</param>
        /// <param name="releaseRetained">
        /// Called before a proven-finished record with retained staging files is cleared; returns the attempts it could NOT
        /// release. Null: such a record is never cleared (fail closed).
        /// </param>
        public FingerprintSlot(ISlotStore store, IProcView view, Func<SlotRecord, IReadOnlyList<StagingAttempt>>? releaseRetained = null)
        {
            _store = store;
            _view = view;
            _releaseRetained = releaseRetained;
        }

        public static string Serialize(SlotRecord record) => JsonSerializer.Serialize(record, Json);

        public static SlotRecord? Deserialize(string text)
        {
            try { return JsonSerializer.Deserialize<SlotRecord>(text); }
            catch (JsonException) { return null; }
        }

        /// <summary>A whole manual run (staging + sequential fpcalc launches) holds the slot in state Staging.</summary>
        public SlotDecision TryBeginRun(ValidatedExecutable executable) => Begin(executable, "Staging");

        public SlotDecision TryBegin(ValidatedExecutable executable) => Begin(executable, "Launching");

        private SlotDecision Begin(ValidatedExecutable executable, string initialState)
        {
            lock (_gate)
            {
                if (_active) return new SlotDecision(null, "another fingerprint process is active in this Lidarr process");
                var self = _view.SelfPid();
                if (self.Presence != ProcPresence.Present) return new SlotDecision(null, "this Lidarr process cannot identify itself: " + self.Why);
                var owner = ProcessIdentity.Capture(_view, self.Value);
                var boot = _view.BootId();
                var ns = _view.PidNamespace();
                var visibility = _view.Visibility();
                if (owner.Presence != ProcPresence.Present || boot.Presence != ProcPresence.Present || ns.Presence != ProcPresence.Present ||
                    visibility.Presence != ProcPresence.Present)
                    return new SlotDecision(null, "process identity is not available, so a reservation cannot be made safely");

                var current = SafeRead();
                if (current.Status == StoreReadStatus.Unreadable) return new SlotDecision(null, "the slot store is unreadable: " + current.Why);
                if (current.Status == StoreReadStatus.Present)
                {
                    var record = Deserialize(current.Text!);
                    var (liveness, why) = ProcessIdentity.Assess(record, _view);
                    if (liveness != Liveness.Gone) return new SlotDecision(null, $"an earlier fingerprint reservation is not proven finished: {why}");
                    if (record!.Attempts.Count > 0)
                    {
                        var kept = _releaseRetained?.Invoke(record) ?? record.Attempts;
                        if (kept.Count > 0) return new SlotDecision(null, $"{kept.Count} retained staging file(s) of the earlier run cannot be released yet");
                    }
                    var cleared = SafeDelete(current.Version!);
                    if (cleared != StoreOutcome.Ok) return new SlotDecision(null, $"the proven-finished record could not be cleared ({cleared}); another instance may be acting");
                }

                var reservation = new SlotRecord
                {
                    State = initialState, BootId = boot.Value, PidNamespace = ns.Value, Uid = visibility.Value.Uid, Owner = owner.Value, ExecutablePath = executable.Path,
                    ExecutableSha256 = executable.Sha256, Reservation = Guid.NewGuid().ToString("N"), SinceUtc = DateTime.UtcNow,
                };
                var created = SafeWrite(() => _store.TryCreate(Serialize(reservation)));
                if (created.Outcome != StoreOutcome.Ok || created.Version == null)
                    return new SlotDecision(null, created.Outcome == StoreOutcome.Conflict ? "another Lidarr instance holds the reservation" : "the reservation could not be persisted");
                _active = true;
                return new SlotDecision(new Reservation(reservation, created.Version), "reserved");
            }
        }

        /// <summary>
        /// Publish fpcalc's identity. <see cref="PublishStatus.ExitedBeforeIdentified"/>: the process was CONFIRMED absent
        /// (already exited and reaped) before it could be identified; the record stays a launch owned by this live process,
        /// and the caller decides containment from its output pipes. <see cref="PublishStatus.Failed"/>: the identity could
        /// not be read or persisted; the caller must keep the reservation.
        /// </summary>
        public (PublishStatus Status, string Why) Publish(Reservation reservation, int pid)
        {
            var id = ProcessIdentity.Capture(_view, pid);
            if (id.Presence == ProcPresence.Absent) return (PublishStatus.ExitedBeforeIdentified, $"fpcalc pid {pid} exited before it could be identified ({id.Why})");
            if (id.Presence != ProcPresence.Present) return (PublishStatus.Failed, $"fpcalc pid {pid} could not be identified: {id.Why}");
            reservation.Record.State = "Running";
            reservation.Record.Fpcalc = id.Value;
            var replaced = SafeReplace(reservation, reservation.Record);
            return replaced == StoreOutcome.Ok ? (PublishStatus.Published, "published") : (PublishStatus.Failed, $"the fpcalc identity could not be persisted ({replaced})");
        }

        /// <summary>Record a staged file BEFORE it is created (false: do not create it).</summary>
        public bool AddAttempt(Reservation reservation, StagingAttempt attempt)
        {
            lock (_gate)
            {
                if (!attempt.Valid || reservation.Record.Attempts.Count >= SlotRecord.MaxAttempts) return false;
                reservation.Record.Attempts.Add(attempt);
                if (SafeReplace(reservation, reservation.Record) == StoreOutcome.Ok) return true;
                reservation.Record.Attempts.Remove(attempt);
                return false;
            }
        }

        public bool UpdateAttempt(Reservation reservation, string id, string state, long bytes, string? reason = null)
        {
            lock (_gate)
            {
                var attempt = reservation.Record.Attempts.FirstOrDefault(a => a.Id == id);
                if (attempt == null || !StagingAttempt.States.Contains(state, StringComparer.Ordinal)) return false;
                attempt.State = state;
                attempt.Bytes = bytes;
                attempt.Reason = reason;
                return SafeReplace(reservation, reservation.Record) == StoreOutcome.Ok;
            }
        }

        /// <summary>Forget a staged file AFTER it was deleted.</summary>
        public bool RemoveAttempt(Reservation reservation, string id)
        {
            lock (_gate)
            {
                var attempt = reservation.Record.Attempts.FirstOrDefault(a => a.Id == id);
                if (attempt == null) return false;
                reservation.Record.Attempts.Remove(attempt);
                if (SafeReplace(reservation, reservation.Record) == StoreOutcome.Ok) return true;
                reservation.Record.Attempts.Add(attempt);
                return false;
            }
        }

        /// <summary>Run mode: Staging -> Launching, persisted BEFORE a process can be created.</summary>
        public bool BeginLaunch(Reservation reservation)
        {
            lock (_gate)
            {
                if (reservation.Record.State != "Staging") return false;
                reservation.Record.State = "Launching";
                if (SafeReplace(reservation, reservation.Record) == StoreOutcome.Ok) return true;
                reservation.Record.State = "Staging";
                return false;
            }
        }

        /// <summary>Run mode: fpcalc (and every descendant) confirmed terminated and its pipes at EOF: back to Staging.</summary>
        public bool EndLaunch(Reservation reservation)
        {
            lock (_gate)
            {
                if (reservation.Record.State is not ("Launching" or "Running")) return false;
                var (state, fpcalc, descendants) = (reservation.Record.State, reservation.Record.Fpcalc, reservation.Record.Descendants);
                reservation.Record.State = "Staging";
                reservation.Record.Fpcalc = null;
                reservation.Record.Descendants = new List<ProcessId>();
                if (SafeReplace(reservation, reservation.Record) == StoreOutcome.Ok) return true;
                (reservation.Record.State, reservation.Record.Fpcalc, reservation.Record.Descendants) = (state, fpcalc, descendants);
                return false;
            }
        }

        /// <summary>Everything is confirmed finished AND no staged file remains: free the slot (compare-and-swap).</summary>
        public bool Release(Reservation reservation)
        {
            lock (_gate)
            {
                if (reservation.Record.Attempts.Count > 0) return false;
                var deleted = SafeDelete(reservation.Version);
                _active = false;
                return deleted == StoreOutcome.Ok;
            }
        }

        /// <summary>Something may survive: persist what is known and keep the slot blocked (fail closed).</summary>
        public bool MarkUnresolved(Reservation reservation, string reason, IEnumerable<ProcessId> descendants, bool unknownDescendant)
        {
            lock (_gate)
            {
                var record = reservation.Record;
                record.State = "Unresolved";
                record.Reason = reason;
                record.Descendants = descendants.Where(d => d.Valid).ToList();
                record.UnknownDescendant |= unknownDescendant;
                var replaced = SafeReplace(reservation, record);
                _active = false;
                return replaced == StoreOutcome.Ok;
            }
        }

        private StoreOutcome SafeReplace(Reservation reservation, SlotRecord record)
        {
            var written = SafeWrite(() => _store.TryReplace(reservation.Version, Serialize(record)));
            if (written.Outcome != StoreOutcome.Ok || written.Version == null) return written.Outcome == StoreOutcome.Ok ? StoreOutcome.Failed : written.Outcome;
            reservation.Version = written.Version;
            return StoreOutcome.Ok;
        }

        private static StoreWrite SafeWrite(Func<StoreWrite> action)
        {
            try { return action() ?? new StoreWrite(StoreOutcome.Failed, null); }
            catch (Exception) { return new StoreWrite(StoreOutcome.Failed, null); }
        }

        private StoreRead SafeRead()
        {
            try { return _store.Read(); }
            catch (Exception error) { return new StoreRead(StoreReadStatus.Unreadable, null, null, error.GetType().Name); }
        }

        private StoreOutcome SafeDelete(string version) => Guard(() => _store.TryDelete(version));

        private static StoreOutcome Guard(Func<StoreOutcome> action)
        {
            try { return action(); }
            catch (Exception) { return StoreOutcome.Failed; }
        }
    }
}
