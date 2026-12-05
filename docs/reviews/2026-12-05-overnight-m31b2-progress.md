# Overnight M31b-2 development run: authoritative progress and handoff (2026-12-05)

This is the single progress document for the overnight run, including its resumed session. It is the **consolidated morning handoff**.

**Standing boundaries, all held:**
- **No releases, no deployment.** Nothing was merged except the approved #80.
- **No production access.** Production Lidarr, NAS, SMB shares, library, lyrics, download clients and production databases were never touched. Every experiment ran on fresh GitHub-hosted VMs or local throwaway containers.
- **No operational fingerprinting.** fpcalc has **zero callers** from the plugin.
- **Write-enabled Crescendarr is NO-GO.** The writer build is still rejected (`WRITER_BUILD_REJECTED`).
- **No new process sites, P/Invoke or shell execution.** There is still exactly one process site (`FpcalcRunner::Launch`), and no scanner exceptions were broadened.
- **All implementation PRs are drafts.**
- **The later corrective session (§0) held the same boundaries.** Its decisions, corrections, current heads and CI are in §0; §§1–12 below are the overnight record.

## 0. Corrective session after review (2026-12-05, later): decisions, corrections, current heads

**Your decisions, recorded:**
1. **Decoder: option C.** Operational fingerprinting stays blocked until an acceptable maintained, pinned decoder or a meaningful runtime sandbox exists. #82 now records this, and qualifies its findings: they establish ordinary decoder behaviour, **not** guarantees against arbitrary code execution or every malformed input.
2. **Root** is part of the trusted administrative boundary in the supported layouts. This is documented in the design doc §11.2, together with the open-file scan's limits: descriptor passing, UID changes, mount aliases, renamed files and other namespaces. Known open descriptors still block cleanup, and unverifiable non-root ownership fails closed.
3. **Every `hidepid` configuration is refused**, as implemented.
4. **The D-state hooks stay off main.** On #87 they are now compiled **only into the spec program** (`CRESCENDARR_TEST_HOOKS`, defined solely by the spec project). The M25 scan fails if a hook name appears in the plugin DLL. The production runner source changes only by `#if` blocks, which the plugin build compiles out.
5. **All acoustic verdicts stay experimental** until real-audio calibration.

**Heads now** (all drafts; nothing merged; CI in §0.4):

| PR | Head | Change this session |
|---|---|---|
| #81 | `3b3a2de` | A–D corrections (§0.1); unambiguous crefs |
| #82 | `a0335b0` | decision C, qualification, and the new options report `m31b2-decoder-options.md` |
| #83 | `edfad56` | cross-milestone corrections (§0.2); native-lane and container-lane fixes (§0.4) |
| #84 | this commit | this section |
| #85 | `f3795a5` | unchanged: no overlap with #81 or #83; 51/51 still green |
| #86 | `0707f50` | #83 merged, and the store is bound to its fingerprint folder (§0.3) |
| #87 | `8fcdfa0` | #86 merged, compile-time-only hooks, harness on the new store lifecycle |

### 0.1 #81 corrective review
- **A. Storage lost across a restart:**
  - **The fault:** `Open` created the folder and lock, so a new instance on a vanished or empty AppData silently started an empty store.
  - **The fix:** `Initialize` (first time only: creates only the leaf folder, the lock and a store-id marker; never the AppData chain) is now separate from `Open(folder, expectedStoreId)` (reopen only; creates nothing). A missing, empty or substituted store is refused, including by an **independent new process**.
  - **Persistent storage only:** **tmpfs and overlay are refused** for the store, and the store folder must be on its parent's mount.
  - **Deployment contract:** design §10.4a. The store id is recorded in Lidarr's database on the same volume. Re-initializing after a loss is an operator action, and restoring a backup is safe only after a reboot.
- **B. Offline recovery:**
  - each identity is probed **only in its own boot, PID namespace and visibility context**, never as a raw PID across namespaces;
  - **any** non-Gone assessment, finalized or interrupted, needs a written attestation;
  - the confirmation phrase is always required;
  - "offline" is an explicit operator attestation (`--lidarr-stopped`), plus a best-effort refusal when a Lidarr process is visible;
  - attestations are documented as **operator statements, not proof**.
