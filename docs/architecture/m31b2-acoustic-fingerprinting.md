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

### 2.1 Executable validation (`FpcalcLocator`; before every launch)

1. **Exact path, single production constructor:**
   - The path is `Path.Combine(AppContext.BaseDirectory, "fpcalc")`, Lidarr's own install folder. There is no `PATH` lookup, setting or override. Linux only.
   - **Production:** only `FpcalcLocator.ForLidarrInstall()`, which uses the frozen official pins. The general constructor is `internal`. In the shipped DLL the scan allows it only from `ForLidarrInstall`, and allows `ValidatedExecutable` construction only from `Locate` (§4).
   - **Tests:** they compile the sources and inject their own folder and pins. Test injection never exists in the shipped DLL as a callable path.
2. **Path checks** (no symlink anywhere):
   - from `/` to the install folder, no directory may be a symlink, and none may be group- or world-writable **unless it is sticky** (as `/tmp` is);
   - the file itself is not a symlink, not a directory or device, **1 byte to 64 MiB**, user-executable, and **not group- or world-writable**.
3. **Special files:** st_size 0 also rejects FIFOs, devices and sockets *before anything is opened*, so a FIFO can't block the hash read.
4. **Pinned hash:**
   - the SHA-256 must be one of the **frozen** official pins (`FpcalcPins.Official`: x64, arm64 and arm, with glibc and musl identical), re-derived in CI from all six official 3.1.6.5079 tarballs;
   - an unknown hash means **unavailable**, reported with the hash, and nothing runs;
   - each pin carries `CalibratedForComparison`, which is true only for x64 (the build calibrated in §3.2a). Uncalibrated builds may be validated and launched in later increments, but **never feed similarity comparisons**.
5. **Recheck before every launch:** validation is repeated immediately before every launch, so a substitution (different bytes or path) is refused before `exec`. The residual window between that hash and `exec` is §9.
6. **Version probe:** `-version` must print `fpcalc version 1.5.1`. It goes through the same runner and limits.

**Trust model:**
- **What is assumed:** the trust root is the pinned hash, plus the absence of symlinks and of group or world write on the whole path.
- **What can't be checked:** without P/Invoke (forbidden, §4), .NET cannot read a file's **owner**, its **link count** or its file-type bits.
  - So a folder **owned by Lidarr's own user** (typical for tarball installs) is accepted. Anyone who can write it as that user can already replace Lidarr's own DLLs, so this check adds no new trust boundary there.
  - In **LSIO** images the install folder belongs to root and isn't writable by the `abc` user.
- **Fail closed:** wherever a check cannot be made (unreadable mode, missing `/proc`, an exception), the result is unavailable.

### 2.2 Launching (`FpcalcRunner.Launch`, the one process site)

**Entry points:** the runner exposes `Version(executable)` and `Fingerprint(executable, stagedFile, lengthSeconds)`. Both go through the private `Launch`, the only method allowed to touch `System.Diagnostics.Process`.

**Staged input:**
- it must be a file **directly** inside the staging root, named `<32 lowercase hex>.<ext>` (a random 128-bit name generated by the stager);
- its extension must be one of `flac`, `mp3`, `ogg`, `opus`, `wav`, `aiff` or `m4a`;
- it must not be a symlink, and its size must be 1 byte to 256 MiB;
- the staging root itself must not be a symlink;
- the run ID belongs in the staging ledger (§3.3), not in the name.

**`ProcessStartInfo`:**
- `FileName` is the validated path;
- `UseShellExecute = false`;
- `ArgumentList` only: `-raw -json -algorithm 2 -length N -ignore-errors <staged>`;
- the **child** environment is cleared, then `LC_ALL=C` is set. Lidarr's own process environment is never modified (tested);
- `WorkingDirectory` is the staging root;
- stdin is closed at once.

**Output and parsing:**
- stdout is capped at **512 KiB** and stderr at **16 KiB**, read asynchronously with cancellation. Overflow kills the process.
- JSON is parsed only after exit, and rejected unless `duration` is a finite number in (0, 24 h] and `fingerprint` is a non-empty array of 32-bit integers.

**Priority:** `PriorityClass = BelowNormal`, which is nice 10 on Linux (tested). It is best effort: failure never blocks the safety handling.

### 2.3 Deadlines, termination and descendants

**One monotonic deadline:**
- the process's run time is `Timeout`: **30 s** in the defaults; whole-file mode will pass its own value;
- killing, confirming termination of fpcalc **and every descendant**, and draining output all share **one** `CleanupAllowance` (**5 s**). It is never a fresh grace period per process.

**Killing and confirmation:**
- `Kill(entireProcessTree: true)`.
- fpcalc's exit is confirmed with a bounded `WaitForExit`.
- Each tracked descendant that is still the *same* process (same start time) is killed, and its **termination is confirmed through `/proc`**: confirmed absent, or the PID reused. **A kill request is never counted as termination.**

**Descendant tracking:**
- Descendants are polled every 50 ms from `/proc/<pid>/task/*/children`, recursively through every known descendant on every pass, so late grandchildren are found. There is one final pass after fpcalc exits.
- Limits: at most 64 tracked descendants and a depth of 16.

