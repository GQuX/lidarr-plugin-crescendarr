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
// Lifecycle (corrective review, 2026-12-05): FIRST-TIME INITIALIZATION and REOPENING are separate operations.
//   Initialize  creates ONLY the store folder itself (its parent must already exist), the lock file and a marker
//               (store.json) holding a random store id. The caller records that id in its own durable configuration.
//   Open        reopens an ESTABLISHED store and never creates anything: folder, lock file and marker must exist, and the
//               marker's id must equal the id the caller recorded. A lost store (vanished AppData mount, deleted folder,
//               a fresh empty folder or a different store substituted in its place) is refused, never re-initialized.
//   OpenReadOnly  for inspection: never creates, never locks, never removes anything.
// Persistent storage only: tmpfs and overlay (a container's writable layer, discarded when the container is recreated)
// are refused for the store because they can vanish while a recorded process survives in the same boot; the store
// folder must also be on the same mount as its parent. See the deployment contract in the design doc (§2.4).
//
// Exclusion: a lock file that is created once and NEVER deleted or replaced by Crescendarr. It is opened with
// FileShare.None, for which .NET on Linux takes flock(LOCK_EX|LOCK_NB) on the open file description: it excludes every
// other descriptor (other processes AND other FileStreams in this process), is released when the descriptor closes or
// the process dies (including SIGKILL), and is not inherited by child processes (.NET opens files O_CLOEXEC; the lock is
// never held while a process is started anyway). A per-path SemaphoreSlim serialises threads first. After acquiring,
// and again immediately before every mutation, the store must still be the one opened: /proc/self/fd/<fd> names the
// lock path, the mount instance (mount ID) is unchanged and the marker still carries this store's id. Locking that .NET
// has disabled (DOTNET_SYSTEM_IO_DISABLEFILELOCKING / System.IO.DisableFileLocking) is refused, and an in-process
// self-test proves a second exclusive open is rejected before the store is trusted.
//
// Scope of the guarantees: they hold against concurrent Crescendarr instances and threads, crashes and SIGKILL, and
// against ordinary storage failures (vanished, replaced or read-only mounts, deleted folders). Deliberate administrative
// tampering by a local user with write access to AppData (hand-edited records, restored old backups, a store copied
// under a different path, mounts stacked between checks) is DETECTED on a best-effort basis only, not prevented.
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
        public const string MarkerName = "store.json";
        public static readonly TimeSpan LockWait = TimeSpan.FromSeconds(2);

        /// <summary>
        /// Local filesystems (never network or FUSE). Suitable for short-lived local files such as staging, which may
        /// legitimately vanish with a container. NOT sufficient for the persistent store: see <see cref="PersistentFilesystems"/>.
        /// </summary>
        public static readonly string[] LocalFilesystems = { "ext2", "ext3", "ext4", "xfs", "btrfs", "zfs", "f2fs", "bcachefs", "jfs", "overlay", "tmpfs" };

        /// <summary>
        /// Filesystems trusted for the persistent store: local AND backed by storage that outlives the process and its
        /// container. tmpfs (memory) and overlay (a container's writable layer) are excluded; anything else (cifs, smb3,
        /// nfs, fuse.*, 9p, virtiofs, ceph...) or unknown is refused.
        /// </summary>
        public static readonly string[] PersistentFilesystems = { "ext2", "ext3", "ext4", "xfs", "btrfs", "zfs", "f2fs", "bcachefs", "jfs" };

        private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);
        private static readonly Regex VersionPattern = new Regex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant);
        private static readonly Regex PartialPattern = new Regex("^slot\\.json\\.partial-[0-9a-f]{32}$", RegexOptions.CultureInvariant);
        private static readonly Regex MarkerPartialPattern = new Regex("^store\\.json\\.partial-[0-9a-f]{32}$", RegexOptions.CultureInvariant);
        private readonly string _folder;
        private readonly string _lockPath;
        private readonly string _recordPath;
        private readonly string _markerPath;
        private readonly Func<string, string?> _mountIdentity;
        private readonly bool _readOnly;
        private string? _mount;

        private FileSlotStore(string folder, Func<string, string?> mountIdentity, bool readOnly)
        {
            _folder = folder;
            _mountIdentity = mountIdentity;
            _readOnly = readOnly;
            _lockPath = Path.Combine(folder, LockName);
            _recordPath = Path.Combine(folder, RecordName);
            _markerPath = Path.Combine(folder, MarkerName);
        }

        /// <summary>The random id written once by <see cref="Initialize(string)"/>; the caller records it and passes it to <see cref="Open(string, string)"/>.</summary>
        public string StoreId { get; private set; } = string.Empty;

        /// <summary>The store folder (full path); consumers check it is the fingerprint folder they were given.</summary>
        public string Folder => _folder;

        /// <summary>True for a store opened by <see cref="OpenReadOnly(string)"/>: every mutation fails without touching the disk.</summary>
        public bool IsReadOnly => _readOnly;

        /// <summary>Test seam ONLY: called at each persistence transition (tests crash the process there). Null in production.</summary>
        internal Action<string>? CrashPointForTests { get; set; }

        private sealed class Envelope
        {
            public int Schema { get; set; }
            public string Version { get; set; } = string.Empty;
            public string PayloadSha256 { get; set; } = string.Empty;
            public string Payload { get; set; } = string.Empty;
        }

        private sealed class Marker
        {
            public int Schema { get; set; }
            public string StoreId { get; set; } = string.Empty;
        }

        /// <summary>
        /// FIRST-TIME initialization of the store in <paramref name="folder"/> (Crescendarr's AppData state folder +
        /// "/fingerprint"). Creates only that folder (never its parents), the lock file and the marker, and returns the new
        /// store with its <see cref="StoreId"/>. Refused when a store already exists there, when the folder holds anything
        /// but an unfinished initialization, and for every reason <see cref="Open(string, string)"/> refuses. The caller must call this
        /// ONLY when its own durable configuration records no store; otherwise it must <see cref="Open(string, string)"/> the recorded id.
        /// </summary>
        public static (FileSlotStore? Store, string? Refusal) Initialize(string folder) => Initialize(folder, Disk.MountInstance);

        /// <summary>
        /// Reopen an ESTABLISHED store. Never creates a folder, lock file or marker. Refused unless the folder, lock file
        /// and a valid marker exist and the marker's id equals <paramref name="expectedStoreId"/>. Pass null only from the
        /// offline recovery tool (an explicit operator action bound to a token and version instead).
        /// </summary>
        public static (FileSlotStore? Store, string? Refusal) Open(string folder, string? expectedStoreId) => Open(folder, expectedStoreId, Disk.MountInstance);

        /// <summary>
        /// Inspection only: validates the established store like <see cref="Open(string, string)"/> but never creates, locks or removes
        /// anything. Reads rely on the atomic rename (a reader sees the old or the new record, never a mix).
        /// </summary>
        public static (FileSlotStore? Store, string? Refusal) OpenReadOnly(string folder) => OpenReadOnly(folder, Disk.MountInstance);

        internal static (FileSlotStore? Store, string? Refusal) Initialize(string folder, Func<string, string?> mountIdentity)
        {
            return Guarded(() =>
            {
                var full = Preflight(folder);
                if (full.Refusal != null) return (null, full.Refusal);
                var path = full.Path!;
                var parent = Path.GetDirectoryName(path);
                if (parent == null || Disk.Probe(parent) != Disk.PathState.Directory)
                    return (null, "the store's parent folder does not exist (Crescendarr's AppData state folder must already be there; it is never recreated)");
                if (Disk.HasLinkInChain(parent, "/")) return (null, "the slot store path traverses a symbolic link");
                var problem = MountProblem(parent, null, mountIdentity);
                if (problem != null) return (null, problem);
                switch (Disk.Probe(path))
                {
                    case Disk.PathState.Absent:
                        break;
                    case Disk.PathState.Directory:
                        if (Disk.IsLink(path)) return (null, "the slot store path traverses a symbolic link");
                        problem = MountProblem(path, parent, mountIdentity);
                        if (problem != null) return (null, problem);
                        if (File.Exists(Path.Combine(path, MarkerName)) || Disk.IsLink(Path.Combine(path, MarkerName)))
                            return (null, "a slot store is already initialized here; reopen it with its recorded id");
                        var names = Directory.EnumerateFileSystemEntries(path).Select(Path.GetFileName).ToList();
                        if (names.Any(n => n != LockName && !MarkerPartialPattern.IsMatch(n ?? string.Empty)))
                            return (null, "the store folder exists and holds files from something other than an unfinished initialization");
                        break;
                    default:
                        return (null, "the store path exists and is not a folder");
                }

                var store = new FileSlotStore(path, mountIdentity, readOnly: false);
                using var held = store.OpenLock(LockWait, create: true);
                if (held == null) return (null, "the slot lock could not be acquired");
                store._mount = mountIdentity(path);
                problem = MountProblem(path, parent, mountIdentity);
                if (problem != null) return (null, problem);
                var exclusion = store.SecondOpenRejected();
                if (exclusion != null) return (null, exclusion);
                if (!store.StillOurs(held)) return (null, "the slot lock file changed while initializing");
                var id = Guid.NewGuid().ToString("N");
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new Marker { Schema = 1, StoreId = id });
                if (!store.WriteRecord(store._markerPath, bytes)) return (null, "the store marker could not be written");
                store.StoreId = id;
                return (store, null);
            });
        }

        internal static (FileSlotStore? Store, string? Refusal) Open(string folder, string? expectedStoreId, Func<string, string?> mountIdentity)
        {
            return Guarded(() =>
            {
                var (store, refusal) = Established(folder, mountIdentity, readOnly: false);
                if (store == null) return (null, refusal);
                if (expectedStoreId != null && !string.Equals(store.StoreId, expectedStoreId, StringComparison.Ordinal))
                    return (null, $"a different slot store is in place (expected {expectedStoreId}, found {store.StoreId}): the recorded store was lost or replaced");
                using var held = store.OpenLock(LockWait, create: false);
                if (held == null) return (null, "the slot lock could not be acquired");
                if (!store.StillOurs(held)) return (null, "the slot lock file changed while opening");
                var exclusion = store.SecondOpenRejected();
                return exclusion == null ? (store, null) : (null, exclusion);
            });
        }

        internal static (FileSlotStore? Store, string? Refusal) OpenReadOnly(string folder, Func<string, string?> mountIdentity) =>
            Guarded(() => Established(folder, mountIdentity, readOnly: true));

        private static (FileSlotStore? Store, string? Refusal) Guarded(Func<(FileSlotStore?, string?)> body)
        {
            if (!OperatingSystem.IsLinux()) return (null, "the persistent slot store is supported on Linux only");
            try
            {
                return body();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or CrescendarrGuardException)
            {
                return (null, "the slot store could not be prepared: " + error.GetType().Name);
            }
        }

        private static (string? Path, string? Refusal) Preflight(string folder)
        {
            if (LockingDisabled()) return (null, ".NET file locking is disabled in this process (DOTNET_SYSTEM_IO_DISABLEFILELOCKING / System.IO.DisableFileLocking)");
            return (Path.GetFullPath(folder).TrimEnd('/'), null);
        }

        /// <summary>The validation shared by Open and OpenReadOnly. Creates nothing and takes no lock.</summary>
        private static (FileSlotStore? Store, string? Refusal) Established(string folder, Func<string, string?> mountIdentity, bool readOnly)
        {
            var full = Preflight(folder);
            if (full.Refusal != null && !readOnly) return (null, full.Refusal);
            var path = full.Path ?? Path.GetFullPath(folder).TrimEnd('/');
            var parent = Path.GetDirectoryName(path);
            if (Disk.Probe(path) != Disk.PathState.Directory)
                return (null, "no established slot store here (the folder is missing: if a store existed, its storage was lost; it is never recreated)");
            if (parent == null || Disk.HasLinkInChain(path, "/")) return (null, "the slot store path traverses a symbolic link");
            var problem = MountProblem(path, parent, mountIdentity);
            if (problem != null) return (null, problem);
            var store = new FileSlotStore(path, mountIdentity, readOnly) { _mount = mountIdentity(path) };
            if (Disk.IsLink(store._lockPath) || Disk.Probe(store._lockPath) != Disk.PathState.File)
                return (null, "the store folder has no lock file: it is not an established slot store");
            var marker = store.ReadMarker();
            if (marker == null) return (null, "the store folder has no valid marker: it is not an established slot store (or initialization never finished)");
            store.StoreId = marker;
            return (store, null);
        }

        /// <summary>
        /// The store folder must be on a persistent local filesystem and, when <paramref name="parent"/> is given, on the
        /// same mount as its parent (a separate mount at the store folder could vanish on its own).
        /// </summary>
        private static string? MountProblem(string folder, string? parent, Func<string, string?> mountIdentity)
        {
            var identity = mountIdentity(folder);
            var fsType = identity?.Split('|')[0];
            if (fsType == null || !PersistentFilesystems.Contains(fsType, StringComparer.Ordinal))
                return $"the slot store is not on a trusted persistent local filesystem ({identity ?? "mount unknown"}; tmpfs and container overlay layers are not persistent)";
            if (parent != null && !string.Equals(identity, mountIdentity(parent), StringComparison.Ordinal))
                return "the slot store folder is a separate mount from its parent (it must live on the AppData volume itself)";
            return null;
        }

        private static bool LockingDisabled()
        {
            var env = Environment.GetEnvironmentVariable("DOTNET_SYSTEM_IO_DISABLEFILELOCKING");
            if (env != null && (env == "1" || env.Equals("true", StringComparison.OrdinalIgnoreCase))) return true;
            return AppContext.TryGetSwitch("System.IO.DisableFileLocking", out var disabled) && disabled;
        }

        /// <summary>While the lock is held, a second exclusive open must fail; otherwise locking is not effective here.</summary>
        private string? SecondOpenRejected()
        {
            using var second = OpenLock(TimeSpan.Zero, create: false);
            return second == null ? null : "file locking is not effective on this filesystem (a second exclusive open succeeded)";
        }

        /// <summary>The marker's store id, or null if it is missing, a symlink, oversized or malformed.</summary>
        private string? ReadMarker()
        {
            try
            {
                if (Disk.IsLink(_markerPath) || Disk.Probe(_markerPath) != Disk.PathState.File) return null;
                if (new FileInfo(_markerPath).Length > 1024) return null;
                var marker = JsonSerializer.Deserialize<Marker>(File.ReadAllBytes(_markerPath));
                return marker != null && marker.Schema == 1 && VersionPattern.IsMatch(marker.StoreId ?? string.Empty) ? marker.StoreId : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }

        public StoreRead Read()
        {
            var unavailable = new StoreRead(StoreReadStatus.Unreadable, null, null, "the slot store is unavailable (lock, mount or marker changed)");
            if (_readOnly) return SameStorage() ? ReadUnlocked() : unavailable;
            return Locked(_ => ReadUnlocked(), unavailable);
        }

        public StoreWrite TryCreate(string text)
        {
            if (_readOnly) return new StoreWrite(StoreOutcome.Failed, null);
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
            if (_readOnly) return new StoreWrite(StoreOutcome.Failed, null);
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
            if (_readOnly) return StoreOutcome.Failed;
            return Locked(held =>
            {
                RemoveAbandonedPartials();
                var current = ReadUnlocked();
                if (current.Status == StoreReadStatus.Unreadable) return StoreOutcome.Failed;
                if (current.Status != StoreReadStatus.Present || !string.Equals(current.Version, version, StringComparison.Ordinal)) return StoreOutcome.Conflict;
                if (!StillValid(held)) return StoreOutcome.Failed;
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
            if (!StillValid(held)) return new StoreWrite(StoreOutcome.Failed, null);
            return WriteRecord(_recordPath, bytes) ? new StoreWrite(StoreOutcome.Ok, envelope.Version) : new StoreWrite(StoreOutcome.Failed, null);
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
                // The storage must still be the one we opened: same mount instance, folder, lock file and marker. A
                // vanished or replaced mount (and the empty directory beneath it) is never mistaken for "no reservation".
                if (!SameStorage()) return unavailable;
                using var held = OpenLock(LockWait, create: false);
                if (held == null) return unavailable;
                CrashPointForTests?.Invoke("lock-acquired");
                if (!StillValid(held)) return unavailable;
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

        /// <summary>Same mount instance (mount ID included) and the same store id in the marker as when opened.</summary>
        private bool SameStorage() =>
            _mount != null && string.Equals(_mountIdentity(_folder), _mount, StringComparison.Ordinal)
            && string.Equals(ReadMarker(), StoreId, StringComparison.Ordinal);

        /// <summary>Checked under the lock immediately before every mutation.</summary>
        private bool StillValid(FileStream held) => StillOurs(held) && SameStorage();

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
        /// Barrier site: take the exclusive lock (bounded retry). Only <see cref="Initialize(string)"/> may create the folder
        /// (never its parents) and the lock file (<paramref name="create"/>); afterwards both must already exist, so a
        /// vanished store is never recreated.
        /// </summary>
        private FileStream? OpenLock(TimeSpan wait, bool create)
        {
#if CRESCENDARR_AUDIT_BUILD
            AuditBarrier.RequireStatePath(_lockPath);
#endif
            if (_readOnly) return null;
            if (Disk.IsLink(_folder) || Disk.IsLink(_lockPath)) return null;
            if (create)
            {
                var parent = Path.GetDirectoryName(_folder);
                if (parent == null || Disk.Probe(parent) != Disk.PathState.Directory) return null;
                if (Disk.Probe(_folder) == Disk.PathState.Absent) Directory.CreateDirectory(_folder);
            }
            else if (Disk.Probe(_folder) != Disk.PathState.Directory || Disk.Probe(_lockPath) != Disk.PathState.File)
            {
                return null;
            }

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

        /// <summary>Barrier site: temp file + fsync + atomic rename over the record (or, once, the marker).</summary>
        private bool WriteRecord(string target, byte[] bytes)
        {
#if CRESCENDARR_AUDIT_BUILD
            AuditBarrier.RequireStatePath(target);
#endif
            if (_readOnly || (target != _recordPath && target != _markerPath)) return false;
            var temporary = target + ".partial-" + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }

                CrashPointForTests?.Invoke("temp-written");
                File.Move(temporary, target, overwrite: target == _recordPath);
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
            if (_readOnly) return false;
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
            if (_readOnly) return;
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
