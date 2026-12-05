#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Crescendarr.Core.Recordings;

// M31b-2d: manual fingerprint-scan ORCHESTRATION FOUNDATION (design §13). Inactive: no command handler exists, nothing
// calls it, and the audit scan proves the scheduled inventory cannot reach it. The fingerprint provider is an interface;
// the only implementations are SYNTHETIC (tests). The real fpcalc runner stays disconnected until the prerequisite
// safety reviews (decoder risk decision, real D-state test) are satisfied.
namespace NzbDrone.Core.Plugins.Crescendarr
{
    public sealed record FingerprintOutcome(bool Ok, uint[]? Items, string Detail);

    /// <summary>Produces one fingerprint from one staged file within the run's reservation. Synthetic only in this increment.</summary>
    public interface IFingerprintProvider
    {
        string Sha256 { get; }
        string Version { get; }
        FingerprintOutcome Fingerprint(Reservation run, StagingResult staged);
    }

    public sealed record ScanSettings(bool Enabled, int FilesPerRun, long ReadBudgetBytes);

    public sealed record ScanFileReport(int TrackFileId, string RecordingId, string Outcome, string Detail, bool FromCache = false, AcousticVerdict? Verdict = null,
        double? Similarity = null, string? VerdictReason = null);

    public sealed record ScanReport(
        string Status, IReadOnlyList<ScanFileReport> Files, IReadOnlyList<ScanSkip> Skipped, long BytesRead, long BytesAbandoned, long BytesDiscarded,
        int StagingAttempts, int Retries, long BudgetRemaining, int RetainedStagedFiles, string Calibration, IReadOnlyList<string> Notes);

    public sealed class FingerprintScanOrchestrator
    {
        private readonly FileSlotStore _store;
        private readonly IProcView _view;
        private readonly BoundedProbe _worker;
        private readonly string _fingerprintFolder;
        private readonly IFingerprintProvider _provider;
        private readonly ValidatedExecutable _executable;
        private readonly Func<string, long, int, byte[]>? _readForTests;
        private readonly Func<string, LibraryStat?>? _statForTests;

        /// <param name="store">The persistent store only: the in-memory store is never accepted (it is not cross-process).</param>
        /// <param name="view">Process identity view.</param>
        /// <param name="worker">The single bounded storage worker.</param>
        /// <param name="fingerprintFolder">Crescendarr's state folder + "/fingerprint".</param>
        /// <param name="provider">The fingerprint provider (synthetic in this increment).</param>
        /// <param name="executable">The validated fpcalc the reservation is recorded for.</param>
        /// <param name="readForTests">Test seam for library reads. Null in production.</param>
        /// <param name="statForTests">Test seam for library stats. Null in production.</param>
        public FingerprintScanOrchestrator(FileSlotStore store, IProcView view, BoundedProbe worker, string fingerprintFolder, IFingerprintProvider provider,
            ValidatedExecutable executable, Func<string, long, int, byte[]>? readForTests = null, Func<string, LibraryStat?>? statForTests = null)
        {
            _store = store;
            _view = view;
            _worker = worker;
            _fingerprintFolder = fingerprintFolder;
            _provider = provider;
            _executable = executable;
            _readForTests = readForTests;
            _statForTests = statForTests;
        }

