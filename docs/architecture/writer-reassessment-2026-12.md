# Writer reassessment (selective per-track import), 2026-12-06

**Status:** assessment only. **Write-enabled Crescendarr stays NO-GO**, and nothing here enables or changes writer behaviour.

**Scope:** the experimental writer in `src/Crescendarr.Lidarr.Plugin`:
- `Executors` (plan, import, recover);
- `Operator` (status, propose, approve);
- `Automation` (the M20 unattended cycle);
- `ImportBoundary` (observing the stock import);
- `HostAdapter` (read-only observation).

**Sources:** the release-gate evidence (M17–M27), issues #3, #7, #41, #58 and #72, and what the M31b-2 fingerprint work taught about storage, D-state and recovery.

**Goal, unchanged:** from a completed album download, import **only** the tracks that improve the library (Upgrade) or fill gaps (Add), keep the better existing tracks (Keep), and never lose a lyric, a selected edition or a better file.

## 1. What already works (proven on the official stock daemon, disposable hosts)

| Capability | Evidence |
|---|---|
| Per-track plan: Upgrade, Keep, Add or Review through Lidarr's own identification and quality profile | M17–M21, real MusicBrainz fixture (`realistic-rename`, 123 checks), multi-disc, rename on and off |
| Selective execution through **stock** `ImportApprovedTracks` (no file mover of our own); album-folder extras untouched | M17–M21 |
| **One durable whole-operation journal** (format v3) and a reconciler that decides every step on first run and after restart, never from the Commands table | M18–M19; journal lab specs |
| Crash recovery at post-move/pre-row, post-row/pre-link, after lyric restore or bind, and through a mid-album rescan cascade | M18, M19 (**PROVEN**: recovery or a typed approval) |
| Album-wide lyric backup **before** any destructive step, plus restore and rebind; no `.lrc` recycled in the proven lanes | M18–M21 |
| Fail-closed on other editions, duplicate recordings, conflicting destinations, dangling links, symlinks, unreadable journals and corrupt backups | M18, M21 matrix |
| Operator workflow: read-only status; propose against a fresh snapshot; approve only with a typed token bound to the operation, generation, action and snapshot | M19 |
| Real SABnzbd through Lidarr's client: waits while extracting, imports when complete, never sends a delete | M22 |
| Kernel CIFS library: interrupted-import lanes (SIGKILL, server loss, unmount, read-only remount) | M23: 18/18 at the time, but see #72 |

## 2. What remains experimental or unproven

| Area | Status |
|---|---|
| Crash **during** the byte transfer, during a stock rescan, or a power loss; directory fsync | UNTESTED; source-level reasoning only (M21 matrix) |
| Hardlinks and bind mounts (invisible from paths); Unicode paths | UNTESTED |
| Other download clients (qBittorrent, NZBGet), remote path mappings, retries, failed jobs | UNTESTED |
| A real NAS (non-Samba-loopback), other kernels, `hard` mounts | UNTESTED for the writer |
| **#72:** after `NATIVE_IMPORT`, the write path can stall (seen at `RelinkLyric`) while SMB is frozen. It recurred on 2026-12-05 (run 47563694832) | **OPEN, intermittent** |
| **#41:** a stock album scan with one unregistered audio file can re-import every track and recycle every registered `.lrc` (source-pinned evidence) | **OPEN P0**: only characterized (PR #42) |
| **#7:** honest completion semantics (NoImprovement, PartialApplied, RequiresReview, RecoveryRequired) | **OPEN P0** |

## 3. New findings from this reassessment

1. **Lost journal storage looks like "nothing to recover" (new blocker W1).**
   - `CrescendarrRecoverCommand` (`Executors.cs:312-317`) logs `RECOVERY_NONE` when `crescendarr/ops` does not exist.
   - `UnfinishedOperations` (`Executors.cs:1017-1019`) and the review health check (`Automation.cs:230-231`) treat a missing folder as no blocked operations.
   - `Directory.Exists` is also false on permission and I/O errors.
   - So a vanished, unmounted or unreadable journal root silently **unblocks albums that have an interrupted operation**.
   - This is the same defect class #81 just fixed for the fingerprint store. The fix pattern exists:
     - separate "initialize" from "reopen";
     - keep a store-id marker bound to configuration;
     - check the mount instance;
     - treat any error as *unknown*, never *absent*.
