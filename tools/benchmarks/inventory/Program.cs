// Audit beta 2 scale benchmark: the recording inventory (M31a) and opt-in tag inspection (M31b-1) on SYNTHETIC libraries.
//   dotnet run -c Release -- <tracks> [--stat-ms 3] [--tag-ms 25] [--tag-budget 100] [--root DIR] [--no-tags]
// It runs the real pure inventory (RecordingInventory.Build, called as often as the plugin calls it), the real
// BoundedProbe with the plugin's production limits, and the real AudioEvidenceInspector with its cache over real (sparse)
// files. Storage latency is SIMULATED: each stat in the probe sleeps --stat-ms, each tag read sleeps --tag-ms. Lidarr's
// database phase is NOT exercised (no Lidarr here); its query count is reported analytically. Never point --root at a
// real library: the harness creates and deletes its own files there.
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Crescendarr.Core.Policies;
using Crescendarr.Core.Recordings;
using NzbDrone.Core.Plugins.Crescendarr;

internal static class Program
{
    // The plugin's production limits (CrescendarrRecordingInventoryExecutor / AudioEvidenceInspector).
    private const int ProbeBudget = 2000;
    private static readonly TimeSpan PerProbe = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ProbeTotal = TimeSpan.FromSeconds(60);

    private sealed class Ranking : IRecordingQualityComparer
    {
        private static readonly Dictionary<string, int> Rank = new() { ["FLAC"] = 3, ["MP3-320"] = 2, ["MP3-V0"] = 1 };
        public IncomingQuality Compare(string profileKey, string a, string b)
        {
            if (!Rank.TryGetValue(a, out var x) || !Rank.TryGetValue(b, out var y)) return IncomingQuality.Incomparable;
            return x > y ? IncomingQuality.StrictlyPreferred : x == y ? IncomingQuality.Equal : IncomingQuality.Inferior;
        }
    }

