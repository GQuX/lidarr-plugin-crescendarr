#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Crescendarr.Core.Recordings;

// M31b-2b.2: bounded audio STAGING for fingerprinting (design §3, §10, §11). Inactive: nothing calls it.
//
// Guarantees: the library is only ever opened read-only (File.OpenRead) and only on the single bounded storage worker,
// one chunk per job, each bounded by min(per-chunk deadline, the run's remaining time); a stuck read latches the worker
// (no replacement worker). The worker NEVER touches a staged file: the caller thread writes each chunk into a local
// file under <AppData>/crescendarr-audit/fingerprint/staging (0700 folder, 0600 files, unique random names), so a frozen
// share can never pin a staged file. Every staged file is recorded in the run's reservation record (the ledger) BEFORE
// it is created, and only forgotten AFTER it was deleted. Expected size and modification time are checked before and
// after copying; bytes are admitted against the run budget before each read; abandoned and discarded bytes are counted.
// Mutations happen only in three barrier sites (EnsureStagingFolder, CreateStagedFile, DeleteStagedFile).
namespace NzbDrone.Core.Plugins.Crescendarr
{
    public sealed record StagingCandidate(int TrackFileId, string LibraryPath, long ExpectedSize, long ExpectedModifiedTicks, long CatalogDurationMs);

    /// <summary>A library file's size and modification time as seen by the storage worker.</summary>
    public sealed record LibraryStat(long Size, long ModifiedTicks);

    public enum StagingStatus { Staged, NotInspected, Changed, StorageUnavailable, LedgerFailed, Refused }

    public sealed record StagingResult(StagingStatus Status, string Detail, string? StagedPath = null, ContainerInfo? Container = null, string? AttemptId = null,
        long BytesStaged = 0);

    public sealed class AudioStager
    {
        public const string FolderName = "staging";
        private readonly BoundedProbe _worker;
        private readonly FingerprintSlot _slot;
        private readonly string _folder;
        private readonly Func<StagingCandidate, long, int, byte[]?> _readChunk;
        private readonly Func<string, LibraryStat?> _stat;
        private readonly Func<string, string?> _mountIdentity;

        /// <param name="worker">The single bounded storage worker (all library I/O).</param>
        /// <param name="slot">The run's slot (its record is the staging ledger).</param>
        /// <param name="fingerprintFolder">Crescendarr's state folder + "/fingerprint".</param>
        /// <param name="readChunkForTests">Test seam: replaces the library read (blocking or slow storage). Null in production.</param>
        /// <param name="statForTests">Test seam: replaces the library stat. Null in production.</param>
        /// <param name="mountIdentityForTests">Test seam: replaces the /proc/self/mountinfo lookup. Null in production.</param>
        public AudioStager(BoundedProbe worker, FingerprintSlot slot, string fingerprintFolder,
            Func<string, long, int, byte[]>? readChunkForTests = null, Func<string, LibraryStat?>? statForTests = null, Func<string, string?>? mountIdentityForTests = null)
        {
            _mountIdentity = mountIdentityForTests ?? Disk.MountIdentity;
            _worker = worker;
            _slot = slot;
            _folder = Path.Combine(Path.GetFullPath(fingerprintFolder).TrimEnd('/'), FolderName);
            _readChunk = readChunkForTests != null ? (c, offset, length) => readChunkForTests(c.LibraryPath, offset, length) : ReadLibraryChunk;
            _stat = statForTests ?? StatLibrary;
        }

        public string Folder => _folder;