2. **Stock writes cannot be bounded (structural).**
   - The writer delegates every library mutation to stock services on Lidarr's command thread, inside a `RequiresDiskAccess` command.
   - The M31b-2 D-state experiment proved that a frozen **hard**-mounted CIFS share holds a process in **unkillable** `D` state in the open path (`smb2_reconnect`).
   - A stock move or recycle on a frozen share can therefore pin Lidarr's command thread, and possibly prevent a clean container stop, for as long as the share is gone.
   - **Crescendarr cannot time out a stock call**: the bounded-worker pattern only works for our own reads. #72 is very likely an instance of this.
   - **Consequence:** the writer's safety must not depend on stock calls returning. Only the journal, local and checked before every step, can carry it, and the documented behaviour must be "the command waits as long as storage does; recovery is by journal after restart".
3. **Completed Download Handling conflict is inherent.**
   - With CDH **on**, the stock default, Lidarr imports whole albums itself and can overwrite what Crescendarr would Keep (seen in the M27 pre-release test).
   - The only proven non-racing mode is CDH **off**. That is a **global** Lidarr setting, so every download then depends on Crescendarr or on manual import. It is a large operational commitment for users.
4. **Rescans are the main lyric-loss risk, not Crescendarr's own writes.**
   - #41 and the M23 mtime-drift observations show stock rescans re-importing whole albums and recycling registered `.lrc` files independently of any Crescendarr action.
   - Any write-enabled beta must state, and test, what happens when a stock rescan interleaves with or follows a selective import.
5. **Settlement:** Crescendarr never removes client items and never claims stock settlement (by design, M20). With CDH off, the stock queue hides completed items, so the plugin's own registry is the only record. Retention and cleanup UX is unsolved (#7).

## 4. Architecture: retain, simplify or revise?

**Retain:**
- the pure planner (`Crescendarr.Core`);
- the journal and reconciler, with backups before destruction;
- delegation of byte moves to the **stock** importer, with `ImportBoundary` observation;
- the typed-token operator approval;
- the audit-only/writer split enforced by the IL scanner.

All of these are proven and still fit.

**Simplify (recommended):**
1. **Manual first, then automatic.** Remove the M20 unattended cycle from the next writer milestone. A guarded manual beta needs only one approved download at a time, through the existing propose and approve flow. That also avoids demanding CDH off for every download: CDH off only while an approval is pending is a design question, see §5.
2. **Add-only before Upgrade.**
   - *Add* (missing tracks) never calls `UpgradeTrackFile`, so it never recycles an existing file or its lyric. It removes most of the #41 and #7 exposure from the first writer beta.
   - *Upgrade* (replace a worse file, with lyric protection) follows only after #41 has a proven guard.
3. **One operation in flight, globally**, the same "never a second process while one is unresolved" rule as the fingerprint slot.

**Revise:**
1. **Journal root hardening (W1):** port #81's lifecycle to `crescendarr/ops`, namely:
   - initialize versus reopen;
   - a marker bound to the configuration;
   - persistent-filesystem and mount-instance checks;
   - unknown, never absent.
2. **Storage-wait policy (#72):**
   - make the stall deterministic (reuse #87's freeze-and-sample harness);
   - record the kernel stack;
   - define the outcome: the command blocks and the journal recovers after restart, **never** a Completed claim;
   - tell operators to use `soft` mounts for the library, so that the kernel, not Crescendarr, returns an error.
3. **Upstream path:** Lidarr PR #6166 (song selection and selective import) is **still open** (last updated 2026-11-12). If it lands, Crescendarr's writer should shrink to a policy and lyric-protection layer over it. Keep #3 tracking it, and avoid investing in automation that #6166 would replace.

## 5. Writer release blockers (prioritized)

| # | Blocker | Needed for |
|---|---|---|
| W1 | Journal-root loss indistinguishable from "no operations" | any writer beta |
| #72 | Deterministic reproduction and policy for the post-import SMB stall | any writer beta |
| #41 | A proven album-wide lyric guard across stock rescans | Upgrade (not needed for Add-only) |
| #7 | Honest completion and settlement semantics, plus operator UX | any writer beta (Add-only needs the "partial" and "no improvement" states) |
| #58 | Interrupted-write durability beyond process events (power loss is out of reach; document the limit) | stable |
| CDH | A documented and tested coexistence mode (off globally, or a per-download pending state) | any writer beta |
| UX | Propose and approve exist only as API commands; a manual beta needs a usable surface (Connect-page action or report links) | manual beta |
| Scale | Writer paths untested at library scale (the audit inventory is benchmarked separately) | automatic |

**Decision requested (D5):** adopt the simplified sequence: manual Add-only beta → manual Upgrade beta (after #41) → automatic. The alternative is to keep the M20 automatic design as the next target.