- **C. Read-only inspection:** `OpenReadOnly` never creates, locks or removes anything. It reads while another process holds the lock, and the folder listing is unchanged afterwards.
- **D. Lock and mount guarantees:**
  - the mount instance (including the **mount ID**) and the marker are re-checked before every operation and every mutation;
  - the guarantees are scoped to concurrent Crescendarr operation and ordinary storage failure. Deliberate administrative tampering is detected best-effort only.
- **Evidence:**
  - Linux specs (non-root, ext4 volume): all store and recovery specs pass, including **5 new ones** (lifecycle, storage replaced, read-only, recovery contexts, refusals extended);
  - the only failures on #81 alone are the 3 known non-reaping-PID-1 runner specs, which #83 fixes;
  - **mutation-tested:** removing the expected-id check, read-only mode, or the namespace check makes the lifecycle, read-only and recovery-context specs fail respectively.

### 0.2 #83 cross-milestone review
- **Recovery must not forget staged files.**
  - **The defect:** `RecoverOffline` deleted the record, which is the only ledger of retained staged files.
  - **The fix:** a record with attempts is now rewritten as **`Recovered`**, keeping every attempt and the attestation. An invalid record listing attempts is never cleared.
  - `Recovered` clears the process latch only. A retained file is deleted only where ownership is **verifiable**: a different boot, or the same boot **and** PID namespace without `hidepid`, **and** no holder in the open-file scan. Otherwise the file stays recorded and counted, and the slot stays taken until a reboot.
- **Per-handle checks:** every library chunk is read through a handle whose **own** length and modification time must match Lidarr's record before and after the read, not only the path before and after the whole copy.
- **Partial read then exception:** previously **not counted** at all; it now counts in full.
- **Cleanup bounds:** `Release` now also refuses a staging folder off the trusted local mount. The quota fails closed if the folder holds anything other than regular files.
- **Runner bound to the stager:** the public `FpcalcRunner` constructor takes the `AudioStager`; the explicit-root constructor is internal. The staging mount is re-checked before every launch.
- **A regression from the overnight zombie fix, caught by the container lane:**
  - a thread group being torn down reports **0 threads** while `Z` or `X`;
  - `ParseStat` treated that as malformed, so a cleanly exited fpcalc became Unresolved (a race);
  - it is now "exited", while a running process claiming 0 threads stays malformed. Spec added.
- **Evidence:** **78/78** Linux specs pass with a non-reaping PID 1 (local container, real pinned fpcalc).

### 0.3 #86 and #87
- **#86:**
  - the orchestrator refuses a store that is read-only or belongs to another fingerprint folder;
  - its spec now initializes the store in an existing state folder;
  - **83/83** Linux specs pass;
  - **#85:** no regression, nothing to change.
- **#87:**
  - the harness initializes the store once and reopens it in "restarted" processes;
  - the D-state workflow was re-dispatched on the new head (§0.4).

### 0.4 CI at the current heads
| PR | Head | Checks | Key runs |
|---|---|---|---|
| #81 | `3b3a2de` | **56/56** | M25 47563694988 (after re-running the failed jobs of the current head once servarr recovered) |
| #82 | `a0335b0` | **22/22** | |
| #83 | `edfad56` | **58/58** | isolation 47567208185 (host lane and clean container lane), native 47567208248, M25 47567208191 |
| #85 | `f3795a5` | **51/51** | unchanged |
| #86 | `0707f50` | **60/60** | isolation 47567211372, native 47567211277, M25 47567211285 |
| #87 | `8fcdfa0` | **36/36** | native 47567216105, M25 47567215931 (`TEST_HOOKS_ABSENT_FROM_PLUGIN`), **D-state 47567215962 `DSTATE_EXPERIMENT_OK`**: open path Unresolved in 12.0 s, a restart refused, then cleared; mid-read `MIDREAD_PROVEN`, TimedOut in 8.06 s with fpcalc gone while frozen. Same result on 47557631181 at `18fa3c5` |

**Scanner guarantees at every head (M25):** `AUDIT_SCAN_OK`; the single `PROCESS_SITE …FpcalcRunner::Launch`; `FPCALC_CALLERS 0`; `FPCALC_REACHABLE_FROM 0`; `WRITER_BUILD_REJECTED 36`; a reproducible DLL.

**CI incidents during this session, and how each was classified:**

