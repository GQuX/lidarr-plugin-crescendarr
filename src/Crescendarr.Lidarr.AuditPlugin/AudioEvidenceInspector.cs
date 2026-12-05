using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
// M31b: opt-in, READ-ONLY embedded-tag inspection of duplicate candidates for the recording inventory.
// Every file access runs on the ONE shared BoundedProbe worker (one inspection at a time; an overrun latches the worker
// stuck and stops all further storage calls). Tags are read with stock Lidarr's AudioTag (TagLib, read access only: it
// touches the tag regions and stream header, not the audio). Results are cached in the audit state folder keyed by path,
// size and modification time; an unchanged file is answered from the cache after a stat, without opening it.
using System.Globalization;
using System.Text.Json;
using Crescendarr.Core.Recordings;

namespace NzbDrone.Core.Plugins.Crescendarr
{
    public sealed record InspectionCandidate(int TrackFileId, string Path, long ExpectedSize);

    /// <summary>
    /// <paramref name="AvailabilityChanges"/> (M31b-1.1): copies whose storage state no longer matches the M31a probe. The run
    /// applies them before rebuilding the inventory, so a file changed between M31a and M31b keeps no stale 'Available'.
    /// </summary>
    public sealed record InspectionReport(
        Dictionary<int, TagReading> Readings, int Candidates, int Reads, int CacheHits, int Failures, bool BudgetExhausted, bool WorkerStuck, List<string> Notes,
        Dictionary<int, Availability> AvailabilityChanges = null, int Changed = 0);

    public sealed class AudioEvidenceInspector
    {
        /// <summary>Bump to invalidate every cached entry when the reading rules change.</summary>
        public const string CachePolicy = "embedded-tags-v1";
        public static readonly TimeSpan PerFile = TimeSpan.FromSeconds(10);
        public static readonly TimeSpan Total = TimeSpan.FromSeconds(120);

        /// <summary>No file is started with less than this left of the run's budget.</summary>
        public static readonly TimeSpan MinimumSlice = TimeSpan.FromMilliseconds(250);

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { WriteIndented = true };
        private readonly BoundedProbe _worker;
        private readonly Func<string, TagReading> _readTags;

        /// <summary><paramref name="readTags"/> is StockTagReader.Read in the plugin; tests inject their own.</summary>
        public AudioEvidenceInspector(BoundedProbe worker, Func<string, TagReading> readTags)
        {
            _worker = worker;
            _readTags = readTags;
        }

        public sealed class CacheEntry
        {
            public string Path { get; set; }
            public long Size { get; set; }
            public long ModifiedTicks { get; set; }
            public string Status { get; set; }
            public string RecordingId { get; set; }
            public string ReleaseArtistId { get; set; }
            public string Title { get; set; }
            public string Artist { get; set; }
            public int DurationMs { get; set; }
            public string Detail { get; set; }
            public DateTime InspectedUtc { get; set; }
        }

        public sealed class CacheFile
        {
            public string Policy { get; set; } = CachePolicy;
            public Dictionary<string, CacheEntry> Entries { get; set; } = new Dictionary<string, CacheEntry>();
        }

        /// <summary>The cache lives in the local AppData state folder (never on the library share). Unreadable or stale policy: start empty.</summary>
        public static CacheFile LoadCache(string path)
        {
            try
            {
                if (!File.Exists(path)) return new CacheFile();
                var cache = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(path));
                return cache != null && cache.Policy == CachePolicy && cache.Entries != null ? cache : new CacheFile();
            }
            catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
            {
                return new CacheFile();
            }
        }

        public static string Serialize(CacheFile cache) => JsonSerializer.Serialize(cache, Json);

