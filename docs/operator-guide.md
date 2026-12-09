# Crescendarr operator guide (EXPERIMENTAL, disposable hosts only)

> This guide covers the **experimental writer prototype** (disposable CI hosts only; write-enabled is NO-GO). For the published **audit-only beta** see [audit-beta/README-AUDIT-BETA.md](audit-beta/README-AUDIT-BETA.md).

**Production write-enabled is NO-GO.** The plugin is inert unless all of these are present:
- `CRESCENDARR_M17_OPT_IN=DISPOSABLE_SYNTHETIC_ONLY`;
- `CI=true` and `GITHUB_ACTIONS=true`;
- a marked `CRESCENDARR_M17_ROOT`.

Every write is confined to that root.

## Configure (stock Lidarr UI, no fork)

Settings > Connect > **+** > **Crescendarr (EXPERIMENTAL, disposable hosts only)**. This is an ordinary stock notification provider: Lidarr renders the form and stores it in its own database.

| Setting | Values | Default |
|---|---|---|
| Mode | Disabled, **Audit only**, Guarded auto | Audit only |
| Cycle interval (minutes) | 1–1440 | 5 |
| Max imports per cycle | 1–10 | 1 |
| Quality policy | Artist profile, strict upgrade only | (only option) |
| Retention | Keep everything | (only tested option) |

The **Test** button reports whether the host is inert, and why. More than one Crescendarr Connect entry is treated as a configuration error, and nothing runs.

## What runs automatically

- **Trigger:** stock Lidarr runs `RefreshMonitoredDownloads` every minute. When it finishes, the plugin's handler pushes one queued **`CrescendarrCycle`**, at most once per interval and never while one is already queued or running. A restart also pushes one. The handler itself never writes.
- **Each cycle is one stock `RequiresDiskAccess` command:**
  1. **Recovery first (Guarded auto).** Every journaled, unfinished operation is reconciled before any new work. Audit only performs no recovery and reports it as pending.
  2. **Observe every completed download** from stock download clients whose name starts with `Crescendarr Synthetic`, read only through Lidarr's own client code.
  3. **Plan** each download with the stock decision maker and Crescendarr's per-track planner.
  4. **Import only fresh `Ready` plans** (Guarded auto), and only for albums with no unfinished operation. Anything else is recorded for review with zero library change.
- **Download registry** (`crescendarr/downloads/*.json`): one record per download folder and content digest. It records the state, plan, `pluginHandled`, `lidarrImported=false`, `downloaderRemoved=false` and `sourceRetained`. A download already handled with the same bytes is never processed again.
  - The plugin **never** calls a client's `RemoveItem`, never deletes a source and never marks a stock queue item imported. Completed Download Handling stays off.

## Review and approval

- **System > Status** (stock health check):
  - an **error** lists every operation that needs an operator;
  - a **warning** lists Audit-only downloads whose Ready plan awaits approval.
- **Approve an Audit-only download:** queue `CrescendarrImport` with `downloadId` and `planId` from its registry file. A stale plan ID is refused.
- **Inspect:** `CrescendarrOperatorStatus` writes `crescendarr/status.json`. Each operation folder also holds `review.json`: hashes, row IDs, identities, lyric linkage, reasons, and what salvage did.
- **Act:**
  1. `CrescendarrPropose {operationId, action}` is a dry run. It returns a token bound to the operation, journal generation, action and a fresh host snapshot.
  2. `CrescendarrApprove {operationId, action, token}` re-checks and applies.
  3. The actions are:
     - `register-placed`: a file was placed but has no row;
     - `link-placed-row`: a row exists but the track was not linked;
     - `salvage-lyrics`: restore or register lyrics only;
     - `resolve`: release the album block once everything is verified. This is not import completion and not download settlement;
     - `reverify` (Add-only): complete a reviewed Add-only operation whose **only** review cause was an added file's byte comparison,
       when every addition is now proven: its exact bytes, or the same audio payload with only metadata rewritten by Lidarr's
       "Write Audio Tags". It records the journal and `reverified.json` only, and changes no file, row, lyric, edition or download.
       Steps and conditions: `docs/architecture/addonly-metadata-verification.md` section 7.
- **Never delete `crescendarr/ops/<id>`.** After a destructive rescan it can hold the only copy of your lyrics.

## Add-only approval codes (lifecycle and revocation)

