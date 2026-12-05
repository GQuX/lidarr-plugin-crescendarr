# M31b-2d: manual fingerprint-scan orchestration foundations (inactive)

**Status:** foundations implemented and tested with a **synthetic** fingerprint provider.

**Not done:**
- There is **no command handler**, so nothing can start a scan.
- The real fpcalc runner is **not connected**: no provider wraps `FpcalcRunner`. It stays disconnected until the decoder-risk decision and the genuine D-state test.

**Structural guarantee:** the audit scan's manual-only reachability rule now covers `FpcalcRunner`, `AudioStager` and `FingerprintScanOrchestrator`. Nothing but the future manual handler (`CrescendarrFingerprintScanExecutor`) may reach them, directly or indirectly. A fixture (`SCHEDULED_REACHES_STAGER`) proves the scheduled inventory reaching the stager is rejected. **The scheduled inventory can only ever display cached evidence.**

## Pure planning (`Crescendarr.Core.Recordings.FingerprintScan`)
- **Cache key:** track file ID, path, expected and observed size, modification time, fpcalc SHA-256, fpcalc version, algorithm, window, calibration policy, staging policy.
- **Reuse:** an entry is reusable only when it is valid **and** every key field matches the current file, binary and policies, and the recording ID matches.
- **Invalid entries** are ignored, never repaired: wrong schema, inconsistent sizes, empty or oversized fingerprints (over 4000 items), future or non-UTC capture times.
- **Candidates:**
  - only recordings held more than once with a single recording ID;
  - every copy confirmed available and not multi-recording;
  - tag evidence `Agrees` or `Incomplete` (tags first);
  - a known catalog duration;
  - **whole recordings only** (a comparison needs every copy);
  - preferred copy first;
  - at most 10 files per run by default, 25 at most.
- **Skips:** everything skipped is reported with its reason.

## Orchestration (`FingerprintScanOrchestrator`, plugin)
- **Default off:** with the feature disabled, nothing is read and nothing is reserved.
- **Refusals:**
  - an uncalibrated provider or binary (evidence comes only from the calibrated x64 pin);
  - more than 25 files per run, or a budget outside 1 byte to 2 GiB;
  - **any store but the persistent `FileSlotStore`**, enforced by the constructor's type, so there is no in-memory production fallback.
- **One run reservation** (`TryBeginRun`, state `Staging`), and per file:
  1. a current stat through the bounded worker, bounded by the run's remaining time;
  2. **cache reuse** if the key matches;
  3. otherwise **stage** (the M31b-2b.2 stager), mark the ledger `Fingerprinting`, get the fingerprint, set it back to `Ready`, and **release** the staged file;
  4. **one retry** with a doubled prefix when the fingerprint is insufficient;
  5. still insufficient means `NotCompared`.
- **New evidence is cached only after a complete, sufficient inspection.** Failed, interrupted or insufficient inspections persist nothing.
- **Comparison:** within one recording ID, every copy against the preferred copy, with the experimental M31b-2c engine.
- **End of run:** the reservation is released only when no staged file remains. Otherwise it stays held, and cleanup is retried when proven safe. A **provider failure** is uncertain, so the staged file stays recorded and the reservation is held.
- **Report:**
  - files: outcome, detail, cache source and time, verdict, similarity and reason;
  - skips with reasons;
  - bytes read, abandoned and discarded;
  - attempts and retries;
  - remaining budget;
  - retained staged files;
  - calibration status;
  - notes.

## Tests
- **Core K01–K02:** cache key invalidation on every field, validation, candidate selection rules.
- **Storage specs (real `FileSlotStore`, real stager, real bounded worker, synthetic provider):**
  - default off, uncalibrated and out-of-range refusals: nothing read, no reservation;
  - same audio is Supports and different audio is Challenges; the reservation and every staged file are released;
  - cache reuse without staging, an mtime change invalidating exactly that file, and a failure persisting nothing;
  - the insufficient-prefix retry; still insufficient gives NotCompared; the budget and an exhausted deadline stop cleanly;
  - a provider failure keeps the staged files recorded and the reservation held, and the next run is refused.

## Not yet
- the command handler and its settings (the manual command);
- a real fpcalc provider;
- integration into the inventory report (showing cached evidence and its date);
- health and recovery messages in Lidarr's UI.
