// M31a: bounded, isolated filesystem availability probing (design §8, issue #72).
// A kernel CIFS call against a frozen SMB server can block for many minutes and cannot be cancelled or killed safely.
// So every stat runs on ONE dedicated background thread, created once per process. Callers only WAIT on it with a deadline.
// If a probe overruns, the worker is "stuck": the thread is abandoned (never killed, never duplicated) and every later
// probe answers Unavailable immediately until the stuck call returns. A frozen share therefore costs at most one blocked
// thread and never blocks the caller beyond its deadline. Unavailable always means UNKNOWN, never absent.
// No Lidarr dependency, so it is unit-tested with an injected blocking probe.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public enum ProbeAnswer { Available, Missing, SizeMismatch, ReachedThroughLink, Unavailable, NotProbed }

    public sealed record ProbeRequest(int Id, string Path, long ExpectedSize, string Root);

    /// <param name="Roots">Beta 2: the root-folder outcome this run actually decided for each root of its requests.</param>
    public sealed record ProbeReport(IReadOnlyDictionary<int, ProbeAnswer> Answers, IReadOnlyList<string> Notes, bool WorkerStuck, int Performed,
        IReadOnlyDictionary<string, ProbeAnswer>? Roots = null);

    /// <summary>M31b: outcome of one arbitrary storage job on the shared worker.</summary>
    public enum WorkStatus { Completed, TimedOut, WorkerBusy, WorkerStuck, Failed }

    public sealed record WorkResult<T>(WorkStatus Status, T Value, string Error);

    public sealed class BoundedProbe
    {
        public static readonly BoundedProbe Shared = new BoundedProbe(DefaultRootProbe, DefaultFileProbe);

        /// <summary>No probe is started with less time than this left: it could not finish and would only leave queued I/O.</summary>
        public static readonly TimeSpan MinimumSlice = TimeSpan.FromMilliseconds(50);

        private readonly Func<string, ProbeAnswer> _rootProbe;
        private readonly Func<ProbeRequest, ProbeAnswer> _fileProbe;
        private readonly BlockingCollection<Job> _jobs = new BlockingCollection<Job>();
        private readonly object _gate = new object();
        private Thread _worker;
        private Job _running;
        private Job _pending;
        private int _threadsCreated;

        public BoundedProbe(Func<string, ProbeAnswer> rootProbe, Func<ProbeRequest, ProbeAnswer> fileProbe)
        {
            _rootProbe = rootProbe;
            _fileProbe = fileProbe;
        }

        /// <summary>How many worker threads this instance ever created (tests assert it stays 1).</summary>
        public int ThreadsCreated => _threadsCreated;

        /// <summary>True while a previous probe is still blocked in the filesystem.</summary>
        public bool Stuck
        {
            get { lock (_gate) return _running != null && _running.Overdue; }
        }

        public ProbeReport Run(IReadOnlyCollection<ProbeRequest> requests, TimeSpan perProbe, TimeSpan total, int budget)
        {
            var answers = requests.ToDictionary(r => r.Id, _ => ProbeAnswer.NotProbed);
            var notes = new List<string>();
            var clock = Stopwatch.StartNew();
            var performed = 0;
            if (Stuck)
            {
                foreach (var r in requests) answers[r.Id] = ProbeAnswer.Unavailable;
                notes.Add("a previous storage call is still blocked; nothing was probed and every copy is treated as unknown");
                return new ProbeReport(answers, notes, true, 0,
                    requests.Select(r => r.Root).Distinct(StringComparer.Ordinal).ToDictionary(r => r, _ => ProbeAnswer.Unavailable, StringComparer.Ordinal));
            }

            var roots = new Dictionary<string, ProbeAnswer>(StringComparer.Ordinal);
            foreach (var group in requests.GroupBy(r => r.Root, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var remaining = total - clock.Elapsed;
                var root = remaining < MinimumSlice ? ProbeAnswer.NotProbed : Execute(() => _rootProbe(group.Key), Min(perProbe, remaining), perProbe, out _);
                roots[group.Key] = root;
                if (root != ProbeAnswer.Available)
                {
                    foreach (var r in group) answers[r.Id] = root == ProbeAnswer.NotProbed ? ProbeAnswer.NotProbed : ProbeAnswer.Unavailable;
                    notes.Add($"root folder {group.Key}: {(root == ProbeAnswer.NotProbed ? "not probed (time budget)" : "not reachable")}; its copies are unknown, never treated as absent");
                    if (Stuck) break;
                    continue;
                }

                foreach (var r in group.OrderBy(r => r.Id))
                {
                    if (Stuck)
                    {
                        answers[r.Id] = ProbeAnswer.Unavailable;
                        continue;
                    }

                    var left = total - clock.Elapsed;
                    if (performed >= budget || left < MinimumSlice) break;
                    answers[r.Id] = Execute(() => _fileProbe(r), Min(perProbe, left), perProbe, out var completed);
                    if (completed) performed++;
                    else if (answers[r.Id] == ProbeAnswer.NotProbed) break;   // budget-cut or worker still busy: stop issuing I/O
                }

                if (Stuck)
                {
                    notes.Add($"a storage call under {group.Key} did not return within {perProbe.TotalSeconds:0.#} s; probing stopped and remaining copies are unknown");
                    foreach (var r in requests.Where(r => answers[r.Id] == ProbeAnswer.NotProbed)) answers[r.Id] = ProbeAnswer.Unavailable;
                    break;
                }
            }

            if (answers.Values.Any(a => a == ProbeAnswer.NotProbed))
                notes.Add($"{answers.Values.Count(a => a == ProbeAnswer.NotProbed)} cop(ies) not probed (budget {budget} stats / {total.TotalSeconds:0} s): treated as unknown");
            return new ProbeReport(answers, notes, Stuck, performed, roots);
        }

        /// <summary>
        /// Beta 2: the current state of each root folder (one bounded stat-only call per root, on the same worker and with
        /// the same rules as <see cref="Run"/>). Anything but Available (unreachable, timed out, not probed in the time
        /// budget, worker stuck) means the root's storage is not known to be available in this run.
        /// </summary>
        public IReadOnlyDictionary<string, ProbeAnswer> ProbeRoots(IEnumerable<string> roots, TimeSpan perProbe, TimeSpan total)
        {
            var result = new Dictionary<string, ProbeAnswer>(StringComparer.Ordinal);
            var clock = Stopwatch.StartNew();
            foreach (var root in roots.Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal))
            {
                var remaining = total - clock.Elapsed;
                result[root] = Stuck ? ProbeAnswer.Unavailable
                    : remaining < MinimumSlice ? ProbeAnswer.NotProbed
                    : Execute(() => _rootProbe(root), Min(perProbe, remaining), perProbe, out _);
            }

            return result;
        }

        /// <summary>
        /// Beta 2: the roots whose storage is NOT confirmed available in this run, combining BOTH root checks: the pre-check
        /// of every root (<see cref="ProbeRoots"/>) and the root outcomes the window probe decided itself. A root that passed
        /// the first check but failed the second is unavailable; after a stuck worker every root is. Earlier observations
        /// of files on these roots must not support current availability.
        /// </summary>
        public static IReadOnlySet<string> UnavailableRoots(IEnumerable<string> roots, IReadOnlyDictionary<string, ProbeAnswer> preCheck, ProbeReport window)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            foreach (var root in roots)
            {
                var first = preCheck.TryGetValue(root, out var a) ? a : ProbeAnswer.NotProbed;
                var second = window.Roots != null && window.Roots.TryGetValue(root, out var b) ? b : ProbeAnswer.Available;   // not in the window: only the pre-check applies
                if (window.WorkerStuck || first != ProbeAnswer.Available || second != ProbeAnswer.Available) result.Add(root);
            }

            return result;
        }

        /// <summary>
        /// Waits at most <paramref name="timeout"/>. A probe is only ever queued to an IDLE worker, so nothing piles up behind an
        /// unfinished call. Only a probe that overran the full per-probe timeout latches the worker as stuck; one cut short by
        /// the run's total budget is NotProbed (unknown; the worker finishes it and becomes idle again).
        /// </summary>
        private ProbeAnswer Execute(Func<ProbeAnswer> probe, TimeSpan timeout, TimeSpan perProbe, out bool completed)
        {
            var result = Run(() => (object)probe(), timeout, latchOnTimeout: timeout >= perProbe);
            completed = result.Status == WorkStatus.Completed;
            return result.Status switch
            {
                WorkStatus.Completed => (ProbeAnswer)result.Value,
                WorkStatus.WorkerBusy => ProbeAnswer.NotProbed,
                WorkStatus.TimedOut when timeout < perProbe => ProbeAnswer.NotProbed,
                _ => ProbeAnswer.Unavailable,
            };
        }

        /// <summary>
        /// M31b: one storage job (for example a tag read) on the SAME single worker, with the same rules as a probe: queued only
        /// to an idle worker, waited for at most <paramref name="timeout"/>, and an overrun latches the worker as stuck so no
        /// further storage call is issued until it returns. Never throws; a job exception is reported as Failed.
        /// </summary>
        public WorkResult<T> RunJob<T>(Func<T> work, TimeSpan timeout, bool latchOnTimeout = true) where T : class
        {
            var result = Run(() => work(), timeout, latchOnTimeout);
            return new WorkResult<T>(result.Status, result.Value as T, result.Error);
        }

        private WorkResult<object> Run(Func<object> work, TimeSpan timeout, bool latchOnTimeout)
        {
            Job job;
            lock (_gate)
            {
                if (_running != null && _running.Overdue) return new WorkResult<object>(WorkStatus.WorkerStuck, null, null);
                if (_running != null || _pending != null || _jobs.Count > 0) return new WorkResult<object>(WorkStatus.WorkerBusy, null, null);
                EnsureWorker();
                job = new Job(work);
                _pending = job;
                _jobs.Add(job);
            }

            if (job.Done.Wait(timeout))
                return job.Error == null ? new WorkResult<object>(WorkStatus.Completed, job.Result, null) : new WorkResult<object>(WorkStatus.Failed, null, job.Error);

            if (latchOnTimeout) job.MarkOverdue();
            return new WorkResult<object>(WorkStatus.TimedOut, null, null);
        }

        private void EnsureWorker()
        {
            if (_worker != null) return;
            _worker = new Thread(Loop) { IsBackground = true, Name = "crescendarr-bounded-probe" };
            Interlocked.Increment(ref _threadsCreated);
            _worker.Start();
        }

        private void Loop()
        {
            foreach (var job in _jobs.GetConsumingEnumerable())
            {
                lock (_gate)
                {
                    _running = job;
                    if (ReferenceEquals(_pending, job)) _pending = null;
                }
                try { job.Result = job.Work(); }
                catch (Exception error) { job.Error = error.GetType().Name + ": " + error.Message; }
                finally
                {
                    lock (_gate) _running = null;
                    job.Done.Set();
                }
            }
        }

        private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

        private static ProbeAnswer DefaultRootProbe(string root) =>
            Disk.Probe(root) == Disk.PathState.Directory ? ProbeAnswer.Available : ProbeAnswer.Unavailable;

        private static ProbeAnswer DefaultFileProbe(ProbeRequest request)
        {
            switch (Disk.Probe(request.Path))
            {
                case Disk.PathState.Absent: return ProbeAnswer.Missing;
                case Disk.PathState.Error: return ProbeAnswer.Unavailable;
                case Disk.PathState.Directory: return ProbeAnswer.SizeMismatch;
            }

            if (Disk.HasLinkInChain(request.Path, request.Root)) return ProbeAnswer.ReachedThroughLink;
            return new System.IO.FileInfo(request.Path).Length == request.ExpectedSize ? ProbeAnswer.Available : ProbeAnswer.SizeMismatch;
        }

        private sealed class Job
        {
            private int _overdue;

            public Job(Func<object> work) => Work = work;

            public Func<object> Work { get; }

            public ManualResetEventSlim Done { get; } = new ManualResetEventSlim(false);

            public object Result { get; set; }

            public string Error { get; set; }

            public bool Overdue => Volatile.Read(ref _overdue) == 1;

            public void MarkOverdue() => Interlocked.Exchange(ref _overdue, 1);
        }
    }
}
