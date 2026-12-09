# Release gate: guarded manual Add-only beta (DRAFT; no release candidate)

**Status:** preparation only. **Write-enabled Crescendarr is NO-GO.** Nothing is tagged, packaged for release or published. This document lists what a candidate must prove; the evidence sections are filled from the final milestone validation.

## 1. What the build is

- **Build:** `-p:CrescendarrAddOnlyBuild=true` (`ADDONLY_BUILD`) over the shared writer implementation (design: `docs/architecture/addonly-release-boundary.md`).
- **It can:** add **missing** tracks of one explicitly approved completed download.
- **It cannot** (compiled out, then proven by the scan, §3):
  - replace or upgrade a track;
  - recycle or delete existing audio or lyrics;
  - rewrite existing lyrics (no salvage);
  - import or recover automatically;
  - settle or remove downloads;
  - accept an "add-only" parameter (there is none).
- **Approval** happens only through the operator surface (`docs/architecture/addonly-operator-surface.md`): a code shown in System > Status, typed into Settings > Connect > Crescendarr. **Direct API submission** of `CrescendarrImport` with a fresh plan ID is also manual approval, by a holder of the Lidarr API key. It is re-validated exactly like the UI path (fresh plan, settings pre-flight, stock History, the track still missing), and it can only add.

## 2. Supported deployment (first Add-only beta)

**Release guard (implemented, Add-only flavor only).** The full experimental writer keeps its disposable-only guard: it refuses to build without `CrescendarrDisposableHostBuild=true` and to run outside a marked CI runner. The Add-only flavor builds without that flag and runs only when **all** of the following hold, checked by every entry point (plan, import, recovery, propose, approve, re-initialization, cycle, health, the startup line):
- the Crescendarr Connect entry is valid and **Mode** is not **Disabled** (Disabled is the default);
- **Enable guarded Add-only** is ticked (an explicit opt-in);
- the host is Linux running Lidarr **3.1.6.5079**;
- AppData is on persistent **local** storage;
- **Library root** is exactly one of Lidarr's root folders, reached without links;
- the **Crescendarr data root** contains that library root folder as a strict subfolder (journal and staging live in `<data root>/crescendarr`, never inside a Lidarr root folder: the journal refuses overlapping roots);
- AppData is on a supported persistent local filesystem: an **allowlist** of ext2/3/4, xfs, btrfs, zfs and f2fs; network, FUSE, overlay and tmpfs are refused;
- at least one **approved download client** is selected, and only completed folders inside the **Allowed download folders** are considered.

Unconfigured, the build logs `READY configured=false reason=…` and does nothing. Even when disabled, the health check reads the journal root recorded in AppData and keeps the **unresolved-operation rollback warning** visible.

**Separate trees:** the library root and the completed-download folders are separate trees, as in SABnzbd deployments; the lifecycle lane asserts it.

**Test-only paths:**
- writer fault points exist only on a marked disposable host;
- the UI lane's login-free access (`Lidarr__Auth__Method=External`) is set only for that lane's disposable host (`CRESCENDARR_UI_LANE=1`).

- **Lidarr:** 3.1.6.5079 stable only (official binary or LinuxServer.io `3.1.6.5079-ls49`), Linux, .NET 8.
- **One Lidarr host manages the library.** Several Lidarr instances or hosts on the same library are unsupported; a second instance is refused by the instance-bound journal identity, which is not claimed as general cross-host locking.
- **Lidarr AppData on persistent local storage** (refused on network or unknown filesystems). The library may be local or on kernel CIFS/SMB.
- **Required stock settings,** enforced and named by the pre-flight:
  - Completed Download Handling **Off** (a global stock setting: every download then needs a manual import or a Crescendarr approval);
  - `RescanAfterRefresh` **Never**;
  - Watch Root Folders **Off**;
  - Unmonitor deleted tracks **Off**;
  - Recycle Bin **set**.