**Output pipes:** each drain ends as `Eof`, `Failed` or `Cancelled`. Containment needs **genuine EOF on both pipes**. A failed or cancelled read never produces fingerprint evidence and preserves the reservation, marked as an unknown descendant.

**When something can't be confirmed, fail closed:**

| Situation | Result |
|---|---|
| fpcalc not confirmed exited | `Unresolved` |
| A descendant not confirmed terminated | `Unresolved`, with its identity persisted |
| Children unreadable, or the limits exceeded | `Unresolved`, recorded as an unknown descendant |
| Output pipes still open after everything identified has ended | `OutputHeldOpen`, recorded as an unknown descendant |

**A process that exits before it can be identified (approved rule):** `-version` can exit, and be reaped by .NET, before its identity is read. A **confirmed** absence proves it has exited. It then counts as contained only if **both** output pipes reach genuine EOF; otherwise it fails closed. An **unreadable** identity is never treated this way: it fails closed.

**Errors:**
- **Before process creation**, any failure releases the reservation, because nothing can survive.
- An `exec` failure (`Win32Exception`) is treated as nothing having run.
- **Any other uncertainty after creation** may have started a process, so it preserves the reservation: start outcome unknown, identity not capturable, identity not persistable, or an unexpected exception.
- **Cleanup:** handles are always disposed and drain tasks are cancelled. A process-wide counter proves that none accumulate (tested).

### 2.4 The slot, the reservation and recovery

**Atomic persistence contract (`ISlotStore`):**
- **Operations:** `Read`, `TryCreate` (create-if-absent), and `TryReplace` / `TryDelete` (compare-and-swap on a version). Writes return their new version atomically and never re-read it.
- **Test reference only:** `InMemorySlotStore` gives exclusion inside one process. It is never a production fallback.
- **Production:** `FileSlotStore`, the persistent cross-process store, implemented in M31b-2b.1 (§10).

**Record (schema 3):**
- `State`: one of `Launching`, `Running` or `Unresolved`;
- `BootId`, `PidNamespace`, and the owner's real **`Uid`** (fpcalc and its descendants run as the same user);
- **`Owner`**: the reserving Lidarr process (PID and start time), written **before** a process can be created;
- `Fpcalc` (PID and start time) once published;
- `Descendants`, `UnknownDescendant`;
- the executable's path and hash, a reservation token, a timestamp and a reason.

**Validation before any assessment:**
- **These never clear automatically:** a record with any missing, malformed or incomplete field, an unknown namespace, an unsupported state or schema, or a structurally corrupt record.

**`/proc` answers are three-valued:** each is present, **confirmed absent**, or unverifiable. Unverifiable covers permission, I/O, malformed data and a missing `/proc`. An executable path proves nothing, because exec, rename and deletion all change it, so it is never used to declare termination.

**Finalized and interrupted lifecycles:** a run is **positively finalized** in exactly two ways:
- a successful run **deletes** its record (compare-and-swap);
- an unsuccessful one writes **one** `Unresolved` record atomically, holding every identity it knows, including surviving descendants.

A `Launching` or `Running` record whose owner is gone is an **interrupted lifecycle**: a crash, or a failed final write. Descendants discovered in memory may never have been recorded, so such a record **never clears automatically**, even if the owner and fpcalc are confirmed gone. This is deliberately conservative recovery rather than a continuously updated descendant journal.

**Automatic clearing happens only on:**
1. a **verified different boot**; or
2. a **finalized `Unresolved` record** on the same boot and PID namespace, whose fpcalc and every recorded descendant are **confirmed absent or verified reused** (same PID, different start time).

**Procfs visibility (supported configuration, narrowed in M31b-2b.1):**
- *Confirmed absent* is trusted **only** when `/proc`:
  - is a procfs mounted **without `hidepid`**, which is the LSIO, Docker and default-host case (LSIO verified, §10.5); and
  - belongs to **our own PID namespace**: `/proc/self` must name this process.
- **Every `hidepid` mode is unsupported** (1/`noaccess`, 2/`invisible`, 4/`ptraceable`). In the kernel's `has_pid_permissions()`, visibility depends on `ptrace_may_access(PTRACE_MODE_READ)`, which also depends on dumpability and LSM policy. So even a **same-UID** process can be hidden, and matching UIDs are not proof. The M31b-2a same-UID exception is removed. Under `hidepid`, absence fails closed, and recovery is by reboot or the manual procedure.
- A permission failure is never read as absence: an ESRCH-style read error counts as absence only on a typed *not found* for `/proc/<pid>` itself (not `Directory.Exists`).
- Verified PID reuse (the PID visibly belongs to another process) remains valid evidence.
- The owner's UID is still recorded, for reports.

**Everything else blocks:**
- an unverifiable answer;
- a different or unknown namespace;
- an unknown descendant;
- **a launch whose fpcalc was never published**, whether its owner is alive or gone. A crash, or a restart beside a stuck old Lidarr, can leave an unidentified fpcalc behind, so seeing no fpcalc proves nothing.

