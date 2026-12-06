# Next writer milestone: W1 journal-root hardening and the #72 investigation plan (design, 2026-12-06)

**Status:** design only. No writer behaviour is enabled, released or changed by this document. **Write-enabled Crescendarr stays NO-GO.** Approved sequence (D5): manual Add-only → manual Upgrade → automatic.

## Part A: W1, journal-root hardening

### A.1 The defect (verified in the code on `main` at `691e7b9`)

| Site | Behaviour today | Consequence |
|---|---|---|
| `CrescendarrRecoverCommand` (`Executors.cs:312-317`) | `crescendarr/ops` missing → `RECOVERY_NONE no operations` | A vanished, unmounted or unreadable journal root looks like "nothing to recover" |
| `UnfinishedOperations` (`Executors.cs:1017-1019`) | missing folder → no unfinished operations | The album block is lifted; a new operation may start on an album whose earlier one is unresolved |
| Review health check (`Automation.cs:230-231`) | missing folder → nothing blocked | The operator sees no problem |
| `OperationState` (`Operator.cs:242-251`) | an operation folder without `journal.json` → `Unpublished`; `File.Exists` is false on a permission or I/O error too | A deleted or unreadable journal downgrades an interrupted operation to "never started" |

The writer only runs on a marked disposable root (`CRESCENDARR_M17_ROOT`), so this is dormant. It **must** be fixed before any writer beta, Add-only included.

### A.2 Principles reused from the #81 store lifecycle