        public StagingResult Stage(Reservation run, StagingCandidate candidate, StagingBudget budget, int attempt, TimeSpan perChunk, Func<TimeSpan> remaining)
        {
            if (attempt < 0 || attempt > StagingPolicy.MaxPrefixRetries) return new StagingResult(StagingStatus.Refused, "only one prefix retry is allowed");
            var folderProblem = EnsureStagingFolder();
            if (folderProblem != null) return new StagingResult(StagingStatus.Refused, folderProblem);
            budget.Attempt(retry: attempt > 0);

            // Retained space: every file present counts (known or not), before anything is read.
            var retained = RetainedBytes();
            if (retained == null) return new StagingResult(StagingStatus.Refused, "the staging folder cannot be measured");
            if (retained.Value >= StagingPolicy.RetainedQuotaBytes) return new StagingResult(StagingStatus.NotInspected, "retained staging space is at its quota");

            // Before: the file must still be the one the inventory knows.
            var before = Worker(() => _stat(candidate.LibraryPath) ?? Missing, perChunk, remaining);
            if (before.Status != WorkStatus.Completed) return Unavailable(before.Status, "stat before staging");
            if (before.Value!.Size != candidate.ExpectedSize || before.Value.ModifiedTicks != candidate.ExpectedModifiedTicks)
                return new StagingResult(StagingStatus.Changed, "the library file differs from Lidarr's record before staging");

            // Header: identify by content, walk metadata (bounded), keep the bytes for the staged file.
            var header = new MemoryStream();
            ContainerInfo info;
            var want = (int)Math.Min(candidate.ExpectedSize, StagingPolicy.ChunkBytes);
            while (true)
            {
                var read = ReadInto(header, candidate, want - (int)header.Length, budget, perChunk, remaining);
                if (read != null) return read;
                info = AudioContainers.Identify(header.ToArray(), candidate.ExpectedSize);
                if (!info.NeedsMoreHeader) break;
                if (info.AudioStart > StagingPolicy.MaxHeaderBytes || info.AudioStart > candidate.ExpectedSize)
                    return new StagingResult(StagingStatus.NotInspected, "metadata before the audio is too large");
                want = (int)Math.Min(candidate.ExpectedSize, Math.Max(info.AudioStart + 4096, header.Length + StagingPolicy.ChunkBytes));
            }

            if (info.Container == AudioContainer.Unsupported) return new StagingResult(StagingStatus.NotInspected, "unsupported container: " + info.Refusal);
            var prefix = AudioContainers.PrefixBytes(info, candidate.ExpectedSize, candidate.CatalogDurationMs, StagingPolicy.WindowSeconds, attempt);
            if (prefix == null) return new StagingResult(StagingStatus.NotInspected, "too large to stage (256 MiB per file) or no usable duration");
            if (retained.Value + prefix.Value > StagingPolicy.RetainedQuotaBytes)
                return new StagingResult(StagingStatus.NotInspected, "this file would exceed the retained staging quota");

            // Ledger first, then the file.
            var id = Guid.NewGuid().ToString("N");
            var extension = info.Container switch
            {
                AudioContainer.Flac => "flac", AudioContainer.Mp3 => "mp3", AudioContainer.Wav => "wav", AudioContainer.Ogg => "ogg", _ => "m4a",
            };
            var entry = new StagingAttempt { Id = id, FileName = id + "." + extension, State = "Writing" };
            if (!_slot.AddAttempt(run, entry)) return new StagingResult(StagingStatus.LedgerFailed, "the staging attempt could not be recorded; nothing was created");
            var path = Path.Combine(_folder, entry.FileName);
            long written = 0;
            (StagingStatus Status, string Detail)? failure = null;
            var output = CreateStagedFile(path);
            if (output == null) return Discard(run, entry, path, budget, 0, StagingStatus.Refused, "the staged file could not be created");
            try
            {
                var bytes = header.ToArray();
                var first = (int)Math.Min(bytes.Length, prefix.Value);
                output.Write(bytes, 0, first);
                written = first;
                while (written < prefix.Value && failure == null)
                {
                    var length = (int)Math.Min(StagingPolicy.ChunkBytes, prefix.Value - written);
                    if (!budget.TryAdmit(length))
                    {
                        failure = (StagingStatus.NotInspected, "the run's staging-read budget is exhausted");
                        break;
                    }

                    var offset = written;
                    var chunk = Worker(() => _readChunk(candidate, offset, length) ?? SourceChanged, perChunk, remaining);
                    if (chunk.Status != WorkStatus.Completed)
                    {
                        // Unknown bytes count in full: a timed-out read, and a read that returned some bytes and then threw.
                        if (chunk.Status != WorkStatus.WorkerBusy) budget.Abandon(length);
                        var unavailable = Unavailable(chunk.Status, "read during staging");
                        failure = (unavailable.Status, unavailable.Detail);
                        break;
                    }

                    if (ReferenceEquals(chunk.Value, SourceChanged))
                    {
                        budget.Abandon(length);
                        failure = (StagingStatus.Changed, "the opened library file no longer matches Lidarr's record (size or modification time)");
                        break;
                    }

                    budget.Completed(chunk.Value!.Length);
                    if (chunk.Value.Length != length)
                    {
                        failure = (StagingStatus.Changed, "the library file ended early (changed during staging)");
                        break;
                    }

                    output.Write(chunk.Value, 0, chunk.Value.Length);
                    written += chunk.Value.Length;
                }

                if (failure == null) output.Flush(flushToDisk: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failure = (StagingStatus.Refused, "writing the staged file failed: " + error.GetType().Name);
            }
            finally
            {
                // Our (caller-thread) handle is closed BEFORE any discard: the open-file check counts our own descriptors.
                output.Dispose();
            }

            if (failure != null) return Discard(run, entry, path, budget, written, failure.Value.Status, failure.Value.Detail);

            // After: the source must not have changed while it was copied.
            var after = Worker(() => _stat(candidate.LibraryPath) ?? Missing, perChunk, remaining);
            if (after.Status != WorkStatus.Completed) return DiscardStatus(run, entry, path, budget, written, Unavailable(after.Status, "stat after staging"));
            if (after.Value!.Size != candidate.ExpectedSize || after.Value.ModifiedTicks != candidate.ExpectedModifiedTicks)
                return Discard(run, entry, path, budget, written, StagingStatus.Changed, "the library file changed while it was being staged");

            if (info.Container == AudioContainer.Mp4)
            {
                var reference = AudioContainers.Mp4ExternalReference(File.ReadAllBytes(path));
                if (reference != null) return Discard(run, entry, path, budget, written, StagingStatus.NotInspected, reference);
            }

            if (!_slot.UpdateAttempt(run, id, "Ready", written))
                return new StagingResult(StagingStatus.LedgerFailed, "the staged file could not be marked ready (it stays recorded and is cleaned up later)", path, info, id, written);
            return new StagingResult(StagingStatus.Staged, $"{written} bytes staged", path, info, id, written);
        }

        /// <summary>
        /// Delete a staged file of OUR run once nothing holds it, then forget it. False: it is kept (still open somewhere,
        /// unverifiable, or the ledger could not be updated).
        /// </summary>
        public bool Release(Reservation run, string attemptId, IProcView view)
        {
            var entry = run.Record.Attempts.FirstOrDefault(a => a.Id == attemptId);
            if (entry == null) return false;
            if (!DeleteIfUnheld(_folder, entry.FileName, view, _mountIdentity)) return false;
            return _slot.RemoveAttempt(run, attemptId);
        }

        /// <summary>
        /// For <see cref="FingerprintSlot"/>: the retained files of a PROVEN-FINISHED earlier run (its record already
        /// validated). Each listed file is deleted only by its exact recorded name, never by pattern, and only if nothing
        /// holds it. Returns the attempts that could not be released.
        /// </summary>
        public static IReadOnlyList<StagingAttempt> ReleaseRetained(SlotRecord record, string fingerprintFolder, IProcView view)
        {
            var folder = Path.Combine(Path.GetFullPath(fingerprintFolder).TrimEnd('/'), FolderName);
            // Ownership must be VERIFIABLE from here before any file is deleted: a different boot (every process that could
            // hold it is gone), or the same boot AND PID namespace on a procfs without hidepid (the open-file scan can see
            // every process that could hold it). A record cleared by offline recovery across namespaces keeps its files.
            if (OwnershipProblem(record, view) != null) return record.Attempts.ToList();
            return record.Attempts.Where(a => !a.Valid || !DeleteIfUnheld(folder, a.FileName, view, Disk.MountIdentity)).ToList();
        }

        /// <summary>Why the processes that could hold <paramref name="record"/>'s staged files cannot all be seen from here (null: they can).</summary>
        internal static string? OwnershipProblem(SlotRecord record, IProcView view)
        {
            var boot = view.BootId();
            if (boot.Presence != ProcPresence.Present) return "the current boot cannot be identified";
            if (!string.Equals(boot.Value, record.BootId, StringComparison.Ordinal)) return null;
            var ns = view.PidNamespace();
            if (ns.Presence != ProcPresence.Present || !string.Equals(ns.Value, record.PidNamespace, StringComparison.Ordinal))
                return "the staged files were recorded in another PID namespace of this boot";
            var visibility = view.Visibility();
            return visibility.Presence == ProcPresence.Present && !visibility.Value.Restricted ? null : "procfs visibility is restricted or unknown";
        }

        /// <summary>
        /// The staging folder must be on a trusted LOCAL filesystem and on the SAME mount as its parent (the fingerprint
        /// folder, which the slot store already requires to be local), so nothing can be mounted at it. Uses
        /// /proc/self/mountinfo only: the folder itself is never touched, so this cannot stall on storage.
        /// </summary>
        internal static string? MountProblem(string folder, Func<string, string?> mountIdentity)
        {
            var mount = mountIdentity(folder);
            var parent = mountIdentity(Path.GetDirectoryName(folder)!);
            if (mount == null || !FileSlotStore.LocalFilesystems.Contains(mount.Split('|')[0], StringComparer.Ordinal) || !string.Equals(mount, parent, StringComparison.Ordinal))
                return $"the staging folder is not on the fingerprint folder's trusted local filesystem ({mount ?? "mount unknown"})";
            return null;
        }

        private static bool DeleteIfUnheld(string folder, string fileName, IProcView view, Func<string, string?> mountIdentity)
        {
            // Before ANY access to the folder: never touch a staging folder that is (now) on another mount.
            if (MountProblem(folder, mountIdentity) != null) return false;
            var path = Path.Combine(folder, fileName);
            switch (Disk.Probe(path))
            {
                case Disk.PathState.Absent: return true;   // already gone
                case Disk.PathState.File: break;
                default: return false;
            }

            if (Disk.IsLink(path) || Disk.HasLinkInChain(folder, "/")) return false;
            var holders = OpenHolders(path);
            if (holders != 0) return false;   // held, or unverifiable (-1)
            return DeleteStagedFile(path);
        }

        /// <summary>
        /// How many open descriptors refer to <paramref name="path"/> (0 means none; counted per task, so callers test zero):
        /// scans /proc/[pid]/task/[tid]/fd of every live task acting as OUR user (staged
        /// files are 0600 in a 0700 folder, so only our user or root can open them; root is outside this check and is
        /// trusted by assumption, design §11). -1: some same-user process's descriptors could not be read (conservative).
        /// </summary>
        public static int OpenHolders(string path)
        {
            var visibility = LinuxProcView.Instance.Visibility();
            if (visibility.Presence != ProcPresence.Present || visibility.Value.Restricted) return -1;
            var holders = 0;
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out _)) continue;
                IEnumerable<string> tasks;
                try
                {
                    tasks = Directory.EnumerateDirectories(Path.Combine(dir, "task")).ToList();
                }
                catch (Exception error) when (error is DirectoryNotFoundException or FileNotFoundException)
                {
                    continue;   // that process exited while being scanned
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return -1;
                }