**Overlapping instances:**
- `TryCreate` makes exactly one reservation win (tested with 16 concurrent instances over 20 rounds).
- A second Lidarr instance never clears the first's reservation while that owner lives, nor after it disappears without publishing fpcalc.

**Manual recovery (approved two-phase procedure, implemented in M31b-2b.1):**
1. **Read-only inspection.** The report lists every recorded identity (owner, fpcalc, descendants: PID, start time, UID, boot, namespace), the record's state and reason, and its **reservation token and store version**.
2. **Explicit offline recovery.** With Lidarr stopped, the operator confirms that **every earlier owner and recorded process has terminated**, or that the host has rebooted. The clear is bound to the **exact reservation token and version**, so a record that changed in the meantime is not touched.

There is no "force clear" button, no automatic termination of unrelated processes, and no automatic deletion of retained staged files. A **verified reboot remains the preferred recovery** for unidentifiable processes.

The rules below also apply to manual recovery. It must be done by an operator who has **confirmed that every recorded process has terminated**: the owner, fpcalc and each descendant, by PID and start time, or that the host has rebooted. **Stopping the current Lidarr is not enough**, because an earlier owner can survive beside it.
- The report lists every recorded identity for that purpose.
- The command or procedure that clears the record, with that confirmation, belongs to M31b-2b. Crescendarr never clears such a record by itself.

**Reporting:** the state comes from `/proc/<pid>/stat` (`D` means stuck in kernel I/O). There is no automatic retry loop and no replacement process, and the latch never stops tag inspection or the catalog phases.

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

**Unique paths.** Every staging attempt gets a new path (`<32 hex>.<ext>`, a random 128-bit name; the run ID is kept in the ledger, §2.2). A retry or a later run never writes to an earlier attempt's path, so a still-blocked worker can never interleave writes with a new attempt.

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

## 4. Audit DLL scan: deny by default, one exact exception (implemented in M31b-2a)

The rules are structural IL checks (§9), each proven by a deliberately violating fixture in CI (`tools/audit-scan/fixtures`: 26 violating cases and 2 compliant ones).

1. **One process site:**
   - any call on `System.Diagnostics.Process` or `ProcessStartInfo` outside `NzbDrone.Core.Plugins.Crescendarr.FpcalcRunner::Launch` (and its closures and local functions) is a violation;
   - **forbidden in the site:** the static `Process.Start`, the `Arguments` string, `ProcessStartInfo(string…)`, `UseShellExecute` other than a constant `false`, `Verb`, `UserName`, `Password` or `Domain`, an unbounded `WaitForExit()` or `WaitForExitAsync`, and any `Kill` other than `Kill(true)`;
   - **required in the site:** `ArgumentList`, `get_Environment` **immediately followed by `Clear`**, a bounded `WaitForExit(timeout)`, `Kill(true)` and `PriorityClass`.
2. **Callers:** only `CrescendarrFingerprintScanExecutor`, the future manual handler, may call `FpcalcRunner`.
   - **Indirect paths:** any method that can reach the runner through direct call edges, *including through that handler*, is a violation. A scheduled inventory calling the handler therefore fails.
   - **Handler interfaces:** the handler may implement only Lidarr's `IExecute<T>`, so it can't be entered through an interface.
   - **Today:** `FPCALC_CALLERS 0` and `FPCALC_REACHABLE_FROM 0`, and M25 asserts both.
3. **Factories:** `FpcalcLocator` may be constructed only in `ForLidarrInstall`, and `ValidatedExecutable` only in `Locate`.
4. **No native code or loading:** P/Invoke (`DllImport` and `LibraryImport`), `calli` and function pointers, `NativeLibrary`, `Marshal.GetDelegateForFunctionPointer`, `Type.GetType`, `Activator.CreateInstance`, `Assembly.Load*`, reflective `Invoke`, and string literals naming process types or shells.
5. **Report:** the scan prints `PROCESS_SITE`, `FPCALC_CALLERS` and `FPCALC_REACHABLE_FROM`. The writer build stays rejected (positive control).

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

## 9. M31b-2a guarantees and limits (what is proven, and what is not)

**Structural, not runtime.** The audit scan (§4) checks the compiled IL. It checks direct call edges, delegate creation and constants, the only allowed process site, the required calls in it (a child environment `Clear`, a bounded `WaitForExit`, `Kill(true)` and `PriorityClass`), the factory-only constructors, and transitive reachability of the runner. It is **not a sandbox**. Virtual or interface dispatch, reflection beyond the denied APIs, and Lidarr's own code are outside what a metadata scan can see. The runtime behaviour is proven by the specs, not by the scan.

**Not bounded by managed code:**
- `Process.Start` (fork and exec);
- the pre-launch hash of fpcalc;
- `/proc` reads;
- the slot store.

The M31b-2b integration must call the runner on a dedicated worker with a caller-side deadline, like `BoundedProbe`, with fpcalc, the staging folder and the slot store on **local** storage. AppData on network storage already makes fingerprinting unavailable (§3.1).