| Failure | Where | Class | Evidence and action |
|---|---|---|---|
| native-characterization **CS0246** (`AudioStager` not found) | #83, #86, #87 | **Code: my regression** | The runner's new stager constructor widened its source closure, but the native lane copies sources into Lidarr's Core.Test. **Fixed at #83:** the lane now copies the closure, and `Disk.cs` got explicit usings. Propagated forward |
| native **CS0419** ambiguous `cref` | #83, #86, #87 | **Code: my regression** | Overloaded `Initialize`/`Open`/`OpenReadOnly`. **Fixed at #81** with exact crefs, then propagated |
| native **IDE0005** unnecessary using | #83, #86, #87 | **Code: my regression** | Lidarr enforces IDE0005. I reproduced it locally: the old set gave CI's exact 3 errors and the fix gives none. **Fixed at #83**, then propagated |
| runner-specs container lane: 11 store specs "not on a trusted persistent filesystem (overlay)" | #83, #86, #87 | **Test environment, by design** | The clean container's `/tmp` is overlay, which the store now correctly refuses. The lane now puts TMPDIR on a bind mount of the runner's ext4 disk, like a `/config` volume. **No assertion was weakened** |
| M20 / M24 / M25 / M27 **health** assertions | #81, #83, #86 | **Infrastructure** | Every failing log shows `HttpException [521:521]` from `lidarr.servarr.com` (Cloudflare: origin down). Stock Lidarr's own `CheckHealth` command failed, so the health checks that read it failed. At the same time, the same lanes passed on other heads carrying identical or superset code, and the endpoint timed out from outside too. It answered HTTP 200 later, and re-running only the current head's failed jobs passed |
| `cifs-unmounted`: `curl: (56) Connection reset` downloading the pinned Lidarr tarball | #86 (superseded head) | **Infrastructure** | It failed before any code ran |
| `cifs-server-loss`: `IMPORT_OUTCOME` not seen in time | #81 `3b3a2de` | **Known writer-prototype defect #72, recurring (corrected: first reported here as a "flake")** | The same signature as #72: `NATIVE_IMPORT … Imported`, then no outcome while SMB is frozen. It is not caused by #81, which touches nothing on the writer path, and the lane passed on every superset head at the same time. The re-run passed. **This is evidence that #72 still reproduces intermittently**, recorded on #72. Write-enabled stays NO-GO |

**Re-runs:** only failed jobs of **current** heads, once servarr recovered. Runs of superseded commits were cancelled (29 in total).

### 0.5 Decoder research (new report on #82)
- **Lidarr has moved:** `develop` switched to fpcalc **1.6.2** (`Openur.ChromaprintStatic` 1.6.2.14, FFmpeg 9.x, Lavc 63.24) together with **.NET 10** on 2026-11-17. **No released Lidarr ships it yet** (v3.2.1.5196 predates the switch).
- **Upstream chromaprint is maintained again:** 1.6.0 (2025-08), 1.6.1 (2026-07) and 1.6.2 (2026-10), the last with FFmpeg 8.0.
- **Neither new binary embeds its FFmpeg configuration,** so #82's static configuration gate must move to verifying the build script, plus the dynamic trace.
- **Earliest realistic unblock under C:** a Lidarr *release* that ships a maintained fpcalc, re-traced and re-calibrated. It is still not a sandbox.
- **Recommended spikes:**
  - a managed-decoder spike (it removes the native memory-safety class);
  - operator-level LSIO sidecar isolation as documented hardening.
- **Prerequisite for any future Lidarr release:** the plugin needs a **.NET 10** compatibility check.

### 0.6 Remaining blockers
- **Decoder (C):** blocked until a maintained pinned decoder or a sandbox exists.
- **Real-audio calibration:** required before any verdict surfaces.
- **Production topology:** NAS and kernel not verified (the D-state evidence comes from loopback Samba on one kernel).
- **Real Lidarr restart:** still simulated by new processes.
- **Wiring:** the plugin must record the store id in its configuration and call `Initialize` only when none is recorded (§10.4a).
- **.NET 10:** compatibility for the next Lidarr release.

## 1. PRs (overnight heads; superseded by §0)