    public static int Main(string[] args)
    {
        var tracksWanted = int.Parse(args[0]);
        double Opt(string name, double fallback) { var i = Array.IndexOf(args, name); return i >= 0 ? double.Parse(args[i + 1]) : fallback; }
        var statMs = Opt("--stat-ms", 3);
        var tagMs = Opt("--tag-ms", 25);
        var tagBudget = (int)Opt("--tag-budget", 100);
        var tags = Array.IndexOf(args, "--no-tags") < 0;
        var rootIndex = Array.IndexOf(args, "--root");
        var root = Path.Combine(rootIndex >= 0 ? args[rootIndex + 1] : Path.GetTempPath(), "crescendarr-bench-" + Guid.NewGuid().ToString("N"));

        var results = new Dictionary<string, object> { ["tracksRequested"] = tracksWanted, ["statMs"] = statMs, ["tagMs"] = tagMs, ["tagBudget"] = tagBudget };
        var proc = Process.GetCurrentProcess();
        var gen = Stopwatch.StartNew();
        var input = Generate(tracksWanted, root, out var artists, out var otherReleases);
        results["generateSeconds"] = gen.Elapsed.TotalSeconds;
        results["artists"] = artists;
        results["albums"] = input.Albums.Length;
        results["tracks"] = input.Tracks.Length;
        results["files"] = input.Files.Length;
        // Lidarr's DB phase as the plugin issues it (RecordingInventoryRun.ReadCatalog): 3 bulk reads, track reads in chunks
        // of 500 releases, 2 reads PER ARTIST (files, lyrics), track-by-file reads in chunks of 500, 1 read per non-monitored release.
        results["dbQueriesProjected"] = 3 + (int)Math.Ceiling(input.Albums.Length / 500.0) + 2 * artists + (int)Math.Ceiling(input.Files.Length / 500.0) + otherReleases;

        var ranking = new Ranking();
        GC.Collect();
        var cpu0 = proc.TotalProcessorTime;
        var alloc0 = GC.GetTotalAllocatedBytes(true);
        var total = Stopwatch.StartNew();

        // Phase 1 (pure): preliminary build, exactly as the plugin does before probing.
        var sw = Stopwatch.StartNew();
        var preliminary = RecordingInventory.Build(input, ranking);
        results["build1Seconds"] = sw.Elapsed.TotalSeconds;
        results["groups"] = preliminary.Groups.Length;

        // Phase 2: stat-only probe of copies a verdict depends on, through the real bounded worker, with beta 2's ROTATING
        // coverage (AvailabilityRotation, exactly as RecordingInventoryRun wires it). Run 1 is timed with the simulated
        // stat latency; the coverage curve over the following daily runs uses the same planner without sleeping.
        var dependent = preliminary.Groups.Where(g => g.Copies.Length > 1 || (g.Copies.Length == 1 && g.Appearances.Select(a => a.AlbumId).Distinct().Count() > 1)).ToList();
        var fileById = input.Files.ToDictionary(f => f.TrackFileId);
        var eligible = AvailabilityRotation.Normalize(dependent.Select(g => new RotationGroup(g.Key,
            g.Copies.Select(c => new RotationCopy(c.TrackFileId, fileById[c.TrackFileId].Path, fileById[c.TrackFileId].Size)).GroupBy(c => c.TrackFileId).Select(c => c.First()).ToImmutableArray())));
        var stats = 0;
        var probe = new BoundedProbe(_ => ProbeAnswer.Available, r =>
        {
            Interlocked.Increment(ref stats);
            if (statMs > 0) Thread.Sleep(TimeSpan.FromMilliseconds(statMs));
            return ProbeAnswer.Available;
        });
        var day0 = new DateTime(2026, 12, 1, 3, 0, 0, DateTimeKind.Utc);
        var state = new AvailabilityRotationState();
        sw.Restart();
        var plan = AvailabilityRotation.Plan(eligible, state, ProbeBudget);
        var report = probe.Run(plan.Requests.Select(c => new ProbeRequest(c.TrackFileId, c.Path, c.Size, "/music")).ToList(), PerProbe, ProbeTotal, ProbeBudget);
        var rotation = AvailabilityRotation.Apply(plan, eligible, state, report.Answers.ToDictionary(k => k.Key, k => Enum.Parse<Availability>(k.Value.ToString())), day0);
        results["probeWanted"] = plan.EligibleFiles;
        results["probePerformed"] = report.Performed;
        results["probeSeconds"] = sw.Elapsed.TotalSeconds;
        results["eligibleGroups"] = plan.EligibleGroups;

        // Phase 3 (pure): final build of run 1.
        sw.Restart();
        var result = RecordingInventory.Build(input with { FileAvailability = rotation.Availability, AvailabilityObservedUtc = rotation.ObservedUtc, ObservationRunUtc = day0 }, ranking);
        results["build2Seconds"] = sw.Elapsed.TotalSeconds;
        results["undecidedRecordings"] = result.Counters.TryGetValue("undecidedRecordings", out var u) ? u : -1;
        results["recordingsWithSeveralCopies"] = result.Counters.TryGetValue("recordingsWithSeveralCopies", out var m) ? m : -1;

        // Coverage over successive daily runs (the probe answers every request; storage is healthy here).
        var runsToFull = 1;
        var curve = new List<int> { rotation.Counters["neverObserved"] };
        var stateNow = rotation.State;
        var outcome = rotation;
        while (outcome.Counters["neverObserved"] > 0 && runsToFull < 100)
        {
            runsToFull++;
            var next = AvailabilityRotation.Plan(eligible, stateNow, ProbeBudget);
            outcome = AvailabilityRotation.Apply(next, eligible, stateNow, next.Requests.ToDictionary(c => c.TrackFileId, _ => Availability.Available), day0.AddDays(runsToFull - 1));
            stateNow = outcome.State;
            curve.Add(outcome.Counters["neverObserved"]);
        }

        results["runsToFullCoverage"] = runsToFull;
        results["neverObservedByRun"] = string.Join(",", curve.Count <= 12 ? curve : curve.Take(6).Concat(curve.Skip(curve.Count - 3)));
        var steady = RecordingInventory.Build(input with { FileAvailability = outcome.Availability, AvailabilityObservedUtc = outcome.ObservedUtc, ObservationRunUtc = day0.AddDays(runsToFull - 1) }, ranking);
        results["undecidedRecordingsAfterFullCoverage"] = steady.Counters.TryGetValue("undecidedRecordings", out var us) ? us : -1;
        results["copiesFromEarlierRunsAfterFullCoverage"] = steady.Counters.TryGetValue("copiesAvailabilityFromEarlierRuns", out var ce) ? ce : -1;
        results["rotationStateBytes"] = AvailabilityRotation.Serialize(outcome.State).Length;
        // Phase 4 (opt-in): tag inspection over real sparse files, cold cache then warm cache.
        if (tags)
        {
            var candidates = RecordingInventory.InspectionCandidates(result).Select(c => new InspectionCandidate(c.TrackFileId, c.Path, c.Size)).ToList();
            results["tagCandidates"] = candidates.Count;
            sw.Restart();
            foreach (var c in candidates)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(c.Path)!);
                using var f = new FileStream(c.Path, FileMode.Create, FileAccess.Write);
                f.SetLength(c.ExpectedSize);   // sparse: size matters, content does not (the tag parser is simulated)
            }

