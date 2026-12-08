# Add-only identity and cross-edition policy

**Status:** design direction approved by the owner (2026-12-07), with the corrections in §0. Only the swapped-ID safety rule is implemented: it is a tightening, shipped in #106 / beta 3. Everything else remains a design. Write eligibility is **not** expanded until production facts from a diagnostics-enabled build have calibrated it.

> **Terminology correction (2026-12-07).** Earlier text below calls `NewDownload = false` "Manual Import mode". That is wrong. In the pinned Lidarr source, stock's **Manual Import identifies with `NewDownload = true`** (`ManualImportService`: `IncludeExisting = !replaceExisting`, and `UpdateItems` forces the chosen release with `SingleRelease = true`). Stock's Manual Import **executes** by building explicit decisions for the operator-selected tracks, re-running no import specification.
>
> `NewDownload = false` is principally **existing-file identification**. Read "Manual Import mode" below as "existing-file identification". The writer's selective design uses `NewDownload = true` with the release forced and `IncludeExisting = true`, which is the same identification mode as stock's Manual Import. See `addonly-identity-calibration.md` §3 and §5.

## 0. Owner decisions and required corrections (2026-12-07)

| # | Decision | Status |
|---|---|---|
| 1 | Swapped-ID safety fix | **Approved, implemented (#106).** `IdentityCorroboration`: the embedded title and track number must agree with the matched track, a present disc tag must not contradict it, and the length must not differ flagrantly. Enforced in the plan and re-checked before every native add, in recovery and for operator actions. |
| 2 | Corroborated identity | Approved for **read-only evaluation first** (`tools/identity-eval`). |
| 3 | Manual Import identification | Approved **conditionally**; see C1. |
| 4 | Cross-edition additions | Approved in principle. The monitored release is **never** changed. |
| 5 | Individual exclusions and contested-track protection | Approved in principle. |
| 6 | Calibration | The 0.10 uniqueness margin is retained as provisional. Absolute numbering without disc tags on multi-disc releases stays excluded. |

**Required corrections:**

- **C1. Identification is not execution.**
  - `NewDownload = false` (Manual Import mode) makes stock treat files as *existing* files, and stock can import such a file **in place** (observed in M18). Manual Import mode may therefore only *identify*.
  - Any execution design must prove all of the following on the real daemon before it is enabled:
    - the final physical destination;
    - the database path;
    - an unchanged monitored release;
    - the preserved source (the completed download);
    - unchanged existing audio and lyrics.
  - Today's executor accepts only a stock **new-download** decision on an operation-owned staged copy (`SafeDecision` rejects `ExistingFile`), and that stays.
- **C2. Uniqueness without embedded IDs.** The facts now report `uniquenessWithoutIds` (stock's distance with the embedded recording ID removed) next to stock's normal distance. Both must single out the target by the margin.
- **C3. Embedded vs file-name-derived values.** The facts now report `embedded` (stock's tag reader) separately from stock's parsed values, which fill missing tags from the file name. Corroboration uses embedded values only. The fixture `filename only` (title only in the file name) is never eligible.
- **C4. Sibling IDs only by exact catalog relationship.** A sibling-edition release ID or release-track ID is not a conflict only when:
  - the release belongs to **this album**;
  - the release-track ID is a track **of that release**;
  - that track's recording is the **target's** recording.

  Any other sibling ID remains a conflict. The fixture `deluxe wrong track ids` excludes 6 and 7.
- **C5. No generic stock-rejection bypass.**
  - Every selected write keeps **positive stock acceptance** of the decision actually executed.
  - No rule may accept a rejection by classifying its text.
  - The album- / track- / quality-scope classification in the facts is diagnostic only.
- **C6. Residual risk stays explicit.** Corroborated metadata is **not** acoustic verification. A remaster, re-recording or otherwise indistinguishable recording with the same title, position and length passes. See §6.
- **C7. Approval report.** The report shows, per source file, its embedded title, target track, identity tier and outcome or exclusion reason. Implemented in #106: `proposals.md` table and `proposals.json` `Files`.

**Next step after beta 3 is deployed:**
1. Run the on-demand `CrescendarrPlan` command once. Facts reports are written only by that command, never by the scheduled cycle, because the forced re-identification is expensive.
2. Collect the facts reports for the 41 production downloads.
3. Run `tools/identity-eval` on them.
4. Calibrate before any eligibility change is proposed for implementation.

**Beta 3 review correction:** the duration corroboration reads the file's freshly decoded length (`AudioTag.Duration`) on every path. Earlier it used stock's cached parse, which is absent for operator actions. Regression: the daemon lane `three-addonly-identity-duration`.

**Evidence:** PR #104 adds three things:
- identity facts reports;
- `tools/identity-eval`, which runs this policy as a *shadow* verdict;
- production-like fixtures, exercised by the planning-only lane `identity-eval.yml` (run 47745523466: every expectation met).

## 1. What production showed, and why

| Production class | Size | Cause, confirmed in code and on the real daemon |
|---|---|---|
| `UNVERIFIED_IDENTITY` | 12 downloads, 281 files (Toxicity: 15 FLAC, all stock-approved) | **Strict rule.** The four embedded IDs must equal stock's matched track: recording, release track, release and artist. A missing ID fails (`Same(null, x)` is false). Ordinary rips carry none or only some. |
| `EDITION_MISMATCH` | 27 downloads, 337 files | **Release mismatch.** Stock picked another edition of the same album. Stock itself also rejects it with "Album release not requested" (the album's `AnyReleaseOk` is off). Importing stock's decision would **switch the monitored release** (`ImportApprovedTracks` calls `SetMonitored(newRelease)`). |
| Edition not identified | 2 downloads | **Unknown release.** Stock found no single release. These must stay blocked. |
| Track matched, no file | 183 candidates | **Potential additions.** They are exactly what this policy has to qualify. |

**Synthetic reproduction.** The fixtures reproduce each class. The facts show:
- **untagged:** all four checks are `absent`;
- **deluxe:** an edition mismatch with "Album release not requested";
- **merged ID:** the recording tag is `old-id`;
- **incomplete or duplicate download:** album-wide "Has missing tracks" / "Has unmatched tracks".

### Finding: today's "verified" rule is circular

Stock chooses the matched track partly *from the embedded IDs*. A recording-ID match carries weight 10, the strongest component. The strict rule then compares the same IDs with that track.

In the **wrong ids** fixture, files 06 and 07 carry each other's recording and release-track IDs, with correct titles and track numbers:
- stock maps each to the other's track;
- all four IDs "match";
- the plan is **Ready**: `FINDING_CIRCULAR_VERIFIED`.

**Effect on beta 2 (published):** a self-consistently mistagged file is offered for approval and added under the wrong track.
- Add-only never replaces, recycles or deletes, so no existing data is lost.
- The library would gain a wrong recording in a missing slot.
- The proposal message lists catalog titles, not file titles, so the operator would not see the mismatch.

**Recommendation:** fix this first, in the next build, as a tightening (§3, rule I3). Until then, the operator should compare an approval's tracks with the files.

## 2. Stock facts the policy relies on (Lidarr 3.1.6.5079 source, verified on the daemon)

- **What stock approval means.** It is a fuzzy distance:
  - **Per-track components:** title string distance, length (10 s free, then a 30 s ramp), position, and recording ID when tagged.
  - **Assignment:** files are mapped one-to-one per release (Munkres).
  - **Thresholds:** track distance ≤ 0.4; album ≤ 0.2 for new downloads.
  - **Merged IDs:** an old recording ID counts as the same recording.
  - **Conclusion:** stock approval is **necessary, not sufficient**.
- **Album-level rejections are copied onto every track's decision.** The facts now separate `album`, `track` and `quality` scope.
- **Two stock modes:**
  - *New download* (automatic import): adds the completeness checks "Has missing tracks" / "Has unmatched tracks", and an album distance that includes missing and unmatched tracks.
  - *Manual Import* (`NewDownload = false`, Lidarr's Manual Import screen): omits those completeness checks. Every per-track check still applies.
- **Release override.** `IdentificationOverrides.AlbumRelease` restricts stock's identification to exactly one release. It is the manual-import "choose release" path.

## 3. Proposed policy (evaluated as a shadow verdict by `tools/identity-eval`)

### Identification source (P1, P2)

- **P1.** Only the **monitored** release is ever a target, and the monitored release is never changed.
  - A download that stock matched to the monitored release *without* album-wide rejection is judged on stock's own decisions.
  - Otherwise it is judged on stock's **Manual Import** re-identification, forced onto the monitored release. This covers an edition mismatch, an incomplete download and extra files.
- **P2.** Any album-wide rejection that stock **still** raises in the judged mode blocks the whole download.
  - Example: the remix set is rejected at 58% even in Manual Import mode.
  - A per-track stock rejection (other than quality) excludes that file only.

### Per-file identity (I1–I4)

A file is eligible to be **added** only if all of the following hold:

- **I1. Positive stock acceptance of its track.** No per-track rejection other than quality.
- **I2. The M29 Provisional checks, all of them.**
  - The tag title equals the monitored track's title (normalized). The title is not repeated on the release and is not too short.
  - The track number equals the position. The disc number equals the medium, and is required on multi-disc releases.
  - The length differs by at most min(3 s, 10%), and the track is at least 10 s.
  - The album and artist tags agree. Joint credits stay excluded.
  - The recording maps to exactly one monitored track, with one file per track.
  - No embedded ID is malformed or conflicting. A merged (old) ID counts as agreement.
- **I3. Embedded IDs never replace I2.** A file whose four IDs match must still pass the title, position and duration checks (this fixes the circular finding). "Verified" means the IDs match **and** I2 passes.
- **I4. Uniqueness on the monitored release.** Stock's best track distance for the file is its mapped track, by a margin of at least **0.10** over the second best. In the fixtures the margin is 0.41–0.84. The threshold needs calibration on production facts.

### Cross-edition (X1–X3)

- **X1.** Stock's decision for another edition is never imported; it would switch the monitored release. Only the forced monitored-release decisions are used. This holds whatever the album's `AnyReleaseOk`: Add-only preserves the **current** monitored release (`CrescendarrEditionPolicy.PreserveMonitoredEdition`, see `addonly-edition-eligibility.md`), and the edition gate also runs when the proposal is made, so an ineligible import never gets a code.
- **X2.** When the forced match's embedded **recording** ID equals the monitored track's recording, tags that name the **sibling edition** of the same album are not conflicts: its release ID, its release-track IDs and its release title as the album tag.
  - An untagged sibling file may use only the album-title allowance, and must pass I2 against the monitored track.
  - Example: a deluxe edition that inserts tracks mid-list fails on track number. That is correct, because the positions don't correspond.
- **X3.** Files that map to no monitored track (bonus tracks) are excluded. Monitored tracks absent from the download are simply not added.

### Exclusion instead of blocking (E1–E3)

- **E1.** A file failing any rule is **excluded** and listed with its reasons. It is never imported.
- **E2.** A monitored track is **contested**, and receives nothing in this operation, if an excluded file maps to it or lies within stock's per-track acceptance distance (≤ 0.4).
  - **Duplicate fixture:** both copies of track 7 are excluded and 6, 8, 9 and 10 are added.
  - **Bonus tracks:** these lie far from every monitored track and contest nothing.
- **E3.** Download-level doubts block the whole download as today:
  - integrity;
  - several or no editions;
  - album-wide rejection still raised (P2);
  - artist mismatch;
  - an unresolved operation.

### Unchanged

- Add-only only: never replace, upgrade, recycle, delete or settle.
- Approval code per exact proposal; the approval binds the exact set of additions, exclusions and contested tracks.
- Fresh re-validation immediately before each native import.
- Journal, recovery, path confinement, lyric protection, storage gate, writer reservation and release guard.

## 4. Shadow results on the production-like fixtures

| Download | Today (planner) | Proposed policy |
|---|---|---|
| Untagged FLAC (Toxicity-like) | `UNVERIFIED_IDENTITY` | adds 6–10 (corroborated); 1–5 already owned |
| Recording IDs only | `UNVERIFIED_IDENTITY` | adds 6–10 |
| Full tags | Ready | adds 6–10 (verified and corroborated) |
| **Swapped IDs** | **Ready (would add the wrong recordings to 6 and 7)** | **6 and 7 excluded** (title, number, length); adds 8–10 |
| Merged recording ID | `UNVERIFIED_IDENTITY` | adds 6–10 |
| Deluxe edition, tagged / untagged | `EDITION_MISMATCH` | adds 6–10 via Manual Import on the monitored release; bonus tracks excluded |
| Incomplete (6–8 only) | `UNVERIFIED_IDENTITY` + "Has missing tracks" | adds 6–8 |
| Remix set | `UNVERIFIED_IDENTITY` | **blocked** (album-wide rejection in both modes) |
| Duplicate copy of 7 | `UNVERIFIED_IDENTITY` + "Has unmatched tracks" | 7 **contested**; adds 6 and 8–10 |
| Two-disc, per-disc numbering | `UNVERIFIED_IDENTITY` | adds disc 2 |
| Two-disc, absolute numbering, no disc tag | `UNVERIFIED_IDENTITY` | nothing (`DISC_NUMBER_MISSING`, `TRACK_NUMBER_MISMATCH`) |

Planning was read-only throughout: no library file changed and no operation was started.

## 5. Decisions requested

1. **I3 now:** ship the circular-verification fix (verified IDs must also pass title, position and duration) as the next build. It only tightens.
2. **Corroborated tier (I1–I4)** for Add-only additions. Missing tracks only; never upgrades.
3. **Manual Import mode on the monitored release (P1, P2)** for operator-approved Add-only.
   - It drops stock's *new-download* completeness gates (missing and unmatched tracks) and judges each file instead. Stock's per-track gates and any remaining album-wide rejection still apply.
   - This is the same mode Lidarr's own Manual Import screen uses.
4. **Cross-edition mapping (X1–X3)** without switching the monitored release.
5. **Exclusion and contested tracks (E1–E3)** instead of all-or-nothing.
6. **Calibration.**
   - Uniqueness margin 0.10.
   - Absolute numbering on multi-disc stays excluded unless you want an "absolute position equals stock's total track number" allowance.

**Write-path consequences (superseded by C1 and C5; still to be designed):**
- **Manual Import is identification only.** Stock's Manual Import mode treats files as existing files and can import them in place. It identifies; it never executes.
- **Execution stays positively approved by stock.** Any future execution must keep a **positively stock-approved new-download decision** on an operation-owned staged copy, as today. One candidate route: stage only the eligible files. The approach must be proven on the real daemon first (C1).
- If stock still rejects that executed decision, **nothing is written**. No rejection is accepted by its text.
- Every existing re-validation, journal and recovery step stays.

## 6. Limits

- **Synthetic data:** synthetic audio and catalog rows, with titles chosen to be distinct. Real albums with near-identical titles, live versions, remasters (same title, position and length, but a different recording) and translated titles are not represented. A remaster still passes I2, which is the documented M29 limitation. Fingerprints are parked.
- **Calibration:** the margin and thresholds are not calibrated on production. Run `tools/identity-eval` on production facts reports from a facts-enabled build before enabling anything.
- **What the facts can't tell:** they do not say whether a title came from a tag or from the file name. Stock fills missing tags from the file name.
