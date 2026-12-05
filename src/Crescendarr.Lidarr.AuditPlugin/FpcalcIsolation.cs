#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

// M31b-2a: fpcalc process-isolation FOUNDATION (design docs/architecture/m31b2-acoustic-fingerprinting.md §2, §4).
// Nothing in the plugin calls this yet: there is no operational fingerprint scan, no staging and no NAS I/O. The audit
// scan proves it mechanically (FpcalcRunner may only be called from the future manual scan handler; today: from nowhere).
// No P/Invoke anywhere: process identity comes from /proc only.
namespace NzbDrone.Core.Plugins.Crescendarr
{
    /// <summary>
    /// fpcalc binaries shipped in OFFICIAL Lidarr tarballs, by SHA-256 (verified against the release assets in CI by
    /// m31b2a-fpcalc-isolation.yml). glibc and musl tarballs ship the same static fpcalc, hence three hashes for six.
    /// An unknown binary is never executed. Each pin carries the calibration of §3.2a (only x64 calibrated so far).
    /// </summary>
    public static class FpcalcPins
    {
        public const string ExpectedVersion = "fpcalc version 1.5.1";

        public static readonly IReadOnlyDictionary<string, string> Allowed = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["085a1adf67b4a71a2e57b7b05bc425c1ea21b371b2b43049fc8ba37b53cb472b"] = "Lidarr 3.1.6.5079 linux-core-x64 / linux-musl-core-x64",
            ["bfcdd59a9b78a3cb99cff5b32e95b7423f6c3e1dba92984702a0626e0af38ed6"] = "Lidarr 3.1.6.5079 linux-core-arm64 / linux-musl-core-arm64",
            ["480b716ddcad5ea29bfc38042b030479b8c18976d4efb481a874f6ebe2ffebff"] = "Lidarr 3.1.6.5079 linux-core-arm / linux-musl-core-arm",
        };
    }

    /// <summary>An fpcalc that passed every check. Only <see cref="FpcalcLocator"/> can create one.</summary>
    public sealed class ValidatedExecutable
    {
        internal ValidatedExecutable(string path, string sha256, string build)
        {
            Path = path;
            Sha256 = sha256;
            Build = build;
        }

        public string Path { get; }
        public string Sha256 { get; }
        public string Build { get; }
    }

    public sealed record LocateResult(ValidatedExecutable? Executable, string? Unavailable);

    /// <summary>
    /// Exact-path validation (§2.1): Lidarr's own install folder, never PATH, never a setting. A regular file (no symlink),
    /// executable, not group- or world-writable, in a folder that is not a symlink and not group- or world-writable, no
    /// larger than 64 MiB, whose SHA-256 is pinned. Re-checked immediately before every launch (substitution).
    /// </summary>
    public sealed class FpcalcLocator
    {
        public const long MaximumSize = 64L * 1024 * 1024;
        private readonly string _folder;
        private readonly IReadOnlyDictionary<string, string> _allowed;

        public FpcalcLocator(string installFolder, IReadOnlyDictionary<string, string> allowed)
        {
            _folder = System.IO.Path.GetFullPath(installFolder);
            _allowed = allowed;
        }

        /// <summary>Production: the folder Lidarr runs from, and the official pins.</summary>
        public static FpcalcLocator ForLidarrInstall() => new FpcalcLocator(AppContext.BaseDirectory, FpcalcPins.Allowed);

        public LocateResult Locate()
        {
            if (!OperatingSystem.IsLinux()) return Unavailable("fingerprinting is supported on Linux hosts only");
            var path = System.IO.Path.Combine(_folder, "fpcalc");
            try
            {
                var folder = new DirectoryInfo(_folder.TrimEnd(System.IO.Path.DirectorySeparatorChar));
                if (!folder.Exists) return Unavailable("Lidarr's install folder was not found");
                if (folder.LinkTarget != null) return Unavailable("Lidarr's install folder is a symlink");
                if ((File.GetUnixFileMode(folder.FullName) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                    return Unavailable("Lidarr's install folder is group- or world-writable");

                var file = new FileInfo(path);
                if (file.LinkTarget != null) return Unavailable("fpcalc is a symlink");
                if (!file.Exists) return Unavailable("fpcalc not found in Lidarr's install folder");
                if (file.Length <= 0 || file.Length > MaximumSize) return Unavailable($"fpcalc has an implausible size ({file.Length} bytes)");
                var mode = File.GetUnixFileMode(path);
                if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0) return Unavailable("fpcalc is group- or world-writable");
                if ((mode & UnixFileMode.UserExecute) == 0) return Unavailable("fpcalc is not executable");

                var sha = Sha256(path);
                if (!_allowed.TryGetValue(sha, out var build)) return Unavailable($"fpcalc is not a pinned official build (sha256 {sha})");
                return new LocateResult(new ValidatedExecutable(path, sha, build), null);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return Unavailable("fpcalc could not be checked: " + error.GetType().Name);
            }
        }

        /// <summary>Immediately before a launch: same path, still a regular file, still the same pinned bytes.</summary>
        public string? Recheck(ValidatedExecutable executable)
        {
            var again = Locate();
            if (again.Executable == null) return "fpcalc no longer passes validation: " + again.Unavailable;
            if (!string.Equals(again.Executable.Path, executable.Path, StringComparison.Ordinal) ||
                !string.Equals(again.Executable.Sha256, executable.Sha256, StringComparison.Ordinal))
                return "fpcalc changed since it was validated (substitution)";
            return null;
        }

        private static LocateResult Unavailable(string reason) => new LocateResult(null, reason);

        private static string Sha256(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
    }

    /// <summary>Read-only view of process identity from /proc. Tests substitute stale or foreign records.</summary>
    public interface IProcView
    {
        string BootId();
        string PidNamespace();
        /// <summary>Field 22 of /proc/&lt;pid&gt;/stat (clock ticks since boot), or null when the process is absent.</summary>
        long? StartTicks(int pid);
        /// <summary>The /proc/&lt;pid&gt;/stat state letter (R, S, D, Z...), or null when absent.</summary>
        string? State(int pid);
        /// <summary>The resolved /proc/&lt;pid&gt;/exe, or null when it cannot be read (absent, or another user's process).</summary>
        string? Exe(int pid);
        IEnumerable<int> Children(int pid);
        IEnumerable<int> AllPids();
    }

    public sealed class LinuxProcView : IProcView
    {
        public static readonly LinuxProcView Instance = new LinuxProcView();

        public string BootId() => File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();

        public string PidNamespace() => new FileInfo("/proc/self/ns/pid").LinkTarget ?? "unknown";

        public long? StartTicks(int pid)
        {
            var fields = StatFields(pid);
            return fields != null && fields.Length > 19 && long.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ? ticks : null;
        }

        public string? State(int pid) => StatFields(pid)?[0];

        public string? Exe(int pid)
        {
            try { return new FileInfo($"/proc/{pid}/exe").LinkTarget; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }

        public IEnumerable<int> Children(int pid)
        {
            var result = new List<int>();
            try
            {
                foreach (var task in Directory.EnumerateDirectories($"/proc/{pid}/task"))
                {
                    var text = File.ReadAllText(System.IO.Path.Combine(task, "children"));
                    foreach (var part in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var child)) result.Add(child);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // The process ended while being read: no children to report.
            }

            return result;
        }

        public IEnumerable<int> AllPids()
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
                if (int.TryParse(System.IO.Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) yield return pid;
        }

        /// <summary>Fields after the ")" that closes the command name (which may itself contain spaces or parentheses).</summary>
        private static string[]? StatFields(int pid)
        {
            try
            {
                var text = File.ReadAllText($"/proc/{pid}/stat");
                var close = text.LastIndexOf(')');
                return close < 0 ? null : text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>A process identified so that a later check can tell "still that process" from "gone" or "PID reused".</summary>
    public sealed class ProcessRecord
    {
        public string State { get; set; } = "Launching";
        public int Pid { get; set; }
        public long StartTicks { get; set; }
        public string BootId { get; set; } = string.Empty;
        public string PidNamespace { get; set; } = string.Empty;
        public string Exe { get; set; } = string.Empty;
        public DateTime SinceUtc { get; set; }
        public string? Reason { get; set; }

        /// <summary>An unidentified descendant held fpcalc's output open: nothing can prove it gone except a reboot.</summary>
        public bool UnknownDescendant { get; set; }
    }

    public enum Liveness { Gone, Alive, Unverifiable }

    public static class ProcessIdentity
    {
        /// <summary>
        /// §2.4: a different boot proves the process is gone; a different PID namespace cannot be checked (fail closed);
        /// on the same boot and namespace, an absent PID, or one with another start time or executable, is gone.
        /// A record without a PID ("Launching": the host stopped between starting fpcalc and recording it) is gone only
        /// if no process in this namespace runs the recorded executable.
        /// </summary>
        public static (Liveness Liveness, string Why) Assess(ProcessRecord record, IProcView view)
        {
            if (!string.Equals(record.BootId, view.BootId(), StringComparison.Ordinal)) return (Liveness.Gone, "the host has rebooted since");
            if (!string.Equals(record.PidNamespace, view.PidNamespace(), StringComparison.Ordinal))
                return (Liveness.Unverifiable, $"recorded in another PID namespace ({record.PidNamespace}); it may still be running there");
            if (record.UnknownDescendant)
                return (Liveness.Unverifiable, "an unidentified descendant of an earlier fpcalc held its output open; only a reboot or a manual clear proves it gone");
            if (record.Pid <= 0)
            {
                var running = view.AllPids().Where(p => string.Equals(view.Exe(p), record.Exe, StringComparison.Ordinal)).ToList();
                return running.Count == 0
                    ? (Liveness.Gone, "no process runs the recorded executable")
                    : (Liveness.Unverifiable, $"a launch was not recorded and {running.Count} process(es) run {record.Exe}");
            }

            var ticks = view.StartTicks(record.Pid);
            if (ticks == null) return (Liveness.Gone, $"process {record.Pid} has exited");
            if (ticks != record.StartTicks) return (Liveness.Gone, $"PID {record.Pid} now belongs to another process (different start time)");
            var exe = view.Exe(record.Pid);
            if (exe != null && !string.Equals(exe, record.Exe, StringComparison.Ordinal))
                return (Liveness.Gone, $"PID {record.Pid} now runs another executable");
            return (Liveness.Alive, $"process {record.Pid} is still running (state {view.State(record.Pid) ?? "?"})");
        }
    }

    public sealed record SlotDecision(bool MayLaunch, string Reason);

    /// <summary>
    /// The single fingerprint slot (§2.4), persisted through the caller's load/save (the plugin will store it in its own
    /// AppData state folder; this class performs no file writes itself). Never two fpcalc processes; never a replacement
    /// while an earlier one is unresolved; a record is cleared only when its process is PROVEN gone.
    /// </summary>
    public sealed class FingerprintSlot
    {
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { WriteIndented = true };
        private readonly Func<string?> _load;
        private readonly Action<string?> _save;
        private readonly IProcView _view;
        private readonly object _gate = new object();
        private bool _inUse;
        private ProcessRecord? _current;

        public FingerprintSlot(Func<string?> load, Action<string?> save, IProcView view)
        {
            _load = load;
            _save = save;
            _view = view;
        }

        public ProcessRecord? Persisted()
        {
            var text = _load();
            if (string.IsNullOrWhiteSpace(text)) return null;
            try { return JsonSerializer.Deserialize<ProcessRecord>(text); }
            catch (JsonException) { return new ProcessRecord { State = "Corrupt", Reason = "the slot record could not be read" }; }
        }

        /// <summary>Reserve the slot for one launch of <paramref name="executable"/>. Refuses while anything is unresolved.</summary>
        public SlotDecision TryBegin(string executable)
        {
            lock (_gate)
            {
                if (_inUse) return new SlotDecision(false, "another fingerprint process is running in this Lidarr process");
                var record = Persisted();
                if (record != null)
                {
                    if (record.State == "Corrupt") return new SlotDecision(false, "the slot record is unreadable: clear it manually with Lidarr stopped");
                    var (liveness, why) = ProcessIdentity.Assess(record, _view);
                    if (liveness != Liveness.Gone)
                        return new SlotDecision(false, $"an earlier fpcalc process ({record.State}) is not proven gone: {why}");
                }

                _current = new ProcessRecord
                {
                    State = "Launching", BootId = _view.BootId(), PidNamespace = _view.PidNamespace(), Exe = executable, SinceUtc = DateTime.UtcNow,
                };
                _save(JsonSerializer.Serialize(_current, Json));
                _inUse = true;
                return new SlotDecision(true, record == null ? "slot free" : "the earlier record's process is proven gone");
            }
        }

        public void Running(int pid)
        {
            lock (_gate)
            {
                if (_current == null) return;
                _current.State = "Running";
                _current.Pid = pid;
                _current.StartTicks = _view.StartTicks(pid) ?? 0;
                _current.Exe = _view.Exe(pid) ?? _current.Exe;
                _save(JsonSerializer.Serialize(_current, Json));
            }
        }

        /// <summary>The process exited and was reaped (or never started): free the slot.</summary>
        public void Finished()
        {
            lock (_gate)
            {
                _current = null;
                _inUse = false;
                _save(null);
            }
        }

        /// <summary>The process did not exit after being killed, or an escaped descendant held its output: fail closed.</summary>
        public void Unresolved(string reason, bool unknownDescendant = false)
        {
            lock (_gate)
            {
                if (_current != null)
                {
                    _current.State = "Unresolved";
                    _current.Reason = reason;
                    _current.UnknownDescendant = unknownDescendant;
                    _save(JsonSerializer.Serialize(_current, Json));
                }

                _current = null;
                _inUse = false;
            }
        }
    }
}