**Descendant containment is not complete:**
- **Polling:** `/proc/<pid>/task/*/children` polling every 50 ms can miss a process that double-forks and is reparented between two polls.
- **Tree kill:** `Kill(entireProcessTree: true)` only reaches processes still linked to the tree.
- **Session escape:** a descendant that calls `setsid`, closes its inherited output and escapes before it is seen can't be detected without kernel support. That would need cgroups or a subreaper, both unavailable without P/Invoke.
- **What is caught:** escapes that keep fpcalc's output open (they fail closed as `OutputHeldOpen`) and every descendant that is seen.
- **Main mitigation:** the pinned official fpcalc is a static binary that never forks, so any descendant at all is already treated as abnormal.

**Residual windows:**
- **Hash to exec:** between the last hash check and `exec` (microseconds), within a folder the trust model above covers.
- **Crash before reservation:** a crash between `TryCreate` and process creation leaves a `Launching` record that needs manual recovery. This is deliberate, because we fail closed.
- **D-state:** a real kernel stall is simulated in ordinary CI. A real stall test belongs only in an isolated, disposable environment (§7.1).

**Review decisions (2026-12-05) for what follows M31b-2a:**
- **M31b-2b is split** into two separately reviewed increments:
  - **M31b-2b.1**: the persistent reservation store, cross-process exclusion and recovery;
  - **M31b-2b.2**: bounded audio staging and SMB safety.
- **Persistent store (M31b-2b.1), approved in principle together with one narrowly scoped barrier-protected write site:**
  - **Required properties:** atomic creation, compare-and-swap, durable versioning, crash-safe updates and conservative failure behaviour.
  - **Locking to investigate:** OS-backed file locking on a lock file with a stable inode, plus in-process synchronization. A lock file merely existing is not sufficient.
  - **No fallback:** the in-memory store must never be available as a production fallback.
- **Descendant containment** is accepted with the documented polling limits under the pinned, non-forking executable. There will be no P/Invoke, no new executable sites and no general sandbox.
- **File metadata:** the owner and link-count limits are accepted for this inactive foundation, keeping the installation trust assumptions and pinned hashes.
- **Genuine D-state testing** is mandatory before operational approval, and only in a fresh disposable environment.
- **Open M31b-2b requirement:** investigate whether the pinned fpcalc (with FFmpeg 4.4 inside) can follow external references or attempt network access for malformed or misleadingly named local inputs (for example playlists or reference containers). A local input path alone is not proof of local-only decoder I/O.

## 10. M31b-2b.1: persistent reservation store and recovery (implemented, inactive)

### 10.1 Research findings (Linux, .NET 8)

| Question | Finding | Consequence |
|---|---|---|
| What does `FileShare.None` do on Linux? | .NET takes `flock(LOCK_EX\|LOCK_NB)` on the **open file description** | It conflicts with every other descriptor, including another `FileStream` in the **same** process and other processes |
| `FileStream.Lock` | POSIX `fcntl` record locks: process-associated, and released when **any** descriptor of the file in the process closes | Not used |
| Process death, including SIGKILL | The kernel closes the descriptors and releases the `flock` | Tested with an independent process |
| Inheritance by children | .NET opens files `O_CLOEXEC`, so the lock is not inherited | The lock is also never held while a process starts |
| `DOTNET_SYSTEM_IO_DISABLEFILELOCKING` / `System.IO.DisableFileLocking` | Turns the lock into a no-op | Refused. A runtime self-test (a second exclusive open must fail) independently catches ineffective locking (mutation-tested) |
| Atomic replace | `File.Move(overwrite: true)` is `rename(2)`: atomic for observers, and a process crash keeps either the old or the new file | Used |
| Durability | Files are `fsync`ed. The **parent directory cannot be `fsync`ed from managed code** | After a **power loss** a previous record may reappear. That is safe: power loss implies a reboot, and a different boot ID proves every recorded process gone. A process crash cannot lose a completed rename |
| Network filesystems | `flock` on CIFS and NFS is emulated or advisory per client and unreliable across hosts | Refused by an allow-list of **persistent** local filesystem types: ext2/3/4, xfs, btrfs, zfs, f2fs, bcachefs, jfs. **tmpfs and overlay are refused for the store** (corrective review): both can vanish (container recreated, tmpfs unmounted) while a recorded fpcalc survives in the same boot |
| Bind mounts | `mountinfo` reports the backing filesystem type | A Docker named volume shows `ext4` (accepted). A Docker Desktop Windows bind shows `9p` (refused). Unknown types are refused |
| Mount replaced in place | `mountinfo` gives each mount a **mount ID** that changes on every mount, even of the same source at the same place | `Disk.MountInstance` adds the mount ID and device number; an open store compares it before every operation |
| Inode identity without P/Invoke | `/proc/self/fd/<fd>` names the locked inode's path, or "(deleted)" | Checked after locking and immediately before each mutation, so a replaced lock file aborts the operation |

### 10.2 Design (`FileSlotStore`, `SlotRecovery`)

