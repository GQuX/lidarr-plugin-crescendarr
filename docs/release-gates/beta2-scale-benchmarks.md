# Audit beta 2: inventory scale benchmarks (synthetic), 2026-12-06

> **Superseded in part (2026-12-06):** these are the SYNTHETIC pure-Core results. The running-Lidarr measurements in PR #90 (`docs/release-gates/beta2-release-candidate.md` §5) supersede the memory and responsiveness figures here: peak Lidarr memory was about 2× the synthetic retained heap (about 1.0–1.6 GB at 100k, 2.2–3.3 GB at 250k). They also found a second scale defect: the database phase, quadratic through per-artist stock queries (26 min at 250k), which is fixed in #90 (25 s per run). Probe-window starvation (finding 4) is fixed in #90 by rotating availability coverage (D7).

**Harness:** `tools/benchmarks/inventory` (added in PR #88). Run it in a disposable Linux container; it creates and deletes its own sparse files and never touches a real library.

```sh
dotnet run -c Release --project tools/benchmarks/inventory -- 250000 --root /scratch [--stat-ms 3] [--tag-ms 25] [--tag-budget 100] [--no-tags] [--dump out.json]
```

**What is real and what is simulated:**
- **Real:** the pure inventory (`RecordingInventory.Build`, called twice as the plugin does), the real `BoundedProbe` with the plugin's production limits (2,000 probes, 2 s each, 60 s total), the real `AudioEvidenceInspector` and its cache over real sparse files (stats are real), and the exact `inventory.json` payload the plugin writes.
- **Simulated:** probe latency (`--stat-ms`, sleep per stat) and the tag parser (`--tag-ms`, sleep per read).
- **Not exercised:** Lidarr's database phase (there is no Lidarr in the harness). Its query count is projected from the plugin's code: 3 bulk reads, chunked track reads, **2 per artist**, and 1 per non-monitored release.

**Synthetic library:** per artist, about 8 albums of 12 tracks, 3 singles and an EP reusing album recordings, a deluxe edition for 30% of artists, and cross-artist compilations. 90% of tracks have a file; 30% of files have a lyric; qualities are FLAC, MP3-320 and MP3-V0.

**Environment:** Docker Desktop Linux VM (8 vCPU, 16 GB), .NET 8, ext4 named volume. Single runs: these are indicative, not statistically averaged.

## Results after the fix (PR #88: per-album copy evidence built once)

**SMB-like profile** (3 ms per stat, 25 ms per tag read, tag budget 100):

| Tracks (artists) | Build ×2 | Probe (performed / wanted) | Undecided recordings | Tag pass (cold) | `inventory.json` | Total wall | CPU | Peak WS | Retained heap | Projected DB queries |
|---|---|---|---|---|---|---|---|---|---|---|
| 10,024 (92) | 0.36 + 0.32 s | 1,947 / 1,947, 6.3 s | 0 | 2.6 s (100 reads, 1,969 stats) | 7.0 MB | 15.0 s | 1.6 s | 126 MiB | 43 MiB | 209 |
| 50,031 (459) | 1.50 + 1.03 s | **2,000 / 9,513**, 6.6 s | 3,973 | 2.6 s | 34 MB | 17.3 s | 4.0 s | 366 MiB | 259 MiB | 1,024 |
| 100,011 (916) | 2.43 + 1.84 s | **2,000 / 19,122**, 6.6 s | 9,043 | 2.6 s | 68 MB | 19.4 s | 6.1 s | 650 MiB | 515 MiB | 2,039 |
| 250,018 (2,291) | 5.15 + 4.63 s | **2,000 / 47,549**, 6.5 s | 24,038 | 2.6 s | 169 MB | 25.3 s | 12.4 s | 1,464 MiB | 1,158 MiB | 5,093 |

**Local-disk profile** (0.05 ms per stat, 2 ms per tag read): 10k in 1.7 s total and 250k in 12.1 s total. The builds are the same as above; the probe and tag phases are negligible.

**Before the fix, same harness:** one build took **0.46 s at 10k, 3.9 s at 50k, 20 s at 100k and 159 s at 250k**, which is quadratic.
- **Cause:** `ReleaseEvidence` scanned every copy for every album.
- **After the fix:** 5.2 s at 250k, about 30× faster.
- **Correctness:** output byte-identical after normalising the random root folder (SHA-256 at 10k and 50k); Core specs 119/119.

## Findings

1. **Fixed: the quadratic build** (PR #88). At 250k it would have held a Lidarr command thread for about 5 minutes of CPU per daily inventory.
2. **Fixed: the report string.** `inventory.json` was built as one UTF-16 string, then encoded. It is now written as UTF-8 bytes; the report is 169 MB at 250k.
3. **Memory in Lidarr's process:**
   - the inventory holds about **1.2 GB** (retained) and peaks near **1.5 GB** at 250k tracks, about 0.5 GB at 100k, and more in production, because Lidarr's own entities are loaded first;
   - it is released after the run;
   - **document it**, and consider streaming the per-artist phase later (not a beta 2 blocker for libraries ≤ 100k).
4. **Probe coverage starvation (new):**
   - Availability is probed for at most 2,000 copies per run, **always the same 2,000** (sorted by file ID). Above about 10k tracks most duplicate candidates are therefore **never** probed, and their recordings stay *undecided* every day: 24,038 at 250k.
   - That is safe, because undecided is never redundant, but coverage never improves.
   - **Recommendation:** rotate the probe window by recording group across runs (a persisted cursor, with whole groups per window so a decision has all its copies probed in the same run).
   - Small and pure-testable. Candidate for beta 2 (**decision D7**) or beta 2.1.
5. **Tag inspection:** each run reads `budget` files (100 by default) and **stats every remaining candidate** (about 2,000). The cache grows by the budget each day, and cache hits still cost one stat each, by design. The candidates are bounded by the probe window (finding 4).
6. **Database phase:** projected at about 5,100 stock queries at 250k tracks, with 2 per artist plus 1 per non-monitored release (N+1). It is **not measured here**. Measure it in a disposable stock Lidarr with a large seeded database before a "large library" claim; it is a candidate for bulk reads.
7. **Lidarr responsiveness:** the inventory is one queued command (`RequiresDiskAccess=false`) on one thread. After the fix its CPU is about 12 s at 250k. The probe and tag phases sleep on I/O on the single bounded worker. Expect no starvation of other stock commands, but this was **not measured in a running Lidarr**; it is a stage 2 metric.
8. **Repeated SMB reads:** none. The inventory never reads audio. Stats are capped per run, and tag reads are budgeted and cached, with a cache hit costing one stat and no read.

## Reproduce

```sh
# SMB-like, the four sizes
for n in 10000 50000 100000 250000; do dotnet tools/benchmarks/inventory/bin/Release/net8.0/Crescendarr.InventoryBench.dll $n --root /scratch; done
# Equality across a code change
... $n --root /scratch --stat-ms 0 --no-tags --dump /out/after-$n.json; sed -E 's/crescendarr-bench-[0-9a-f]{32}/ROOT/g' /out/after-$n.json | sha256sum
```