        public ScanReport Run(ScanSettings settings, ScanSelection selection, Dictionary<int, FingerprintCacheEntry> cache, Func<TimeSpan> remaining)
        {
            var notes = new List<string>();
            ScanReport Stop(string status) => new ScanReport(status, Array.Empty<ScanFileReport>(), selection.Skipped, 0, 0, 0, 0, 0, settings.ReadBudgetBytes, 0,
                Calibration(), notes);
            if (!settings.Enabled) return Stop("fingerprinting is off (default); nothing was read");
            if (!string.Equals(_provider.Sha256, AcousticCalibration.CalibratedSha256, StringComparison.Ordinal) || !_executable.CalibratedForComparison)
                return Stop("the fingerprint binary is not the calibrated build: no comparison evidence can be produced");
            // The provider must fingerprint with the SAME binary the reservation is recorded for (and the cache is keyed on).
            if (!string.Equals(_provider.Sha256, _executable.Sha256, StringComparison.Ordinal))
                return Stop("the fingerprint provider's binary is not the validated executable the reservation is for");
            // The reservation, the staging ledger and staging itself must all live in ONE fingerprint folder, in a store that
            // can be written (a read-only inspection store never reserves).
            if (_store.IsReadOnly || !string.Equals(_store.Folder, System.IO.Path.GetFullPath(_fingerprintFolder).TrimEnd('/'), StringComparison.Ordinal))
                return Stop("the slot store is not the writable store of this fingerprint folder");
            if (settings.FilesPerRun < 1 || settings.FilesPerRun > FingerprintScanPolicy.MaxFilesPerRun)
                return Stop($"files per run must be 1..{FingerprintScanPolicy.MaxFilesPerRun}");
            StagingBudget budget;
            try { budget = new StagingBudget(settings.ReadBudgetBytes); }
            catch (ArgumentOutOfRangeException) { return Stop("the staging-read budget is outside 1 byte..2 GiB"); }

            var slot = new FingerprintSlot(_store, _view, record => AudioStager.ReleaseRetained(record, _fingerprintFolder, _view));
            var decision = slot.TryBeginRun(_executable);
            if (!decision.MayLaunch) return Stop("the fingerprint reservation is not available: " + decision.Reason);
            var run = decision.Reservation!;
            var stager = new AudioStager(_worker, slot, _fingerprintFolder, _readForTests, _statForTests);
            var files = new List<ScanFileReport>();
            var samples = new Dictionary<int, AcousticSample>();
            var stat = _statForTests ?? (p => { var i = new System.IO.FileInfo(p); return i.Exists ? new LibraryStat(i.Length, i.LastWriteTimeUtc.Ticks) : null; });

            foreach (var candidate in selection.Selected.Take(settings.FilesPerRun))
            {
                if (remaining() <= TimeSpan.Zero)
                {
                    files.Add(new ScanFileReport(candidate.TrackFileId, candidate.RecordingId, "NotInspected", "the run's time budget is exhausted"));
                    continue;
                }

                // Cache: reusable only if every key field matches, including a CURRENT stat through the bounded worker.
                var left = remaining();
                var wait = left < TimeSpan.FromSeconds(10) ? left : TimeSpan.FromSeconds(10);
                var now = _worker.RunJob(() => stat(candidate.Path) ?? new LibraryStat(-1, -1), wait, latchOnTimeout: wait >= TimeSpan.FromSeconds(10));
                if (now.Status == WorkStatus.Completed && now.Value!.Size == candidate.ExpectedSize)
                {
                    var key = Key(candidate, now.Value.ModifiedTicks);
                    if (cache.TryGetValue(candidate.TrackFileId, out var cached) && FingerprintCache.Reusable(cached, key, candidate.RecordingId))
                    {
                        samples[candidate.TrackFileId] = Sample(candidate, cached.Items);
                        files.Add(new ScanFileReport(candidate.TrackFileId, candidate.RecordingId, "Cached", $"from the cache ({cached.CapturedUtc:u})", FromCache: true));
                        continue;
                    }

                    var (outcome, items, detail) = Inspect(run, slot, stager, candidate, now.Value.ModifiedTicks, budget, remaining);
                    files.Add(new ScanFileReport(candidate.TrackFileId, candidate.RecordingId, outcome, detail));
                    if (items != null)
                    {
                        samples[candidate.TrackFileId] = Sample(candidate, items);
                        // New evidence is persisted only after a complete, sufficient inspection.
                        cache[candidate.TrackFileId] = new FingerprintCacheEntry(FingerprintScanPolicy.CacheSchema, key, candidate.RecordingId, candidate.CatalogDurationMs, items, DateTime.UtcNow);
                    }
                }
                else
                {
                    files.Add(new ScanFileReport(candidate.TrackFileId, candidate.RecordingId, now.Status == WorkStatus.Completed ? "Changed" : "StorageUnavailable",
                        now.Status == WorkStatus.Completed ? "the file differs from Lidarr's record" : "storage did not answer (unknown, never missing)"));
                }
            }

            // Comparisons: within one recording ID only, every copy against the preferred copy (experimental).
            foreach (var recording in selection.Selected.Take(settings.FilesPerRun).GroupBy(c => c.RecordingId))
            {
                var reference = recording.FirstOrDefault(c => c.Preferred) ?? recording.First();
                foreach (var other in recording.Where(c => c.TrackFileId != reference.TrackFileId))
                {
                    samples.TryGetValue(reference.TrackFileId, out var a);
                    samples.TryGetValue(other.TrackFileId, out var b);
                    var comparison = AcousticComparer.Compare(a, b);
                    var index = files.FindIndex(f => f.TrackFileId == other.TrackFileId);
                    if (index >= 0) files[index] = files[index] with { Verdict = comparison.Verdict, Similarity = comparison.Similarity, VerdictReason = comparison.Reason };
                }
            }

            var retained = run.Record.Attempts.Count;
            if (retained == 0 && slot.Release(run)) notes.Add("the reservation was released");
            else notes.Add($"{retained} staged file(s) could not be released yet: the reservation stays (cleanup is retried when it is proven safe)");
            return new ScanReport("completed", files, selection.Skipped, budget.Read, budget.Abandoned, budget.Discarded, budget.Attempts, budget.Retries, budget.Remaining,
                retained, Calibration(), notes);
        }