- **Location:** `<AppData>/crescendarr-audit/fingerprint/`, holding `slot.lock`, `store.json` (the marker) and `slot.json` (the record).
- **First-time initialization and reopening are separate** (corrective review, 2026-12-05):
  - `Initialize` creates **only** the store folder (never its parents: a missing AppData chain is refused), the lock file and the marker `{Schema, StoreId}` with a random id. It refuses when a store is already there, and when the folder holds anything other than an unfinished initialization (a lock file and marker temp files). The caller records the id in its own durable configuration.
  - `Open(folder, expectedStoreId)` **reopens** an established store and never creates anything. Folder, lock file and a valid marker must exist, and the marker id must equal the recorded id. A vanished AppData mount (empty directory or nothing), a deleted folder, or a fresh store initialized in its place is **refused**, so a new local directory can never silently stand in for a lost reservation. `null` is accepted only from the offline recovery tool.
  - `OpenReadOnly` validates the same way for inspection, and never creates, locks or removes anything.
- **Opening refuses:** non-Linux; a symlink anywhere on the path; a non-persistent, non-local or unknown filesystem; a store folder that is a separate mount from its parent; disabled locking; a failing self-test.
- **Lock file:** created once, by `Initialize` only, and never deleted or replaced. Every later operation requires the folder, lock file and marker to **already exist**, the **mount instance (including the mount ID) to be unchanged** and the marker to carry the same store id. So a vanished or replaced mount (and the empty directory under it) is never mistaken for "no reservation".
- **Locking order:** a per-path `SemaphoreSlim` (threads), then the `flock` (descriptors and processes), with a bounded 2 s wait. A busy lock makes reads *unreadable* and writes *failed*, never *empty*.
- **Record envelope:** `{Schema, Version, PayloadSha256, Payload}`.
  - `Version` is a random 128-bit value for every write, so a version never recurs (no ABA).
  - The record is at most 64 KiB.
  - Corrupt, truncated, oversized, symlinked, checksum-mismatched or unknown-schema records are **unreadable** (never absent), and no write proceeds over them.
- **Mutations** happen only in four barrier sites: `OpenLock`, `WriteRecord`, `DeleteRecord` and `RemoveAbandonedPartials`. Each calls `AuditBarrier.RequireStatePath`, and the scan enforces it with positive and negative fixtures.
- **Abandoned temp files** (`slot.json.partial-<hex>`) are removed under the lock, by exact name only.
- **Recovery (two-phase):**
  - `SlotRecovery.Inspect` is read-only, and the tool runs it on `OpenReadOnly`. It reports the token, version, state, every identity with its liveness, and whether a host attestation is required.
  - **Each identity is probed only in its own context:** the same boot id, the same PID namespace and a procfs of known visibility. A different boot proves it gone without probing. Another or unknown namespace, an unknown boot, unknown visibility or an invalid record makes it **unverifiable**. A raw PID is never probed across namespaces, where it could name an unrelated process or none. Under `hidepid`, a visible live process is still reported alive, but an absence is unverifiable.
  - `SlotRecovery.RecoverOffline` clears only the exact token **and** version, with the exact confirmation phrase (which lists every inspected identity) **in every case**, and never while any identity or the assessment is alive.
  - **Whenever the assessment is not Gone**, whether the lifecycle was interrupted **or finalized**, a written host attestation is also required. "No recorded process is visibly alive" is never enough on its own. An unreadable store is never cleared.
  - **Offline is attested, not established.** The code cannot prove Lidarr is stopped, because Lidarr may run in another container or PID namespace. The operator must pass `--lidarr-stopped`; a process named Lidarr visible from the tool is refused as an extra best-effort check. Concurrent safety does not rest on it: the clear is a compare-and-swap on the exact version, so a record Lidarr rewrote is never removed.
  - **Attestations are operator statements, not machine-verified proof.** The tool requires and records them but cannot check them. A verified reboot (a different boot id) is the only machine-verified recovery.
  - It never kills a process or deletes a staging file, and there is no force-clear.
  - `tools/fingerprint-recovery` is the offline operator tool. It is not part of the plugin.

### 10.3 Tests (Linux; independent processes via the spec program's helper mode)

| Area | Coverage |
|---|---|
| Opening | Refusals: symlinks (open and initialize), cifs/smb3/nfs4/fuse/9p/**tmpfs/overlay**/unknown with nothing created, a separate mount at the store folder, disabled locking in a separate process |
| Lifecycle | Reopening a missing store creates nothing; initialization never recreates a missing AppData chain; an established store is never re-initialized; a wrong expected id is refused; after the storage is lost, a new instance on an empty folder **and an independent new process** refuse and create nothing; a substitute store gets a new id and the instance bound to the lost id refuses it; an unfinished initialization can be completed, a folder holding a record without a marker cannot |
| Storage replaced | A new mount ID under an open instance makes reads unreadable and writes fail; a changed marker stops every operation |
| Read-only inspection | A missing or empty folder: refused, nothing created; with another process **holding the lock**, it reads without waiting; every mutation fails; the folder listing (names, sizes, times, including an abandoned temp file) is unchanged |
| Semantics | Create, compare-and-swap, stale versions, ABA, 200 writes with unique versions |
| Bad records | Corrupt, truncated, empty, oversized, checksum mismatch, unknown schema, symlink |
| Unavailability | Permission failures; a vanished store, which is never recreated |
| Exclusion | 12 processes racing create (3 rounds, exactly one winner); 6 processes × 30 compare-and-swap increments (no lost update, 181 unique versions); 16 threads |
| Lock holder | A SIGKILLed lock holder (others blocked with a bounded wait, then released) |
| Crashes | `Environment.FailFast` at every transition (lock acquired, temp written, renamed, before and after delete), each leaving exactly the old or new state and a working store |
| Lock file | Replaced while held: the operation is aborted |
| Recovery | Wrong token, version, phrase or attestation; alive processes; stale confirmation after a newer write; finalized versus interrupted; unpublished launch; unreadable store; staging files untouched; the phrase and the Lidarr-stopped attestation are required even when gone |
| Recovery contexts | Another PID namespace (a live unrelated PID and an empty view both stay unverifiable, never probed); a finalized but unverifiable reservation needs an attestation; `hidepid` (absence unverifiable, a visible live process alive and never overridden); an active owner; a reused owner PID; a stale phrase against a newer version; a different boot (gone, nothing probed, no attestation); an unknown boot |

