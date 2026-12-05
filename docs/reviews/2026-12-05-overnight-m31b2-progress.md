# Overnight M31b-2 development run: authoritative progress (2026-12-05)

This is the single progress document for the autonomous overnight run. It is updated at each checkpoint so another session can resume without reconstructing the work.

**Standing boundaries, unchanged:**
- no releases, no deployment, no unreviewed merges;
- no production Lidarr, NAS, library, lyrics, download clients or production databases (all untouched);
- no operational fingerprinting;
- write-enabled Crescendarr stays **NO-GO**.

## Status by phase

| Phase | State | PR | Base | Head (at last update) |
|---|---|---|---|---|
| 1. Merge M31b-2a (#80) | **Done** | #80 → main `646be66` | main | merged at the reviewed head `9364ef3` |
| 2. M31b-2b.1: persistent reservation store and recovery | **Draft, CI green (21/21)** | #81 | main | `9416cd5` |
| 3. M31b-2b.2: bounded staging and ledger | **Draft, CI running** | #83 | `feat/m31b2b1-slot-store` (stacked on #81) | `69cf5c0` |
| 4. Decoder isolation research | **Draft** | #82 | main | (see PR) |
| 5. Pure acoustic comparison | Next | – | main | – |
| 6. Manual scan orchestration | Planned (synthetic provider; fpcalc stays disconnected) | – | stacked on #83 | – |
| 7. Disposable validation | Planned | – | – | – |

**Dependency graph:** `main ← #81 ← #83 ← (orchestration)`. #82 (research) and the comparison engine are independent and based on main.

## Phase 1: M31b-2a merge evidence
- **Merge:** #80 at the reviewed head `9364ef337a52…`, with 19/19 checks passing before the merge. It was squash-merged as **`646be66`**, and main's tree is identical to the reviewed head.
- **Main push workflows:** the pure planner specs and the journal lab passed.
- **Dispatched on main:**
  - M31b-2a isolation: passed;
  - native Lidarr: passed;
  - M25: the `candidate` job, which builds and scans the merged DLL, passed. It showed a reproducible DLL (`30f7586a…` twice), `AUDIT_SCAN_OK`, one `PROCESS_SITE FpcalcRunner::Launch`, `FPCALC_CALLERS 0`, `FPCALC_REACHABLE_FROM 0`, and `WRITER_BUILD_REJECTED 36`;
  - M25's `daemon (audit-readonly)` lane failed during the **known external `lidarr.servarr.com` HTTP 521 outage** (#8), and it was rerun.

## Phase 2: M31b-2b.1 (#81)
See design §10. **Implemented:**
- `FileSlotStore`: `flock` via `FileShare.None` on a never-replaced lock file, a per-path semaphore, a `/proc/self/fd` identity check, refusals (symlink, non-local or unknown filesystem, disabled locking, failed self-test), an envelope with random 128-bit versions, SHA-256 and a 64 KiB bound, temp file + fsync + rename, and four barrier sites;
- `SlotRecovery` with two-phase inspection and offline recovery, bound to the token, version and identities;
- `tools/fingerprint-recovery`, the offline operator tool;
- procfs hardening: no `hidepid` support, an own-namespace check, and a typed not-found instead of `Directory.Exists`.

**Tested** with independent processes:
- create races (12 processes × 3 rounds);
- compare-and-swap increments (6 × 30, no lost update, 181 unique versions);
- 16 threads;
- a SIGKILLed lock holder;
- `FailFast` at every transition;
- a replaced lock file;
- the recovery matrix.

**Mutation-tested:** broken exclusion is caught by the self-test, and with the self-test also disabled the race specs fail. **LSIO characterized:** no `hidepid`; `/config` is `ext4` on a named volume, or `9p` on a Docker Desktop bind (refused); fpcalc has the pinned x64 hash. CI: 21/21.

## Phase 3: M31b-2b.2 (#83)
See design §11. **Implemented:**
- pure Core staging logic;
- schema-4 record as the ledger;
- run reservations;
- runner run mode and forced `-format`;
- `AudioStager`;
- conservative cleanup.

**Tested** (68/68 storage specs, ×3): end to end with the **real pinned fpcalc on a staged prefix (948 items)**, frozen and late reads, changes, budget, quota, ledger failure, cleanup and recovery. **Bug found and fixed:** discarding while our own handle was open.

## Phase 4: decoder isolation (#82)
See `docs/architecture/m31b2-decoder-isolation.md`.

**Conclusions for the pinned binaries:**
- FFmpeg is built with `--disable-network`, and only the `file` and `pipe` protocols exist; this holds for all three pinned binaries (static check);
- QuickTime external references are parsed but **not followed** (`enable_drefs` off), verified by ffprobe debug logging and `strace`;
- content probing ignores extensions;
- a forced `-format` decodes identically and refuses mismatches.

**Residual risk:** unsandboxed FFmpeg 4.4 memory safety. **Operational fingerprinting stays blocked**, and a decision is requested.

## Safety defects found and corrected this run
1. A store that would have recreated a vanished storage folder as "no reservation". Fixed before commit: only `Open` creates, and every operation checks the mount identity.
2. A staging discard while the writer's own handle was open (partial file kept). Fixed: the handle is closed first.
3. M31b-2a procfs: a same-UID process can be hidden under any `hidepid` mode, and `Directory.Exists` conflates permission errors with absence. Fixed in #81.

## Decisions requiring human approval
1. **Decoder risk:** fingerprinting with an unsandboxed FFmpeg 4.4 (options a/b/c in the decoder report). **Provisional: (c), blocked.**
2. **Root processes and staged files:** root processes are trusted not to hold staged files, because their descriptor tables are unreadable unprivileged. That's the alternative to never cleaning up.
3. **Supported procfs:** without `hidepid` only. Hosts with `hidepid` fail closed, and recovery is by reboot or the manual procedure.

## Next steps
- Phase 5 comparison engine (independent).
- Phase 6 orchestration with a synthetic provider.
- Phase 7: extend the kernel CIFS lane for staging; D-state harness.
"""