            results["tagFilesCreateSeconds"] = sw.Elapsed.TotalSeconds;
            var reads = 0;
            TagReading Reader(string path)
            {
                Interlocked.Increment(ref reads);
                if (tagMs > 0) Thread.Sleep(TimeSpan.FromMilliseconds(tagMs));
                return new TagReading(InspectionStatus.Read, null, null, Path.GetFileNameWithoutExtension(path), "Synthetic", 200_000, false, null);
            }

            var cache = new AudioEvidenceInspector.CacheFile();
            foreach (var pass in new[] { "cold", "warm1", "warm2" })
            {
                reads = 0;
                sw.Restart();
                var inspection = new AudioEvidenceInspector(new BoundedProbe(_ => ProbeAnswer.Available, _ => ProbeAnswer.Available), Reader)
                    .Inspect(candidates, cache, tagBudget, AudioEvidenceInspector.Total);
                results[$"tag_{pass}_seconds"] = sw.Elapsed.TotalSeconds;
                results[$"tag_{pass}_reads"] = inspection.Reads;
                results[$"tag_{pass}_cacheHits"] = inspection.CacheHits;
                results[$"tag_{pass}_budgetExhausted"] = inspection.BudgetExhausted;
                // Derived from the inspector's code path: every inspected candidate is stat'ed once, and twice more around a tag read
                // (before + after); a run cut by its time budget stops early (reported as budgetExhausted).
                var timeCut = sw.Elapsed >= AudioEvidenceInspector.Total - TimeSpan.FromSeconds(1);
                results[$"tag_{pass}_timeCut"] = timeCut;
                results[$"tag_{pass}_statsDerived"] = timeCut ? -1 : candidates.Count + 2 * inspection.Reads;
            }