        public InspectionReport Inspect(IReadOnlyList<InspectionCandidate> candidates, CacheFile cache, int readBudget, TimeSpan total)
        {
            var readings = new Dictionary<int, TagReading>();
            var notes = new List<string>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int reads = 0, hits = 0, failures = 0, changed = 0, uncertain = 0;
            var availabilityChanges = new Dictionary<int, Availability>();
            var exhausted = false;
            var readBudgetHit = false;
            foreach (var candidate in candidates)
            {
                if (_worker.Stuck)
                {
                    notes.Add("a storage call is still blocked: remaining candidates were not inspected (unknown, never treated as missing)");
                    break;
                }

                // The run's TOTAL deadline bounds every wait: a file never gets more than what is left of it (review fix).
                var remaining = total - clock.Elapsed;
                if (remaining < MinimumSlice)
                {
                    exhausted = true;
                    notes.Add($"time budget ({total.TotalSeconds:0} s) reached: remaining candidates not inspected");
                    break;
                }

                cache.Entries.TryGetValue(Key(candidate.TrackFileId), out var cached);
                var allowRead = reads < readBudget;
                var wait = remaining < PerFile ? remaining : PerFile;
                var cutByBudget = wait < PerFile;
                var result = _worker.RunJob(() => Job(candidate, cached, allowRead), wait, latchOnTimeout: !cutByBudget);
                if (result.Status != WorkStatus.Completed)
                {
                    if (cutByBudget && result.Status is WorkStatus.TimedOut or WorkStatus.WorkerBusy)
                    {
                        // Cut short by the run's budget, not by a full per-file overrun: not 'storage unavailable', and the
                        // worker is not latched. It finishes this call on its own; nothing else is queued behind it.
                        exhausted = true;
                        notes.Add($"time budget ({total.TotalSeconds:0} s) reached during file {candidate.TrackFileId}: it and the remaining candidates were not inspected");
                        break;
                    }

                    if (result.Status == WorkStatus.WorkerBusy)
                    {
                        notes.Add("the storage worker is still finishing an earlier call: remaining candidates were not inspected");
                        break;
                    }

                    if (result.Status is WorkStatus.TimedOut or WorkStatus.WorkerStuck)
                    {
                        readings[candidate.TrackFileId] = new TagReading(InspectionStatus.StorageUnavailable, null, null, null, null, 0, false, "storage did not answer within " + PerFile.TotalSeconds + " s");
                        failures++;
                        notes.Add($"inspection of file {candidate.TrackFileId} did not complete within {PerFile.TotalSeconds:0} s; inspection stopped");
                        break;
                    }

                    if (result.Status == WorkStatus.Failed)
                    {
                        readings[candidate.TrackFileId] = new TagReading(InspectionStatus.Unreadable, null, null, null, null, 0, false, result.Error);
                        failures++;
                    }

                    continue;
                }

                var outcome = result.Value;
                if (outcome.Skipped)
                {
                    exhausted = true;
                    readBudgetHit = true;
                    continue;
                }

                readings[candidate.TrackFileId] = outcome.Reading;
                if (outcome.Availability is Availability observed) availabilityChanges[candidate.TrackFileId] = observed;
                if (outcome.Reading.Status == InspectionStatus.Changed)
                {
                    changed++;
                    failures++;
                    if (outcome.Evict) cache.Entries.Remove(Key(candidate.TrackFileId));
                    continue;
                }

                if (outcome.Reading.Status == InspectionStatus.StorageUnavailable)
                {
                    // Unknown, never missing: no read counted, the cache entry kept, the copy no longer 'Available'.
                    uncertain++;
                    failures++;
                    continue;
                }

                if (outcome.Reading.FromCache) hits++;
                else reads++;
                if (outcome.Reading.Status != InspectionStatus.Read) failures++;
                if (outcome.NewEntry != null) cache.Entries[Key(candidate.TrackFileId)] = outcome.NewEntry;
                else if (outcome.Evict) cache.Entries.Remove(Key(candidate.TrackFileId));
            }

            if (readBudgetHit) notes.Add($"read budget ({readBudget} files per run) reached: some candidates keep their previous evidence or stay not inspected");
            if (uncertain > 0) notes.Add($"{uncertain} file(s) could not be checked (filesystem error, unreachable or possibly unmounted folder): storage state unknown, never treated as missing");
            if (changed > 0) notes.Add($"{changed} file(s) changed since Lidarr's record or during inspection: no evidence kept, sent to review");
            return new InspectionReport(readings, candidates.Count, reads, hits, failures, exhausted, _worker.Stuck, notes, availabilityChanges, changed);
        }

        private sealed record JobOutcome(TagReading Reading, CacheEntry NewEntry, bool Evict, bool Skipped, Availability? Availability = null);

        private static JobOutcome ChangedOutcome(string detail, Availability availability) =>
            new JobOutcome(new TagReading(InspectionStatus.Changed, null, null, null, null, 0, false, detail), null, true, false, availability);

        /// <summary>Storage could not say: never 'Missing'. The cache entry is kept (nothing is known to have changed).</summary>
        private static JobOutcome UncertainOutcome(string detail) =>
            new JobOutcome(new TagReading(InspectionStatus.StorageUnavailable, null, null, null, null, 0, false, detail), null, false, false, Availability.Unavailable);

        private enum Presence { Present, ConfirmedMissing, Uncertain, NotAFile }

        private sealed record Stat(Presence Presence, long Size, long ModifiedTicks, string Detail);

