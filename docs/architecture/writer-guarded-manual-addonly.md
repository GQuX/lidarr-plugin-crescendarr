# Guarded manual Add-only writer milestone: design and test plan (2026-12-06)

**Status:** design only. Nothing is enabled. **Write-enabled Crescendarr stays NO-GO.** This milestone may start implementation only after **W1** (#92) and **#72** (#93) have coherent, reviewed solutions (approved sequence D5: manual Add-only → manual Upgrade → automatic).

**Product objective served:** import the *missing* tracks of a completed album download, leaving every existing track, its audio bytes and its lyrics exactly as they are, with explicit operator approval.

## 1. Scope (deliberately limited)

| In | Out |
|---|---|
| One completed download at a time, from an operator-selected client | Automatic or scheduled imports; batch approval |
| Tracks that are **missing** on the monitored edition (no `TrackFileId`) | Any replacement of existing audio (Upgrade), any recycle |
| An explicit, typed, snapshot-bound approval (the M19 propose/approve token) | Auto-approval; approval of a stale plan |
| Lyrics that arrive **with** an added track (stock extra-file import for the new file only) | Touching any existing `.lrc`, registered or not |
| Leaving the download in the client, reported as handled by Crescendarr | Any settlement: no `RemoveItem`, no "imported" claim to stock, no source deletion |

## 2. Add-only is not automatically safe: where stock Lidarr participates

| Stock participation | Hazard to EXISTING tracks or lyrics | Required control |
|---|---|---|
| **Native import** (`ImportApprovedTracks.Import`) for a track with no existing file | No delete-before-transfer (there is no old file), but the album-level import path can run album-wide handlers | Call the native importer with **only** the missing tracks' decisions and `replaceExisting=false`. Assert before the call that every decision targets a track with `TrackFileId == 0`, and after it that every other track's row, bytes and lyric are unchanged. Abort to review on any deviation |
| **Interrupted add** (crash, kill, frozen share) after the move and before the row exists | The placed file is **unregistered**. A later stock album scan re-imports **every** track and recycles registered lyrics (#41, source-pinned evidence) | **The decisive hazard.** Recovery must run **before** any stock scan can see the album: the W1 journal (recovery-first on startup), plus the stock settings below that prevent automatic scans while an operation is unresolved. Recovery registers the placed file through the native path (`register-placed`) or removes it from the library, only when hash-proven |
| **Rescans** (`RescanAfterRefresh`, the scheduled artist refresh, `WatchLibraryForChanges`) | Any scan that interleaves with an add can trigger the cascade above | See §3. Each lane proves a stock rescan **after** a successful add changes nothing else |
| **Completed Download Handling** (global `EnableCompletedDownloadHandling`) | With CDH on, stock may import the same download, whole-album, before or after the approval, replacing files Crescendarr would keep | CDH **off** for the guarded beta (it is global in stock Lidarr: §3). The approval refuses when stock History already shows the download imported |
| **Monitoring** (`AutoUnmonitorPreviouslyDownloadedTracks`) | Stock may change monitoring as a side effect | Leave it **off**. The add never changes monitoring; lanes assert monitoring rows are unchanged |
| **Identity** (edition and recording) | A different edition or a repeated recording could add the wrong track | Existing planner rules: other editions and duplicate recordings are Review (fail closed, M21) |
| **Stale approval** | The library or download changed between propose and approve | The token is bound to a fresh snapshot (journal generation, rows, observed bytes). Approve re-proposes, and a mismatch is refused (M19) |
| **Frozen storage during the add (#72)** | The native call can block indefinitely on a frozen share, and may be unkillable on a `hard` mount | The journal records the operation before the call. A command that does not return stays journaled. **No second writer operation can start** while one is unresolved (§4) |

## 3. Stock Lidarr settings that must be disabled or coordinated (operator checklist, enforced by a pre-flight check)

The pre-flight check runs before every propose **and** every approve, and refuses with the exact setting name.

| Setting (stock name) | Required value | Why |
|---|---|---|
| Completed Download Handling (`EnableCompletedDownloadHandling`) | **Off** | Prevents stock importing the same download whole-album. It is global in stock Lidarr: with it off, **every** download needs manual import, and the operator guide states this cost |
| Rescan Artist Folder after Refresh (`RescanAfterRefresh`) | **Never** | Prevents scheduled refreshes scanning an album with an unresolved add (#41 cascade) |
| Watch Root Folders for file changes (`WatchLibraryForChanges`) | **Off** | Prevents event-driven scans during an add |
| Unmonitor deleted tracks (`AutoUnmonitorPreviouslyDownloadedTracks`) | **Off** | Prevents monitoring side effects |
| Import Extra Files (`ImportExtraFiles`) and extensions | On, with `lrc` allowed | Lyrics of **added** tracks only. Existing lyrics are never touched (asserted) |
| Recycle Bin (`RecycleBin`) | Set (not empty) | Defence in depth: should stock ever delete, it moves files instead of destroying them |
| Use Hardlinks instead of Copy (`CopyUsingHardlinks`) | Either; both tested | The download source must remain intact; lanes cover both |

## 4. Exclusive ownership and the recovery latch (design)

- **One writer operation globally.** It is a durable latch in the W1 journal store (the same "never a second process while one is unresolved" rule as the fingerprint slot):
  - an operation is **unresolved** from its first journal entry until it is Completed with every check passed, or resolved by an operator;
  - while any operation is unresolved, propose and approve refuse with the operation id.
- **A timeout never cancels the native importer.** A command that exceeds its expected time stays unresolved; it is not abandoned and retried. Only recovery (after the process ends, or after a restart) may advance it.
- **Recovery first, on every startup and before any approval:**
  - W1's typed journal store must be Present (Lost or Unreadable blocks everything);
  - every unresolved operation is reconciled from hash-proven state, or left for an operator.

## 5. Disposable tests required before the first enable (all on CI runners; no production)

| Test | Assertion |
|---|---|
| Add-only happy path (local, CIFS `soft`, CIFS `hard`) | Only the missing tracks are added. Every other track's bytes, row, link and lyric bytes are unchanged; monitoring is unchanged; the download source is intact; no settlement claim |
| A stock rescan **after** a successful add (forced `RescanFolders`) | Nothing else changes; no lyric is recycled |
| SIGKILL at every journal boundary (pre-move, post-move/pre-row, post-row/pre-link, after the lyric import), restart, **then a forced stock rescan** | Recovery runs first. No existing lyric is recycled; the placed file is registered or removed only when hash-proven |
| #72 freeze during the add (`soft` and `hard`; resume, kill, container stop) | No Completed claim while frozen. No second operation can start during the stall. Recovery after resume or restart reaches a safe state |
| W1 journal storage lost or unreadable between crash and restart | Everything blocked; health error; nothing imported |
| CDH accidentally **on** | The pre-flight refuses propose and approve |
| Stock already imported the download (History) | The approve is refused |
| Stale approval (library or download changed) | Refused with zero change |
| Edition mismatch; duplicate recording; a track whose file exists | Review; zero change |
| Interleaved stock refresh during an approved add (`RescanAfterRefresh=Never` enforced) | The pre-flight blocks the misconfiguration; the lane proves the cascade cannot start |

**Acceptance for an operator-trial build:**
- every row above is green on two consecutive runs;
- W1 and #72 are resolved;
- the writer IL scan shows mutation only in the journaled executor;
- the operator guide covers the global CDH-off cost and the recovery procedure.

## 6. Reuse (no new persistence or import subsystem)

- **Planner:** `Crescendarr.Core`, restricted to the Add class of the plan.
- **Executor:** the existing journaled native executor, with `replaceExisting=false` and missing-track decisions only.
- **Boundaries:** M18's post-move/pre-row boundary and the M19 operator propose/approve flow, typed tokens included.
- **Journal store:** W1 (#92).
- **New code is limited to:**
  - the Add-only restriction and its before/after assertions;
  - the stock-settings pre-flight;
  - the global exclusive latch;
  - an approval surface that does not require the API.
