# v0.25.0-audit-beta.2: release-candidate gate (PR #90)

> **Retired workflows (2026-12-07).** `beta2-lidarr32-smoke.yml`, `beta2-scale-daemon.yml` and `postpublish-beta2.yml` were removed once v0.25.0-audit-beta.2 was published and verified. Their final versions are in Git history (`git show c3c6610:.github/workflows/<name>`). Their scripts remain in `tools/experiments/`.

**Nothing is published or tagged.** This records the evidence for the release-preparation PR. Per your instruction, the **final merged release commit** gets its own release-candidate validation (the same gates, re-run on `main`) before you approve publication. Write-enabled stays **NO-GO**, and fingerprinting stays blocked (option C).

## 0. Final code head and the review corrections (2026-12-06)

**Final code head:** `4240205`. Commits after it change only this document. **All 68 checks are green at `4240205`.**

| Workflow | Run |
|---|---|
| M25 | 47595561120 |
| M27 | 47595561268 |
| Running-Lidarr scale | 47595561141 |
| 3.2.x smoke | 47595561139 |
| Isolation and disk specs | 47595561299 |
| Native characterization | 47595561161 |
| M24 | 47595561318 |
| M23 | 47595561248 |

**Your decisions:**
- the documented memory ranges are accepted for beta 2 (inventory Off by default), and a longer memory soak is a separate, non-blocking investigation;
- the 35-day window is accepted for **historical** observations only, never as proof of current availability;
- servarr-independent CI is desirable but non-blocking;
- fingerprinting and writer functionality stay disabled.

**Availability-rotation consistency fixes (your review):**
1. **Later findings are persisted.**
   - A file that embedded-tag inspection finds resized, missing or unreachable now has that finding written into the rotation state (`AvailabilityRotation.RecordLater`), and the state is saved again.
   - The run's earlier observation cannot reappear on the next run.
   - Spec **V09**.
2. **Unavailable storage suppresses history.**
   - Every root folder of an eligible copy is checked in each run: one bounded stat per root, on the same worker and under the same rules (`BoundedProbe.ProbeRoots`).
   - Copies on a root that does not answer as available, or after the worker got stuck, are **Unavailable for this run**, including copies outside the rotation window. No earlier observation may claim availability for them.
   - The stored history is kept, with its date, for later runs.
   - Specs **V10** and *Beta 2 bounded probe: every root is checked per run…*.
3. **Honest counters.**
   - `confirmedThisRun` counts definite answers only.
   - `uncheckableThisRun` counts copies answered Unavailable. They are recorded so nothing older is believed instead, and they are never counted as checked.
   - `unreachedThisRun` counts copies the run never reached. Such a copy keeps its earlier evidence **with its earlier date**, and the decision states "observed in an earlier run".
   - The report notes say all of this.
   - Spec **V11**.

**What did not change:** the file budget (2,000), the rotation strategy and zero action-eligible space.

**Final consistency correction (second review):**
- **The defect:** `ProbeRoots` checked every root, but the window probe (`BoundedProbe.Run`) checks the window's roots again. A root that passed the first check and failed the second, without latching the worker, still let earlier observations of its files **outside** the window be used, because suppression saw only the first result.
- **The fix:**
  - `Run` now reports the root outcomes it decided (`ProbeReport.Roots`, an optional trailing field);
  - `BoundedProbe.UnavailableRoots` combines both checks, and any root not confirmed available by both is unavailable (all of them after a stuck worker);
  - suppression uses that combined snapshot.
- **Not changed:** the worker, the file budget, the timestamps and the rotation progress.
- **Regression test:** disk spec *a root available at the pre-check but unavailable at the window probe suppresses history OUTSIDE the window*. It drives the real probe and the real rotation; the mutation that drops the second check fails it.
- **Report wording** now says that a copy which could not be checked is unavailable and uses no earlier observation, while an unreached copy keeps only its earlier, **dated** observation.
- **Specs:** Core 130/130; disk 49/49 locally; the release scan still shows `AUDIT_SCAN_OK` and `PROCESS_SITE none`.
- **Evidence for the final, merged commit:** recorded in §9 after merge.

