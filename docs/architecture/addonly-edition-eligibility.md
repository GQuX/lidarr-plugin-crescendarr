# Add-only: edition eligibility and the approval lifecycle

**Status:** implemented on `fix/addonly-edition-eligibility` (not released). **Baseline:** `v0.27.0-addonly-beta.2` (`36a9d9b`), stock Lidarr 3.1.6.5079 (`da7b4dfb…`).

## 1. What happened (production, summarized; no library data)

The first controlled production Add-only test proposed **one missing track** on an album whose other tracks (FLAC and LRC) were all present. Identity was verified, and stock identification picked the album's **monitored** release at distance 0. The owner typed the code. The import was refused **before any change**:

```text
CommandFailedException: Edition preflight refused: AlbumAllowsAnyEdition
STAGING_RELEASED … when=failed-before-operation outcome=Released
```

Every original file, row, link and release record was unchanged.

Afterwards:
- `approval-status.json` said `Accepted`;
- `approvals.json` held the code;
- System > Status showed nothing about the refusal.

## 2. Root causes

1. **The edition refusal.**
   - The M14 edition preflight (`CrescendarrEditionPreflight`) refused every album with `AnyReleaseOk` on (Lidarr's default for albums it adds), even when the import targets the album's current monitored release.
   - The rule was a conservative **proxy**: "the album is locked to an edition, so the importer cannot move it". It was not a check of the actual invariant: "this import cannot change the edition".
2. **The misleading proposal.**
   - The planner and the executor used different eligibility checks. The proposal path ran identity and executability, while the edition preflight ran **only** in the executor, after the staging copies.
   - So the planner offered a code for an import the executor was certain to refuse.
3. **The approval lifecycle.**
   - Under the beta-2 contract, an accepted code queues exactly one import command and is recorded as used: one code, one approval. That is replay protection, and it is correct.
   - The defect is that a plan's code is derived from the plan ID **alone**. Once its import was refused before any change, the same plan would forever show the same code, which is already used, so the plan could never be approved again.
   - In addition, the import's outcome was never recorded against the approval, so "Accepted" looked like success.

## 3. Can Add-only support `AnyReleaseOk = true` safely? Yes, under one condition

Source reading of the pinned 3.1.6.5079 tree, confirmed by native tests on real SQLite:

| Stock code | Behaviour relevant to the edition |
|---|---|
| `ImportApprovedTracks.Import` | Never reads or writes `Album.AnyReleaseOk`. For each album it calls `ReleaseService.SetMonitored(decision.Release)` **before** moving files, whatever `replaceExisting` is. Then it publishes `AlbumEditedEvent(album, album)` |
| `ReleaseRepository.SetMonitored` | Loads every release of the album and sets `Monitored = (Id == release.Id)` on all of them. A decision bound to the **current** monitored row therefore rewrites identical flags |
| `AlbumEditedService.Handle` | Unlinks **every** track file of the album and queues a rescan, but only when the monitored set changed or `AnyReleaseOk` turned **on**. With `(album, album)` it compares the album with itself and does nothing |
| `ReleaseWantedSpecification`, `DownloadDecisionComparer`, `AcceptableSizeSpecification`, `AlbumYearMatcher` | The **only** readers of `AnyReleaseOk`: identification and search. With it on, stock **accepts** a candidate on another edition, and importing that candidate would switch the monitored release |
| `ManualImportService` (`DisableReleaseSwitching`) | The only stock code that writes `AnyReleaseOk`. Crescendarr never uses it |
| `RefreshAlbumService.MonitorSingleRelease` | Can change the monitored release during a metadata refresh, independently of `AnyReleaseOk` |

**Condition:** every imported decision must target the album's **current monitored release row**, read fresh. Under that condition the import cannot change the edition, whatever `AnyReleaseOk` is. A candidate on any other edition must still be refused, and with `AnyReleaseOk` on it is exactly the candidate stock would accept.

### Edition policy (implemented)

`CrescendarrEditionPolicy` takes one of two values:

- `RequireLockedEdition`: the old rule, still the default. Every non-Add-only writer path keeps it.
- `PreserveMonitoredEdition`: Add-only. `AnyReleaseOk` is read and **recorded**, never required off. Every other preflight check is unchanged:
  - CDH off;
  - the album identity, and that the album is monitored;
  - exactly one monitored release, equal to the planned one;
  - every candidate's album and release row is the monitored row, refused otherwise as `CandidateEditionMismatch`;
  - one track per file;
  - the fresh track row: release membership, MBIDs and an unchanged file link.

The `AlbumAllowsAnyEdition` guard was **not** removed. The Add-only path instead checks the invariant the guard stood in for. No album preference is changed, even temporarily: there is no lock-and-restore, so no crash window leaves an album locked.

### Defence in depth during execution

- **Before every native add** (`AddOnlyStepProblem` → `AlbumPreferenceProblem`):
  - the album is still monitored;
  - it has exactly the bound monitored release;
  - `AnyReleaseOk` equals the value read before the operation was published (`operation.json` `albumPreferences`).

  Any change stops the operation for review **before** anything is added, because stock may react to the owner's edit by unlinking every track file and rescanning (characterized natively). Crescendarr never reverts the owner's change.
- The journal's reconciler already requires, at every step and at completion:
  - the bound monitored release (ID and MBID);
  - every kept track still linked to a row at its protected path, with unchanged bytes.
- The executor still runs the full preflight after staging and immediately before publishing the operation. Early validation does **not** replace it.

### Residual risks (documented, unchanged by this work)

- **Concurrent metadata refresh.** `RefreshAlbum` and `RefreshArtist` are not disk-access commands, so they are not serialized with Crescendarr's import (see `stock-command-queue-serialization.md`). A refresh that changes the monitored release *between* the last check and `ImportApprovedTracks.SetMonitored` would be overwritten back to the bound release.
  - The post-step reconciler then sees that the monitored release differs from what the refresh chose, and stops for review.
  - The same window exists with `AnyReleaseOk` off. It is not widened by this change.
- **Later stock behaviour.** With `AnyReleaseOk` on, a **stock** rescan (manual, or after a refresh; Crescendarr requires "Rescan after refresh = Never") may re-identify the album and switch its edition on its own. That is the owner's chosen preference, and adding the missing track of the monitored release does not make it more likely.
  - Crescendarr preserves the edition **during** its operation. It does not lock the edition against stock behaviour the owner has permitted.

## 4. Eligibility at proposal time (P0)

`HostAdapter.ObserveSelective` runs the **same** `CrescendarrEditionPreflight` (Add-only policy) over exactly the planned additions, right after the plan is built.

If it refuses:
- the observation is `Blocked` with `EDITION_BLOCKED:<Reason>: <explanation>. Track identity may be verified, but the import is not eligible now, so no approval code is offered; it is re-evaluated every cycle`;
- no proposal or code is produced;
- `proposals.md` lists the download under **"Not importable now (no approval code)"**, with the tracks it would add and the blocker.

The registry evaluation includes the blocker text, so a change in album configuration is a re-evaluation (`reevaluated` counter), and the next cycle shows a proposal and code once the blocker is gone.

The cycle log records `edition="<reason> policy=<policy> anyReleaseOk=<value> monitoredRelease=<mbid>"` whenever the state changes.

## 5. Approval lifecycle: semantics and revocation

| Stage | Where it is recorded | What can act on it |
|---|---|---|
| Code **shown** | `proposals.json` / `proposals.md` | Nothing. Typing it is required |
| Code **accepted** | `approval-status.json` `Accepted`; the code is appended to `approvals.json` (used) | Exactly **one** queued `CrescendarrImport` command, carrying the code |
| Import **queued** | Stock command queue (in memory and in its Commands table) | That command only. After a restart, stock skips a queued plugin command (`UnknownCommand`, M16 evidence); nothing re-runs it |
| Import **refused before any change** | `approval-outcomes.json` `RefusedBeforeChange`, recorded **only** when no operation folder exists for the plan | Nothing. The code stays used; the plan is offered a **new** code |
| Import **failed after an operation was created** | `approval-outcomes.json` `OperationCreated` | Only the journal and recovery (recovery codes), never the approval |
| Import **completed** | `approval-outcomes.json` `Completed`; registry `Imported` | Nothing |
| Outcome **unknown** (storage state unreadable) | `Unknown` | Nothing; no new code |

- **No approval is ever pending on disk.** An accepted code never executes again:
  - not after a restart;
  - not after re-enabling the plugin;
  - not when an album later becomes eligible.

  The only thing it ever caused is the one queued command. The `approvals.json` list keeps the code used forever, and a used code in the field is answered `AlreadyUsed`.
- **A new code after a pre-change refusal** (`ApprovalOutcomes.ProposalCode`):
  - the code for a plan is `Code(planId)` while no refusal is recorded, so existing proposals are unchanged;
  - after *n* proven pre-change refusals it is `Code(planId + "\nattempt:" + n)`, skipping any used code.

  The new code must still be **shown** and then **typed** after the field is cleared. If `approval-outcomes.json` is lost, the attempt count reads as 0, so the plan shows its original, used code, which is refused: fail closed, never a revived code. An unreadable outcome file is kept aside, never overwritten.
- **System > Status** shows `approval code X was accepted, but its import was refused before any change (<reason>). Nothing was imported and the code is used up; it is never acted on again. Clear "Approve Add-only (code)": when the proposal is eligible it is shown with a new code.`
- **Revocation (supported method).**
  - Clear **Settings > Connect > Crescendarr > "Approve Add-only (code)"**, or disable Add-only or Crescendarr.
  - A code that was not yet accepted is then never acted on.
  - A code that was accepted has nothing left to revoke: its single command has run, or after a restart will never run, and the code is used.
  - No JSON file, journal or ledger is edited by hand. `RESET-USED-CODES` remains only for a **lost** used-code list.

## 6. Tests

| Level | Test | Scenarios (task numbering) |
|---|---|---|
| Native, real SQLite (`CrescendarrAnyEditionAddOnlyImportFixture`) | Production shape: 12 tracks, 11 FLAC + 11 LRC, track 8 missing via MP3, a 13-track alternate edition. Real `ImportApprovedTracks` with `AnyReleaseOk` true **and** false; real `AlbumEditedService` receives the importer's event | 1, 2: exactly one import; all 22 original hashes, TrackFile IDs and paths, links and lyric rows unchanged; monitored edition and `AnyReleaseOk` unchanged; no rescan or recycle |
| | Alternate-edition candidates, same recording and bonus track | 3, 5: refused by the gate with zero importer calls |
| | Characterizations | 4 (via the gate): stock **switches** the edition when given an alternate candidate. 8: stock **unlinks every file** when the owner turns `AnyReleaseOk` on |
| Native (`CrescendarrEditionPreflightSqliteFixture`, +6) | Locked policy still refuses; Add-only policy confirms with both values; refuses an alternate candidate, an edition changed after the proposal, an unmonitored album, and a track that gained a file | 3, 6, 9, 10 |
| Specs (`AddOnlyRulesSpecs.Outcomes`) | Classification; the used code never acts again (re-enable, restart, eligible album); a new code only when shown and typed; lost or unreadable records fail closed; only proven pre-change refusals earn a code | 15, 16, 17 |
| Daemon (`three-addonly-any-edition`) | `AnyReleaseOk` on, two editions. Ineligible → `EDITION_BLOCKED`, no code, re-evaluated → code. Accepted → refused before change → status says so → used code refused → new code → completed with edition, preference, originals and download unchanged | 1, 12, 15, 16, 17 |
| Daemon (`three-addonly-edition-change`) | The edition switches after the proposal, so the code approves nothing. `AnyReleaseOk` changes while paused before the native add → review, nothing added, owner change kept. A monitored-release change after approval hits the same step check (`AlbumPreferenceProblem`, and the existing `SelectiveStepProblem`) | 6, 8 (7 by the same check) |
| Existing lanes (unchanged) | `three-addonly-config-change`, `-rescan-queued` (11), `-recovery` and `-stranded-staging` (13, 14), `-stale-approval` (15), `-history-ambiguous` (18), the #72 and CIFS matrices (19) | 11, 13, 14, 15, 18, 19 |

## 7. Future edition-aware capabilities (documented, not implemented)

None of these widens the writer's authority. Add-only never replaces, deletes, recycles, deduplicates or imports automatically.

- **Recording-level additions from compatible alternate editions.** Identity policy X2 already accepts sibling-edition tags when the recording matches a monitored track; the import always targets the monitored release.
  - Next step: read-only reporting of how many downloads this unlocks.
- **Quality upgrades across equivalent recordings.** Needs the upgrade-capable writer (issue #7, NO-GO).
- **Bonus-track discovery.** Report recordings present on another edition but absent from the monitored one, without switching editions. Read-only.
- **Library-wide edition compatibility report.** Read-only: per album, `AnyReleaseOk`, the monitored release, owned-file coverage per edition, and downloads blocked by edition.

## 8. Controlled production revalidation (owner-run; not performed by this change)

1. Install the reviewed build only after it is released. Confirm System > Status shows no operation that needs an operator and no journal-store error.
2. Keep the album currently locked for testing as it is. Pick a **second** test album that still has `AnyReleaseOk` **on** and exactly one missing track. Back up its files and record:
   - SHA-256s;
   - TrackFile IDs and paths;
   - release rows (monitored flag);
   - `AnyReleaseOk`.
3. Clear "Approve Add-only (code)". Enable Crescendarr and Add-only (max one import per cycle). Wait for one cycle.
4. Expect a proposal with a code, and the cycle log line `edition="ExactEditionConfirmed policy=PreserveMonitoredEdition anyReleaseOk=True …"`. For the earlier album, expect a **new** code (its old code stays used), or "Not importable now" with the named blocker.
5. Type the code; wait one cycle. Expect `APPROVAL_ACCEPTED`, then `APPROVAL_OUTCOME … outcome=Completed`.
6. Verify:
   - exactly one new track file;
   - every recorded hash, ID, path and link is unchanged;
   - the same monitored release;
   - `AnyReleaseOk` unchanged;
   - lyrics intact;
   - the download intact;
   - nothing in the recycle bin.
7. Disable Add-only, then clear the code field.
