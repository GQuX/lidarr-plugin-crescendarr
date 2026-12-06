# Guarded manual Add-only: the smallest usable operator surface (plan)

**Status:** plan only; nothing is built. **Write-enabled stays NO-GO.**

**Constraint:** no separate dashboard, service or API calls for normal users. Use only what stock Lidarr already renders: **System > Status health messages**, **Settings > Connect > Crescendarr** (provider settings with Test and Save), and the plugin's report files in AppData, as the audit beta does.

## What the operator must be able to see, and where

| Question | Surface |
|---|---|
| Which missing tracks would be added | A **health warning per proposed download**: `Crescendarr: "<album>" can ADD 2 missing tracks (3, 4); approve with code 7F3K in Settings > Connect`. The full list (track numbers, titles, incoming format) goes in `AppData/crescendarr-writer/proposals.md` |
| Which existing tracks stay untouched | `proposals.md`: per album, every owned track listed as "kept as is (file, quality, lyric)" |
| Which upgrades are intentionally excluded | `proposals.md`: "upgrade available for track 1 (MP3-192 → MP3-256): **excluded by Add-only**" |
| Why an operation is blocked | A health **error**, with the exact reason already produced in the logs: journal store Lost or Unreadable, stock setting X must be Y, an earlier operation unresolved, storage did not answer |
| Whether recovery is required | A health **error**: `Crescendarr: an interrupted add needs recovery; run "Crescendarr Recover" (System > Tasks)`, or `… needs your decision; see proposals.md` with the proposal code |

## Approval without API calls

- **Proposals:** the planner already produces a deterministic `planId` bound to the observed bytes and rows. The surface shows a **short approval code** derived from it (for example 4 characters from a hash of `planId` plus the operation-free journal generation).
- **Approval:** in **Settings > Connect > Crescendarr**, the operator types the code into an "Approve Add-only" field and presses **Save**. The provider queues one `CrescendarrImport` for exactly that plan, fresh re-validation included, and clears the field. A stale code (plan changed) is refused with a health message.
- **Recovery:** two stock-visible commands, **Crescendarr Recover** and **Crescendarr Status**. They are registered as manual tasks, so they appear in System > Tasks with a Run button.
- **Exception:** the operator re-initialization (W1) stays a deliberate command with a typed confirmation, because it should not be one click.

## Not in this milestone

- Any automatic approval or scheduled import.
- Any UI beyond health messages, the Connect settings form, task buttons and report files.
- Multi-download approvals (one approval code at a time).

## Open questions for review

1. Whether a Connect provider's Save may queue a command. Stock does this for some providers' tests; this needs confirming against Lidarr 3.1.6.5079 source before implementation.
2. Whether manual tasks in System > Tasks are available to plugins without a scheduled interval.