            results["tagCacheEntries"] = cache.Entries.Count;
            results["tagCacheBytes"] = AudioEvidenceInspector.Serialize(cache).Length;
        }

        // Report: serialization of the full result (report.json-equivalent payload).
        sw.Restart();
        // The same selection the plugin writes to inventory.json (RecordingInventoryRun), as UTF-8 bytes like the plugin now does.
        var payload = new { counters = result.Counters, space = result.Space, releases = result.Releases, overlaps = result.Overlaps, neighbours = result.Neighbours,
            recordings = result.Groups.Where(g => g.Appearances.Select(a => a.AlbumId).Distinct().Count() > 1 || g.Copies.Length > 1) };
        var json = JsonSerializer.SerializeToUtf8Bytes(payload, new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } });
        results["reportJsonSeconds"] = sw.Elapsed.TotalSeconds;
        results["reportJsonBytes"] = json.Length;
        var dump = Array.IndexOf(args, "--dump");
        if (dump >= 0) File.WriteAllBytes(args[dump + 1], json);   // byte-for-byte comparison across code changes

        results["totalSeconds"] = total.Elapsed.TotalSeconds;
        results["cpuSeconds"] = (proc.TotalProcessorTime - cpu0).TotalSeconds;
        results["allocatedMiB"] = (GC.GetTotalAllocatedBytes(true) - alloc0) / 1048576.0;
        proc.Refresh();
        results["peakWorkingSetMiB"] = proc.PeakWorkingSet64 / 1048576.0;
        GC.Collect();
        results["retainedHeapMiB"] = GC.GetTotalMemory(true) / 1048576.0;
        GC.KeepAlive(result);
        GC.KeepAlive(input);
        Console.WriteLine("BENCH " + JsonSerializer.Serialize(results));
        try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        return 0;
    }

    /// <summary>
    /// A deterministic synthetic library: per artist ~8 studio albums of 12 tracks, plus singles/EPs that reuse album
    /// recordings, a deluxe edition for 30% of artists (album + 4 bonus), and compilation appearances. 90% of tracks have a
    /// file, 30% of files a lyric; qualities FLAC / MP3-320 / MP3-V0.
    /// </summary>
    /// <summary>A deterministic MusicBrainz-shaped id (the inventory groups only GUID recording ids, as Lidarr stores them).</summary>
    private static string Mbid(string key) => new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(key))).ToString("D");

    private static InventoryInput Generate(int tracksWanted, string root, out int artists, out int otherReleases)
    {
        var rng = new Random(20261206);
        var albums = ImmutableArray.CreateBuilder<CatalogAlbum>();
        var tracks = ImmutableArray.CreateBuilder<CatalogTrack>();
        var files = ImmutableArray.CreateBuilder<CatalogFile>();
        int albumId = 0, trackId = 0, fileId = 0, artistId = 0;
        var qualities = new[] { "FLAC", "MP3-320", "MP3-V0" };
        otherReleases = 0;
        var compilationPool = new List<(string Recording, string Title)>();
        while (trackId < tracksWanted)
        {
            artistId++;
            var artist = $"Artist {artistId:D6}";
            var studio = new List<(string Recording, string Title)>();
            void Album(string type, string[] secondary, IEnumerable<(string Recording, string Title)> content)
            {
                albumId++;
                albums.Add(new CatalogAlbum(albumId, artistId, artist, $"{type} {albumId}", $"rg-{albumId}", type, secondary.ToImmutableArray(), true,
                    albumId * 10, $"rel-{albumId}", "profile-1", $"artist-{artistId}"));
                var position = 0;
                foreach (var (recording, title) in content)
                {
                    trackId++;
                    position++;
                    var hasFile = rng.NextDouble() < 0.9;
                    var fid = 0;
                    if (hasFile)
                    {
                        fid = ++fileId;
                        var q = qualities[rng.Next(qualities.Length)];
                        var size = q == "FLAC" ? 25_000_000L + rng.Next(10_000_000) : 8_000_000L + rng.Next(4_000_000);
                        var path = Path.Combine(root, "music", artist, $"{type} {albumId}", $"{position:D2} {title}.{(q == "FLAC" ? "flac" : "mp3")}");
                        files.Add(new CatalogFile(fid, albumId, path, size, q, q, new DateTime(2026, 1, 1).AddMinutes(fid), rng.NextDouble() < 0.3));
                    }

                    tracks.Add(new CatalogTrack(trackId, albumId, albumId * 10, true, Mbid(recording), ImmutableArray<string>.Empty, title, 1, position,
                        180_000 + rng.Next(120_000), fid));
                }
            }

            for (var a = 0; a < 8 && trackId < tracksWanted; a++)
            {
                var content = Enumerable.Range(1, 12).Select(i => ($"rec-{artistId}-{a}-{i}", $"Song {a}-{i}")).ToList();
                studio.AddRange(content);
                Album("Album", Array.Empty<string>(), content);
            }

            // Singles and EPs drawn from the albums (catalog-redundant candidates).
            for (var s = 0; s < 3 && studio.Count > 0; s++) Album("Single", Array.Empty<string>(), new[] { studio[rng.Next(studio.Count)] });
            if (studio.Count > 4) Album("EP", Array.Empty<string>(), Enumerable.Range(0, 4).Select(_ => studio[rng.Next(studio.Count)]).Distinct());
            // Deluxe edition: a whole album plus bonus tracks (edition overlap).
            if (rng.NextDouble() < 0.3 && studio.Count >= 12)
                Album("Album", Array.Empty<string>(), studio.Take(12).Concat(Enumerable.Range(1, 4).Select(i => ($"rec-{artistId}-bonus-{i}", $"Bonus {i}"))));
            // Compilation appearances across artists.
            compilationPool.AddRange(studio.Take(2));
            if (artistId % 10 == 0 && compilationPool.Count >= 15)
            {
                Album("Album", new[] { "Compilation" }, compilationPool.OrderBy(_ => rng.Next()).Take(15).ToList());
                compilationPool.Clear();
            }
        }

        artists = artistId;
        return new InventoryInput(albums.ToImmutable(), tracks.ToImmutable(), files.ToImmutable(), new Dictionary<int, Availability>());
    }
}