| PR | Content | Base | Final head | CI at final head |
|---|---|---|---|---|
| #80 | M31b-2a fpcalc isolation | main | merged as **`646be66`** | main green (§2) |
| #81 | M31b-2b.1 persistent reservation store and recovery | main | `9416cd5` | **21/21** |
| #82 | Decoder isolation research | main | `be78584` | **24/24** |
| #83 | M31b-2b.2 bounded staging and ledger | #81 | `ea4c183` | **58/58** (isolation 47540971601, M25 47540971566) |
| #84 | This document | main | (this commit) | docs |
| #85 | M31b-2c pure acoustic comparison | main | `f3795a5` | **51/51** |
| #86 | M31b-2d manual-scan orchestration (synthetic provider) | #83 (contains #85) | `3155541` | **60/60** (isolation 47541273938, M25 47541273917) |
| #87 | Phase 7: genuine kernel D-state experiment | #86 | `3f1c650` | **37/37**, `DSTATE_EXPERIMENT_OK` incl. mid-read (47546110139) |

**Dependencies:** `main ← #81 ← #83 ← #86 ← #87`. #86 also merges #85. #82, #84 and #85 are independent.

**Recommended review and merge order:**
1. #81
2. #83
3. #85 (at any point before #86)
4. #86
5. #87, harness only (see §7 on its test seam).

#82 and #84 can be reviewed at any time. **All merges are your decision.**