**Evidence:**
- Core specs **130/130**. Mutation-checked: disabling `RecordLater` fails V09, and disabling the suppression fails V10.
- Linux disk specs green in CI (run 47595561299).
- The M25 inventory lane's coverage report on the final head shows the new counters: `confirmedThisRun=10, uncheckableThisRun=0, historySuppressedStorageUnavailable=0`.
- The running-Lidarr scale run at `4240205` (47595561141) reproduces the earlier results on healthy storage, run by run: undecided 1,352 / 828 / 858 at 10k and 47,511 / 46,938 / 46,371 at 250k; `confirmedThisRun` equals the copies answered; no suppression. The database phase is 0.4 / 2.6 / 4.1 / 9.4 s at 10k / 50k / 100k / 250k.
- Release package at `4240205`: `Crescendarr-v0.25.0-audit-beta.2.net8.0.zip` SHA-256 `e569c758…61fe2`; reproducible DLL `83305726…`.

## 1. Approved decisions and where they are implemented
| Decision | Implementation |
|---|---|
| D1: `v0.25.0-audit-beta.2` | `CrescendarrChannel` default `audit-beta.2` (M25 builds the release as `audit-beta.2`, and the update test as `audit-beta.3`) |
| D2: no fingerprint foundation in the release DLL | `Compile Remove` unless `-p:CrescendarrFingerprintFoundation=true`; M25 requires `PROCESS_SITE none` and `RELEASE_SURFACE_OK`, and separately scans the foundation build |
| D3: Recording inventory Off/Daily, default **Off** | Connect field `recordingInventory`; the scheduler queues it only when Daily; the executor skips it when Off, even when pushed |
| D4: cut before the fingerprint PRs | #81–#86 are not merged; their file names are also excluded from release builds |
| D6: Lidarr 3.2.x smoke (non-blocking) | `beta2-lidarr32-smoke.yml` |
| D7: rotating availability coverage | `Crescendarr.Core.Recordings.AvailabilityRotation`, wired in `RecordingInventoryRun` |
| D8: #88 | squash-merged at `55419c3` as **`691e7b9`**; main's checks green (pure planner, journal lab, download inventory) |

## 2. Release DLL scanner evidence (M25, run 47582243461 at `ace5cb5`; re-run on every later head)
- `AUDIT_SCAN_OK no library-mutation capability found`: the metadata/IL scan.
- `PROCESS_SITE none`: **no external process execution site**.
- `FPCALC_CALLERS 0`.
- `RELEASE_SURFACE_OK`: none of `CrescendarrImportExecutor`, `CrescendarrImportCommand`, `CrescendarrRecoverCommand`, `CrescendarrApproveCommand`, `CrescendarrProposeCommand`, `CrescendarrCycleCommand`, `CrescendarrImportBoundary`, `FpcalcRunner`, `FpcalcLocator`, `LinuxProcView`, `FingerprintSlot`, `FileSlotStore`, `AudioStager`, `FingerprintScanOrchestrator` or `SlotRecovery` appears in the DLL. The writer build contains `CrescendarrImportExecutor` (positive control).
- `WRITER_BUILD_REJECTED 36`: the scanner still rejects the writer build.
- `FOUNDATION_SCAN_OK`: the research foundation (not released) has one fpcalc site, 0 callers and 0 reachability.
- **Reproducible:** `REPRODUCIBLE_DLL` (two clean builds identical); both packages built twice byte-identical; `M26_NATIVE_ASSET_OK`.

