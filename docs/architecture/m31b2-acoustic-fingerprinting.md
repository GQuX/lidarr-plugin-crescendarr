# M31b-2: opt-in acoustic fingerprinting (technical design, for review)

**Status:** design only. Nothing here is implemented. Audit-only and recommendation-only. Write-enabled Crescendarr stays **NO-GO**; #72 and the other recovery blockers stay open.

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

**Setting:** *Audio inspection* gains a third value. The options become: `Off` (the default), `EmbeddedTags`, and `EmbeddedTagsAndFingerprints`. Fingerprinting is never on without tags. There is also a separate *fingerprints per run* budget, defaulting to 25 with a range of 1–500.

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
- `<staged-path>` is generated by us: `<AppData>/crescendarr-audit/fingerprint/staging/job-<counter>.<ext>`. It never contains a library file name, so there is no injection or leading-dash risk.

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

**Across restarts:**
- The slot is persisted to `fingerprint/slot.json` in AppData.
- On the first run after a Lidarr or container restart, a persisted `Unresolved` or `Running` PID still counts if `/proc/<pid>` exists, its `exe` resolves to the validated fpcalc and its start time matches. In that case it stays unresolved and nothing is started.
- Inside a container the restart normally ends the PID namespace, so the record clears.

**Reporting:**
- the state comes from `/proc/<pid>/stat` (`D` means stuck in kernel I/O) and is shown in the report and health message: "fingerprinting paused: process <pid> stuck in uninterruptible I/O since …";
- there is **no automatic retry loop and no replacement process**;
- the latch never stops tag inspection or the catalog phases.

### 2.5 Lidarr's command thread

Fingerprinting runs inside the existing `CrescendarrRecordingInventory` command:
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

**Caps:** **256 MiB per file**, plus a per-run byte budget of **2 GiB by default**. Whole-file mode uses the same caps.

**Standard input instead of staging:** fpcalc does accept `pipe:0`, but staging is chosen.
- An MP4 with its index at the end cannot be decoded from a pipe.
- A staged file can be hashed and size-checked before fpcalc runs.
- The process stays killable at every point, since it only reads local disk.

### 3.3 Clean-up of staged files

- The staging folder holds **at most one file** (the slot is single).
- The staged file is deleted after a run ends or is killed, and the folder is emptied at the start of every run. Deletion also goes through the barrier site.
- If the process is still `Unresolved`, its staged file is kept until it exits, because it may still be open.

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
| **Stuck in D state** (real fpcalc on a kernel CIFS mount, server SIGSTOPped; this happens only in the test, since production never gives fpcalc a share path) | Kill issued; slot `Unresolved` with `/proc` state `D`; the next run starts **no** process and finishes on time with tags only; after SIGCONT the process exits, the next run frees the slot |
| Lidarr restart while `Unresolved` | The persisted PID is still alive, so nothing is spawned; once it's gone, the slot clears |
| Wrong hash, writable location, symlink, network AppData | Unavailable, with the reason; zero process launches (counted) |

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

## 8. Decisions requested

1. **Staging versus direct fpcalc on the share.** §3 makes fpcalc read only local staged copies, at the cost of up to 256 MiB per file of temporary AppData space, held one at a time. Approve staging as the only mode?
2. **Allow-list of fpcalc hashes per Lidarr version and architecture** (§2.1.3): an unknown build is unavailable rather than trusted. Acceptable for LSIO arm64 users? Their hash would be added from the official arm64 tarball.
3. **Defaults:**
   - 25 fingerprints per run, 2 GiB staged bytes per run;
   - 30 s per process, 300 s total;
   - whole-file mode off.
4. **Experimental effect:** only `Challenges` → review takes effect before §7.3; `Supports` is display-only. Confirm.
5. **M31b-1.1 (§6)** as a separate small PR before any M31b-2 code.
