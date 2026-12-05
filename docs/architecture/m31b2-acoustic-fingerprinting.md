# M31b-2: opt-in acoustic fingerprinting (technical design, for review)

**Status:** design approved. **M31b-2a (process-isolation foundation) is implemented** in `FpcalcIsolation.cs` / `FpcalcRunner.cs`: validation, pins, runner, slot and the scanner rules of §4, with tests. Nothing in the plugin calls the runner yet (the scan proves `FPCALC_CALLERS 0`); staging, SMB I/O, similarity verdicts and the manual scan command come in later increments.

**M31b-2a implementation notes:**
- **Pins:** three distinct official fpcalc binaries cover six tarballs; glibc and musl builds ship the same static fpcalc. They are x64 `085a1adf…`, arm64 `bfcdd59a…` and arm `480b716d…`. CI re-derives them from every official 3.1.6.5079 Linux tarball.
- **What isn't checked, and why:**
  - Without P/Invoke (forbidden by §4), .NET can't read a file's owner or link count. Validation therefore relies on: no symlink, no group or world write on the file or its folder, executable, at most 64 MiB, and the pinned hash, rechecked immediately before each launch.
  - A same-user attacker who can rewrite Lidarr's install folder already controls Lidarr itself.
- **Descendants:** they are tracked from `/proc/<pid>/task/*/children` while fpcalc runs and killed afterwards. A descendant that escapes before it is seen and keeps the output open makes the runner **fail closed**: it records an `UnknownDescendant` that only a reboot or a manual clear removes.
- **Scanner limits:** the scan can't prove that `FileName` comes from the validator; the C# type (`Launch` takes a `ValidatedExecutable`, which only `FpcalcLocator` can create) enforces that. Audit-only and recommendation-only. Write-enabled Crescendarr stays **NO-GO**; #72 and the other recovery blockers stay open.