## 3. Lifecycle evidence (M27, LinuxServer.io 3.1.6.5079-ls49, real SABnzbd, kernel CIFS library; run 47582243636 at `ace5cb5`)
- **V1 is the actual published beta 1 asset**, pinned SHA-256 `70063a9e…c83a6` (checked against the pin and against the release's own `.sha256`).
- **Install** of beta 1 through Lidarr's installer, then an audit cycle (beta 1 state written).
- **Upgrade** to beta 2 through the installer:
  - the DLL is exactly the scanned beta 2 DLL;
  - Connect mode, clients, folders and interval are preserved;
  - the new fields read Off;
  - the audit cycle continues on beta 1's state with `errors=0`;
  - the report is rewritten in schema 2;
  - **the recording inventory stays inactive** (a pushed command is skipped, and no `recordings/` folder appears).
- **The functional steps on beta 2** (stock CDH ON):
  - previews;
  - a symlinked path refused;
  - an unselected client ignored;
  - 8 injected writer commands refused;
  - an invalid mode refused;
  - SMB server frozen, then resumed with identical previews;
  - restart.
- **Inventory and embedded tags on:** the inventory and its rotation state are written under `crescendarr-audit/recordings`; the stored settings are verified in Lidarr's database.
- **Rollback to the published beta 1 with the new settings and state present:**
  - beta 1 runs and reads its settings;
  - it does not know the new fields;
  - the audit cycle runs with `errors=0`;
  - no configuration error;
  - **the beta 2 settings survive in the database**;
  - **beta 2's inventory files are untouched**.
- **Re-upgrade:** every beta 2 setting returns; the inventory reuses its rotation state (no reset); the audit cycle runs.
- **Uninstall:**
  - exactly the plugin folder is removed;
  - stock logs it;
  - no Crescendarr code runs afterwards;
  - stock Lidarr is healthy;
  - stock settings are unchanged.
- **Reinstall:** the scanned beta 2 DLL.
- **Attribution:** every step after the upgrade from beta 1 is `NO_LIBRARY_CHANGE`. The single library change in the run, `after-good-with-stock-cdh`, is **stock Lidarr's own import**, attributed through stock History. Stock settings were unchanged at every step, and Crescendarr's files exist only in `crescendarr-audit/` and its plugin folder.
- **The last step (fresh defaults after reinstall) failed on a harness race:** the state was deleted while the startup cycle was still writing. It is fixed in `ccc65a8` by stopping Lidarr first, and it is re-run on the later heads.

## 4. Infrastructure failures, kept separate from code
- On several runs, `lidarr.servarr.com` answered HTTP 521, so stock Lidarr's own `CheckHealth` failed and the health assertions of M20, M24, M25 and M27 failed with it.
- Every such failure shows `521:521` in its log, and the same lanes pass on re-runs.
- Only failed jobs of the **current** head were re-run, after servarr answered again.

## 5. Performance and responsiveness on a running stock Lidarr (`beta2-scale-daemon.yml`)
The library is cloned from the stock-seeded M25 fixture (MusicBrainz ids remapped per clone, files hardlinked to real seeded files). The release DLL runs three back-to-back inventory runs with tag inspection on (budget 100).

| Tracks (files, artists) | Inventory run before the bulk-read fix (DB phase) | After the fix (DB phase) | Peak Lidarr RSS, runs 1/2/3 (after) | Idle RSS | API p95 during run (idle) | Stock command median during run (idle) |
|---|---|---|---|---|---|---|
| 10,010 (4,235, 770) | 3.0 s (1.8 s) | 1.8 s (0.6 s) | 396 / 455 / 461 MiB | 238 MiB | 3–38 ms (2 ms) | 306–357 ms (307 ms) |
| 50,024 (21,164, 3,848) | 47 s (44 s) | 7.3 s (2.5 s) | 658 / 816 / 1,075 MiB | 284 MiB | 53–118 ms (3 ms) | 309–327 ms (314 ms) |
| 100,022 (42,317, 7,694) | 259 s (252 s) | 10.2 s (4.0 s) | 966 / 1,392 / 1,616 MiB | 336 MiB | 37–142 ms (3 ms) | 306–346 ms (309 ms) |
| 250,016 (105,776, 19,232) | 1,606 s (1,591 s) | 24.9 s (9.7 s) | 2,203 / 2,935 / 3,327 MiB | 304 MiB | 104–155 ms (3 ms) | 306–390 ms (308 ms) |

**Runs:** before = 47582243519 at `ace5cb5`; after = 47590011028 at `ccc65a8`.

- **Cause of the slow database phase:** the per-artist stock queries. Each `GetFilesByArtist` is a five-table join filtered by artist, plus one lyric query per artist and one `GetRelease` per non-monitored release.
- **The fix:** one bulk read each, filtered in memory with the **same selection**. Evidence: the undecided-recording counts and coverage are **identical run by run** before and after at every size (for example 47,511 / 46,938 / 46,371 at 250k).
- **Responsiveness:** stock command latency did not change. API p95 rose from a few milliseconds to at most about 155 ms while the inventory ran (its work is now concentrated into seconds, not spread over minutes). No API call or stock command failed.
- **Memory:** peaks grew over back-to-back runs. .NET keeps memory it has used, and this measurement cannot distinguish that from a leak. It is documented with the measured ranges, the inventory is **Off by default**, and the help text states the cost. **Open item:** a longer soak (daily cadence, several days) before claiming a stable peak.
- **Coverage over runs** (rotation, healthy storage): about 2,000 more copies per run at every size; for example at 250k, never observed 94,161 → 92,162 → 90,162. At 10k, full coverage by run 2. Tag cache: 100 reads per run, cache hits 0 → 100 → 200.
- **Synthetic pure-Core harness** (`tools/benchmarks/inventory`, no Lidarr): full coverage in 1 / 5 / 10 / 24 daily runs at 10k / 50k / 100k / 250k; 0 undecided recordings after full coverage; rotation state 0.4 / 1.9 / 3.8 / 9.5 MB. It does **not** establish Lidarr responsiveness; §5's running-Lidarr numbers do.

## 6. Lidarr 3.2.x develop smoke (D6, non-blocking)
- The release DLL, built against the 3.1.6.5079 references, ran on **Lidarr 3.2.1.5196 develop** (SHA-256 pinned).
- Results: M25 `audit-readonly` → `M25_LANE_COMPLETE`; M25 `recording-inventory` → `M25_LANE_COMPLETE` (run 47582243588).
- This is informational only. 3.2.x remains unsupported.

## 7. Release checklist (status at the PR head; repeat on the merged commit)
1. [x] D1–D8 decided; #88 merged (`691e7b9`).
2. [x] Release-preparation implementation (#90): version, opt-in inventory, rotation, release-surface exclusion, docs.
3. [x] Core specs 130/130, including 11 rotation specs (mutation-checked), and the review's three consistency fixes (§0).
4. [x] M25 green: release scan, foundation scan, reproducible DLL and packages, inventory lanes including Off-skips.
5. [x] M27 lifecycle from the **published** beta 1: upgrade, rollback with new state, re-upgrade, uninstall and reinstall (the fresh-defaults step is re-run after its harness fix).
6. [x] Running-Lidarr scale: database phase fixed; memory documented.
7. [ ] **Your review and merge of #90** (not merged by me).
8. [ ] **RC validation of the merged `main` commit:** M25, M27, M23/M24 audit lanes, native characterization, the scale workflow (dispatch from `main`) and reproducible packages. Record the release asset SHA-256.
9. [ ] Release notes `docs/release/v0.25.0-audit-beta.2.md` final, with the measured numbers from step 8.
10. [ ] **Your approval to publish**, then tag `v0.25.0-audit-beta.2` as a pre-release with one `net8.0.zip` and its `.sha256`.
11. [ ] After publication: resume the fingerprint PR merge order (#85, #81, #83, #86), which stays blocked from operational use under option C.

## 8. Remaining items for your approval or attention
- **Merge #90** at its final head (this commit), and the documentation PRs #89 and #91, which are ready for review.
- **After the merge:** RC validation of the exact merged commit (step 8), then your separate publication decision.
- **Non-blocking, by your decision:** the memory soak; servarr-independent CI.
- **Separate and independent:** W1 slice 1 (draft #92, writer prototype only; write-enabled stays NO-GO).

## 9. Final release validation of the merged commit

**Release commit (tag and asset target): `5a6f4e15e714cd2670d3ffe40497e4e54036192b`** (squash merge of #90, 2026-12-06).
- **Reviewed PR head** before the merge: `c1038e8c769d1d4fa25f43fb7b79ebff85a3acca`, with all 65 checks green. It was merged with `--match-head-commit`.
- **Merged tree** `9c34f0a0…` equals the merge of that head with the docs-only #89 and #91, which touch no file in common with #90.
- **Code identity:** `src/`, `tests/`, `tools/` and `.github/` are byte-identical to the reviewed head.

**This section is recorded by a later docs-only commit.** That commit is **not** the release commit: the tag `v0.25.0-audit-beta.2` and its asset must point at `5a6f4e1` (the commit built and validated below), not at this docs commit. The release notes at `5a6f4e1` already state that checksums and runs are recorded separately, so no release-surface file changes after validation.

| Gate (all at `5a6f4e1`) | Run | Result |
|---|---|---|
| M25 candidate: reproducible build, IL scan, packaging; daemon lanes audit-readonly, recording-inventory (local, CIFS), package-lifecycle | [47607010056](https://github.com/GQuX/lidarr-plugin-crescendarr/actions/runs/47607010056) | success |
| M27 LinuxServer.io 3.1.6.5079-ls49, real SABnzbd, kernel CIFS, real plugin installer: install, restart, upgrade, rollback to published beta 1, re-upgrade, reinstall with defaults, uninstall | [47607012133](https://github.com/GQuX/lidarr-plugin-crescendarr/actions/runs/47607012133) | success (140 `CHECK_OK`, 0 failed) |
| M23 kernel CIFS durability (6 lanes) | [47607014222](https://github.com/GQuX/lidarr-plugin-crescendarr/actions/runs/47607014222) | success |
| M24 registry re-evaluation (4 lanes) | [47607016161](https://github.com/GQuX/lidarr-plugin-crescendarr/actions/runs/47607016161) | success |
| Native Lidarr safety characterization | [47607017988](https://github.com/GQuX/lidarr-plugin-crescendarr/actions/runs/47607017988) | success |
| Core (pure planner) specs | [47606991964](https://github.com/GQuX/lidarr-plugin-crescendarr/actions/runs/47606991964) (push) | success |
| Journal and recovery lab (disk specs) | [47606991969](https://github.com/GQuX/lidarr-plugin-crescendarr/actions/runs/47606991969) (push), [47607020000](https://github.com/GQuX/lidarr-plugin-crescendarr/actions/runs/47607020000) | success |
| Inventory specs | [47606992036](https://github.com/GQuX/lidarr-plugin-crescendarr/actions/runs/47606992036) (push), [47607021837](https://github.com/GQuX/lidarr-plugin-crescendarr/actions/runs/47607021837) | success |
| Running-Lidarr scale (10k / 50k / 100k / 250k tracks, 3 runs each) | [47607025884](https://github.com/GQuX/lidarr-plugin-crescendarr/actions/runs/47607025884) | success; 250k: wall 23.2–23.5 s, DB 9.2–9.5 s, ~2,000 files probed per run |
| Lidarr 3.2.1.5196 develop smoke (informational, non-blocking) | [47607023675](https://github.com/GQuX/lidarr-plugin-crescendarr/actions/runs/47607023675) | success |

**Required results (M25 run 47607010056):**
- `REPRODUCIBLE_DLL first=c4f1434e… second=c4f1434e…` (two clean builds, byte-identical); candidate ZIPs packaged twice, byte-identical.
- `AUDIT_SCAN_OK no library-mutation capability found`
- `PROCESS_SITE none`, `FPCALC_CALLERS 0`, `FPCALC_REACHABLE_FROM 0`
- `RELEASE_SURFACE_OK no writer, process-execution or fingerprint type in the release DLL`
- `WRITER_BUILD_REJECTED 36 violations (positive control)`; the native packager also refused the writer DLL ("audit-only build markers are missing").
- `FOUNDATION_SCAN_OK` (fingerprint foundation, never released)
- `M26_NATIVE_ASSET_OK net8.0.zip only pre-scanned DLL, deterministic, checksum verified`

**Release artifact:** CI artifact `crescendarr-audit-beta-candidate`, id `15969089630`. The artifact ZIP's digest is `sha256:453f2ed280eb478a768d1f7b88364c5cafda19af93c85a3c1030ca638b6c43f8`.

| File | SHA-256 |
|---|---|
| `Lidarr.Plugin.Crescendarr.dll` (release DLL, inside both beta.2 packages) | `c4f1434ea65599dee6b648179730a0437465170db8da1b09638a26f065edde16` |
| `Crescendarr-v0.25.0-audit-beta.2.net8.0.zip` (**the release asset** for Lidarr's native installer; contains only the DLL) | `2ce2b0e4ee057d617104bdc7212fcf1ebe66d1e7b6b617ccb2f6fba5699bc4df` |
| `crescendarr-audit-beta-0.25.0-audit-beta.2.zip` (manual bundle: DLL, README, CHANGELOG, LICENSE, notices, SHA256SUMS) | `a3edd411e81579a6aeade16f52ae42b1d75640048b668c5b6c048c61f4b95396` |
| `crescendarr-audit-beta-0.25.0-audit-beta.3.zip` | **test-only** upgrade target for the lifecycle lanes (DLL `4ccbbceb…`); **not a release asset** |

**Minimum Lidarr version:** `3.1.6.5079` (stable; the official binary or LinuxServer.io `3.1.6.5079-ls49`).

**Release notes:** [`docs/release/v0.25.0-audit-beta.2.md`](../release/v0.25.0-audit-beta.2.md) as at `5a6f4e1`.

**Status:** audit-only, zero process sites. **Published** as the pre-release [`v0.25.0-audit-beta.2`](https://github.com/GQuX/lidarr-plugin-crescendarr/releases/tag/v0.25.0-audit-beta.2) on 2026-12-06 after owner approval: the tag points at `5a6f4e15e714cd2670d3ffe40497e4e54036192b`, and the two assets (the native ZIP and its `.sha256`) are the files of CI artifact 15969089630, verified by checksum before the upload and again after a re-download from the release.

**Post-publication correction (owner-approved, 2026-12-06):** the release was first created with `target_commitish` = the commit SHA, which Lidarr 3.1.6.5079's installer ignores (it accepts only `main`/`master` for a repository URL without a tree). The real-GitHub verification caught it: beta 1 was offered no update. Only `target_commitish` was changed, to `main`. Before and after, the tag resolved to `5a6f4e15e714cd2670d3ffe40497e4e54036192b`, the asset IDs (839622871, 839622873), sizes and digests were identical, and the release stayed a pre-release. Future releases follow `docs/release/publication-procedure.md`.
