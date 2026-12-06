// Issue #72 (writer prototype only; write-enabled stays NO-GO). Evidence: PR #93. A frozen SMB server leaves the thread
// that touches the library in an uninterruptible kernel wait (D state, CIFS reconnect) for as long as the server is
// frozen, on soft and hard mounts alike, and SIGKILL may not take effect until it returns.
//
// The gate runs a cheap metadata probe (stat + one directory entry) of the library folder on a worker thread with a
// deadline, BEFORE each journal step. SINGLE OWNER: at most one probe exists at any time. Ownership is reserved
// atomically (under one lock) BEFORE the worker is created, and released only by that probe's own completion:
//   - another caller while a probe is reserved (running or stuck) is refused; no replacement worker is ever started;
//   - a probe that misses its deadline stays the owner (the LATCH): every writer action is refused until it returns;
//   - late completion releases ownership; the next caller starts a fresh probe.
// What this does NOT promise: a probe that answered says nothing about the NEXT call (a native import may still block on
// storage that freezes afterwards). Mutation safety comes from the writer reservation and the journal, not from this gate.
namespace NzbDrone.Core.Plugins.Crescendarr
{
    public static class StorageGate
    {
        public static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(20);

        private static readonly object Sync = new object();
        private static Probe? _owner;
        private static int _started;

        /// <summary>Test seam: replaces the metadata probe (returns null when the folder answered, else the failure).</summary>
        internal static Func<string, string?>? ProbeOverride;

        /// <summary>Number of probe workers ever started (tests assert that refused callers start none).</summary>
        public static int StartedWorkers => Volatile.Read(ref _started);

        private sealed class Probe
        {
            public Probe(string folder) => Folder = folder;
            public string Folder { get; }
            public DateTime StartedUtc { get; } = DateTime.UtcNow;
            public bool Done;
            public bool TimedOut;
            public string? Answer;
            public readonly ManualResetEventSlim Finished = new ManualResetEventSlim(false);
        }

        /// <summary>Non-null while a probe that exceeded its deadline is still blocked: every writer action must refuse.</summary>
        public static string? Latched
        {
            get
            {
                lock (Sync)
                {
                    return _owner is { TimedOut: true } stuck
                        ? $"a storage probe of {stuck.Folder} has been blocked since {stuck.StartedUtc:O} (frozen or unreachable storage); no writer action until it returns"
                        : null;
                }
            }
        }

        /// <summary>
        /// True when <paramref name="folder"/> answered a metadata probe within <paramref name="deadline"/>. Otherwise false
        /// with the reason: storage failed, did not answer in time (the latch is then held), or another probe owns the gate.
        /// </summary>
        public static bool Responsive(string folder, TimeSpan deadline, out string why)
        {
            Probe probe;
            lock (Sync)
            {
                if (_owner != null)
                {
                    why = _owner.TimedOut
                        ? $"a storage probe of {_owner.Folder} has been blocked since {_owner.StartedUtc:O} (frozen or unreachable storage); no writer action until it returns"
                        : $"another storage probe of {_owner.Folder} is in progress (single owner)";
                    return false;
                }

                probe = new Probe(folder);
                _owner = probe;
            }

            var worker = new Thread(() => Run(probe)) { IsBackground = true, Name = "crescendarr-storage-gate" };
            Interlocked.Increment(ref _started);
            worker.Start();

            if (!probe.Finished.Wait(deadline))
            {
                lock (Sync)
                {
                    if (!probe.Done)
                    {
                        probe.TimedOut = true;   // remains the owner: the latch
                        why = $"storage did not answer a metadata probe of {folder} within {deadline.TotalSeconds:0} s (frozen or unreachable)";
                        return false;
                    }
                }
            }

            why = string.IsNullOrEmpty(probe.Answer) ? string.Empty : $"storage probe of {folder} failed: {probe.Answer}";
            return string.IsNullOrEmpty(probe.Answer);
        }

        private static void Run(Probe probe)
        {
            string answer;
            try
            {
                answer = ProbeOverride != null ? ProbeOverride(probe.Folder) ?? string.Empty : Metadata(probe.Folder);
            }
            catch (Exception error)
            {
                answer = error.GetType().Name;
            }

            lock (Sync)
            {
                probe.Answer = answer;
                probe.Done = true;
                if (ReferenceEquals(_owner, probe)) _owner = null;   // late completion releases ONLY its own ownership
            }

            probe.Finished.Set();
        }

        private static string Metadata(string folder)
        {
            var attributes = File.GetAttributes(folder);
            if ((attributes & FileAttributes.Directory) == 0) return "not a directory";
            using var entries = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
            entries.MoveNext();
            return string.Empty;
        }
    }
}