| #81 principle | W1 application |
|---|---|
| Explicit **Initialize** versus **Reopen**; reopening never creates | `ops/` gets a marker `ops-store.json {Schema, StoreId, CreatedUtc}`. Only an explicit initialize (when the plugin's durable configuration records no store id) may create `ops/`. Every other code path *opens*, and a missing folder or marker is an **error state**, never "no operations" |
| **Persistent identity** bound to configuration | The store id is recorded with the writer's Connect settings in Lidarr's database, the same failure domain as AppData (#81 §10.4a). A different or missing id is "journal storage lost or substituted" |
| **Substitution detection** | Mount **instance** (mount ID) re-checked before every journal write and every enumeration. The `ops/` folder must be on its parent's persistent mount (no tmpfs or overlay) |
| **Unreadable ≠ empty** | Enumeration returns `Present(list) / Empty / Unreadable(why)` with typed errors (the `Disk.Probe` style). A permission or I/O failure is **Unreadable**, which blocks every album and raises a health **error** |
| **Recovery after restart** | Recovery opens the store, enumerates with the typed enumerator, and refuses to run (keeping everything blocked) on Unreadable or Lost |
| **Fail closed after loss** | Journal storage lost: no new operation anywhere; health error "journal storage lost: no writer action until an operator verifies the library and re-initializes". Re-initialization is an explicit, typed, attested operator action (the `SlotRecovery` pattern: phrase plus attestation, documented as an operator statement, not proof) |

**Additional journal-level rules:**
- **Per-operation index in the marker.** The marker also holds the ids of operations that are not finalized, written atomically before an operation's first destructive step and after its finalization. An operation folder that disappeared while listed in the index is **lost**: the album stays blocked and health shows an error. This catches selective deletion of one operation, which the store id alone cannot.
- **`OperationState` typing.** A missing or unreadable `journal.json` for an indexed operation is **Lost/Unreadable** (blocking), never `Unpublished`. `Unpublished` remains only for a folder created before the index entry (a crash before publication), which is the existing M18 semantics.

### A.3 Implementation plan (separate draft PR when you approve the start)

1. **Shared primitive.** After #81 merges, extract its lifecycle core into `DurableStateRoot` (initialize/open/read-only, marker, mount instance, typed probes) in `Disk`-level code, used by the fingerprint store and the journal store alike. Until then, the writer gets its own copy that follows #81 exactly. (#81's code is not on `main`; no fingerprint behaviour changes.)
2. **Writer wiring:** `RequireRoot` → `JournalStore.Open(root/crescendarr/ops, recordedId)` in every entry point (plan, import, recover, propose, approve, status, health, automation); typed enumeration everywhere `Directory.Exists`/`GetDirectories` is used today; the index update around the first destructive step and around finalization.
3. **Specs** (disk specs, independent processes as in #81):
   - a vanished mount;
   - an empty replacement folder;
   - an unreadable `ops/` (permission);
   - a missing marker;
   - a substitute store (new id);
   - a deleted single operation still in the index;
   - an unreadable `journal.json`;
   - an independent new process (restart) in each case;
   - mutation tests for each rule.
4. **Daemon lanes (M18/M19 style):** delete or replace `ops/` between a crash and a restart, then assert that recovery refuses, the album stays blocked, health shows an error, and a new download for that album is not imported.
5. **Acceptance:**
   - every case above fails closed with zero library change;
   - no existing M17–M24 lane regresses;
   - the scanner still shows the writer's mutation sites only in the journaled executor.

## Part B: #72, deterministic investigation plan

### B.1 What is known

- **The signature:** after `NATIVE_IMPORT … Imported` while every `smbd` is SIGSTOPped, no `IMPORT_OUTCOME` appears within the lane deadline (420 s). Seen at `RelinkLyric` (run 47434107056) and again on 2026-12-05 (run 47563694832).
- **Intermittent:** re-runs pass.
- **The M31b-2 D-state experiment (#87) showed, on the same kernel family:**
  - on a **hard** CIFS mount, the open/lookup path waits **unkillably** in `smb2_reconnect`;
  - the read path waits **killably** in `folio_wait_bit_common`.
- **M23 lanes use `soft,echo_interval=2,retrans=1`.** A soft mount returns errors eventually, but the exact bound depends on reconnect timing.

### B.2 Deterministic reproduction (disposable CI only)

1. **Boundary.**
   - Arm the existing plugin fault point `pause-after-native-1`, which pauses after the first native import and before `RelinkLyric`.
   - Wait for `FAULT_PAUSED after-native-1`.
   - SIGSTOP every `smbd`, then release the fault point (`release-after-native-1`).
   - The writer continues **into** the frozen share at exactly the reported boundary, every time.
2. **Matrix:**
   - `soft` mount (the M23 options) versus `hard` mount;
   - freeze longer than the CIFS timeouts (≥ 180 s) versus shorter (30 s);
   - 5 repetitions per cell, to establish determinism.
3. **Kernel evidence while frozen** (the #87 technique), sampled at 2 s, 10 s, 60 s and 170 s:
   - for every Lidarr thread: `/proc/<pid>/task/<tid>/stat` (state), `wchan` and `stack` (sudo on the runner);
   - for the command thread: the managed stack, via `dotnet-stack` in a later iteration if needed;
   - `/proc/mounts` for the share, and `dmesg` CIFS lines.
4. **Outcomes to assert:**
   - **(a) Resume** (SIGCONT): the operation reaches a **safe terminal state**. That is Completed with every lyric relinked and verified, or StorageUnavailable/RequiresReview with the journal intact and **no Completed claim**. Lyric bytes are preserved (#41).
   - **(b) SIGKILL of Lidarr during the stall:**
     - record whether the process exits; with `hard` it may stay in `D` until resume, as #87 showed for fpcalc;
     - after a restart, the reconciler resolves the journal (recovery or typed approval) with no Completed claim and lyrics preserved.
   - **(c) Container stop during the stall** (LSIO lane): record whether `docker stop` completes. This is the operator-visible consequence.
5. **Classification of the blocked call** from the stacks:
   - `RelinkLyric`'s own file operation, Crescendarr code;
   - a stock rescan or extra-file service triggered by the import, stock code;
   - the database, which is local and should not block.

### B.3 Policy decision (after the evidence; for your approval)

- **If the blocking call is Crescendarr's own:** move it behind a bounded worker (the inventory pattern), with explicit `StorageUnavailable` on timeout and the journal left for recovery.
- **If it is stock code on the command thread:** it cannot be bounded by a plugin. Document that a frozen share can hold the import command for as long as the share is frozen. Recommend `soft` mounts for the library. Make the outcome rule explicit: **never** Completed without verified lyric relink; recovery by journal after restart.
- **In both cases,** the Add-only beta must state what an operator sees during, and after, a frozen NAS.

### B.4 Deliverables and acceptance

- **Deliverables:**
  - a new dispatch-only workflow `m23-72-freeze.yml`, modelled on #87's `m31b2-dstate-experiment.yml`;
  - a harness extension in `tools/experiments/cifs_fixture.py` (fault-point coordination plus stack sampling).
- **Acceptance:**
  - the stall reproduces in **≥ 4/5** runs of the chosen cell;
  - the blocking call is identified from kernel stacks sampled **while frozen**;
  - outcomes (a)–(c) are recorded with evidence;
  - the policy is decided by you.
- **Scope:** no production NAS is ever used; all outages are on disposable runners (roadmap correction, 2026-12-06).
