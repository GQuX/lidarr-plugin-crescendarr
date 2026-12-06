// Writer ownership (integration of W1 and #72; writer prototype only; write-enabled stays NO-GO).
// Design: docs/architecture/writer-ownership.md.
//
// SUPPORTED DEPLOYMENT: ONE Lidarr host manages a library. The reservation is the LIVENESS part of writer ownership on
// that host: an exclusive OS lock on <AppData>/crescendarr-writer/writer.lock, held for the whole duration of every
// mutation-capable command (import, cycle, recovery, propose, approve, journal re-initialization).
//   - It lives on Lidarr's own persistent LOCAL AppData, never on the library share: its semantics do not depend on
//     SMB/CIFS byte-range or flock emulation, and taking or releasing it cannot block on a frozen NAS.
//   - Refused (before any filesystem write) when .NET file locking is disabled (DOTNET_SYSTEM_IO_DISABLEFILELOCKING or the
//     System.IO.DisableFileLocking switch), when AppData is reached through a link, or when AppData is on a network or
//     unknown filesystem.
//   - Removal or replacement of the lock file while held is detected through the held descriptor (/proc/self/fd/N shows
//     "(deleted)" or another path): the reservation is then INVALID and every journal step stops.
// The lock is released by the OS when its process ends; it is never the durable record. The DURABLE part is the journal:
// an unresolved operation blocks every new operation for whoever holds the lock next (see UnresolvedOperations). A second
// HOST is not excluded by this lock; it is refused by W1's instance-bound journal identity (one instance owns a journal).
using System.Text;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public sealed class WriterReservation : IDisposable
    {
        private static readonly object Sync = new object();
        private static WriterReservation? _held;
        private static readonly string[] NetworkFileSystems =
            { "cifs", "smb3", "smbfs", "nfs", "nfs4", "9p", "glusterfs", "ceph", "afs", "davfs", "fuse.sshfs", "fuse.rclone", "fuse.s3fs", "fuse.glusterfs" };

        private readonly FileStream _stream;
        private readonly string _path;

        private WriterReservation(FileStream stream, string path, string purpose)
        {
            _stream = stream;
            _path = path;
            Purpose = purpose;
        }

        public string Purpose { get; }

        /// <summary>The reservation held by this process, if any.</summary>
        public static WriterReservation? Current
        {
            get { lock (Sync) return _held; }
        }

        public static string LockPath(string appData) => Path.Combine(appData, JournalRoot.MarkerFolder, "writer.lock");

        public static string OwnerPath(string appData) => Path.Combine(appData, JournalRoot.MarkerFolder, "writer.owner");

        /// <summary>
        /// ALLOWLIST of supported persistent local filesystems for Lidarr's AppData. Anything else (network, FUSE, overlay or
        /// tmpfs container layers, unknown) is refused: the reservation and the journal marker must survive restarts locally.
        /// </summary>
        private static readonly string[] SupportedLocalFileSystems = { "ext2", "ext3", "ext4", "xfs", "btrfs", "zfs", "f2fs" };

        public static bool IsSupportedLocalFileSystem(string? fsType) =>
            fsType != null && SupportedLocalFileSystems.Contains(fsType, StringComparer.OrdinalIgnoreCase);

        public static bool IsNetworkFileSystem(string? fsType) => !IsSupportedLocalFileSystem(fsType);

        public static bool FileLockingDisabled() =>
            Environment.GetEnvironmentVariable("DOTNET_SYSTEM_IO_DISABLEFILELOCKING") is { } value && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase)) ||
            AppContext.TryGetSwitch("System.IO.DisableFileLocking", out var disabled) && disabled;

        /// <summary>The reservation, or null with the reason. Every precondition is checked BEFORE any filesystem write.</summary>
        public static WriterReservation? TryAcquire(string appData, string purpose, out string why)
        {
            lock (Sync)
            {
                if (_held != null)
                {
                    why = $"the writer reservation is already held in this process ({_held.Purpose})";
                    return null;
                }

                if (FileLockingDisabled())
                {
                    why = ".NET file locking is disabled (DOTNET_SYSTEM_IO_DISABLEFILELOCKING / System.IO.DisableFileLocking): writer exclusion cannot be guaranteed";
                    return null;
                }

                var appDataFull = Path.GetFullPath(appData);
                var folder = Path.Combine(appDataFull, JournalRoot.MarkerFolder);
                if (!Path.IsPathFullyQualified(appData) || Disk.Probe(appDataFull) != Disk.PathState.Directory || Disk.HasLinkInChain(folder, appDataFull))
                {
                    why = "Lidarr's AppData is not a plain local directory (or the reservation folder is reached through a link)";
                    return null;
                }

                var mount = Disk.MountIdentity(appDataFull);
                var fsType = mount?.Split('|')[0];
                if (IsNetworkFileSystem(fsType))
                {
                    why = $"Lidarr's AppData is not on a supported persistent local filesystem ({fsType ?? "unknown"}; supported: {string.Join(", ", SupportedLocalFileSystems)})";
                    return null;
                }

                var path = LockPath(appDataFull);
                FileStream stream;
                try
                {
                    Directory.CreateDirectory(folder);
                    if (Disk.Probe(path) is not (Disk.PathState.Absent or Disk.PathState.File) || Disk.HasLinkInChain(path, appDataFull))
                    {
                        why = "the writer reservation file is not a regular file";
                        return null;
                    }

                    stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException error)
                {
                    why = $"another Lidarr process holds the writer reservation ({Holder(OwnerPath(appDataFull))}; {error.GetType().Name})";
                    return null;
                }
                catch (UnauthorizedAccessException error)
                {
                    why = "the writer reservation cannot be taken: " + error.GetType().Name;
                    return null;
                }

                var reservation = new WriterReservation(stream, path, purpose);
                if (!reservation.Valid(out why))
                {
                    stream.Dispose();
                    return null;
                }

                try
                {
                    File.WriteAllText(OwnerPath(appDataFull), $"pid={Environment.ProcessId} host={Environment.MachineName} purpose={purpose} utc={DateTime.UtcNow:O}\n");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Diagnostics only; the lock itself is what matters.
                }

                _held = reservation;
                why = string.Empty;
                return reservation;
            }
        }

        /// <summary>
        /// True while the held descriptor still IS the lock file at its path (not removed, not replaced). Checked before every
        /// journal step; a lost reservation stops the run without writing.
        /// </summary>
        public bool Valid(out string why)
        {
            try
            {
                if (_stream.SafeFileHandle.IsClosed)
                {
                    why = "the writer reservation was released";
                    return false;
                }

                if (OperatingSystem.IsLinux())
                {
                    var fd = _stream.SafeFileHandle.DangerousGetHandle().ToInt64();
                    var target = new FileInfo($"/proc/self/fd/{fd}").LinkTarget;
                    if (target == null || !string.Equals(target, _path, StringComparison.Ordinal))
                    {
                        why = $"the writer reservation file was removed or replaced while held ({target ?? "unknown"})";
                        return false;
                    }
                }

                if (Disk.Probe(_path) != Disk.PathState.File)
                {
                    why = "the writer reservation file is gone";
                    return false;
                }

                why = string.Empty;
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                why = "the writer reservation cannot be verified: " + error.GetType().Name;
                return false;
            }
        }

        private static string Holder(string path)
        {
            try
            {
                var text = File.ReadAllText(path);
                return "holder: " + (text.Length > 256 ? text[..256] : text).Trim();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return "holder unknown";
            }
        }

        public void Dispose()
        {
            lock (Sync)
            {
                _stream.Dispose();
                if (ReferenceEquals(_held, this)) _held = null;
            }
        }
    }
}