**Mutation tests:**
- Breaking exclusion (`FileShare.ReadWrite`) is caught by the self-test.
- Removing the environment check is still caught by the self-test.
- Breaking exclusion **and** the self-test **and** the thread gate makes the process and thread race specs fail: 12 of 12 "won", increments were lost, and 5 of 16 threads won.

### 10.4 Limits
- **Directory durability:** no directory `fsync` is available. This is safe by the reboot argument in §10.1.
- **Inode check:** the lock-file inode check uses the `/proc/self/fd` path, not the inode number. Only external tampering could defeat it, since nothing in Crescendarr replaces the lock file.
- **Local storage only:** the store must be on persistent local storage, and other storage is refused.
- **Tampering:** the guarantees hold against concurrent Crescendarr instances and threads, crashes, SIGKILL and ordinary storage failures (vanished, replaced or read-only mounts, deleted folders). Deliberate administrative tampering by someone with write access to AppData (hand-edited records, an old backup restored, a store copied to another path, mounts stacked between two checks) is **detected best-effort only, not prevented**.

### 10.4a Supported deployment contract (persistent storage)
The plugin cannot manage volumes. These guarantees therefore depend on the deployment:
1. **AppData is one persistent local volume** (LSIO: `/config` as a named volume or a bind mount of a local ext4/xfs/btrfs/zfs host folder). It must not be tmpfs, the container's writable layer, or network storage. The store refuses tmpfs, overlay and network filesystems, so a misconfigured `/config` fails closed rather than silently.
2. **The store id lives in the same failure domain.** The future wiring will record the store id in Crescendarr's settings in Lidarr's database, which is on the same AppData volume. If AppData is lost entirely, Lidarr itself starts fresh, the plugin is unconfigured, and no scan can run until an operator configures it again. If only the store folder is lost or replaced, the recorded id no longer matches and every scan is refused.
3. **Re-initializing after a loss is an operator action:** reboot the host (or otherwise establish that no earlier fpcalc survives), then reset the recorded store id. The plugin never does this on its own.
4. **Restoring an AppData backup** can bring back an older record. It is safe only after a reboot (a different boot id proves every recorded process gone). This is documented, not enforced.
- **Bounded waits:** a process stuck holding the lock (for example in local-disk D-state) makes others fail after 2 s, never proceed.

### 10.5 LSIO characterization (image pinned by digest in M27, inspected read-only in a disposable container)
- **`/proc`:** a procfs without `hidepid`, so supported.
- **Lidarr:** runs as `abc` (`s6-setuidgid abc /app/lidarr/bin/Lidarr -data=/config`).
- **`/config`:**
  - a Docker named volume is `ext4`, and the store accepts it;
  - a Docker Desktop Windows bind mount is `9p`, and the store refuses it;
  - a Linux host bind mount shows the host's filesystem type.
- **`/app/lidarr/bin/fpcalc`:**
  - its SHA-256 is **`085a1adf…`**, the pinned and calibrated x64 build;
  - the folders `/`, `/app`, `/app/lidarr` and `/app/lidarr/bin` are root-owned with mode 755;
  - the file is owned by UID 1001 with mode 755. Only a container started with `PUID=1001` could modify it in place, and the pre-launch hash recheck covers that.

## 11. M31b-2b.2: bounded staging and its ledger (implemented, inactive)

### 11.1 Decisions made while implementing

1. **The reservation record is the staging ledger.**
   - Staging attempts live in the same schema-4 `SlotRecord` as the process identities.
   - Every transition is one compare-and-swap of one file under one lock, so reservation and ledger can never disagree after a crash.
   - This replaces the separate `staging-ledger.json` of §3.3. Two atomic files would not be an atomic pair.
2. **The storage worker never touches a staged file.**
   - The bounded worker only reads the library, one chunk per job, with `File.OpenRead` (read-only).
   - The **caller thread** writes each chunk into the local staged file.
   - A frozen or late SMB read can therefore only ever hold its own *source* handle, never a staged file.
   - This is stronger than recording the worker as a staged-file owner (§3.3): an abandoned attempt's file is closed by its writer and can be removed at once.
