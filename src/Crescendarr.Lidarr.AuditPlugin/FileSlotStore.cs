#nullable enable
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

// M31b-2b.1: the persistent, cross-process ISlotStore (design docs/architecture/m31b2-acoustic-fingerprinting.md §2.4,
// §10). Local AppData only. Nothing in the plugin uses it operationally yet (no fingerprint scan exists).
//
// Exclusion: a lock file that is created once and NEVER deleted or replaced by Crescendarr. It is opened with
// FileShare.None, for which .NET on Linux takes flock(LOCK_EX|LOCK_NB) on the open file description: it excludes every
// other descriptor (other processes AND other FileStreams in this process), is released when the descriptor closes or
// the process dies (including SIGKILL), and is not inherited by child processes (.NET opens files O_CLOEXEC; the lock is
// never held while a process is started anyway). A per-path SemaphoreSlim serialises threads first. After acquiring,
// and again immediately before every mutation, /proc/self/fd/<fd> must still name the lock path (the inode we locked is
// the one at the path). Locking that .NET has disabled (DOTNET_SYSTEM_IO_DISABLEFILELOCKING / System.IO.DisableFileLocking)
// is refused, and an in-process self-test proves a second exclusive open is rejected before the store is trusted.
//
// Records: a JSON envelope {Schema, Version (random 128-bit, never reused: no ABA), PayloadSha256, Payload}, at most
// 64 KiB, written as temp file + fsync + atomic rename. Parent-directory fsync is not available in managed code: after a
// POWER LOSS the previous record may reappear. That is safe here because power loss implies a reboot, and a different
// boot id proves every recorded process gone (§10). A process crash cannot lose a completed rename.
//
// Every mutation lives in a barrier-protected site (OpenLock, WriteRecord, DeleteRecord, RemoveAbandonedPartials); the
// audit scan requires each to call AuditBarrier.RequireStatePath and rejects mutations anywhere else.
namespace NzbDrone.Core.Plugins.Crescendarr
{
    public sealed class FileSlotStore : ISlotStore
    {
        public const int MaxRecordBytes = 64 * 1024;
        public const string LockName = "slot.lock";
        public const string RecordName = "slot.json";
        public static readonly TimeSpan LockWait = TimeSpan.FromSeconds(2);

        /// <summary>Filesystems trusted as local. Anything else (cifs, smb3, nfs, fuse.*, 9p, virtiofs, ceph...) or unknown is refused.</summary>
        public static readonly string[] LocalFilesystems = { "ext2", "ext3", "ext4", "xfs", "btrfs", "zfs", "f2fs", "bcachefs", "jfs", "overlay", "tmpfs" };