- **NAS behaviour (#72):**
  - a frozen share is detected before each step: the operation records StorageUnavailable and the album stays blocked;
  - a freeze inside stock's own file I/O can hold the import, and Lidarr's disk-access commands, until the NAS returns;
  - no second writer runs meanwhile;
  - recovery is conservative.

## 3. Mechanical gates (every candidate)

| Gate | Requirement | Draft evidence (local, `e04fc30`+) |
|---|---|---|
| Reproducible DLL | Two clean builds, byte-identical | CI job `addonly-scan` |
| `audit-scan --profile=addonly` | `ADDONLY_SCAN_OK`: exactly two native `Import` sites (the addition step and `register-placed`), both with a constant `replaceExisting=false`; `RunImport` and `RecoverOne` called once each (never from the cycle); no `RunSalvage`; no `AddOnly` parameter; no `GuardedAuto`; no recycle, delete or settle members; the import command constructed only by the approval path | Local: `ADDONLY_SCAN_OK` |
| Positive control | The full writer DLL is **rejected** by the profile | Local: rejected, 6 violations |
| Not an audit build | `audit-scan` (audit profile) rejects the flavor | Local: rejected |
| Disk specs | W1 journal, storage gate, writer reservation, Add-only rules | Local: 67/67 (Windows); 65/65 W1, gate and reservation specs on Linux non-root |

**Known limits of the scan:**
- `replaceExisting=false` is necessary but not sufficient (the full writer's upgrade call also passes `false`). Replacement is impossible because no upgrade path exists, and because "the track is still missing" is re-validated immediately before every native add and every operator registration.
- **Multi-recording files** are refused by rule (`AddOnlyRules.CandidateProblem`) and tested with **synthetic decisions**. No practical stock fixture makes Lidarr map one file to several tracks, so no daemon lane exercises it.

## 4. Behavioural gates (disposable real Lidarr, `addonly-build.yml`, with the flavor DLL)

The baseline row (`three-addonly`) shows the format for each lane's evidence.

| Lane | Proves |
|---|---|
| `three-addonly` | Stock defaults are refused by setting name, with nothing staged. Only the missing track is added. Existing audio, rows and lyrics are untouched; nothing is recycled; the download is intact. A stock rescan afterwards changes nothing. A stale approval is refused |
| `three-addonly-history-ambiguous` | A download stock already imported is refused (History, or the planner's NeedsReview). An ambiguous candidate set never imports |
| `three-addonly-config-change` | A settings change after approval stops the operation **before** the native add (`NothingAdded`, review) |
| `three-addonly-rescan-queued` | A stock rescan pushed during the add stays queued (no race) and changes nothing afterwards |
| `three-addonly-partial` | Two additions, settings changed after the first: an honest `PartialApplied`, never Completed |
| `three-addonly-recovery` | Killed between two additions: recovery after a restart completes them under the **persisted** Add-only mode |
| `three-addonly-never-upgrade` | A plan with an upgrade and an add: no upgrade step ever runs, before or after a restart |
| `three-addonly-foreign-journal` | An interrupted **full-writer** operation is not recovered, registered or linked by the Add-only build |
| `three-addonly-tamper` | A linked row whose file has the wrong bytes is **not** reported Completed (an addition counts only when proven by path and bytes, or by an unchanged audio payload, after final verification). It is reported `addedUnverified` / `state=AddedIntegrityUnproven`, never `NothingAdded` |
| `three-addonly-tagging` | M32, the production finding on the real daemon: "Write Audio Tags" = New Files with an embedded cover, `AnyReleaseOk` on, and a physical lyric already present for the missing track. Stock rewrites the added file's tags, and the operation **completes**. The whole-file hash differs and the payloads are identical (an independent ID3-stripping check); `addition-evidence.json` and the boundary record prove it. Exactly one library file changed; originals, lyrics, the edition and the download are unchanged |
| `three-addonly-tagging-crash` | M32: SIGKILL inside the stock import after stock's tag write and before the row insert. Recovery never re-imports: it asks for `register-placed` for the tagged file (a verified metadata-only change), and the approved registration completes the operation |
| `beta3-review` (LSIO job `addonly-beta3-review`) | M32: the **published** beta.3 reproduces the production review (generation 3, addition in flight, `NothingAdded`, `OperationCreated`; payloads identical). After the upgrade, the candidate's operator `reverify` (propose, then approve with the token; a forged token is rejected) completes the journal at generation 4 and writes `reverified.json`. **Zero** change to library files, rows, links, the edition, lyrics and the download. System > Status is clear, and the next cycle records the download Imported |
| `three-addonly-approval` | The proposal lists what is added, untouched and excluded. A code approves exactly the shown plan, once; stale codes do nothing; `GuardedAuto` is rejected; injected salvage and upgrade commands replace nothing |
| `three-addonly-stale-approval` | A Ready proposal turns Blocked for one cycle and returns, with unchanged download bytes. The registry keeps one source digest (the complete download inventory) and never reports a changed source. The code typed for the vanished proposal is refused explicitly (log and System > Status) and is **not** accepted later when the same proposal returns. After the field is cleared for one cycle, the shown code approves and imports exactly that plan, and the next cycle records it as Imported (not an identity conflict). The source digest equals an independent recomputation over every audio file, including an unparsable one added later; a refusal stays visible when a registry-review warning takes priority. After a restart with the used-code list lost, the consumed code is refused and System > Status names the explicit `RESET-USED-CODES` action. The approval ledger lives in AppData and the data root: only a state with neither, and no approval files, is a first installation. A code already in the field before Crescendarr first saw it empty (left over from beta 1) is refused until the field is cleared |
| `three-addonly-any-edition` | The album allows **any** edition (`AnyReleaseOk` on, Lidarr's default) and has two editions. An ineligible proposal (album unmonitored) is `Blocked` with `EDITION_BLOCKED`, has **no** code and is listed under "Not importable now"; it is re-evaluated when the album changes. An accepted code whose import is refused before any change is recorded (`approval-outcomes.json`, System > Status), never acts again, and the plan is offered a **new** code. The new code adds exactly the missing track: the monitored edition, every release row and `AnyReleaseOk` are unchanged, and so are originals, rows, links, lyrics and the download. See `docs/architecture/addonly-edition-eligibility.md` |
| `three-addonly-edition-change` | `AnyReleaseOk` on. The monitored edition switches after the proposal: the shown code approves nothing. The owner changes `AnyReleaseOk` while the approved operation is paused before its native add: review, nothing added, the owner's change kept (`OperationCreated`, no new code) |
| `three-addonly-revocation` | Stale settings never authorize a mutation. The field is cleared, or Add-only or Crescendarr is disabled, while a cycle is paused before its approval step: `APPROVAL_DEFERRED`, and a code captured before a disable stays inert after re-enabling. The same changes after acceptance, before the import starts: refused at command admission (`RefusedBeforeChange`), with nothing staged; the plan gets a new code. Finally the current code imports normally |
| `three-addonly-disable-midway` | Crescendarr is disabled during a two-track operation: it stops before the second add (`PartialApplied`, review), and System > Status still shows the unresolved operation while disabled |
| `three-addonly-refresh-race` | A real stock `RefreshAlbum` inside the add window is detected from Lidarr's command list. Review before the add; nothing added; the edition is unchanged. Final monitored-release equality is not relied on, because stock `SetMonitored` masks an intervening change (native characterization) |
| `three-addonly-stranded-staging` | Staging copies stranded before any operation exists. A failure after the copies releases exactly the claimed, verified copies, and the retry is possible. After a crash at the same point, a tampered staging folder (an unclaimed file) is refused and left untouched. Once it holds only the claimed copies, the retry releases them and the import completes. Cleanup is journal-aware and idempotent, with no blind deletion |
| `three-addonly-ui` | Approval **and recovery** through the actual Lidarr web UI (headless Chromium): System > Status shows the code; it is typed into Settings > Connect > Crescendarr; after an interrupted add, the recovery code is typed the same way and recovery completes |

**Also required** (shared writer foundations, #92, #93, #97):
- the W1 journal lanes;
- the #72 matrix;
- different-album exclusion;
- LinuxServer.io stop and restart;
- the `cifs-server-loss` repetitions.

## 5. Upgrade and rollback from audit beta 2

**Same plugin identity.** The Add-only beta must use the same assembly and repository (`GQuX/lidarr-plugin-crescendarr`), so Lidarr offers it as an update to audit beta 2. The release must follow `docs/release/publication-procedure.md`:
- the tag is created at the validated commit;
- the release is created from that tag with `target_commitish=main`;
- installer discovery is verified against the real API.

**Settings.** The audit build's Connect entry (`CrescendarrAuditConnect`) and the writer's (`CrescendarrConnect`) are different providers. The upgrade must keep the audit entry harmless, either inert or removed by the operator per the guide. The writer entry starts with **mode Audit-only/proposals**, an empty approval code, and no writer action until the operator approves.

**Rollback to audit beta 2** is allowed only with **no unresolved writer operation**:
- the operator runs recovery, or resolves the operation, first;
- the audit build ignores `crescendarr-writer/` and `<root>/crescendarr/`;
- upgrading again finds the journal intact (same instance identity).

**Implemented lane** `addonly-lifecycle` (LinuxServer.io 3.1.6.5079-ls49):
1. The **published** audit beta 2 asset is pinned by SHA-256, configured and run.
2. Upgrade to the candidate: it loads **inert**, creates no writer state, and leaves the audit state and the library unchanged.
3. Explicit configuration, then approval by code; the import is killed mid-add. While it is unresolved, the health message carries **"DO NOT roll back to the audit-only build or uninstall while an operation is unresolved"**. The recovery code completes it.
4. Rollback to audit beta 2, after resolution: it runs, and every writer state file is byte-identical.
5. Re-upgrade: the journal reopens Present.
6. Stock `UninstallPlugin`: no Crescendarr code runs; the library is unchanged; state files remain.

The upgrade step places the candidate DLL in the stock installer's folder. Installer discovery of an Add-only release is verified only after publication, with the real-API post-publication check, as for beta 2.

**Rollback while an operation is unresolved is unsupported.** The health message, the release notes and the operator guide must say so prominently.

## 6. Packaging requirements

- **Asset:** `Crescendarr-v<version>.net8.0.zip` with `<version>` = `X.Y.Z-addonly-beta.N` (implemented: `tools/package_addonly.py`), containing exactly `Lidarr.Plugin.Crescendarr.dll`, with its `.sha256` file.
- **Packager:** must verify, before zipping, that the DLL:
  - passes `--profile=addonly`;
  - carries the `ADDONLY_BUILD` startup marker;
  - is **not** the full writer, and **not** the audit build.

  It must be deterministic (two runs, byte-identical), and the artifact must come from CI at the validated commit, never a local build.

  **Implemented:**
  - the packager requires the scan report of the same DLL (`ADDONLY_SCANNED sha256=…`, plus `ADDONLY_SCAN_OK` with no violations);
  - it refuses the audit build and the full writer by marker;
  - `addonly-scan` packages twice (byte-identical) and requires the packager to refuse the full writer.
- **Release notes** must state:
  - Add-only only;
  - the CDH-off cost;
  - the required settings;
  - one host;
  - the NAS behaviour;
  - the recovery procedure;
  - rollback preconditions;
  - minimum Lidarr 3.1.6.5079.

## 7. Blockers before any Add-only release candidate

1. **Release guard:** implemented for the Add-only flavor (§2). It needs **review**. The full writer remains disposable-only.
2. Review and merge of #92 → #93 → #97 → #98, with the final milestone validation green.
3. A green `addonly-build.yml` (scan, packaging, lanes, lifecycle) at the candidate commit.
4. #72 remains open until the matrix is green on the final head. The residual risk (a freeze inside stock I/O holds the import) must be stated in the release notes.
5. Owner approval of the candidate (commit, run, artifact, checksums), then publication per the procedure.

## 8. Known limitation of the published v0.26.0-addonly-beta.1

- **Symptom:** after installation, beta 1 is **not listed** in System > Plugins (the post-publication check recorded `UPDATE_INSTALLED_LISTING []`). Its plugin identity was the experimental one, with name "Crescendarr (EXPERIMENTAL disposable-host vertical slice)", owner "Crescendarr project" and an empty GitHub URL, and its assembly version was not stamped.
- **What still works:** installing, updating to beta 1 from audit beta 2, uninstalling by repository URL, and every guard. They are verified by the lifecycle lane and the post-publication check.
- **Consequence:** Lidarr cannot offer a later release as an update to beta 1 from System > Plugins. Users reinstall from the repository URL (System > Plugins > Install, `https://github.com/GQuX/lidarr-plugin-crescendarr`) once a fixed build is published. **Reinstall only with no unresolved operation**: System > Status must show no Crescendarr operation that needs an operator, and no journal-store error. Run recovery or resolve the operation first; replacing the build while an operation is unresolved is unsupported, as for rollback.
- **Fix (next patch, not published):** the Add-only build declares the audit build's identity exactly (`lidarr-plugin-crescendarr`, `GQuX`, `https://github.com/GQuX/lidarr-plugin-crescendarr`) and stamps `0.26.0-addonly-beta.2`. The lifecycle lane asserts the System > Plugins entry and its version. Beta 1's tag and assets are unchanged.

## 9. Selective per-track additions (0.27.0-addonly-beta.1)

- **Identity (per file).** Rules: `Crescendarr.Core.Identity.AddOnlyIdentity`. Stock's track-match specification must accept, plus embedded title, number and disc, length, uniqueness with and without IDs, and exact sibling relationships. Excluded files contest every track they plausibly are.
- **Executability.** One rule for planning, staging and recovery: `HostAdapter.ExecutableDecisions`.
  - **Completeness-preserving:** stock positively approves exactly the qualified set, decided with the existing files on the monitored release.
  - **Typed partial-set exception:** only `NoMissingOrUnmatchedTracksSpecification`, only for missing catalog tracks (no unmatched file, count equal to the still-missing tracks). Every other stock album and track specification must accept; `CloseAlbumMatchSpecification` is never overridden.
- **Existing-file integrity.** A precondition, re-checked before every native add together with the monitored release.
- **Gates:**
  - `addonly-build.yml`: the scan with exactly two `replaceExisting=false` import sites; the daemon lanes, including selective proposals in the approval, UI and lifecycle lanes.
  - `identity-eval.yml`:
    - the identity lane;
    - selective lanes: add, partial, partial-fingerprint-gap (production Allow Fingerprinting = All Files: a partial set without acoustic evidence is not executable; control with fingerprinting off), partial-interrupt, cross-edition, interrupt, integrity, race, config, stale-download;
    - the native execution and typed partial-set probe.

### Disposable lanes and stock fingerprinting

The pinned runtime bundles `fpcalc`. With fingerprinting allowed, stock calls the AcoustID web service, which has no entry for synthetic audio, so stock never has acoustic evidence in a disposable lane. The harness therefore pins Allow Fingerprinting to `never` for every lane except `partial-fingerprint-gap`. That lane runs the production value (`allFiles`) and proves that a set for which stock asks for acoustic evidence and gets none is **not** executable. Before this pin, the lanes ran stock's default (`newFiles`), and the lookups returned nothing for synthetic audio, so the lanes test exactly what they tested before.