                // Per TASK, not per process: a thread may have its own descriptor table (unshare(CLONE_FILES)) and its own
                // filesystem uid (setfsuid), and a thread-group leader that called pthread_exit shows Z while its other
                // threads keep running and holding files; /proc/<pid>/fd then reflects only the exited leader.
                foreach (var task in tasks)
                {
                    try
                    {
                        var status = File.ReadLines(Path.Combine(task, "status")).ToList();
                        // An exited task (zombie or dead) closed its descriptors when it exited; its fd table is unreadable but empty.
                        if (status.FirstOrDefault(l => l.StartsWith("State:", StringComparison.Ordinal)) is string state && (state.Contains("Z (zombie)", StringComparison.Ordinal) ||
                            state.Contains("X (dead)", StringComparison.Ordinal))) continue;
                        var uidLine = status.FirstOrDefault(l => l.StartsWith("Uid:", StringComparison.Ordinal));
                        // Uid: real, effective, saved, filesystem. Files are opened with the FILESYSTEM uid, so only tasks acting
                        // as our user can open our 0600 files. A task whose real uid is ours but which acts as root (sudo and
                        // other setuid programs) is in the trusted-root case; its descriptors are unreadable to us anyway.
                        var parts = uidLine?.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts == null || parts.Length < 5) return -1;
                        if (parts[4] != visibility.Value.Uid.ToString(CultureInfo.InvariantCulture)) continue;
                        foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Combine(task, "fd")))
                            if (string.Equals(new FileInfo(fd).LinkTarget, path, StringComparison.Ordinal)) holders++;
                    }
                    catch (Exception error) when (error is DirectoryNotFoundException or FileNotFoundException)
                    {
                        // That task exited while being scanned.
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        return -1;
                    }
                }
            }

            return holders;
        }

        /// <summary>
        /// Total size of everything in the staging folder (recorded, retained or unknown files). Null: cannot be measured,
        /// including when it holds anything but regular files (a subfolder or symlink could hide bytes from the quota).
        /// </summary>
        private long? RetainedBytes()
        {
            try
            {
                long total = 0;
                foreach (var entry in new DirectoryInfo(_folder).EnumerateFileSystemInfos())
                {
                    if (entry is not FileInfo file || entry.LinkTarget != null) return null;
                    total += file.Length;
                }

                return total;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }

        private StagingResult? ReadInto(MemoryStream header, StagingCandidate candidate, int length, StagingBudget budget, TimeSpan perChunk, Func<TimeSpan> remaining)
        {
            while (length > 0)
            {
                var part = Math.Min(length, StagingPolicy.ChunkBytes);
                if (!budget.TryAdmit(part)) return new StagingResult(StagingStatus.NotInspected, "the run's staging-read budget is exhausted");
                var offset = header.Length;
                var chunk = Worker(() => _readChunk(candidate, offset, part) ?? SourceChanged, perChunk, remaining);
                if (chunk.Status != WorkStatus.Completed)
                {
                    // Unknown bytes count in full: a timed-out read, and a read that returned some bytes and then threw.
                    if (chunk.Status != WorkStatus.WorkerBusy) budget.Abandon(part);
                    return Unavailable(chunk.Status, "header read");
                }

                if (ReferenceEquals(chunk.Value, SourceChanged))
                {
                    budget.Abandon(part);
                    return new StagingResult(StagingStatus.Changed, "the opened library file no longer matches Lidarr's record (size or modification time)");
                }

                budget.Completed(chunk.Value!.Length);
                header.Write(chunk.Value, 0, chunk.Value.Length);
                if (chunk.Value.Length != part) return new StagingResult(StagingStatus.Changed, "the library file ended early");
                length -= part;
            }

            return null;
        }

        private WorkResult<T> Worker<T>(Func<T> job, TimeSpan perChunk, Func<TimeSpan> remaining) where T : class
        {
            var left = remaining();
            if (left <= TimeSpan.Zero) return new WorkResult<T>(WorkStatus.TimedOut, null!, "the run's time budget is exhausted");
            var wait = left < perChunk ? left : perChunk;
            return _worker.RunJob(job, wait, latchOnTimeout: wait >= perChunk);
        }

        /// <summary>Sentinel: the opened handle's own size or modification time differs from Lidarr's record.</summary>
        private static readonly byte[] SourceChanged = new byte[1];

        /// <summary>Sentinel for "not there": never equal to an expected size (sizes are positive).</summary>
        private static readonly LibraryStat Missing = new LibraryStat(-1, -1);

        private static StagingResult Unavailable(WorkStatus status, string what) => status switch
        {
            WorkStatus.Failed => new StagingResult(StagingStatus.StorageUnavailable, $"{what} failed (storage error)"),
            WorkStatus.WorkerBusy => new StagingResult(StagingStatus.StorageUnavailable, $"{what}: the storage worker is still finishing an earlier call"),
            _ => new StagingResult(StagingStatus.StorageUnavailable, $"{what} did not complete in time (unknown, never missing)"),
        };

        private StagingResult DiscardStatus(Reservation run, StagingAttempt entry, string path, StagingBudget budget, long written, StagingResult why) =>
            Discard(run, entry, path, budget, written, why.Status, why.Detail);

        /// <summary>Throw away an attempt: the caller thread's handle is already closed, the worker never held the file.</summary>
        private StagingResult Discard(Reservation run, StagingAttempt entry, string path, StagingBudget budget, long written, StagingStatus status, string detail)
        {
            budget.Discard(written);
            var deleted = DeleteIfUnheld(_folder, entry.FileName, LinuxProcView.Instance, _mountIdentity) && _slot.RemoveAttempt(run, entry.Id);
            return new StagingResult(status, deleted ? detail : detail + " (the partial staged file is kept and recorded for later cleanup)");
        }

        private static LibraryStat? StatLibrary(string path)
        {
            var info = new FileInfo(path);
            return info.Exists ? new LibraryStat(info.Length, info.LastWriteTimeUtc.Ticks) : null;
        }

        /// <summary>
        /// Read-only library access (worker thread only): exactly <paramref name="length"/> bytes at <paramref name="offset"/>,
        /// or fewer at EOF. The OPENED HANDLE itself (not just the path) must have Lidarr's expected size and modification
        /// time, before and after the read: a file replaced or rewritten between chunks is caught even if the path looks
        /// the same before and after the whole copy. Null: the handle does not match.
        /// </summary>
        private static byte[]? ReadLibraryChunk(StagingCandidate candidate, long offset, int length)
        {
            using var stream = File.OpenRead(candidate.LibraryPath);
            bool Matches() => RandomAccess.GetLength(stream.SafeFileHandle) == candidate.ExpectedSize &&
                              File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks == candidate.ExpectedModifiedTicks;
            if (!Matches()) return null;
            stream.Seek(offset, SeekOrigin.Begin);
            var buffer = new byte[length];
            var total = 0;
            while (total < length)
            {
                var read = stream.Read(buffer, total, length - total);
                if (read == 0) break;
                total += read;
            }

            if (!Matches()) return null;
            return total == length ? buffer : buffer[..total];
        }

        // ---- barrier-protected mutation sites ----

        /// <summary>Barrier site: the staging folder (0700, no symlink anywhere on its path).</summary>
        private string? EnsureStagingFolder()
        {
#if CRESCENDARR_AUDIT_BUILD
            AuditBarrier.RequireStatePath(_folder);
#endif
            // Before ANY filesystem access to the folder: a mount at it could stall the calling (Lidarr) thread.
            var mountProblem = MountProblem(_folder, _mountIdentity);
            if (mountProblem != null) return mountProblem;
            try
            {
                if (Disk.HasLinkInChain(Path.GetDirectoryName(_folder)!, "/") || Disk.IsLink(_folder)) return "the staging path traverses a symbolic link";
                if (!Directory.Exists(_folder)) Directory.CreateDirectory(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                var mode = File.GetUnixFileMode(_folder);
                return (mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead)) != 0
                    ? "the staging folder is accessible to other users" : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return "the staging folder cannot be prepared: " + error.GetType().Name;
            }
        }

        /// <summary>Barrier site: a new staged file (never an existing one), 0600.</summary>
        private static FileStream? CreateStagedFile(string path)
        {
#if CRESCENDARR_AUDIT_BUILD
            AuditBarrier.RequireStatePath(path);
#endif
            try
            {
                return new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>Barrier site: delete one staged file by its exact path.</summary>
        private static bool DeleteStagedFile(string path)
        {
#if CRESCENDARR_AUDIT_BUILD
            AuditBarrier.RequireStatePath(path);
#endif
            try
            {
                File.Delete(path);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