        private (string Outcome, uint[]? Items, string Detail) Inspect(Reservation run, FingerprintSlot slot, AudioStager stager, ScanCandidate candidate, long modifiedTicks,
            StagingBudget budget, Func<TimeSpan> remaining)
        {
            for (var attempt = 0; attempt <= StagingPolicy.MaxPrefixRetries; attempt++)
            {
                var staged = stager.Stage(run, new StagingCandidate(candidate.TrackFileId, candidate.Path, candidate.ExpectedSize, modifiedTicks, candidate.CatalogDurationMs),
                    budget, attempt, TimeSpan.FromSeconds(10), remaining);
                if (staged.Status != StagingStatus.Staged) return (staged.Status.ToString(), null, staged.Detail);
                FingerprintOutcome outcome;
                if (!slot.UpdateAttempt(run, staged.AttemptId!, "Fingerprinting", staged.BytesStaged)) return ("LedgerFailed", null, "the staged file could not be marked for fingerprinting");
                try
                {
                    outcome = _provider.Fingerprint(run, staged);
                }
                catch (Exception error)
                {
                    // Uncertain: keep the staged file recorded; it is released only when proven safe.
                    return ("Failed", null, "the fingerprint provider failed: " + error.GetType().Name);
                }

                slot.UpdateAttempt(run, staged.AttemptId!, "Ready", staged.BytesStaged);
                stager.Release(run, staged.AttemptId!, _view);
                if (!outcome.Ok || outcome.Items == null) return ("NotCompared", null, outcome.Detail);
                if (AcousticCalibration.Sufficient(outcome.Items.Length, candidate.CatalogDurationMs)) return ("Fingerprinted", outcome.Items, $"{outcome.Items.Length} items");
                if (attempt == StagingPolicy.MaxPrefixRetries || staged.BytesStaged >= candidate.ExpectedSize)
                    return ("NotCompared", null, $"insufficient decoded audio ({outcome.Items.Length} items, {AcousticCalibration.ExpectedItems(candidate.CatalogDurationMs)} expected)");
            }

            return ("NotCompared", null, "insufficient decoded audio");
        }

        private FingerprintKey Key(ScanCandidate c, long modifiedTicks) => new FingerprintKey(c.TrackFileId, c.Path, c.ExpectedSize, c.ExpectedSize, modifiedTicks,
            _provider.Sha256, _provider.Version, AcousticCalibration.Algorithm, AcousticCalibration.WindowSeconds, AcousticCalibration.Policy, StagingPolicy.PolicyVersion);

        private AcousticSample Sample(ScanCandidate c, uint[] items) => new AcousticSample(c.TrackFileId, c.RecordingId, c.CatalogDurationMs, items, _provider.Sha256,
            AcousticCalibration.Policy, AcousticCalibration.Algorithm, AcousticCalibration.WindowSeconds);

        private string Calibration() => string.Equals(_provider.Sha256, AcousticCalibration.CalibratedSha256, StringComparison.Ordinal)
            ? $"calibrated ({AcousticCalibration.Policy})" : "uncalibrated: no comparison evidence";
    }
}