- A code is shown only for an import that is **eligible now**. A download whose missing tracks are identity-verified but whose import would be refused (for example an edition blocker such as an unmonitored album, or files matched to another edition) is listed in `crescendarr-writer/proposals.md` under "Not importable now", with the blocker and **no code**. It is re-evaluated every cycle.
- Albums that allow **any** edition (Lidarr's default) do not need to be locked. Add-only always targets the album's **current** monitored release and never changes the edition or the album's preference.
- A typed code is accepted once and queues exactly one import. What happened to that import is recorded (`approval-outcomes.json`) and shown in System > Status when it did not complete.
- An accepted code never acts again: not after a restart, not after re-enabling, and not when the album becomes eligible. If its import was refused before any change, the proposal is shown with a **new** code. Clear the field, wait one cycle, then type the new code.
- **To revoke:** clear "Approve Add-only (code)", or disable Add-only or Crescendarr, at any time **before the import starts**. The settings are re-read immediately before a cycle approves anything and again before an approved import starts. A revoked import changes nothing, and the plan is later shown with a new code. A code left in the field while Crescendarr or Add-only was disabled stays inert after re-enabling until you clear the field.
- **Once an operation has started it cannot be cancelled from the field.** Disabling Crescendarr or Add-only stops it before its **next** track, never in the middle of one. System > Status keeps showing it; re-enable and run recovery.
- Never edit Crescendarr's JSON state, journals or ledgers by hand. Details: `docs/architecture/addonly-edition-eligibility.md`.

## Add-only with Lidarr's "Write Audio Tags"

- Lidarr rewrites the tags of every newly imported file when Settings > Metadata > "Write Audio Tags" is New Files, All Files
  or Sync. It can also embed the cover. You do **not** need to turn this off.
- An added **MP3 or FLAC** is verified by its audio payload: the audio bytes must be exactly the verified incoming ones, and
  only the metadata may differ. Existing library files, lyrics and downloads are still compared byte for byte.
- With tag writing on, a download in any other format is listed under "Not importable now" (`TAGS_UNVERIFIABLE`) with no code,
  because its import could not be proven afterwards.
- Your **existing** files are never retagged by an Add-only import. In Sync mode, though, a metadata refresh of the album may
  retag them. An operation running at that moment then stops for review, because protected files must stay byte-identical.
- An operation that beta.3 reviewed only because Lidarr had rewritten the added file's tags can be completed with `reverify`
  (see above).

## Known limits

- **Cutoff searches:** stock wanted/cutoff searches may still grab albums Crescendarr considers done. Stock has no per-track "satisfied" concept, and no plugin-only suppression was found.
- **Settlement:** with CDH off, the download stays in the client and the stock queue shows it as untracked. Removal is left to the operator.
- **Health-check link:** the "more info" link points at a non-existent stock wiki anchor. That URL is built by stock code from the check's reason.

## Writer prototype: journal store lost or unreadable (W1)

> Writer prototype only. **Write-enabled Crescendarr is NO-GO**; this section documents the recovery design under test.

The writer keeps a journal of every operation under `<root>/crescendarr/ops`, with an identity file (`store.json`) and a marker in Lidarr's AppData (`crescendarr-writer/journal-store.json`) that records the root, the store id and every operation ever started. Health shows an **error**, and **every** writer action (imports, recovery, automation) is refused, when the store is:

| Status | Meaning | Typical cause |
|---|---|---|
| **Lost** | The journal was in use but its folder is gone, or one recorded operation (folder or `journal.json`) is gone | A NAS volume not mounted, a deleted folder, a restored backup without the journal |
| **Unreadable** | The store cannot be trusted: an I/O or permission error; a corrupt, truncated, oversized or foreign marker, identity or operation record; an **empty replacement** folder; a **different** journal at the same path; a marker naming another root; operations present but the **AppData marker missing** (the operation index cannot be trusted); a journal from before W1 | A stale mount, wrong permissions, a remounted empty volume, a changed root folder, a lost or restored AppData, a second Lidarr instance on the same library |

**First, try to restore the original storage** (mount the volume, fix permissions, restore the folder). When the original journal is back, the store reads Present again and nothing else is needed.

**Only if the journal is really gone**, re-initialize it explicitly:
1. Stop all imports for the affected root. For **every** album that may have had an operation in progress, check the library by hand: audio files and their lyric (`.lrc`) files are present and correct, and Lidarr's track files point at them. The lost operation ids are listed in the health message and in the archive record (step 3).
2. If the journal folder contains anything you do not recognize (another journal's `store.json`, operation folders without an identity), **move it aside** yourself; re-initialization refuses rather than deletes.
3. Run `CrescendarrOperatorStatus` and copy `reinitializeConfirmation` from its log line or from `crescendarr/status.json`. It reads `REINITIALIZE JOURNAL <full root path> <state token>`. The token is derived from the exact state you inspected (status, reason, marker and identity bytes, operation folders). If anything changes before you approve, the confirmation no longer matches and nothing is done.
4. Run the command `CrescendarrReinitializeJournal` with:
   - `confirmation`: exactly that line;
   - `attestation`: what you verified and who you are (at least 20 characters). It is recorded as **your statement, not as proof**.

   The old marker, the lost operation ids and your attestation are archived as `crescendarr-writer/journal-store.reinitialized-<UTC>.json`. Nothing is deleted.
   - If the journal's identity survived, it is kept, and every operation that is still provable (folder, operation record and journal present) stays indexed.
   - When the AppData marker itself was missing, the archive states that operations lost before then **cannot be known**.
   - A journal from before W1 is migrated the same way, explicitly.

The command refuses: a healthy store; storage that still cannot be examined; a confirmation for an earlier state; a missing attestation; a journal belonging to another store; foreign entries or links in the journal folder. Lidarr runs writer commands one at a time, and a command stuck on frozen storage keeps the others (re-initialization included) from starting. Exclusion **across** Lidarr processes or containers is not provided by the journal; see `docs/architecture/writer-ownership.md`.
