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

    public sealed record ProbeReport(IReadOnlyDictionary<int, ProbeAnswer> Answers, IReadOnlyList<string> Notes, bool WorkerStuck, int Performed);

    public sealed class BoundedProbe
    {
        public static readonly BoundedProbe Shared = new BoundedProbe(DefaultRootProbe, DefaultFileProbe);

        private readonly Func<string, ProbeAnswer> _rootProbe;
        private readonly Func<ProbeRequest, ProbeAnswer> _fileProbe;
        private readonly BlockingCollection<Job> _jobs = new BlockingCollection<Job>();
        private readonly object _gate = new object();
        private Thread _worker;
        private Job _running;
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
                return new ProbeReport(answers, notes, true, 0);
            }

            var roots = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var group in requests.GroupBy(r => r.Root, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var remaining = total - clock.Elapsed;
                var root = remaining <= TimeSpan.Zero ? ProbeAnswer.NotProbed : Execute(() => _rootProbe(group.Key), Min(perProbe, remaining), perProbe);
                roots[group.Key] = root == ProbeAnswer.Available;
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
                    if (performed >= budget || left <= TimeSpan.Zero) break;
                    answers[r.Id] = Execute(() => _fileProbe(r), Min(perProbe, left), perProbe);
                    performed++;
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
            return new ProbeReport(answers, notes, Stuck, performed);
        }

        /// <summary>
        /// Waits at most <paramref name="timeout"/>. Only a probe that overran the full per-probe timeout latches the worker
        /// as stuck; one cut short by the run's total budget is just NotProbed (its result is unknown, the worker is busy).
        /// </summary>
        private ProbeAnswer Execute(Func<ProbeAnswer> probe, TimeSpan timeout, TimeSpan perProbe)
        {
            Job job;
            lock (_gate)
            {
                if (_running != null && _running.Overdue) return ProbeAnswer.Unavailable;
                EnsureWorker();
                job = new Job(probe);
                _jobs.Add(job);
            }

            if (job.Done.Wait(timeout)) return job.Answer;
            if (timeout < perProbe) return ProbeAnswer.NotProbed;
            job.MarkOverdue();
            return ProbeAnswer.Unavailable;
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
                lock (_gate) _running = job;
                try { job.Answer = job.Probe(); }
                catch (Exception) { job.Answer = ProbeAnswer.Unavailable; }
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

            public Job(Func<ProbeAnswer> probe) => Probe = probe;

            public Func<ProbeAnswer> Probe { get; }

            public ManualResetEventSlim Done { get; } = new ManualResetEventSlim(false);

            public ProbeAnswer Answer { get; set; } = ProbeAnswer.Unavailable;

            public bool Overdue => Volatile.Read(ref _overdue) == 1;

            public void MarkOverdue() => Interlocked.Exchange(ref _overdue, 1);
        }
    }
}
