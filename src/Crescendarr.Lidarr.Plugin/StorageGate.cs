// Issue #72 (writer prototype only; write-enabled stays NO-GO). Evidence: PR #93, 12/12 runs. A frozen SMB server leaves
// the thread that touches the library in an uninterruptible kernel wait (D state, CIFS reconnect) for as long as the
// server is frozen, on soft and hard mounts alike, and SIGKILL may not take effect until it returns. The first frozen call
// was the writer's OWN storage examination before the next journal step.
//
// The gate runs a cheap metadata probe (stat + one directory entry) of the library folder on a separate worker thread
// with a deadline, BEFORE each journal step:
//   - answered in time: the step proceeds (a freeze that begins after the probe can still block; see the design doc);
//   - no answer: the step is not taken, and the operation returns StorageUnavailable (durable, non-terminal, album
//     blocked), so the import command returns instead of hanging;
//   - LATCH: while a probe thread that timed out has not returned, the process refuses every new writer operation and
//     every recovery. A stuck kernel wait is never abandoned and retried from a second thread.
// The deadline does not distinguish "slow" from "frozen" for the probe itself; it is deliberately metadata-only so that a
// responsive NAS answers in milliseconds.
namespace NzbDrone.Core.Plugins.Crescendarr
{
    public static class StorageGate
    {
        public static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(20);

        private static readonly object Sync = new object();
        private static Thread? _stuck;
        private static string? _stuckPath;
        private static DateTime _stuckSinceUtc;

        /// <summary>Non-null while a probe that exceeded its deadline is still blocked: every writer action must refuse.</summary>
        public static string? Latched
        {
            get
            {
                lock (Sync)
                {
                    if (_stuck == null) return null;
                    if (!_stuck.IsAlive)
                    {
                        _stuck = null;
                        return null;
                    }

                    return $"a storage probe of {_stuckPath} has been blocked since {_stuckSinceUtc:O} (frozen or unreachable storage); no writer action until it returns";
                }
            }
        }

        /// <summary>
        /// True when <paramref name="folder"/> answered a metadata probe within <paramref name="deadline"/>. Otherwise false
        /// with the reason; when the probe is still blocked the latch is set.
        /// </summary>
        public static bool Responsive(string folder, TimeSpan deadline, out string why)
        {
            var latched = Latched;
            if (latched != null)
            {
                why = latched;
                return false;
            }

            string? answer = null;
            var worker = new Thread(() =>
            {
                try
                {
                    var attributes = File.GetAttributes(folder);
                    if ((attributes & FileAttributes.Directory) == 0)
                    {
                        answer = "not a directory";
                        return;
                    }

                    using var entries = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
                    entries.MoveNext();
                    answer = string.Empty;
                }
                catch (Exception error)
                {
                    answer = error.GetType().Name;
                }
            })
            {
                IsBackground = true,
                Name = "crescendarr-storage-gate",
            };
            worker.Start();
            if (!worker.Join(deadline))
            {
                lock (Sync)
                {
                    _stuck = worker;
                    _stuckPath = folder;
                    _stuckSinceUtc = DateTime.UtcNow;
                }

                why = $"storage did not answer a metadata probe of {folder} within {deadline.TotalSeconds:0} s (frozen or unreachable)";
                return false;
            }

            why = string.IsNullOrEmpty(answer) ? string.Empty : $"storage probe of {folder} failed: {answer}";
            return string.IsNullOrEmpty(answer);
        }
    }
}
