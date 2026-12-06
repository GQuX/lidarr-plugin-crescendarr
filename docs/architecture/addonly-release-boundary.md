# Guarded manual Add-only: the release boundary (design; no release candidate)

**Status:** design only. **Write-enabled Crescendarr stays NO-GO.** No Add-only release candidate exists or is being prepared. The experimental full writer stays as it is for disposable research.

## 1. Why a caller parameter is not a release boundary

The prototype's `CrescendarrImport { AddOnly: true }` is enforced in code, persisted with the operation and kept through recovery. It is still a parameter:
- a command sent without it (by the API, a script or a future UI bug) would run the full writer;
- the full writer's code paths (upgrade, replace, recycle-capable stock calls, automation, settlement) are still **present** in the DLL.

The audit-only beta set the bar: a mechanical IL/metadata scan proves the released DLL **cannot** do what it must not do, and a positive control proves the scan rejects the full build. The Add-only build needs the same property for its narrower capability.

## 2. Proposal: a compile-time flavor over the shared implementation

`-p:CrescendarrAddOnlyBuild=true` builds the existing plugin project with `ADDONLY_BUILD` defined. It shares the planner, journal, recovery, W1 store, reservation and #72 gate, and **compiles out** everything else:

| Compiled out (absent from the DLL) | How |
|---|---|
| The upgrade path: `RecoveryAction.InvokeNativeUpgrade` handling, `TrackBinding` construction in `RunImport`, `RestoreLyric` and lyric relink for **replaced** tracks | `#if !ADDONLY_BUILD` around the upgrade branches. The Add-only selection becomes the **only** selection: the `AddOnly` parameter does not exist |
| Automatic imports: `CrescendarrCycleCommand`, `CrescendarrScheduler`, the automation settlement record | Excluded files (`Automation.cs`) in the csproj under the flavor |
| Operator actions that touch existing audio or lyrics: `link-placed-row` for upgrades, `salvage-lyrics` (it rewrites existing lyric files) | `#if` in `Operator.cs`; `register-placed` (needed to recover an interrupted add) and `resolve` remain |
| Download settlement or removal | Not present in any build; asserted by the scan |

At startup the flavor reports `CRESCENDARR WRITER_BUILD_READY flavor="guarded manual Add-only" replace=impossible recycle=impossible automatic=impossible`, mirroring the audit build's `AUDIT_BUILD_READY`.

The compile-time flavor is the simplest enforcement:
- no second implementation and no runtime switch to tamper with;
- the scanner checks the artifact that ships, not a configuration.

## 3. Mechanical scanner requirements (`tools/audit-scan`, new profile `addonly`)

The scanner gains a profile with an explicit allow-list. The release DLL must pass it, and the full writer DLL must be **rejected** (positive control).

1. **Forbidden types:**
   - `CrescendarrCycleCommand`, `CrescendarrScheduler`;
   - the Add-only flag `CrescendarrImportCommand::AddOnly` (its absence proves there is no parameter path);
   - any fingerprint or process type (as in the audit build).
2. **Forbidden host members:**
   - `IRecycleBinProvider` / `RecycleBinProvider` (all members);
   - `IMediaFileService::Delete`, `IMediaFileTableCleanupService`, `IUpgradeMediaFiles`, `IDeleteMediaFiles`;
   - `IDownloadClient::RemoveItem`, `IDownloadClient::MarkItemAsImported`, `ICompletedDownloadService`.
3. **Exactly one native import call site,** `IImportApprovedTracks::Import`, in the Add-only addition step. Its second argument (`replaceExisting`) must be a **constant `false`** in IL: an `ldc.i4.0` immediately before the call's argument sequence.
4. **File mutators** may run only in the journal, staging and AppData barrier sites already allow-listed for the writer. No `File.Delete`, `File.Move` or `File.Replace` may target the library outside stock's import call.
5. **Command surface:** exactly `CrescendarrPlan`, `CrescendarrImport`, `CrescendarrRecover`, `CrescendarrOperatorStatus`, `CrescendarrPropose`, `CrescendarrApprove` and `CrescendarrReinitializeJournal` (allow-list).
6. **Output:** `ADDONLY_SCAN_OK`, `WRITER_BUILD_REJECTED_BY_ADDONLY_PROFILE <n>` (positive control), and `PROCESS_SITE none`.

## 4. Negative command-injection tests (disposable daemon, Add-only build)

| Injected | Expected |
|---|---|
| `CrescendarrImport` with `addOnly: false` or an unknown `replaceExisting: true` field | The unknown field is ignored (it does not exist). Only missing tracks are added; the upgrade is skipped and reported |
| `CrescendarrImport` for a plan whose only actionable decisions are upgrades | Refused ("the approved plan adds no missing track"); zero change |
| `CrescendarrCycle`, or the scheduler's command name | Unknown command (stock rejects it); zero change |
| `CrescendarrApprove` with `salvage-lyrics` or `link-placed-row` | Refused as an unknown action; zero change |
| A hand-edited journal or `operation.json` containing an upgrade binding or `"mode": "full"` | The record is invalid or the step goes to review; no upgrade step exists in the build |
| The full writer DLL in the Add-only package path | The packager refuses it (as the audit packager refuses the writer) |

## 5. Preconditions before any Add-only release candidate

- W1 (#92), the #72 gate (#93) and ownership (#97) reviewed and merged.
- The #72 matrix complete, including LinuxServer.io stop/restart and global exclusion.
- The Add-only lanes (#98) green on two consecutive runs.
- An operator surface (`addonly-operator-surface.md`).
- The `addonly` scanner profile with positive control.
- A new release-gate document analogous to the audit beta's.

## 6. Implementation status (draft, disposable builds only)

- **Flavor:** `-p:CrescendarrAddOnlyBuild=true` (`ADDONLY_BUILD`) compiles out the following; the startup line reads `WRITER_BUILD_READY flavor="guarded manual Add-only"`.
  - the `AddOnly` parameter;
  - `GuardedAuto`;
  - the upgrade step;
  - the cycle's automatic recovery and import;
  - `salvage-lyrics`, including the automatic salvage on review.
- **Deviation from §2:** the cycle **stays** in the flavor, read-only. It observes, writes the proposals and queues an import only for a typed approval code. `link-placed-row` stays as well: it acts on the newly placed file of an interrupted add.
- **Scanner `--profile=addonly`:**
  - exactly two native `Import` sites, the Add-only addition step and `register-placed`, both proven to pass `replaceExisting` as a constant `false`;
  - one `RunImport` site and one `RecoverOne` site, so neither is reachable from the cycle;
  - no `RunSalvage` site;
  - no `AddOnly` parameter and no `GuardedAuto`;
  - no recycle, delete or settle members;
  - `CrescendarrImportCommand` constructed only by the approval path.
- **Local results:** the flavor passes (`ADDONLY_SCAN_OK`); the full writer is rejected with 6 violations; the audit profile rejects the flavor (it is a writer).
- **Finding:** the full writer's **upgrade** call also passes `replaceExisting=false`, so the constant is necessary but **not sufficient**. In the flavor, replacement is impossible because no upgrade path exists and because "the track is still missing" is re-validated immediately before every native add.
- **CI:** `.github/workflows/addonly-build.yml` builds the flavor twice (byte-identical), scans it with the positive control, and runs every Add-only daemon lane plus `three-addonly-approval` (the operator surface and the injection tests) **with the flavor DLL**.