        private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);
        private static readonly Regex VersionPattern = new Regex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant);
        private static readonly Regex PartialPattern = new Regex("^slot\\.json\\.partial-[0-9a-f]{32}$", RegexOptions.CultureInvariant);
        private readonly string _folder;
        private readonly string _lockPath;
        private readonly string _recordPath;
        private readonly Func<string, string?> _mountIdentity;
        private string? _mount;

        private FileSlotStore(string folder, Func<string, string?> mountIdentity)
        {
            _folder = folder;
            _mountIdentity = mountIdentity;
            _lockPath = Path.Combine(folder, LockName);
            _recordPath = Path.Combine(folder, RecordName);
        }

        /// <summary>Test seam ONLY: called at each persistence transition (tests crash the process there). Null in production.</summary>
        internal Action<string>? CrashPointForTests { get; set; }

        private sealed class Envelope
        {
            public int Schema { get; set; }
            public string Version { get; set; } = string.Empty;
            public string PayloadSha256 { get; set; } = string.Empty;
            public string Payload { get; set; } = string.Empty;
        }

        /// <summary>
        /// Open the store in <paramref name="folder"/> (Crescendarr's AppData state folder + "/fingerprint"), or refuse with
        /// the reason. Refused: non-Linux; a symlink anywhere on the path; a non-local or unknown filesystem; .NET file
        /// locking disabled; a lock that does not actually exclude a second open; a folder that cannot be prepared.
        /// </summary>
        public static (FileSlotStore? Store, string? Refusal) Open(string folder) => Open(folder, Disk.MountIdentity);

        internal static (FileSlotStore? Store, string? Refusal) Open(string folder, Func<string, string?> mountIdentity)
        {
            if (!OperatingSystem.IsLinux()) return (null, "the persistent slot store is supported on Linux only");
            try
            {
                var full = Path.GetFullPath(folder).TrimEnd('/');
                if (LockingDisabled()) return (null, ".NET file locking is disabled in this process (DOTNET_SYSTEM_IO_DISABLEFILELOCKING / System.IO.DisableFileLocking)");
                var nearest = full;
                while (!Directory.Exists(nearest) && Path.GetDirectoryName(nearest) is string parent && parent != nearest) nearest = parent;
                if (Disk.HasLinkInChain(nearest, "/")) return (null, "the slot store path traverses a symbolic link");
                var identity = mountIdentity(nearest);
                var fsType = identity?.Split('|')[0];
                if (fsType == null || !LocalFilesystems.Contains(fsType, StringComparer.Ordinal))
                    return (null, $"the slot store is not on a trusted local filesystem ({identity ?? "mount unknown"})");
                var store = new FileSlotStore(full, mountIdentity);
                var proof = store.ProveExclusion();
                return proof == null ? (store, null) : (null, proof);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or CrescendarrGuardException)
            {
                return (null, "the slot store could not be prepared: " + error.GetType().Name);
            }
        }

        private static bool LockingDisabled()
        {
            var env = Environment.GetEnvironmentVariable("DOTNET_SYSTEM_IO_DISABLEFILELOCKING");
            if (env != null && (env == "1" || env.Equals("true", StringComparison.OrdinalIgnoreCase))) return true;
            return AppContext.TryGetSwitch("System.IO.DisableFileLocking", out var disabled) && disabled;
        }

        /// <summary>A second exclusive open of the held lock must fail; otherwise locking is not effective here.</summary>
        private string? ProveExclusion()
        {
            using var held = OpenLock(LockWait, create: true);
            if (held == null) return "the slot lock could not be acquired";
            _mount = _mountIdentity(_folder);
            if (_mount == null || !LocalFilesystems.Contains(_mount.Split('|')[0], StringComparer.Ordinal)) return "the slot store folder is not on a trusted local filesystem";
            using var second = OpenLock(TimeSpan.Zero, create: false);
            return second == null ? null : "file locking is not effective on this filesystem (a second exclusive open succeeded)";
        }

        public StoreRead Read()
        {
            var result = Locked(_ => ReadUnlocked(), new StoreRead(StoreReadStatus.Unreadable, null, null, "the slot lock could not be acquired"));
            return result;
        }

        public StoreWrite TryCreate(string text)
        {
            return Locked(held =>
            {
                RemoveAbandonedPartials();
                var current = ReadUnlocked();
                if (current.Status == StoreReadStatus.Present) return new StoreWrite(StoreOutcome.Conflict, null);
                if (current.Status == StoreReadStatus.Unreadable) return new StoreWrite(StoreOutcome.Failed, null);
                return Write(held, text);
            }, new StoreWrite(StoreOutcome.Failed, null));
        }

        public StoreWrite TryReplace(string version, string text)
        {
            return Locked(held =>
            {
                RemoveAbandonedPartials();
                var current = ReadUnlocked();
                if (current.Status == StoreReadStatus.Unreadable) return new StoreWrite(StoreOutcome.Failed, null);
                if (current.Status != StoreReadStatus.Present || !string.Equals(current.Version, version, StringComparison.Ordinal))
                    return new StoreWrite(StoreOutcome.Conflict, null);
                return Write(held, text);
            }, new StoreWrite(StoreOutcome.Failed, null));
        }

        public StoreOutcome TryDelete(string version)
        {
            return Locked(held =>
            {
                RemoveAbandonedPartials();
                var current = ReadUnlocked();
                if (current.Status == StoreReadStatus.Unreadable) return StoreOutcome.Failed;
                if (current.Status != StoreReadStatus.Present || !string.Equals(current.Version, version, StringComparison.Ordinal)) return StoreOutcome.Conflict;
                if (!StillOurs(held)) return StoreOutcome.Failed;
                return DeleteRecord() ? StoreOutcome.Ok : StoreOutcome.Failed;
            }, StoreOutcome.Failed);
        }

        private StoreWrite Write(FileStream held, string text)
        {
            var payload = text ?? string.Empty;
            var envelope = new Envelope
            {
                Schema = 1, Version = Guid.NewGuid().ToString("N"), Payload = payload,
                PayloadSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant(),
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope);
            if (bytes.Length > MaxRecordBytes) return new StoreWrite(StoreOutcome.Failed, null);
            if (!StillOurs(held)) return new StoreWrite(StoreOutcome.Failed, null);
            return WriteRecord(bytes) ? new StoreWrite(StoreOutcome.Ok, envelope.Version) : new StoreWrite(StoreOutcome.Failed, null);
        }

        /// <summary>Absent only on a typed "not found" while the folder itself is there; everything else is unreadable.</summary>
        private StoreRead ReadUnlocked()
        {
            try
            {
                if (Disk.Probe(_folder) != Disk.PathState.Directory) return new StoreRead(StoreReadStatus.Unreadable, null, null, "the store folder is not available");
                var file = new FileInfo(_recordPath);
                if (file.LinkTarget != null) return new StoreRead(StoreReadStatus.Unreadable, null, null, "the record is a symlink");
                switch (Disk.Probe(_recordPath))
                {
                    case Disk.PathState.Absent: return new StoreRead(StoreReadStatus.Empty, null, null, null);
                    case Disk.PathState.Error: return new StoreRead(StoreReadStatus.Unreadable, null, null, "the record cannot be examined");
                    case Disk.PathState.Directory: return new StoreRead(StoreReadStatus.Unreadable, null, null, "the record path is a directory");
                }

                if (file.Length > MaxRecordBytes) return new StoreRead(StoreReadStatus.Unreadable, null, null, "the record is oversized");
                var bytes = File.ReadAllBytes(_recordPath);
                if (bytes.Length > MaxRecordBytes) return new StoreRead(StoreReadStatus.Unreadable, null, null, "the record is oversized");
                Envelope? envelope;
                try { envelope = JsonSerializer.Deserialize<Envelope>(bytes); }
                catch (JsonException) { return new StoreRead(StoreReadStatus.Unreadable, null, null, "the record is not valid JSON (corrupt or truncated)"); }
                if (envelope == null || envelope.Schema != 1 || !VersionPattern.IsMatch(envelope.Version ?? string.Empty) || envelope.Payload == null)
                    return new StoreRead(StoreReadStatus.Unreadable, null, null, "the record envelope is invalid");
                var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(envelope.Payload))).ToLowerInvariant();
                if (!string.Equals(sha, envelope.PayloadSha256, StringComparison.Ordinal)) return new StoreRead(StoreReadStatus.Unreadable, null, null, "the record checksum does not match");
                return new StoreRead(StoreReadStatus.Present, envelope.Payload, envelope.Version, null);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return new StoreRead(StoreReadStatus.Unreadable, null, null, "the record could not be read: " + error.GetType().Name);
            }
        }

        private T Locked<T>(Func<FileStream, T> body, T unavailable)
        {
            var gate = Gates.GetOrAdd(_lockPath, _ => new SemaphoreSlim(1, 1));
            if (!gate.Wait(LockWait)) return unavailable;
            try
            {
                // The storage must still be the one we opened: same mount, folder and lock file present. A vanished mount
                // (and the empty directory beneath it) is never mistaken for "no reservation".
                if (!string.Equals(_mountIdentity(_folder), _mount, StringComparison.Ordinal)) return unavailable;
                using var held = OpenLock(LockWait, create: false);
                if (held == null) return unavailable;
                CrashPointForTests?.Invoke("lock-acquired");
                if (!StillOurs(held)) return unavailable;
                return body(held);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CrescendarrGuardException)
            {
                return unavailable;
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>The locked descriptor still names the lock path (the lock file was not replaced, removed or redirected).</summary>
        private bool StillOurs(FileStream held)
        {
            try
            {
                var fd = held.SafeFileHandle.DangerousGetHandle().ToInt64();
                var target = new FileInfo($"/proc/self/fd/{fd}").LinkTarget;
                return string.Equals(target, _lockPath, StringComparison.Ordinal);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                return false;
            }
        }

        // ---- barrier-protected mutation sites (the audit scan allows filesystem mutators only here) ----

        /// <summary>
        /// Barrier site: take the exclusive lock (bounded retry). Only <see cref="Open"/> may create the folder and the lock
        /// file (<paramref name="create"/>); afterwards both must already exist, so a vanished store is never recreated.
        /// </summary>
        private FileStream? OpenLock(TimeSpan wait, bool create)
        {
#if CRESCENDARR_AUDIT_BUILD
            AuditBarrier.RequireStatePath(_lockPath);
#endif
            if (Disk.IsLink(_folder) || Disk.IsLink(_lockPath)) return null;
            if (create) Directory.CreateDirectory(_folder);
            else if (Disk.Probe(_folder) != Disk.PathState.Directory || Disk.Probe(_lockPath) != Disk.PathState.File) return null;
            var clock = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    return new FileStream(_lockPath, create ? FileMode.OpenOrCreate : FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
                }
                catch (IOException) when (clock.Elapsed < wait)
                {
                    Thread.Sleep(10);
                }
                catch (IOException)
                {
                    return null;
                }
            }
        }

        /// <summary>Barrier site: temp file + fsync + atomic rename over the record.</summary>
        private bool WriteRecord(byte[] bytes)
        {
#if CRESCENDARR_AUDIT_BUILD
            AuditBarrier.RequireStatePath(_recordPath);
#endif
            var temporary = _recordPath + ".partial-" + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }

                CrashPointForTests?.Invoke("temp-written");
                File.Move(temporary, _recordPath, overwrite: true);
                CrashPointForTests?.Invoke("renamed");
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        /// <summary>Barrier site: remove the record (compare-and-swap is checked by the caller under the lock).</summary>
        private bool DeleteRecord()
        {
#if CRESCENDARR_AUDIT_BUILD
            AuditBarrier.RequireStatePath(_recordPath);
#endif
            try
            {
                CrashPointForTests?.Invoke("before-delete");
                File.Delete(_recordPath);
                CrashPointForTests?.Invoke("deleted");
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>
        /// Barrier site: temp files left by a writer that died mid-write. Under the lock no live writer can own one, so
        /// exactly those names (never symlinks, never anything else, at most 64) are removed.
        /// </summary>
        private void RemoveAbandonedPartials()
        {
#if CRESCENDARR_AUDIT_BUILD
            AuditBarrier.RequireStatePath(_recordPath);
#endif
            try
            {
                foreach (var path in Directory.EnumerateFiles(_folder).Where(p => PartialPattern.IsMatch(Path.GetFileName(p))).Take(64).ToList())
                {
                    if (Disk.IsLink(path)) continue;
                    File.Delete(path);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Leftovers are harmless; the next locked operation tries again.
            }
        }
    }
}