        /// <summary>
        /// Review fix: FileInfo.Exists == false does NOT prove a file is missing (access denied, I/O error, a disconnected or
        /// unmounted share all look the same). A file is CONFIRMED missing only when the OS says "not found" for the file itself
        /// AND its folder is reachable, lists without error and still has other entries (an empty folder may be an unmounted
        /// mount point). Every other case is Uncertain: storage state unknown.
        /// </summary>
        private static Stat StatFile(string path)
        {
            switch (Disk.Probe(path))
            {
                case Disk.PathState.Error:
                    return new Stat(Presence.Uncertain, 0, 0, "filesystem error (access denied, I/O error or disconnected share): storage state unknown");
                case Disk.PathState.Directory:
                    return new Stat(Presence.NotAFile, 0, 0, "the path is now a directory");
                case Disk.PathState.Absent:
                    return ConfirmAbsent(path);
            }

            try
            {
                var info = new FileInfo(path);
                return new Stat(Presence.Present, info.Length, info.LastWriteTimeUtc.Ticks, null);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return new Stat(Presence.Uncertain, 0, 0, "could not read size or modification time (" + error.GetType().Name + "): storage state unknown");
            }
        }

        private static Stat ConfirmAbsent(string path)
        {
            var folder = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(folder) || Disk.Probe(folder) != Disk.PathState.Directory)
                return new Stat(Presence.Uncertain, 0, 0, "not found, and its folder is not reachable: storage state unknown (possibly unmounted or disconnected)");
            try
            {
                using var entries = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
                return entries.MoveNext()
                    ? new Stat(Presence.ConfirmedMissing, 0, 0, "not found, while its folder is reachable and lists other entries")
                    : new Stat(Presence.Uncertain, 0, 0, "not found, and its folder is empty: storage state unknown (possibly an unmounted share)");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return new Stat(Presence.Uncertain, 0, 0, "not found, and its folder could not be listed (" + error.GetType().Name + "): storage state unknown");
            }
        }

        /// <summary>Runs ON the worker thread: stat, then cache hit or (budget permitting) a tag read.</summary>
        private JobOutcome Job(InspectionCandidate candidate, CacheEntry cached, bool allowRead)
        {
            var before = StatFile(candidate.Path);
            switch (before.Presence)
            {
                case Presence.Uncertain: return UncertainOutcome(before.Detail);
                case Presence.ConfirmedMissing: return ChangedOutcome("file no longer present at inspection time: " + before.Detail, Availability.Missing);
                case Presence.NotAFile: return ChangedOutcome(before.Detail, Availability.SizeMismatch);
            }

            var size = before.Size;
            var modified = before.ModifiedTicks;

            // M31b-1.1: the inventory was built on Lidarr's recorded size (and M31a's probe confirmed it). A different size now
            // means the file changed in between: no tag read, no cache answer, and its availability is downgraded.
            if (size != candidate.ExpectedSize)
                return ChangedOutcome($"size {size} bytes differs from Lidarr's record of {candidate.ExpectedSize} bytes", Availability.SizeMismatch);
            if (cached != null && cached.Path == candidate.Path && cached.Size == size && cached.Size == candidate.ExpectedSize && cached.ModifiedTicks == modified)
                return new JobOutcome(FromEntry(cached), null, false, false);
            if (!allowRead) return new JobOutcome(null, null, false, true);

            var reading = _readTags(candidate.Path);

            // Re-stat: a file replaced or rewritten while it was being read gives evidence about neither version.
            var after = StatFile(candidate.Path);
            switch (after.Presence)
            {
                case Presence.Uncertain: return UncertainOutcome("after the read: " + after.Detail);
                case Presence.ConfirmedMissing: return ChangedOutcome("file disappeared while it was being read: " + after.Detail, Availability.Missing);
                case Presence.NotAFile: return ChangedOutcome("after the read: " + after.Detail, Availability.SizeMismatch);
            }

            if (after.Size != size || after.ModifiedTicks != modified)
                return ChangedOutcome("size or modification time changed while the file was being read",
                    after.Size != candidate.ExpectedSize ? Availability.SizeMismatch : Availability.Unavailable);
            var entry = new CacheEntry
            {
                Path = candidate.Path, Size = size, ModifiedTicks = modified, Status = reading.Status.ToString(), RecordingId = reading.RecordingId,
                ReleaseArtistId = reading.ReleaseArtistId, Title = reading.Title, Artist = reading.ArtistName, DurationMs = reading.DurationMs,
                Detail = reading.Detail, InspectedUtc = DateTime.UtcNow,
            };
            return new JobOutcome(reading, reading.Status == InspectionStatus.StorageUnavailable ? null : entry, false, false);
        }

        private static TagReading FromEntry(CacheEntry e) =>
            new TagReading(Enum.TryParse<InspectionStatus>(e.Status, out var s) ? s : InspectionStatus.Unreadable, e.RecordingId, e.ReleaseArtistId, e.Title, e.Artist,
                e.DurationMs, true, e.Detail);

        private static string Key(int trackFileId) => trackFileId.ToString(CultureInfo.InvariantCulture);

    }
}