3. **Run reservations.** A manual run reserves the slot in a new state, **`Staging`** (no fpcalc). Each fingerprint launch goes `Staging → Launching` (persisted before process creation) `→ Running → Staging`. The return to `Staging` is persisted only after confirmed termination and EOF on both pipes. `Release` refuses while any staged file is still recorded.
4. **Assessment of a `Staging` record:** if its owner is gone, the record is gone. No fpcalc can exist in that state, and the owner's worker never held a staged file.
5. **Finished earlier runs:** a proven-finished record with retained attempts is cleared only after `AudioStager.ReleaseRetained` has deleted every listed file:
   - by its exact recorded name, never by pattern;
   - only if nothing holds it open.

   A corrupt or unsupported record is never assessed as gone, so nothing is ever deleted from it.

### 11.2 Behaviour (`Crescendarr.Core.Recordings.AudioStaging`, pure; `AudioStager`, I/O)

**Identification:**
- containers are identified by content (`fLaC`, an ID3v2 tag then FLAC or an MPEG layer III frame sync, `RIFF…WAVE`, `OggS`, `ftyp`); anything else is refused;
- the FLAC metadata walk finds the audio after artwork of any size. Header growth is bounded at 32 MiB, and the picture's bytes are not needed, only its length field;
- ID3v2 skipping handles the footer and refuses malformed syncsafe sizes.

**Prefix sizing:**
- audio start plus `(size − start) × min(1, 135 s / duration) × 1.05`;
- one doubling retry at most;
- the whole file for MP4/M4A and for whole-file mode;
- **256 MiB per file**: larger files are refused, never truncated.

**MP4 self-containment:** after whole-file staging, every `dref` entry must have the self-contained flag; otherwise the file is refused and the staged copy discarded.

**Forced demuxer:** each container maps to `-format` `flac`, `mp3`, `wav`, `ogg` or `mov`, which the runner passes and validates.

**Budget:**
- the default is 512 MiB of read bytes per run, with a configurable maximum of 2 GiB (an out-of-range value is refused);
- each chunk is admitted **before** allocation and read;
- a timed-out chunk counts in full as abandoned, and discarded attempts keep their bytes;
- **a read that returned some bytes and then threw also counts in full** (corrective review: before, it was not counted at all), as does a chunk refused by the per-handle check below.

**Retained quota:** 512 MiB, counting **every** file in the staging folder, including unknown ones and files retained after recovery, which are never deleted by pattern. A new attempt is admitted only if existing plus planned bytes fit. Anything in the folder that is not a regular file (a subfolder or symlink, which could hide bytes) makes the folder unmeasurable, so staging is refused.

**Before and after:** before staging, the size and modification time must equal Lidarr's record; after staging they are checked again; a changed file, a missing file or an early EOF discards the attempt. **Per opened handle** (corrective review): every chunk is read through a newly opened handle, and that handle's own length (`RandomAccess.GetLength`) and modification time (`File.GetLastWriteTimeUtc(SafeFileHandle)`) must equal Lidarr's record before and after the read. A file replaced or rewritten between chunks is therefore caught even when the path looks the same before and after the whole copy. Remaining limit: a rewrite that restores both the size and the modification time to the recorded values between two checks of one handle is not detectable without content hashing.

**Ledger order:**
- `AddAttempt(Writing)` is persisted **before** the file is created; if it fails, no file exists;
- `Ready` is set after the copy;
- `Fingerprinting` is set by the orchestrator before a launch;
- an attempt is removed only **after** its file was deleted.

**Files:** the staging folder `<AppData>/crescendarr-audit/fingerprint/staging` is mode **0700**, files are **0600**, and names are random 128-bit `<hex>.<ext>`. Mutations happen only in three barrier sites: `EnsureStagingFolder`, `CreateStagedFile` and `DeleteStagedFile`.

**Cleanup** deletes a file only if all of these hold:
- it is a regular file, not a symlink, with no link on its path;
- no process of **our UID** has it open (a `/proc/*/fd` scan); an unreadable same-UID descriptor table means *keep*;
- for the earlier-run path, the record was proven finished.

**Who is not checked:** other non-root users cannot open a 0600 file in a 0700 folder. **Root processes are outside the check.** Decision (2026-12-05): in the supported deployment layouts (LSIO container, a dedicated Lidarr service user), **root is part of the trusted administrative boundary**. Their descriptor tables are unreadable to us, so they are not scanned. Known open descriptors of our user always prevent cleanup, and a same-user process whose descriptors cannot be read fails closed.