**Builds on:**
- M31a: recording inventory and the single bounded storage worker;
- M31b-1 (#77, merged as `5979279`): embedded-tag evidence;
- the approved decisions of 2026-12-04:
  - bundled fpcalc, opt-in, isolated;
  - experimental thresholds;
  - a 120 s default window with opt-in whole-file comparison;
  - no AcoustID or other network use.

**Goal:** catch what tags cannot, namely *different audio wrongly sharing one recording ID*, as extra evidence for copies that already share a recording ID. A fingerprint never merges recording IDs and never authorises an action.

---

## 0. Findings from research for this design

| # | Finding | Consequence |
|---|---|---|
| F1 | **The audit DLL scan has no process-execution rule today.** `tools/audit-scan` checks writer types, Lidarr mutators and filesystem mutators. It does not check `System.Diagnostics.Process` or P/Invoke at all, and the current audit DLL references neither (verified). | "Narrowly allow fpcalc" first means **adding** a deny-by-default process rule, then a single exact exception (§4). |
| F2 | **Stock Lidarr's own fpcalc call is not safe to copy.** `FingerprintingService.GetFingerprintUncached`: <ul><li>quotes the path into an `Arguments` string;</li><li>falls back to `fpcalc` on `PATH`;</li><li>buffers stdout and stderr without a limit;</li><li>on its 10 s timeout, **detaches the handlers and leaves the process running**: there is no kill and no reaping.</li></ul> | We use none of it. Our runner is separate and stricter (§2). |
| F3 | **What the bundled fpcalc supports.** Bundled `fpcalc` 1.5.1 (x64 sha256 `085a1adf…cb472b`, statically linked, FFmpeg 4.4 / Lavf 58.76) accepts: <ul><li>`-raw -json -length N -algorithm N`, `-ignore-errors` (undocumented but present);</li><li>raw-PCM input via `-format/-rate/-channels`;</li><li>FFmpeg's `pipe:0`, i.e. standard input.</li></ul> It has no write options. | Input can be a local staged copy or standard input (§3). |
| F4 | **A process stuck in kernel CIFS I/O cannot be killed until the I/O returns.** It sits in uninterruptible sleep (`D` state). `SIGKILL` stays pending and the process becomes a zombie only when the call returns. On a `hard` mount, or a frozen server with long retransmission, that can take minutes or never come. | **fpcalc must never open a file on network storage** (§3). Every byte from the share is read by our managed worker, which already has the M31a/M31b stuck latch. |
| F5 | **M31b-1 ignores the expected size** (`AudioEvidenceInspector.Job`). `InspectionCandidate.ExpectedSize` is passed in but never compared, so: <ul><li>a file that changed size between the M31a probe and the tag read still yields tag evidence for the catalog's file;</li><li>a cache hit is validated only against the current stat, not against Lidarr's recorded size.</li></ul> | Fix this first, as a small M31b-1.1 change (§6), before any fingerprint work. |
| F6 | **Measured synthetic behaviour (#77, §3 of the M31b-1 plan):** <ul><li>encodes ≥ 0.995;</li><li>remasters 0.93–0.97;</li><li>alternate take 0.87;</li><li>edits 0.70–0.77;</li><li>remix and live 0.59–0.62;</li><li>a truncated prefix scores 1.0 inside its window.</li></ul> | Thresholds stay **experimental** (§5); length is always compared alongside. |

## 1. Scope and modes

**On demand, not daily.** Fingerprinting is **not** part of the scheduled inventory. It runs only from a separate manual command, *Crescendarr: fingerprint duplicate candidates* (`CrescendarrFingerprintScan`), which the operator starts. The scheduled inventory keeps showing the last fingerprint results from the cache, marked with their date.

**Settings:**
- *Audio inspection* keeps `Off` / `EmbeddedTags`. A separate opt-in, *Allow on-demand fingerprinting* (default off), enables the manual command. Fingerprinting is never available without tag inspection.
- **Budgets per manual run:**

  | Setting | Default (conservative) | Configurable maximum |
  |---|---|---|
  | Fingerprints per run | **10** | 25 (allowed range 1–25) |
  | Bytes staged per run | **512 MiB** | 2 GiB |
  | Per process | 30 s | fixed |
  | Total | 300 s | fixed |
  | Whole-file comparison | **off** | opt-in |

**What gets fingerprinted:**
- Only copies that M31b-1 has already put in a group of two or more copies of **one recording ID**, and only when that copy's tags came back as `Agrees` or `Incomplete`.
  - A tag `Contradicts` is already enough to send the group to review.
  - `InspectionFailed` gives nothing to compare.
- Comparison is **pairwise, within one recording ID**: each copy against that recording's preferred copy.
- There is no comparison across recording IDs, so there is no similarity search and no fuzzy grouping.

**Whole-file comparison** has its own opt-in setting, *Whole-file fingerprint for inconclusive pairs* (default off). It applies only to pairs that came out inconclusive (§5) or whose lengths differ, and it has a separate byte budget.

**No network:** no AcoustID, no lookup, no submission. The runner has no network code, and fpcalc needs none.

## 2. fpcalc process isolation and cleanup

### 2.1 Executable validation (once per run, before any process starts)

1. **Exact path:** `Path.Combine(AppContext.BaseDirectory, "fpcalc")`, which is Lidarr's own install folder. There is no `PATH` lookup, no setting and no override. Windows and macOS are out of scope; this audit build targets Linux hosts and LSIO containers.
2. **File checks:**
   - it is a regular file: not a symlink, not a directory, and its link count is 1;
   - it is **not writable by the Lidarr process user**, and neither is its directory, checked with `File.GetUnixFileMode` plus owner and group. In LSIO containers both belong to root; on a writable install the result is "fingerprinting unavailable: fpcalc location is writable".
3. **Pinned hash:** the SHA-256 must be in a pinned allow-list of fpcalc binaries shipped in official Lidarr tarballs for the supported versions and architectures: x64 `085a1adf…` for 3.1.6.5079, plus the arm64, arm and musl equivalents, which are added from the official tarballs in CI. An unknown hash means **unavailable**, reported with the hash; nothing runs.
4. **Version probe:** `-version` must print `fpcalc version 1.5.1`. This first launch is itself a full runner invocation (§2.2), so it gets the same limits.
5. **Swap window:** the hash is computed on the worker thread, with the file opened read-only, immediately before each run, not once per Lidarr start. The time-of-check to time-of-use window is limited to the gap between hashing and `exec`, inside a root-owned folder Lidarr cannot write to (step 2).

### 2.2 Launching (one exact site, `FpcalcRunner.Run`)

**`ProcessStartInfo` settings:**
- `FileName` is the validated absolute path;
- `UseShellExecute = false`;
- `ArgumentList` only (never the `Arguments` string): `-raw -json -algorithm 2 -length <120|0> -ignore-errors <staged-path>`;
- `<staged-path>` is generated by us and **unique per staging attempt**: `<AppData>/crescendarr-audit/fingerprint/staging/<runId>-<attemptGuid>.<ext>`. It is never reused, even after a crash or restart. It never contains a library file name, so there is no injection or leading-dash risk.

**Environment and streams:**
- environment cleared (`Environment.Clear()`), with only `LC_ALL=C` set;
- `WorkingDirectory` is the staging folder;
- stdin is redirected and closed immediately (or used as the data source, §3);
- stdout and stderr are redirected.

**Bounded output:**
- stdout and stderr are drained asynchronously into fixed buffers: **stdout up to 512 KiB** (a whole 20-minute track is about 120 KiB of raw JSON) and **stderr up to 16 KiB**;
- exceeding either kills the process and the result is `Failed: oversized output`;
- the JSON is parsed only after the process has exited.

**Priority:** after start, `PriorityClass = BelowNormal` (nice 10). Exactly one fpcalc process runs at a time (§2.4).

**Hard timeout:**
- 120 s window: **30 s** of wall time (measured: under 1 s of CPU per file);
- whole-file mode: `min(120 s, 10 s + duration/4)`.

### 2.3 Cleanup on timeout, oversize or cancellation

1. **Kill:** `Process.Kill(entireProcessTree: true)`. fpcalc is a single static process with no children, but the tree kill is kept as defence in depth.
2. **Grace period:** `WaitForExit` with a **5 s** grace period, then close the redirected streams so no read can hang on a pipe.
3. **If it exited:** the slot is free and the staged file is deleted (§3.3).
4. **If it did not exit:** the slot becomes **Unresolved** (§2.4).

**Reaping:** .NET reaps exited children through its SIGCHLD handling, so this adds no zombies of its own. A process that eventually returns from the kernel is reaped then.

### 2.4 The single slot and "never spawn while unresolved"

`FingerprintSlot` is a process-wide singleton with these states: `Idle`, `Running(pid, startTicks)` and `Unresolved(pid, startTicks, since)`.

**Starting a process:**
- only from `Idle`;
- `Running` and `Unresolved` both refuse, with the reason "a previous fingerprint process has not exited". The run carries on with tags only, and fingerprint evidence for the remaining copies is `NotInspected`.

**Becoming `Idle` again:** only when the tracked process has exited and been reaped, checked at the start of each run. The check is `Process.HasExited` while the handle is alive, otherwise `/proc/<pid>/stat`: absent, or a different start time, means gone.

**Across restarts:** the slot is persisted to `fingerprint/slot.json` in AppData with:
- `pid` and `startTicks` (field 22 of `/proc/<pid>/stat`, in clock ticks since boot);
- `bootId` from `/proc/sys/kernel/random/boot_id`;
- `pidNamespace`: the inode of `/proc/self/ns/pid`, as `readlink` shows it (`pid:[4026532xxx]`);
- `exeSha256` of the validated fpcalc.

On the first manual run after a restart, a persisted `Running`/`Unresolved` record is assessed in this order:

| Check | Result |
|---|---|
| `bootId` differs from the current boot | **The machine rebooted**: every process of the old boot is gone, so the record clears |
| `pidNamespace` differs from ours | **Can't be assessed.** We are in a new container or PID namespace, and the PID means nothing here. The old process may still be alive in the host's namespace, stuck on the share. **Stay `Unresolved`** and report "cannot confirm that an earlier fpcalc process ended (different PID namespace); clear by restarting the host or manually". Fail closed |
| Same boot and namespace, and `/proc/<pid>` absent | Gone: clear |
| Same boot and namespace, PID present, but start time or `exe` differs | PID reused by another process: the original is gone, so clear |
| Same boot, namespace, start time and `exe` | Still alive: stay `Unresolved`, and report its `/proc` state (`D` = stuck in kernel I/O) |

**Clearing manually:** an operator clears a stale `Unresolved` record that can't be confirmed only by deleting `fingerprint/slot.json` while Lidarr is stopped. The report says so, and Crescendarr never clears it by itself.

**Reporting:**
- the state comes from `/proc/<pid>/stat` (`D` means stuck in kernel I/O) and is shown in the report and health message: "fingerprinting paused: process <pid> stuck in uninterruptible I/O since …";
- there is **no automatic retry loop and no replacement process**;
- the latch never stops tag inspection or the catalog phases.

### 2.5 Lidarr's command thread

Fingerprinting runs **only** inside the separate manual command `CrescendarrFingerprintScan` (§1), which an operator starts. **The scheduled `CrescendarrRecordingInventory` never starts fingerprinting, staging or an fpcalc process.** It only reads the fingerprint cache to display earlier results with their date. The audit scan enforces this: `FpcalcRunner` may be called only from the manual command's handler (§4).

Inside the manual command:
- staging reads go through the **existing single storage worker** (`BoundedProbe.RunJob`);
- `FpcalcRunner` waits are bounded by the per-file timeout **and** the remaining run budget, using the same `min(perFile, remaining)` rule as the M31b-1 fix.

**Run budgets:** fingerprinting has its own total, **300 s by default**. The command ends on time whatever happens to a child process.

## 3. Keeping fpcalc off network storage (the CIFS answer)

### 3.1 Staging

**fpcalc only ever opens a local file that we staged.** The bytes come from the share through our managed read on the storage worker, which is the code that already latches as stuck on a frozen share. A CIFS stall therefore stalls only a managed thread, never a child process.

**Read path (on the worker):**
1. Open with `File.OpenRead` (read access, shared read).
2. Size checks:
   - `handle.Length` (fstat on the *opened* handle) must equal Lidarr's recorded size **and** the pre-open stat (F5 / §6);
   - the modification time must equal the stat's.
3. Copy into the staging file in 1 MiB chunks. Each chunk is one worker job with the per-chunk deadline `min(10 s, remaining)`, so a frozen share latches the worker exactly as tag reads do.
4. After the copy, re-stat the source. If the size or modification time changed, the result is `ChangedDuringInspection`, the staged bytes are discarded, and the group goes to review.

**Writing to AppData:**
- The staging file goes through the audit's barrier-protected writer (`AuditBarrier.RequireStatePath`), so it can only be under `crescendarr-audit/`.
- The library file is opened read-only and never written.

**AppData on network storage:**
- If the AppData mount is network-backed (`/proc/self/mountinfo` filesystem type `cifs`, `smb3`, `nfs`, `nfs4` or `fuse.*`), fingerprinting is **unavailable**. Staging there would bring the D-state risk back.
- Reported as "fingerprinting needs local AppData".

### 3.2 How much to read: the 120 s window

**Prefix length:**

```
bytes = min(size, ceil(size × (window + 15 s) / duration) + headerAllowance)
```

- `headerAllowance` is `min(16 MiB, offset of the first audio frame)` when the tag parser reports it, otherwise a fixed 16 MiB, to cover large embedded art.
- FLAC, MP3, Ogg/Opus and WAV decode correctly from a prefix with `-ignore-errors`. The synthetic research already shows a truncated file fingerprints at 1.0 inside its window; this is re-checked on real files (§7).

**MP4 family** (`.m4a`, `.alac`, `.mp4`):
- the `moov` index may be at the end, so these are staged **whole**, within the byte caps;
- otherwise the result is `NotInspected: container needs whole file`.

**Caps:** **256 MiB per file**, **fail closed**. A file larger than 256 MiB in whole-file or MP4 mode, or whose computed prefix exceeds it, is `NotInspected: too large to stage`; it is never partially fingerprinted in place of a whole file. The per-run byte budget is **512 MiB by default** (configurable up to 2 GiB, §1). Unsupported containers (anything other than FLAC, MP3, Ogg Vorbis/Opus, WAV, AIFF and the MP4 family) are `NotInspected: unsupported format`, never attempted.

### 3.2a Is the staged prefix enough audio? (calibrated on the pinned fpcalc)

**fpcalc's JSON `duration` is not evidence of decoded audio.** For FLAC, MP3 and M4A it is the container's or header's media duration: every truncated FLAC/MP3/M4A prefix reported the **full** 240 s, while Ogg and Opus reported what was actually there. It is never used to judge a prefix.

**Calibration** (`tools/experiments/fingerprint_calibration.py`, CI run 47480075128, fpcalc 1.5.1 sha256 `085a1adf…`, `-raw -algorithm 2 -length 120 -ignore-errors`, synthetic audio). "Decodable seconds" are counted independently by decoding the same bytes to PCM.

- **Item count tracks decoded audio exactly, in every format:** `items = 8.080 × min(120, decoded s) − 21.7`. A full 120 s window is **948 items**. Tracks shorter than the window gave 940 (119 s), 705 (90 s), 342 (45 s) and 140 (20 s), each within ±1 item of the formula.
- **Truncated prefixes give proportionally fewer items** with similarity 1.0 on their overlap. Examples: 115 s decoded gives 907–911 items; 119.6 s gives 945.
- **VBR MP3** (V0, V5) behaves the same as CBR.
- **MP4 with the index at the end** (AAC default and ALAC): *any* prefix fails (exit 2). Only the whole file works. `+faststart` files behave like the others.
- **A 4 MiB front-loaded FLAC picture** shifts everything: a 45 % byte prefix held only 8.5 s of audio.
- **Corrupted audio** (64 KiB of noise inside the window):

  | Format | Item count | Similarity to the clean file |
  |---|---|---|
  | MP3, Ogg | **stops at the damage** (269 or 560 items instead of 948) | 1.0 on what remains |
  | **FLAC** | **all 948 items** | **0.66 / 0.81**: it keeps decoding garbage |

**Acceptance rule (replaces the earlier "125 decoded seconds" rule):**
1. **Expected items** `E = round(8.080 × min(window, L) − 21.7)`, where `L` is the **catalog** track length (Lidarr's duration, not fpcalc's), capped at the window.
2. **Accept a fingerprint only if `items ≥ E − 8`** (8 items ≈ 1 s of slack; every complete case measured is within ±1). Otherwise the result is **`NotCompared: insufficient audio`**, never `Challenges` and never `Inconclusive`.
   - This covers truncated prefixes, short staging, and MP3/Ogg corruption that stops decoding.
   - It also requires exit code 0 and non-empty output.
3. **Both sides of a pair must pass.** A comparison is made only between two accepted fingerprints. Their similarity is computed over the first `min(itemsA, itemsB)` items at the best alignment.
4. **Calibration is tied to the binary:** the constants (8.080, 21.7, ±8) belong to the pinned fpcalc hash. A different allowed hash needs its own calibration run before it is enabled (it shares the per-hash pin list of §2.1).

**How much to stage:**
- **FLAC:** parse the `fLaC` metadata block headers from the first bytes of the file (bounded to 32 MiB of metadata). Audio starts after the last block, so the picture is skipped exactly.
- **MP3:** skip the ID3v2 tag size from its 10-byte header.
- **Others:** start at 0.
- **Prefix size:** `audioStart + (size − audioStart) × (window + 15 s) / L`, plus 5 % slack, capped at 256 MiB.
- **MP4 family:** always whole file within the cap. If the file is over the cap: `NotInspected: container needs whole file`.
- **Retry:** if the item rule fails on a prefix that is not the whole file, there is **one retry** with a doubled prefix (within the caps and the byte budget, §3.2b). A second failure gives `NotCompared: insufficient audio`.

**Corruption that keeps decoding (the FLAC case) must not become a `Challenges`.** Corruption leaves the item count intact, so a **similarity profile** is computed alongside the overall score: similarity in 10 s segments (about 81 items each) at the best global alignment.

| Profile | Result |
|---|---|
| Overall below the `Challenges` band **and** ≥ 70 % of segments below it (a uniform difference) | `Challenges` (may send the recording to review) |
| Overall low but driven by a **contiguous run of low segments** while the rest score ≥ 0.95 | `Inconclusive: localised difference (possible damage or edit at t s)`. Never `Challenges` |
| Anything else in between | `Inconclusive` |

The 70 % and the segment length are provisional and are part of the §7.3 real-audio validation. Damaged or edited copies are therefore reported as worth a look, never as "a different recording".

### 3.2b Accounting for bytes read from the share

The per-run byte budget limits **actual bytes read from the share**, not files or bytes that ended up staged.

- **Counted per read.** Each chunk job returns the number of bytes `Read` actually returned. They are added to `sharedBytesRead` as soon as the job completes, whether or not staging finishes.
- **Abandoned reads.** If a chunk job times out, its bytes are unknown. The run counts the **whole requested chunk** (1 MiB) as read (the conservative assumption), marks the worker stuck and stops.
- **Retries and discarded attempts are counted too:** prefix-doubling retries, staging discarded because the file changed, and `InsufficientPrefix` attempts.
- **The budget is checked before each chunk:** a chunk is requested only when `sharedBytesRead + chunkSize ≤ budget`. A file that would cross the budget is abandoned (its bytes so far still counted) and reported `NotInspected: byte budget reached`.
- **Report:** `sharedBytesRead`, `sharedBytesAbandoned`, `stagingAttempts`, `stagingsDiscarded`, and the bytes per completed fingerprint. The budget can never be exceeded by more than one chunk's worth of bytes in flight at the moment of a stall.
- **Tests** count bytes with a read-counting stream wrapper in the Disk specs, and compare against the CIFS client's `/proc/fs/cifs/Stats` read bytes in the disposable kernel-CIFS lane.

### 3.3 Staging files: ownership and clean-up (never delete what someone still holds)

Two things can still hold a staged file:
- the **storage worker**, writing it from the share. A blocked SMB read can leave it holding an open write handle for minutes or for ever, even after the run gave up waiting;
- an **fpcalc process** reading it.

A file either of them may still hold is **never deleted, truncated, reopened or reused**.

**Unique paths.** Every staging attempt gets a new path (`<runId>-<attemptGuid>.<ext>`, §2.2). A retry or a later run never writes to an earlier attempt's path, so a still-blocked worker can never interleave writes with a new attempt.

**Ownership ledger.** `fingerprint/staging-ledger.json` (AppData, written through the barrier site) has one entry per attempt:
- `path`, `runId`, `createdUtc`;
- `owner`: `Worker`, `Process(pid, startTicks, bootId, pidNamespace)` or `None`;
- `state`: `Writing`, `Ready`, `Fingerprinting`, `Abandoned` or `Released`.

| Event | Ledger change |
|---|---|
| Worker starts a staging attempt | entry added: `Writing`, owner `Worker`. Written **before** the first byte is requested |
| Worker finishes writing and closes its handle | `Ready`, owner `None` |
| A chunk times out (worker latched stuck) | `Abandoned`, **owner stays `Worker`**. The worker still holds the handle |
| The latched worker's call finally returns (it closes its handle in a `finally`) | owner `None` |
| fpcalc starts on it | `Fingerprinting`, owner `Process(...)` |
| fpcalc exits and is reaped | owner `None` |
| fpcalc `Unresolved` (§2.4) | owner stays `Process(...)`, persisted across runs and restarts |

**Clean-up rule.** An entry's file is deleted only when **all** of these hold:
1. **Owner is `None`:** the worker's call has returned, and any process is confirmed exited by the same boot-ID, PID-namespace, start-time and `exe` checks as §2.4. An owner that can't be confirmed (different PID namespace) counts as still holding it.
2. **No process has the file open:** a scan of `/proc/*/fd` links (readable for our own user's processes) finds no descriptor pointing at the file. If that scan can't be done, the file is kept.
3. **The storage worker is not latched stuck.** A stuck worker's attempt keeps owner `Worker` until it returns.

Clean-up runs at the start and end of each manual scan, through the barrier site. Each deletion is recorded in the report.

**Across restarts.** A new process-instance ID does **not** prove that the old one has gone. A Lidarr process blocked in kernel CIFS I/O can survive a "restart" that started a new instance beside it, for example a supervisor that respawns, or a container restart while the old PID namespace lingers. So **every** owner is verified the same way:
- a `Worker` owner is recorded with **the Lidarr process's own** identity (`pid`, `startTicks`, `bootId`, `pidNamespace`, `exe`), written when the attempt starts;
- a `Process` owner is recorded with fpcalc's identity.

The owner clears only when the §2.4 checks prove that process is gone:
- a **different boot ID**; or
- the **same boot and the same PID namespace**, and either `/proc/<pid>` is absent or it now belongs to a different start time or `exe`.

A **different PID namespace** can't be checked, so the owner stays and the file is kept (fail closed). Files left by an unconfirmable owner stay, count against the staging quota, and the report shows them: "staging file kept: its earlier owner (Lidarr or fpcalc, pid …) could not be confirmed ended; clear manually with Lidarr stopped".

**Space.** Kept files count against a staging quota: **512 MiB of retained staging files**. While retained files exceed it, no new staging attempt starts: `NotInspected: staging space held by unresolved attempts`. A stuck share therefore can't fill AppData by repeated runs.

**Tests (ordinary CI, simulated):**
- A worker job blocked on a gate while writing attempt A, with the run timing out:
  - the next run must not touch A's file and must stage into a new path B;
  - A's file is still there, still open by the worker;
  - after the gate opens, the next clean-up deletes A.
- An unresolved stub process owning file C: C is kept across a simulated restart; after the stub exits, C is deleted.
- A file held open by a separate test process: it is kept even after its ledger owner is `None`.
- The quota: retained files at the limit block new attempts.

## 4. Audit DLL scan: deny by default, one exact exception

These rules are added to `tools/audit-scan`, each with a deliberately violating fixture DLL in CI that must **fail** the scan.

1. **Process use:** any reference to `System.Diagnostics.Process`, `ProcessStartInfo` or `Process.Start` overloads, outside the exact site `NzbDrone.Core.Plugins.Crescendarr.FpcalcRunner::Run` and its compiler-generated closures, is a violation.
2. **Inside that site:**
   - forbidden: `ProcessStartInfo.set_Arguments` (the string form), the static `Process.Start(string…)` overloads, and `set_UseShellExecute` unless the preceding IL is `ldc.i4.0`;
   - required: `get_ArgumentList`, `Kill(bool)` and `WaitForExit`;
   - `set_FileName` may only take the value returned by `FpcalcLocator::ValidatedPath`.
3. **No P/Invoke:** any `ImplMap` (`DllImport` or `LibraryImport`) entry in the audit DLL is a violation, so `fork`, `exec` and `posix_spawn` can't be reached another way.
4. **No reflection around the rules:** any string literal naming `System.Diagnostics.Process`, `ProcessStartInfo`, `Assembly.Load*` or `Activator.CreateInstance` with a type name is a violation.
5. **Report:** the scan output lists the single allowed process site explicitly (`PROCESS_SITE FpcalcRunner::Run (allowed: fpcalc only)`), so reviewers see it.

Nothing else is relaxed. The filesystem-mutator rule stays as it is, with the staging writer as an existing barrier site.

## 5. Evidence rules (experimental until §7 is met)

**Similarity** is computed in Core (pure and testable): `1 − bit error rate` at the best alignment within ±12 s, with an overlap of at least 40 items (about 5 s), ported from `fingerprint_research.py`. Lengths come from the stream durations.

| Result for a same-ID pair | Rule (bands are **provisional**) | Effect while experimental |
|---|---|---|
| `Supports` | ≥ 0.95 and lengths within min(3 s, 10 %) | **Shown only.** Does not raise any tier, change space figures or count towards "tag-verified potential savings" |
| `Inconclusive` | 0.80–0.95, or lengths disagree | Shown only. **Never a contradiction.** Eligible for opt-in whole-file comparison |
| `Challenges` | < 0.80 | May send the recording to **review**, the conservative direction. The report says it **cannot tell which file is wrong** |
| `NotCompared` | Budget, slot unresolved, unavailable, unsupported container, too short (< 10 s) | No effect |

**Fixed properties:**
- **Not authority:** a fingerprint never merges recording IDs, never upgrades a catalog verdict, and never makes anything action-eligible. *Action-eligible* stays 0.
- **Labelled as experimental:** the report shows an *acoustic* column next to the *tag* column, marked "experimental: thresholds not yet validated on real audio", with the measured similarity.

**After §7 is met,** a separate review may let `Supports` count towards a "tags + audio" tier. That is a later decision.

### Cache

- **File:** `fingerprint-cache.json` in AppData.
- **Key:**
  - `trackFileId`, path, size and modification time ticks (file identity);
  - `fpcalcSha256` and `fpcalcVersion`;
  - `algorithm`, `window` (120 or 0) and the staging policy version.
- **Invalidation:** a change in any part of the key invalidates the entry. Whole-file and 120 s fingerprints are separate entries.
- **What is stored:** the raw fingerprint (base64 of uint32 values, about 4 KiB per 120 s) and the duration.
- **Write timing:** written at the end of the run, so an interrupted run keeps the previous cache (as in M31b-1).
- **Similarity results are not cached:** they are recomputed, which is cheap.

## 6. M31b-1.1: re-check the expected size at tag-inspection time

This is a small, separate fix that goes first.

**In `AudioEvidenceInspector.Job`:**
- After the stat, if `info.Length != candidate.ExpectedSize`, the result is `TagReading(StorageChanged, "size differs from Lidarr's record")`. The tags are **not** read, the copy's availability is downgraded from `Available` to `SizeMismatch`, and the group goes to review. A file changed between M31a and M31b therefore keeps no stale availability evidence.
- A cache hit also requires `cached.Size == candidate.ExpectedSize`.
- After a successful read, re-stat. If the size or modification time moved, the result is `ChangedDuringInspection`: the reading is discarded and not cached.

**New state:** `InspectionStatus.Changed`, mapped to `InspectionFailed` / review, with its own counter.

**Tests:**
- Core and Disk specs: size differs before the read, size changes during the read, a cache hit with an expected-size mismatch.
- A daemon-lane check: append bytes to a seeded copy between two inventory runs and expect review, not evidence.

## 7. Tests and acceptance

### 7.1 Runner and isolation (Disk specs plus real-daemon lanes)

**Fake-fpcalc harness:** the runner gets a validated descriptor. Tests construct descriptors for fake binaries; the production code path builds them only through `FpcalcLocator`.

| Case | Expected |
|---|---|
| Normal JSON | Parsed; slot back to `Idle` |
| Non-zero exit or garbage JSON | `Failed`, no evidence |
| 10 MiB stdout flood | Killed at 512 KiB; `Failed: oversized output` |
| `sleep 3600` | Killed at the timeout, reaped within the grace period, slot `Idle` |
| Ignores SIGTERM | SIGKILL used, so the result is the same as above |
| Forks a child that keeps stdout open | Tree kill; the pipe read doesn't hang; both gone |
| **Simulated unresolved process** (ordinary CI) | A test-only `IProcessHost` stub reports `Kill` issued but `HasExited` false forever, with `/proc` state `D`. Expected: slot `Unresolved`; the next run starts **no** process (launch counter 0) and finishes on time with tags only; when the stub reports exit, the next run frees the slot |
| Persisted slot recovery (ordinary CI, `/proc` readers stubbed) | Each row of the §2.4 table: different boot ID clears; different PID namespace stays `Unresolved`; absent PID clears; reused PID (other start time or `exe`) clears; same identity stays `Unresolved` |
| Lidarr restart while `Unresolved` (real daemon lane, no kernel stall) | The lane starts the **real validated fpcalc** outside Lidarr, reading a named pipe (FIFO) that is never written, so it stays alive in ordinary sleep. It writes the matching `slot.json` (same boot, namespace, start time and `exe`) and restarts Lidarr. Expected: the manual scan starts no process. Closing the FIFO lets fpcalc exit, and the next scan clears the slot |
| Wrong hash, writable location, symlink, network AppData | Unavailable, with the reason; zero process launches (counted) |

**Real D-state test: special isolated environment only.** A real fpcalc stuck in kernel CIFS I/O can leave an unkillable process and a hung mount behind. That test runs only in a dedicated, manually dispatched workflow on a fresh disposable VM runner (`workflow_dispatch`, never on pull requests). It asserts the `Unresolved` behaviour and `D` state, then the VM is discarded; it is never run on shared or long-lived runners. Production never gives fpcalc a share path, so this test exists only to prove the slot latch against a real kernel stall.

**Prefix acceptance (CI, pinned fpcalc, synthetic audio).** The calibration harness becomes an assertion suite:
- truncated prefixes at 5–75 % → `NotCompared`, never `Challenges`;
- VBR MP3 (V0, V5) and CBR prefixes sized by the staging rule → accepted;
- FLAC with a 4 MiB picture, sized from parsed metadata → accepted;
- MP4 moov-at-end and ALAC → whole file only, and a prefix is never attempted;
- MP3 and Ogg corrupted inside the window → `NotCompared` (items short);
- FLAC corrupted inside the window → `Inconclusive: localised difference`, never `Challenges`;
- tracks of 20, 45, 90 and 119 s → accepted on the whole file, with `E` taken from the catalog length.

**Staging lanes:** a kernel-CIFS freeze **during staging** latches the storage worker, so fpcalc never starts and there's no contradiction. A size change during staging gives `ChangedDuringInspection`.

**Scan:** every §4 rule has a failing fixture, and the real audit DLL shows one `PROCESS_SITE`.

**Network:** the daemon lanes run fingerprinting with outbound traffic blocked to everything except loopback (`iptables` on the runner), and assert that it still works.

### 7.2 Evidence (Core specs)

- Similarity: port tests against the research vectors.
- Each band and the length rule.
- `Supports` changes no tier or figure; `Challenges` gives review; different IDs are never compared.
- Every cache-key component invalidates.
- The budget is honoured, and a large-library test shows that only a small fraction is fingerprinted.

### 7.3 Threshold validation on real audio (gate before the bands affect anything)

- **Harness:** `fingerprint_research.py --labels labels.csv <dir>`, run **by you on a disposable local copy**, never against the production NAS directly. It writes only numbers and labels, never file names or paths, so the results can be shared.
- **Labelled categories:**
  - same master in different encodes;
  - remasters;
  - alternate takes;
  - radio and single edits;
  - remixes;
  - live performances;
  - a negative control of different songs.
- **Proposed acceptance:**
  - **zero** different-recording pairs (alternate take, remix, live, edit, different song) at ≥ 0.95;
  - ≥ 99 % of same-master encodes at ≥ 0.95;
  - no same-master pair below 0.80;
  - prefix-staged fingerprints equal to whole-file 120 s fingerprints on real FLAC, MP3, Ogg and M4A.
- **If this fails,** the bands move, or `Supports` stays display-only permanently.
- **CI without your data:** a public, freely licensed set (for example Internet Archive concert recordings of the same song across several shows, re-encoded) covers the live and encode categories.

## 8. Decisions (review of 2026-12-04)

1. **Local staging is the only mode.** At most 256 MiB per file, one staged file at a time, local AppData only. Unsupported or oversized files fail closed (§3.2).
2. **Pinned fpcalc hashes** per supported Lidarr build and architecture, including the official arm64 builds. An unknown binary never executes (§2.1).
3. **Conservative defaults:** 10 fingerprints and 512 MiB staged per run, configurable up to 25 / 2 GiB for manual scans. 30 s per process, 300 s total, whole-file comparison off. Fingerprinting is **on demand** (a manual command), not part of the daily inventory (§1).
4. **Experimental effect:** only low similarity (`Challenges`) may send a recording to review; high similarity is display-only; nothing is actionable (§5).
5. **M31b-1.1 first,** in its own small PR (§6).

Second review corrections: the prefix rule is now a calibrated item-count rule, not fpcalc's JSON duration (§3.2a); the FLAC corruption profile guard (§3.2a); staging ownership and clean-up during blocked reads (§3.3). Refinements added at review: prefix decode validation (§3.2a), boot-ID and PID-namespace checks on slot recovery (§2.4), simulated unresolved-process tests in ordinary CI with real D-state tests only in an isolated disposable environment (§7.1), and strict accounting of share bytes read (§3.2b).
