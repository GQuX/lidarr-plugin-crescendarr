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

### Concurrent metadata refresh (review item 3): what is and is not detectable

`RefreshAlbum`, `RefreshArtist` and `BulkRefreshArtist` are not disk-access commands, so stock does not serialize them with Crescendarr's import. `RefreshAlbumService.MonitorSingleRelease` can change the monitored release.

**The exact race.**
1. Crescendarr validates monitored release A.
2. A refresh persists B.
3. Stock `ImportApprovedTracks` calls `SetMonitored(A)`.
4. The final state shows A again.

This is characterized natively in `characterization_refresh_between_validation_and_set_monitored_is_masked_by_stock`. The final state is **indistinguishable** from an undisturbed import, so neither the reconciler nor any final-equality check can see the intervening change.

The refresh's own write unlinks nothing: it publishes no `AlbumEditedEvent`, so `AlbumEditedService` does not run. If the refresh **deleted** A, stock's `SetMonitored(A)` throws before any file moves (native test), and the add fails closed.

**What Crescendarr does instead: detect the overlap itself.** Lidarr's in-memory command list keeps every command with its start and end times, including finished ones for at least 5 minutes. `ConcurrentRefresh.Overlap` matches any of these that covers the album:
- `RefreshAlbum` for this album or all albums;
- `RefreshArtist` or `BulkRefreshArtist` for this artist or all artists.

It uses that list at three points:
1. **Before the operation exists.** A covering refresh running now refuses the import. Nothing is staged (`RefusedBeforeChange`), and the plan is offered a new code.
2. **The add window opens before the last pre-add point**, and covers the validation and the native call. Before the add, a refresh overlapping the window so far stops the operation for review, with nothing added. Daemon lane `three-addonly-refresh-race` covers this.
3. **After the add**, at the top of the next journal step and before completion, Crescendarr checks for a refresh overlapping the whole window, and re-checks the album preferences. If either fails, the operation stops for review: the edition cannot be proven unchanged during the add.

**What remains possible (documented):**
- A refresh that overlaps the native call itself is detected only **after** that add has happened. The operation then stops for review instead of completing.
  - The added file is the verified missing track of the bound release, and every kept file is protected by the journal.
  - The monitored release may have been set back to A by stock, over the refresh's choice of B. Review shows this, but the release choice the refresh made is not restored automatically.
- A refresh whose command record was already cleaned (finished more than about 5 minutes before the check) cannot be seen. The checks run seconds apart, so this needs a refresh that both starts and ends inside a step lasting minutes.
- An owner edit through the UI or API (`AlbumService.UpdateAlbum`) does not go through the command list. It does publish `AlbumEditedEvent(updated, stored)`: a changed monitored release or `AnyReleaseOk` turned on makes stock **unlink every track file and queue a rescan** (native characterization). The journal's kept-link check and `AlbumPreferenceProblem` both detect this.
- No temporary lock of album preferences and no global setting change is used, so none of these residual cases can leave an album locked.

### Later stock behaviour

With `AnyReleaseOk` on, a **stock** rescan (manual, or after a refresh; Crescendarr requires "Rescan after refresh = Never") may re-identify the album and switch its edition on its own. That is the owner's chosen preference, and adding the missing track of the monitored release does not make it more likely.

Crescendarr preserves the edition **during** its operation. It does not lock the edition against stock behaviour the owner has permitted.

## 4. Eligibility at proposal time (P0)

`HostAdapter.ObserveSelective` runs the **same** `CrescendarrEditionPreflight` (Add-only policy) over exactly the planned additions, right after the plan is built.

If it refuses:
- the observation is `Blocked` with `EDITION_BLOCKED:<Reason>: <explanation>. Track identity may be verified, but the import is not eligible now, so no approval code is offered; it is re-evaluated every cycle`;
- no proposal or code is produced;
- `proposals.md` lists the download under **"Not importable now (no approval code)"**, with the tracks it would add and the blocker.

The registry evaluation includes the blocker text, so a change in album configuration is a re-evaluation (`reevaluated` counter), and the next cycle shows a proposal and code once the blocker is gone.

The cycle log records `edition="<reason> policy=<policy> anyReleaseOk=<value> monitoredRelease=<mbid>"` whenever the state changes.

