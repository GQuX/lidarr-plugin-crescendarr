// Writer ownership (integration of W1 and #72; writer prototype only; write-enabled stays NO-GO).
// Design: docs/architecture/writer-ownership.md.
//
// LIVENESS part of the writer reservation: an exclusive OS lock on <root>/crescendarr/writer.lock, held by the command
// that may mutate (import, cycle, recovery, propose, approve, journal re-initialization) for its whole duration. It sits
// on the same storage as the journal, so every Lidarr process that uses this library root contends for the same lock.
// The lock is released by the OS when its process ends; it is therefore NEVER the durable record. The DURABLE part is the
// journal itself: an unresolved operation blocks every new operation until recovery completes it or an operator resolves
// it, whoever holds the lock next. Nothing is cleared because a deadline expired or another Lidarr instance started.
//
// Limits (documented, tested where possible): .NET implements FileShare.None on Unix with advisory flock(2). That is
// proven here between processes on one host for local filesystems; across HOSTS on SMB/CIFS it depends on the mount's
// lock support and is NOT relied upon: a second host with its own AppData is stopped by W1 (operations present but no
// matching marker -> Unreadable).
using System.Text;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public sealed class WriterReservation : IDisposable
    {
        private static readonly object Sync = new object();
        private static WriterReservation? _held;
        private readonly FileStream _stream;

        private WriterReservation(FileStream stream, string purpose)
        {
            _stream = stream;
            Purpose = purpose;
        }

        public string Purpose { get; }

        public static string LockPath(string root) => Path.Combine(root, "crescendarr", "writer.lock");

        /// <summary>Diagnostics only (who holds the lock); a separate, unlocked file because the lock file itself is flocked.</summary>
        public static string OwnerPath(string root) => Path.Combine(root, "crescendarr", "writer.owner");

        /// <summary>The reservation, or null with the reason (held by this process or by another process, or unsafe path).</summary>
        public static WriterReservation? TryAcquire(string root, string purpose, out string why)
        {
            lock (Sync)
            {
                if (_held != null)
                {
                    why = $"the writer reservation is already held in this process ({_held.Purpose})";
                    return null;
                }

                var folder = Path.Combine(root, "crescendarr");
                var path = LockPath(root);
                if (!Disk.IsUnder(root, Path.GetFullPath(folder)) || Disk.HasLinkInChain(folder, root) || Disk.HasLinkInChain(path, root))
                {
                    why = "the writer reservation path traverses a link or escapes the root";
                    return null;
                }

                FileStream stream;
                try
                {
                    Directory.CreateDirectory(folder);
                    stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException error)
                {
                    why = $"another Lidarr process holds the writer reservation ({Holder(OwnerPath(root))}; {error.GetType().Name})";
                    return null;
                }
                catch (UnauthorizedAccessException error)
                {
                    why = "the writer reservation cannot be taken: " + error.GetType().Name;
                    return null;
                }

                try
                {
                    if (!Disk.HasLinkInChain(OwnerPath(root), root))
                        File.WriteAllText(OwnerPath(root), $"pid={Environment.ProcessId} host={Environment.MachineName} purpose={purpose} utc={DateTime.UtcNow:O}\n");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Diagnostics only; the lock itself is what matters.
                }

                _held = new WriterReservation(stream, purpose);
                why = string.Empty;
                return _held;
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