**Limits of the open-file scan** (it is evidence, not universal proof that no process holds a file):
- **Descriptor passing:** a descriptor sent over a Unix socket (`SCM_RIGHTS`) is in flight in no process's table until received. Only our own processes and fpcalc open staged files, and none passes descriptors, so this needs a cooperating same-user process.
- **UID changes:** the scan matches each task's **filesystem** UID. A task that opened a staged file and then changed its UIDs keeps the descriptor but is skipped unless it still acts as our user. Root-owned tasks fall under the root assumption; an unprivileged task cannot change to another non-root UID.
- **Mount aliases:** `/proc/<pid>/fd` links name the path in the **holder's** mount namespace. A bind mount of the staging folder elsewhere, or a process in another mount namespace, shows a different path and is not matched. The supported layouts have neither; the staging folder must be on its parent's mount (Â§11.2), but the plugin cannot see other namespaces' views.
- **Renamed files:** a staged file renamed while held shows the new name in the holder's link, and cleanup deletes only by the recorded name. A renamed file is no longer at the recorded path, so it looks "already gone" and its ledger entry is forgotten while the renamed file stays (still counted by the quota). Nothing in Crescendarr renames staged files.
- **Other PID namespaces and `hidepid`:** processes outside our PID namespace are invisible, and `hidepid` is refused outright. Deletion of retained files therefore needs ownership to be **verifiable** (below).

**Recovery and retained files** (corrective review): the reservation record is the **only durable ledger** of retained staged files, so clearing the process latch must not discard it.
- Offline recovery of a record with staging attempts **rewrites it as `Recovered`** (every attempt kept, the attestation recorded) instead of deleting it. An invalid record that lists attempts is never cleared.
- `Recovered` clears the process latch only. It **does not authorize deleting** a staged file.
- A later run deletes a retained file only where its ownership is **verifiable**: a different boot, or the same boot **and** PID namespace on a procfs without `hidepid`, **and** the open-file scan shows no holder. Otherwise the files stay recorded and counted, and the slot stays taken until a reboot.
- Cleanup and release never access a staging folder that is not on the fingerprint folder's trusted local mount. `Release` now checks this too, not only the earlier-run path.
- The real runner can only be built from the `AudioStager` (`FpcalcRunner(locator, stager, ...)`), so it reads only from the stager's validated folder. It re-checks that mount before every launch. The explicit-root constructor is internal, for tests.

### 11.3 Tests (Linux, synthetic files, disposable folders; "SMB" simulated through the stager's read and stat seams on the real bounded worker)
- **End to end:** a WAV named `.flac` is staged as WAV by content, exactly the computed prefix, byte-identical, 0600 in 0700, and recorded `Ready`. The **real pinned fpcalc fingerprints the staged prefix in run mode with `-format wav`: 948 items**. The record returns to `Staging`, the release deletes the file, and the run releases the slot.
- **Formats:**
  - 3 MiB of FLAC artwork is walked;
  - a claimed 40 MiB ID3 tag is refused;
  - an MP4 over 256 MiB is refused after reading only its header;
  - a playlist named `.mp3` is refused;
  - no file or ledger entry is left by any refusal;
  - a second retry is refused.
- **MP4 references:** a self-contained MP4 is staged whole; an external reference is refused, discarded and counted.
- **Never returns:** a read frozen after 2 MiB ends the attempt within its 0.5 s deadline. The worker latches stuck, the abandoned chunk counts in full, and the staged file is removed at once. While stuck, no read is issued and no thread is added. The late completion then frees the same worker for the next run.
- **Changes:** an mtime changing during staging, a size differing beforehand, a missing file and an early EOF are each discarded with nothing left behind.
- **Budget:** a 3 MiB budget stops staging. No read goes beyond it, and every byte read is counted and discarded.
- **Quota:** an unknown sparse file near the quota blocks admission and is never deleted.
- **Ledger:** a failed ledger write creates no file.
- **Cleanup:**
  - a handle open in this process, or **in another process** (`sh` holding fd 3), blocks deletion;
  - a staged name replaced by a symlink is neither followed nor deleted;
  - of two concurrent releases, exactly one succeeds.
- **Recovery:**
  - an **earlier owner still alive** (blocked), or **unverifiable**, keeps everything;
  - once the earlier owner is confirmed gone, its file is released and a new run starts;
  - an entry whose file was never created is released as absent;
  - a corrupt or unsupported ledger releases nothing;
  - a verified reboot releases retained files.
- **Recovery keeps the ledger:**
  - a finalized run recorded in another PID namespace becomes `Recovered` with its attempt and attestation, and no file is deleted;
  - the cleared latch does not release a file whose holders cannot be seen; it is kept, recorded and counted, and the slot stays taken;
  - after a verified reboot it is released;
  - in this namespace a recovered file still held open is kept, then released once unheld;
  - an invalid record listing attempts is never cleared.
- **Handles and accounting:**
  - an opened handle whose modification time or size differs is refused, even when the path stat agrees;
  - a read that returns some bytes and then throws counts in full;
  - a release on a non-local mount deletes nothing and keeps the attempt;
  - a subfolder in staging makes the quota fail closed.
- **Fix found by these tests:** a discard ran while our own write handle was still open, and the open-file check correctly refused to delete. The handle is now closed first.

### 11.4 Not yet covered here (Phase 7 and the orchestration increment)
- Staging from a **real kernel CIFS** mount, frozen with SIGSTOP. Simulated here with the seams; the disposable CIFS lane needs an extension.
- A `/proc/*/fd` scan of **root** processes (impossible unprivileged; trusted by assumption).
- Whole-file mode for inconclusive pairs, and orchestration of retries after an insufficient-prefix result (the orchestrator).
