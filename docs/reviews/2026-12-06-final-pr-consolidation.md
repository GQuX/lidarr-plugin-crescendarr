# Final PR consolidation review (#81–#86; #87 kept as the experiment branch), 2026-12-06

**Purpose:** prepare the open M31b-2 PRs for your merge decision. **Nothing has been merged.** Write-enabled Crescendarr stays **NO-GO**, and operational fingerprinting stays blocked (decoder option C).

**Method:** adversarial. Every claim below was checked against the **code at the head named** (grep and diff of the branch), against CI at that head, or by a local reproduction. The progress document (#84) was not taken on trust, and one of its claims was found wrong and corrected (§4).

## 1. Heads reviewed and CI

| PR | Branch → base | Head | CI at head | State |
|---|---|---|---|---|
| #81 store and recovery | `feat/m31b2b1-slot-store` → main | `3b3a2de` | **56/56** | draft |
| #82 decoder research | `research/m31b2-decoder-isolation` → main | `a0335b0` | **22/22** | draft |
| #83 staging and ledger | `feat/m31b2b2-staging` → #81 | `edfad56` | **58/58** | draft |
| #84 progress and handoff | `docs/overnight-progress` → main | `4fb6e90` | docs only | draft |
| #85 acoustic comparison (pure) | `feat/m31b2c-acoustic-comparison` → main | `f3795a5` | **51/51** | draft |
| #86 manual-scan orchestration | `feat/m31b2d-scan-orchestration` → #83 (contains #85) | `0707f50` | **60/60** | draft |
| #87 D-state experiment (**not for merge**) | `test/m31b2-dstate-experiment` → #86 | `8fcdfa0` | **36/36**; D-state run 47567215962 `DSTATE_EXPERIMENT_OK` | draft, preserved |

**Scanner guarantees** (M25 metadata/IL scan of the audit DLL, at #81, #83, #86 and #87):
- `AUDIT_SCAN_OK`;
- exactly one `PROCESS_SITE …FpcalcRunner::Launch`;
- `FPCALC_CALLERS 0` and `FPCALC_REACHABLE_FROM 0`;
- `WRITER_BUILD_REJECTED 36` (positive control);
- a byte-reproducible DLL;
- on #87, `TEST_HOOKS_ABSENT_FROM_PLUGIN`.

## 2. Checks performed

| Area | Verified against | Result |
|---|---|---|
| **Fingerprint unreachable** | Grep at #86 for `IExecute<`, `IHandle<`, scheduled tasks and health checks in the audit plugin. The only handlers are the audit scheduler, the audit cycle and the inventory, and none references `FingerprintScanOrchestrator`, `FpcalcRunner`, `AudioStager` or `FileSlotStore`. The M25 scan agrees (`FPCALC_REACHABLE_FROM 0`) | **Holds** |
| **#85 effect on the shipped inventory** | Diff of `RecordingInventory.cs`: one optional input (`AcousticFindings`, default null) that can only add a review reason (`Challenges`). `Supports` is never read | **Inert unless supplied; nothing supplies it** |
| **Crash recovery and persistent ownership (#81)** | The code paths `Initialize`/`Open`/`OpenReadOnly`, the per-operation `SameStorage` (mount ID and marker) and the namespace-scoped recovery `Context`. Specs include independent processes, SIGKILL and FailFast at every transition, plus mutation tests | **Holds** within the documented scope: concurrent Crescendarr operation and ordinary storage failure, not deliberate tampering |
| **Ledger across recovery (#83)** | `RecoverOffline` rewrites a record that has attempts as `Recovered`. `Assess` treats `Recovered` as a cleared latch only. `ReleaseRetained` requires verifiable ownership plus an unheld file | **Holds** (specs `RecoveryKeepsLedger`) |
| **Storage safety** | Store: persistent filesystem types only, on the parent's mount. Staging: local and on the fingerprint folder's mount, checked before any access, including `Release`. Library reads: per-handle size and modification-time checks, every call on the bounded worker | **Holds** |
| **Regression tests** | Linux specs: 83/83 at #86 and 78/78 at #83 locally, with a non-reaping PID 1 and the real pinned fpcalc. In CI, the host lane and the clean container lane are both green | **Green** |
| **Native compilation** | The runner's source closure compiled with implicit usings off and IDE0005 as an error. Reproduced locally, then green in CI | **Fixed and green** |

## 3. Remaining architectural inconsistencies (none blocks merging; each is recorded)

1. **Two filesystem allow-lists.**
   - The store uses `PersistentFilesystems`; staging uses `LocalFilesystems`, which also allows tmpfs and overlay.
   - Staging must sit on the fingerprint folder's own mount, and that is persistent, so the extra entries can never take effect.
   - **Recommendation:** collapse staging onto `PersistentFilesystems` when the provider is wired. It is harmless now, and changing it would only churn CI.
2. **`FileSlotStore.Open(folder, null)` is public.**
   - `null` skips the store-id binding. It is meant only for the offline tool.
   - **Recommendation:** when wiring, add a scanner rule that the plugin never passes `null`, or make the unbound overload internal to the tool.
3. **Retained files after a cross-namespace recovery keep the slot blocked until a reboot.** That is deliberate and fail-closed: ownership can't be verified, so nothing is deleted. It is still an availability cost, and it is documented.
4. **The open-file scan is evidence, not proof.** Descriptor passing, UID changes, mount aliases and renamed files are documented limits (design §11.2). Root is trusted by your decision.
5. **The store id must be recorded by the plugin.** That wiring does not exist yet; it is a requirement for the fingerprint wiring milestone (design §10.4a).
6. **Dormant runner on `main` since #80.** The beta 2 audit DLL would contain one process site with zero callers. The scanner proves it is unreachable, but it is still code an operator has to trust. **Decision D2 below.**

## 4. Corrections to the progress document (found by this review)

- The `cifs (cifs-server-loss)` failure on #81 `3b3a2de` was **not a flake**. It has exactly the signature of the **known writer-prototype defect #72**: `NATIVE_IMPORT … Imported`, then no outcome while SMB is frozen.
- It is not caused by #81, which touches no writer path, but it is fresh evidence that #72 **still reproduces intermittently**.
- Corrected in #84 (`4fb6e90`) and recorded on #72.

## 5. Merge sequence (recommended)

**The repository squash-merges** (`main` commit subjects end in `(#NN)`). Stacked branches contain their bases' *unsquashed* commits, so:

1. **Cut audit beta 2 from `main` first** (`646be66` plus the release-preparation PR), *before* any M31b-2 PR merges. This follows the M28 precedent ("merge AFTER tagging"). The fingerprint foundation adds nothing an operator can use, and keeping it out of the beta keeps the beta's trust story simple.
2. **#85** (independent, pure).
3. **#81.**
4. **#83:** first "Update branch" (merge `main`). After #81's squash that merge is textually trivial. Re-run CI, then squash.
5. **#86:** the same update-then-squash, after #83 and #85.
6. **#82 and #84** (docs) at any time.
7. **#87: never merge.** Keep it as the dispatchable D-state experiment, and rebase or merge it onto `main` after step 5 so it keeps compiling.

**Every merge is your decision.**

## 6. Decisions for you (consolidated with the release plan)

See `docs/release/v0.25.0-audit-beta.2-plan.md` §8.