## 2. Phase 1: M31b-2a merge (#80)
- #80 was merged at the reviewed head `9364ef3`, with 19/19 checks passing beforehand. It was squash-merged as **`646be66`**, and the tree is identical to the reviewed head.
- **Main after the merge:**
  - the push workflows passed;
  - dispatched isolation and native Lidarr runs passed;
  - the dispatched M25 `candidate` job passed:

    ```
    REPRODUCIBLE_DLL 30f7586a… (twice)
    AUDIT_SCAN_OK
    PROCESS_SITE FpcalcRunner::Launch   (only)
    FPCALC_CALLERS 0
    FPCALC_REACHABLE_FROM 0
    WRITER_BUILD_REJECTED 36
    ```
  - M25 `daemon (audit-readonly)` failed during the **external `lidarr.servarr.com` HTTP 521 outage** (#8), unrelated to the code, and was rerun.

## 3. M31b-2b.1 persistent store (#81), CI 21/21
Runs:

| Workflow | Run |
|---|---|
| isolation | 47500203795 |
| journal | 47500203741 |
| M25 | 47500203778 |
| M27 | 47500203743 |
| native | 47500203878 |
| planner | 47500203729 |

**Implemented:**
- `FileSlotStore`: `flock` via `FileShare.None` on a never-replaced lock file, a per-path semaphore, a `/proc/self/fd` lock identity check, and an allow-list of local filesystems. It refuses disabled .NET locking, a failed exclusion self-test and a changed mount. The envelope carries a random version, SHA-256 and a 64 KiB bound; writes use temp file + fsync + rename at scanner-enforced barrier sites.
- `SlotRecovery`: two-phase recovery. Inspection is read-only; offline recovery is bound to the token, version and identities, and needs a typed confirmation plus host evidence.
- `tools/fingerprint-recovery` (offline CLI).
- Procfs hardening: any `hidepid` fails closed, /proc must be our own namespace, and absence is typed.

**Tested** with independent processes:
- create races;
- compare-and-swap increments (no lost updates);
- 16 threads;
- a SIGKILLed lock holder;
- `FailFast` at every crash point;
- a replaced lock file;
- the recovery matrix.

**Mutation-tested:** the exclusion self-test and the race specs. **LSIO characterized:** no `hidepid`, `/config` is ext4 (named volume) or 9p (Docker Desktop bind, refused), and the fpcalc hash matches the pin.

## 4. M31b-2b.2 bounded staging (#83)
**Implemented:**
- Core staging: container identification, MP4 external-reference refusal, `staging-v1` policy and the byte budget.
- The schema-4 reservation record as the SMB-safe ledger.
- Run reservations: Staging → Launching → Running → Staging.
- Runner run mode with a forced `-format`.
- `AudioStager`: barrier-site file operations, conservative cleanup, and a per-task open-file scan (§9).

**Tested:** 72 storage specs at #83's head on Linux, with a non-reaping PID 1 and python3. The real pinned fpcalc fingerprints a staged prefix (948 items). The cases include frozen and late reads, changed files, budget, quota, ledger failure, cleanup, recovery, zombies, a real zombie leader, and staging-mount refusal.

CI has two lanes:
- **Host lane:** must run the real zombie-leader case.
- **Clean-container lane:** fails on any skip, and its PID 1 never reaps.

## 5. Decoder isolation research (#82), CI 24/24 (run 47500875498)
**Conclusions for all three pinned binaries:**
- FFmpeg 4.4 is built with `--disable-network`, and only the `file`/`pipe` protocols exist.
- QuickTime `alis` external references are parsed but **not followed** (`enable_drefs` off), verified with ffprobe and `strace`.
- Probing ignores file extensions.
- A forced `-format` decodes identically and refuses mismatched input.

**Residual risk:** FFmpeg 4.4 memory safety, unsandboxed, as Lidarr's user. **Operational fingerprinting stays blocked** pending your choice of a/b/c. Provisional: **(c), blocked**.

## 6. Pure acoustic comparison (#85), CI 51/51 (corpus run 47503103794)
**Implemented:**
- calibration: items = 8.080 × min(120, s) − 21.7, tolerance −8;
- BER at the best alignment within ±100 items;
- an 81-item segment profile;
- **experimental** bands of 0.95 and 0.80;
- an ambiguity check only when best ≥ 0.80;
- refusal of low-information audio.

**Evidence policy (re-verified in the safety review):** only `Challenges` sends a recording to review. `Supports` is **never read** anywhere in `src`, and nothing in the plugin supplies acoustic findings yet.

**Tested:** a synthetic 30-variant corpus regenerated in CI gave 0 false Supports and 0 false Challenges. **Real-library accuracy: unverified.**

## 7. Orchestration (#86) and the genuine D-state experiment (#87)

### #86 orchestration
**Pure planning:**
- the cache key covers every field (binary hash and version, policies, a current stat);
- candidate selection takes whole recordings only, needs tags to agree first, and caps a run at 25 files.

**The orchestrator:**
- takes the persistent store only and is **off by default**;
- uses only a calibrated binary, which **must be the same binary** as the reserved executable (added in the safety review);
- produces evidence only after complete inspection, and keeps staged files recorded whenever the outcome is uncertain;
- has a provider interface with **synthetic implementations only**.

The audit scanner treats `FpcalcRunner`, `AudioStager` and `FingerprintScanOrchestrator` as **manual-only**, with fixture `SCHEDULED_REACHES_STAGER` (31 fixtures in total). Storage specs: 77/77 on Linux.

### #87 genuine D-state experiment

**Environment:**
- a fresh GitHub-hosted VM: kernel 7.0.0-1020-azure, cifs.ko 2.59;
- a loopback Samba server;
- a real kernel CIFS mount verified **hard** on its own option list (`vers=3.1.1, cache=strict, actimeo=1`);
- the server frozen with SIGSTOP.

**Evidence** (runs 47510430181, 47511162742, 47539589718, 47541504917 and **47546110139**, all `DSTATE_EXPERIMENT_OK`):
- **Part 1, real fpcalc in kernel D state:**
  - The runner returned **Unresolved** in 12.0 s (bound 8 + 4 + 3 s).
  - fpcalc stayed in **D** after SIGKILL.
  - The record kept the identity.
  - **A new process (restart) refused to launch** while it was in D.
  - After resume, the pending SIGKILL ended it, and a new launch was allowed.
  - Kernel stack (run 47539589718): `comm=fpcalc state=D wchan=smb2_reconnect`, reached through `path_openat → lookup_fast → cifs_d_revalidate → smb2_query_path_info`.
- **Part 1b, mid-read** (run 47546110139): fpcalc opened the file and read 5.1 MB, then the server was frozen.
  - **Kernel stack while frozen:** `D` in `read → cifs_strict_readv → netfs_buffered_read_iter → filemap_read → filemap_get_pages → folio_wait_bit_common`.
  - **The read wait is killable:** SIGKILL ended it while the share was **still frozen**.
  - **Runner result:** **TimedOut** in 8.07 s with fpcalc **confirmed gone**. The slot was free only after that confirmation.
  - **Earlier run 47541504917:** stalled the same way and was killed, but its stack was sampled only after the kill, so it was reported **INCONCLUSIVE** rather than claimed.
- **Part 2, stager on the frozen share:**
  - `StorageUnavailable` in 3.0 s;
  - the worker latched stuck, with one thread and no replacement;
  - a second attempt issued nothing;
  - zero staged files and zero ledger entries.

**History, reported as it happened** (part 1):
1. **Run 1 was invalid:** fpcalc finished before the freeze. It was reported as a failure.
2. **Run 2 hung the caller.** Kernel stacks showed the calling thread in D in `kernel_clone`/`vfork`. That was a **real production defect** (§9, item 4), fixed.
3. **Runs 3 to 5 passed.**
4. The review of the evidence then tightened the hard-mount check and added the kernel stack.

**Exactly what is proven, and what is not:**

| | |
|---|---|
| **Proven** | **Open/path-lookup path** (unkillable, in `smb2_reconnect`): the runner returns Unresolved within its bound, the reservation persists, a restart is refused, and the process is recovered on resume. **Read path** (killable, in `folio_wait_bit_common` under `cifs_strict_readv`): the runner returns TimedOut within its bound, and the process is gone while the share is still frozen. **Stager:** bounded refusal. **Both kernel outcomes are handled safely.** |
| **Not proven** | The production NAS topology (this was loopback Samba on one kernel version). A real Lidarr restart (simulated by a new process). Long-duration D state. Other kernels, where the read wait may be unkillable; the runner's Unresolved path covers that case, as part 1 shows. |

**Test seam:** #87 adds `FpcalcRunner.BeforeStartForTests`, an internal hook that is null in production, called just before process creation, **only on the experiment branch**. Recommendation: keep it off main. Merging #87 would put it in the plugin DLL, so either leave #87 unmerged as a dispatchable experiment branch, or have the scanner forbid any assignment to it outside tests.

## 8. CI incident: the shared failing isolation workflow (#83, #86, #87)
**Root cause:** one inherited failure from #83, in the clean-container lane #83 added.
- After the zombie fix, the runner correctly reported killed orphans as terminated. But two inherited M31b-2a specs still required those orphans to **vanish from /proc**.
- In a container whose PID 1 does not reap them in time, they stay zombies.
- Whether bash as PID 1 reaped them inside the 3-second window was a **race**, which is why it passed locally.

**Fix, made at the earliest affected branch (#83) and merged forward into #86 and #87:**
- The spec helpers accept Z/X as terminated, the same rule production uses; any other state still fails.
- The container lane now uses a **non-reaping PID 1** (`exec su`), making the condition deterministic.
- Reproduced before the fix (2 failures) and after it (pass) under that PID 1.

**Other non-code failures:** the external Servarr 521 outage (#8), handled by reruns.

**Final CI at the final heads: all green.**

| PR | Checks | Isolation run | M25 run |
|---|---|---|---|
| #83 `ea4c183` | 58/58 | 47540971601 | 47540971566 |
| #86 `3155541` | 60/60 | 47541273938 | 47541273917 |
| #87 `3f1c650` | 37/37 | 47546110201 | 47546110142 |

All three M25 runs report `AUDIT_SCAN_OK`, a single `PROCESS_SITE NzbDrone.Core.Plugins.Crescendarr.FpcalcRunner::Launch`, `FPCALC_CALLERS 0`, `FPCALC_REACHABLE_FROM 0` and `WRITER_BUILD_REJECTED 36`. Superseded runs on the stacked branches were cancelled to clear a CI backlog of 38 in progress and 53 queued; only runs for non-head commits were cancelled.

## 9. Safety defects found and fixed in this run
| # | Defect | PR | How found | Fix and test |
|---|---|---|---|---|
| 1 | The store recreated vanished storage as "no reservation" | #81 | design review | Only `Open` creates; every operation checks the mount identity |
| 2 | A staged-file discard ran while our own handle was open (partial file kept) | #83 | specs | The handle is closed first |
| 3 | `hidepid` hiding, and EACCES treated as absence | #81 | review | Fail closed; typed absence |
| 4 | **vfork + chdir froze the caller** on stalled storage. The child's `chdir(WorkingDirectory)` runs before `exec` while the calling (Lidarr) thread is suspended | #83 | **genuine D-state experiment** | fpcalc starts in `/` with an absolute input; a spec asserts the child's working directory |
| 5 | Zombies treated as alive and unverifiable (container hosts) | #83 | clean-container CI | Z/X with one thread counts as exited; real-zombie spec |
| 6 | **Regression from fix 5:** a zombie *leader* with live threads (after `pthread_exit`) was called gone, and the open-file scan reported a file **held by a live thread as free**, so it would have been deleted in use | #83 | cross-milestone safety review | `num_threads` parsed; a zombie counts as exited only with 1 thread; the scan reads every **task's** own fd table and fsuid. Real zombie-leader spec, required in CI, **mutation-tested in both halves** |
| 7 | **The staging folder's mount was never checked.** A mount at `<fingerprint>/staging` would put staged I/O, pre-launch checks and cleanup on network storage in a Lidarr thread, and could hide recorded files so their ledger entries were dropped | #83 | cross-milestone safety review | `MountProblem` reads mountinfo only, requiring an allow-listed fs **on the same mount as its parent**, before any access; cleanup keeps everything recorded. Spec with 4 cases, **mutation-tested** |
| 8 | The orchestrator never required the provider's binary to be the reserved executable | #86 | cross-milestone safety review | Refused before anything is read; spec |

**Experiment-harness defects (not product code):**
- run 1 never froze mid-operation;
- the process match could find the driver;
- the experiment waited without a bound;
- the hard-mount check was a substring match.

All fixed.

**Process defect:** my CI poll depended on `bc`, which is not installed, and looped for over five hours. Polling is now a script with a 75-minute bound, `gh` error counting and no `bc`.

**Remaining, documented, not fixed:**
- **Unverifiable hosts keep files.** A same-UID non-dumpable process, such as systemd's `(sd-pam)`, makes the open-file scan unverifiable, so staged files are **kept**. That is conservative.
- **Decoder memory safety** (§5).
- **Root is trusted** not to hold staged files (decision 2).
- **Runner staging root (requirement for the wiring milestone).** `FpcalcRunner.CheckStaged` stats its staging root on the calling thread. Production must construct the runner with the stager's validated folder (`AudioStager.Folder`). The experiment deliberately violates this to create D state. **This must be enforced when the real provider is wired.**

## 10. Decisions needing your approval (all decided on 2026-12-05; see §0)
1. **Decoder risk** (#82): a/b/c. Provisional: **(c), blocked**.
2. **Root processes and staged files:** trust root, or never clean up on such hosts.
3. **Supported procfs:** no `hidepid` only; all other hosts fail closed.
4. **The D-state test seam** (#87): keep it off main (recommended), or merge it with a scanner rule.
5. **Comparison bands** (#85): experimental and synthetic-only. Real calibration is needed before any `Challenges` is surfaced.
6. ~~Mid-read D state~~: **resolved without needing a decision.** The mid-read variant was built and passed (§7).

**Decided independently** (all in drafts and reversible):
- `/` as fpcalc's working directory;
- Z/X-with-one-thread as exited;
- the per-task open-file scan;
- the staging same-mount rule;
- the provider/executable identity check;
- a non-reaping PID 1 in CI;
- host-aware specs instead of weakened assertions;
- the 25-file cap;
- `Supports` never read.

## 11. Reachable functionality per build
| Build | Reachable from Lidarr |
|---|---|
| **main `646be66`** | The audit-only plugin. `FpcalcRunner` is compiled in with **0 callers and 0 indirect reachability**. Writer rejected. |
| **+ #81** | Store and recovery types (no plugin caller); the offline CLI as a separate tool. |
| **+ #83** | The stager is compiled in; **no caller**. |
| **+ #85** | Pure comparison; the inventory acts only on supplied `Challenges`, and nothing supplies any. |
| **+ #86** | The orchestrator has no command handler and only synthetic providers. The scanner proves scheduled paths cannot reach the manual-only types. **Nothing fingerprints anything.** |
| **+ #87** | A test seam in the runner (§7). It is an experiment and is not intended for merge as is. |

**Status by category:**
- **Implemented and tested:** §§3–9.
- **Simulated:** the restart, the SMB server (loopback) and the corpus (synthetic).
- **Unverified:** the production topology, real-library accuracy and decoder memory safety.

## 12. Next-session plan (updated after the corrective session)
1. Review #81, then #83 (both carry this session's corrections, §0.1 and §0.2).
2. After #83 merges: update #86 and #87, and re-dispatch the D-state workflow on the merged head.
3. Wiring milestone, only if the decoder decision allows it:
   - a real provider behind a manual command, off by default;
   - runner staging root = `AudioStager.Folder`, enforced and tested;
   - scanner proof.
4. Real-audio calibration, on a disposable copy of consented audio only.