## 5. Approval lifecycle: semantics, revocation and outcomes

| Stage | Where it is recorded | What can act on it |
|---|---|---|
| Code **shown** | `proposals.json` / `proposals.md` | Nothing. Typing it is required |
| Code **accepted** | `approval-status.json` `Accepted`; the code is appended to `approvals.json` (used) | Exactly **one** queued `CrescendarrImport` command carrying the code, and only if its approval still stands at admission (below) |
| Import **queued** | Stock command queue | That command only. After a restart, stock skips a queued plugin command (`UnknownCommand`, M16 evidence); nothing re-runs it |
| Import **refused before any change** | `approval-outcomes.json` `RefusedBeforeChange` | Nothing. The code stays used; the plan is offered a **new** code |
| An operation for the **same plan already exists** | `OperationExists` | Only that operation's journal and recovery. No new code |
| Import **created an operation that did not complete** | `OperationCreated` | Only the journal and recovery (recovery codes), never the approval. No new code |
| Import **completed** | `Completed`; registry `Imported` | Nothing |
| Outcome **unknown** | `Unknown` | Nothing. No new code; the owner must review |

### Revocation (review item 1)

A cycle reads the settings when it starts. Every authorization re-reads them **fresh**, using settings only (no storage probe), immediately before acting:

| When the owner changes settings | Path | Result | Lane |
|---|---|---|---|
| Clears the field while a cycle runs (before its approval step) | `WriteProposalsAndApprove` → `ApprovalOutcomes.CycleProblem` | `APPROVAL_DEFERRED`; nothing is decided; the next cycle sees the empty field | `three-addonly-revocation` (a) |
| Disables Add-only or Crescendarr while a cycle runs | Same | `APPROVAL_DEFERRED`; the captured code is recorded **Refused** (sticky). After re-enabling, the code left in the field stays inert until the field is cleared | (b), (c) |
| Clears or changes the field after acceptance, before the import starts | `Execute(CrescendarrImportCommand)` → `ApprovalOutcomes.AdmissionProblem` | `IMPORT_REFUSED … revoked before it started`; `RefusedBeforeChange`; nothing staged; a new code later | (d) |
| Disables Add-only or Crescendarr after acceptance, before the import starts | Same (and `RunImport`'s `RequireRoot`) | Same | (e), (f) |
| Disables Add-only or Crescendarr **during** a multi-track operation | `AddOnlyStepProblem` before every native add | Stops **before the next add**, never inside a step: `PartialApplied`, review. System > Status keeps showing the unresolved operation while disabled. Re-enable, then recover | `three-addonly-disable-midway` |

- **Supported method:** clear **"Approve Add-only (code)"**, or disable Add-only or Crescendarr, any time before the import starts.
- **Not supported:** cancelling an already **journaled** operation from the field. Once the operation is published, the approval is spent. The journal owns the operation, and clearing the field does not stop it, because an irreversible step must never be interrupted. Disabling Crescendarr stops it safely before its next add, and recovery resumes it after re-enabling.
- No JSON file, journal or ledger is ever edited by hand. `RESET-USED-CODES` remains only for a **lost** used-code list.

### Outcome classification and retention (review items 2 and 4)

**Classification.** The outcome is classified from **this command's own progress**, tracked in memory by the executor. There is never a storage probe, so an unavailable, latched, replaced or unreadable store can never be read as "no operation".
- `RefusedBeforeChange`: the command was refused or failed before the point after which it may write its operation folder. Cases:
  - reservation not acquired;
  - storage latch;
  - revoked at admission;
  - guard;
  - any refusal;
  - an exception before that point.

  It changed nothing except its own staging copies, which are released, or kept and reported, by `StagingOwnership`.
  - If an operation of the plan exists on a store that could not be read, the new code cannot cause a second import: that operation's journal refuses any further import of the plan (`operation already exists`, then `OperationExists`).
- `OperationExists`: refused because the **same plan's** operation already exists.
- `OperationCreated`: the command passed the operation point, including through an exception after it.
- `Unknown`: an end that cannot be classified.

**Retention.** `RefusedBeforeChange` records are **never pruned**. Each one is a plan's attempt count, and losing it would bring back an older, used code and leave the plan unapprovable. There is at most one per manually approved import. Every other outcome keeps only the latest 200 (`ApprovalOutcomes.Retain`).

**System > Status messages** (`ApprovalOutcomes.StatusMessage`, each claiming only what its outcome proves):
- **`RefusedBeforeChange`:** "…was refused before it changed anything (reason). That import changed nothing and the code is used up; … when the proposal is eligible it is shown with a new code."
- **`OperationCreated` and `OperationExists`:** the journal and recovery own the operation; see the operation warning; no new code.
- **`Unknown`:** "the result of its import could not be verified (reason). Do not assume nothing changed: check System > Status for an operation that needs an operator and run CrescendarrOperatorStatus." The code is used up and no new code is offered.

**New codes** (`ApprovalOutcomes.ProposalCode`):
- While no refusal is recorded, a plan's code is `Code(planId)`, so existing proposals are unchanged.
- After *n* `RefusedBeforeChange` outcomes it is `Code(planId + "\nattempt:" + n)`, skipping any used code.
- The new code must be **shown** and then **typed** after the field is cleared.
- A lost or unreadable outcome file reads as zero attempts, so the plan shows its original, used code, which is refused: fail closed. An unreadable file is kept aside, never overwritten.

## 6. Tests

| Level | Test | Scenarios (task numbering) |
|---|---|---|
| Native, real SQLite (`CrescendarrAnyEditionAddOnlyImportFixture`) | Production shape: 12 tracks, 11 FLAC + 11 LRC, track 8 missing via MP3, a 13-track alternate edition. Real `ImportApprovedTracks` with `AnyReleaseOk` true **and** false; real `AlbumEditedService` receives the importer's event | 1, 2: exactly one import; all 22 original hashes, TrackFile IDs and paths, links and lyric rows unchanged; monitored edition and `AnyReleaseOk` unchanged; no rescan or recycle |
| | Alternate-edition candidates, same recording and bonus track | 3, 5: refused by the gate with zero importer calls |
| | Characterizations | 4 (via the gate): stock **switches** the edition when given an alternate candidate. 8: stock **unlinks every file** when the owner turns `AnyReleaseOk` on |
| Native (`CrescendarrEditionPreflightSqliteFixture`, +6) | Locked policy still refuses; Add-only policy confirms with both values; refuses an alternate candidate, an edition changed after the proposal, an unmonitored album, and a track that gained a file | 3, 6, 9, 10 |
| Specs (`AddOnlyRulesSpecs.Outcomes`) | Classification; the used code never acts again (re-enable, restart, eligible album); a new code only when shown and typed; lost or unreadable records fail closed; only proven pre-change refusals earn a code | 15, 16, 17 |
| Daemon (`three-addonly-any-edition`) | `AnyReleaseOk` on, two editions. Ineligible → `EDITION_BLOCKED`, no code, re-evaluated → code. Accepted → refused before change → status says so → used code refused → new code → completed with edition, preference, originals and download unchanged | 1, 12, 15, 16, 17 |
| Daemon (`three-addonly-revocation`) | (a)–(f) of section 5: settings changed during a cycle, or after acceptance before the import starts; nothing changes; codes left in the field stay inert after re-enabling; revoked imports are recorded and the plan gets a new code; finally the current code imports normally | 15, 16, 17 |
| Daemon (`three-addonly-disable-midway`) | Crescendarr disabled during a two-track operation: stops before the second add, `PartialApplied`, review, still shown while disabled | 13 |
| Daemon (`three-addonly-refresh-race`) | A real `RefreshAlbum` inside the add window: detected from the command list, review before the add, nothing added, edition unchanged | 11 |
| Native (race characterizations) | A refresh's monitored-release change between validation and `SetMonitored` is **masked** by stock; a refresh that deleted the validated release makes `SetMonitored` throw before any file moves | 11 |
| Specs (outcome messages, retention, revocation, refresh overlap) | Unknown, OperationCreated and OperationExists never claim "nothing changed" or promise a code; refusals survive 500 later outcomes; admission and cycle decisions on stale settings; overlap matching | 15, 16, 17 |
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
