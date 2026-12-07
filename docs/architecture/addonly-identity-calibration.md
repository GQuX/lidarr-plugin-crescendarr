# Add-only identity: production calibration and native execution design (read-only)

**Status:** research result for review. Write eligibility is unchanged.

**Data:** 41 production facts reports (schema 2, Add-only beta 3) were evaluated locally with the corrected `tools/identity-eval` (#109). No production data is committed; downloads are not named here.

## 1. Evaluator corrections (#109)

| Finding | Correction |
|---|---|
| A recording ID appearing twice on a monitored release crashed the evaluator (dictionary keyed by recording) | Exact **track** identities everywhere. The ambiguous recording stays an M29 `AMBIGUOUS_RECORDING` exclusion and is never resolved. An evaluator error is reported as `NOT_EVALUATED`, never as a verdict. |
| E2 contested only the mapped and closest track | **Every** track an excluded file plausibly is (stock distance ≤ 0.4, with *and* without embedded IDs). Schema 3 lists these tracks. With schema 2 (best and second-best only), an unidentified plausible second track contests the whole download. |
| Missing ID-independent uniqueness could pass; targets were compared by position strings | Both uniqueness measures are required. The best track is compared by exact **track ID**. Missing evidence fails closed. |
| Positive stock approval vs classified rejection text | An addition requires **positive stock approval** of the judged decision. No rejection is classified away. Scope labels are diagnostic only. |
| M29 album-level doubts vs individual exclusion | Album, artist, edition and file-count doubts apply to the whole download (E3) and are reported as `ALBUM_LEVEL:<code>`. Per-file doubts exclude only that file (E1). |

## 2. Production results (margin 0.10)

**Files:** 624.
- **Strict four-ID rule:** 7 files pass, all of them from one edition-mismatched download, which stays blocked. 617 have all four IDs absent.

**Shadow policy outcomes:**

| Outcome | Files |
|---|---|
| `ADD_CORROBORATED` | **25**, in **5** downloads |
| `NOT_MISSING` | 127 |
| `EXCLUDED` | 414 |
| `BLOCKED` | 58, in 14 downloads (album-wide stock rejection in the judged mode, or no single edition) |

**Downloads:** 5 with additions, 14 blocked, 22 with nothing to add.

**Most frequent exclusion reasons:**
- no positive stock approval in the judged mode: 135;
- `DISC_NUMBER_MISSING`: 127;
- `TITLE_MISMATCH`: 95;
- album-level doubts: 74;
- `TRACK_NUMBER_MISMATCH`: 39;
- `DURATION_UNKNOWN`: 31;
- not on the monitored release: 26;
- `REPEATED_TITLE_ON_RELEASE`: 20.

Plus smaller counts: not unique, contested, `DURATION_MISMATCH`, `DISC_NUMBER_MISMATCH`, ambiguous recording, duplicate file. (`SIBLING_EDITION_ALBUM_TAG` is an annotation, not a cause.)

**The 25 candidates:**
- All 25 have positive stock approval in the judged mode.
- 12 are cross-edition, and their original and forced monitored-release recordings agree.
- Their uniqueness margins (the smaller of the two measures) range from 0.479 to 0.917, median 0.604.

**Threshold sensitivity:**

| Margin | Additions | Downloads with additions | Effect |
|---|---|---|---|
| 0.10 (reference) | 25 | 5 | |
| 0.25 | 25 | 5 | only `NOT_MISSING` files move to excluded (127 → 115) |
| 0.40 | 25 | 5 | `NOT_MISSING` 127 → 96 |

The thresholds do not establish identity correctness. They only show that the 25 candidates are not near the boundary.

**Duplicate-recording download (51 files):**
- It is now evaluated.
- Its 8 live-track candidates (margins 0.276–0.322) stay **not eligible**: 8 excluded files in the same download have a plausible second track that schema 2 does not identify, so E2 contests every track.
- The sanitized fixture `duplicate recording` (schema 3) shows the likely outcome. An excluded studio file ("Signal Fire") plausibly *is* its live version ("Signal Fire (Live)", stock distance ≤ 0.4), so the live slot is contested too.
- **Expect the 8 live candidates to stay contested under schema 3** unless the policy treats "(Live)" title variants differently. That would be a policy change to review, not a calibration.

## 3. Native execution design (characterized on the real daemon; #109 `execution-probe`)

**Setup:**
- Disposable Lidarr 3.1.6.5079.
- A test-harness probe; Crescendarr itself is not installed.
- The eligible files are **staged** as copies.
- Stock makes **new-download** decisions forced onto the **monitored** release (release override). These are never Manual Import decisions (C1).

**Decisions:**

| Staged set | Stock decision |
|---|---|
| Missing tracks 6–10, `IncludeExisting = false` (today's executor) | **Rejected**: "Has missing tracks". Nothing is importable. |
| Same files, `IncludeExisting = true` | **All 5 positively approved** on the monitored release. Existing library files appear only as existing decisions and are never selected. |
| Sibling (deluxe) edition files, tagged, `IncludeExisting = true` | **All 5 positively approved** on the monitored release. |
| Two staged files while other slots stay missing | **Rejected**: "Has missing tracks". |

**Executed** with stock `ImportApprovedTracks` (Move from the staging copy, `replaceExisting = false`) on exactly the approved, non-existing decisions. All five C1 properties hold:
1. **Destination:** the files are in the artist folder, with stock naming and the staged bytes.
2. **Database:** exactly five new rows, whose paths and sizes are those files.
3. **Release:** the monitored release is unchanged.
4. **Source:** the source download is unchanged; only the staging copies moved.
5. **Existing data:** every existing file, row and lyric is unchanged, and nothing was recycled.

**Constraint (decisive):** stock's positive new-download approval requires the library plus the staged files to cover the **whole** monitored release. Otherwise it raises "Has missing tracks".

| Production candidate set | Monitored tracks still missing after the additions | Executable under positive stock approval |
|---|---|---|
| 3 downloads (1 + 1 + 2 additions) | 0 | **Yes**: 4 tracks |
| 1 download (13 additions) | 2 (excluded for `DURATION_MISMATCH`) | No ("Has missing tracks") |
| 1 download (8 additions, cross-edition) | 17 | No |

## 4. Decisions requested

1. **Execution design:** new-download decisions with `IncludeExisting = true`, forced onto the monitored release, on staged copies of the eligible files only; stock imports exactly the positively approved, non-existing decisions. It is proven on the daemon, and as an extension of today's executor it keeps every existing journal, recovery and re-validation step.
2. **Completeness:** keep stock's "Has missing tracks" as a hard requirement. This means only downloads that complete the release qualify; in production that is 4 of the 25 candidates. Accepting a partial set would need an explicit owner decision to treat that one stock rejection differently, which the current rules (C5) forbid.
3. **Live / remaster title variants (E2):** keep them contested, as now.
4. **Schema 3 in production:** a diagnostics-only build would let the Heartbeat-City-like case be judged on evidence rather than fail closed.

**Residual risk is unchanged.** Corroborated metadata is not acoustic verification: a remaster or re-recording with the same title, position and length passes. Duration tolerance and disc-number requirements are unchanged.

## 5. Owner decisions (2026-12-07) and the selective implementation (#110, disposable hosts only)

**Decisions:**
- The `IncludeExisting = true` staged new-download execution design is approved for implementation and disposable testing.
- Stock's completeness requirement is kept for this first implementation, but not as a permanent limitation.
- Live and remaster variants stay contested.
- Schema-3 diagnostics go into the next candidate.
- Margin 0.10 remains the reference, with 0.25 and 0.40 as comparisons.

**Implementation (#110):**
- **Identity:** `Crescendarr.Core.Identity.AddOnlyIdentity` is a pure, writer-allowed module (specs AQ01–AQ10). It is judged on stock's forced new-download decisions for the download's own files. Identity needs every stock **per-track** specification to accept, evaluated one by one and typed.
- **Executability:** a separate gate. Stock must **positively approve exactly the qualified set**, decided on exactly those files with the album's existing files included.
- **Existing-file integrity:** existing rows count toward completeness only when every owned file is present, unchanged and unshared, and matches exactly one of stock's existing decisions.
- **Where it runs:** the import wiring (command flag, operation mode `add-only-selective`, recovery) exists only in disposable builds. A released DLL only *reports* qualified, executable, completeness-blocked, excluded and contested (facts schema 4).

## 6. Partial-set execution research (disposable probe only; no production override)

**Terminology:**
- Stock's **Manual Import identifies with `NewDownload = true`**: `IncludeExisting = !replaceExisting`, and `UpdateItems` forces the chosen release with `SingleRelease = true`. That is the selective path's identification mode.
- Stock's Manual Import **executes** by constructing explicit `ImportDecision`s for the operator-selected tracks. It re-runs no import specification, only a root-folder check, then calls `ImportApprovedTracks`. Stock therefore imports operator-chosen partial sets itself; its specifications are advisory at identification.
- `NewDownload = false` is existing-file identification, not Manual Import.

**Relevant stock specifications:**
- **`NoMissingOrUnmatchedTracksSpecification`** applies to new downloads only. It rejects "Has unmatched tracks" when `TrackMapping.LocalExtra > 0` (files without a track) and "Has missing tracks" when `TrackMapping.MBExtra > 0` (catalog tracks without a file).
- **`CloseAlbumMatchSpecification`:**
  - **New downloads:** it compares the album distance (which includes the `missing_tracks` and `unmatched_tracks` penalties) with 0.20, then the worst track's distance with 0.40.
  - **Existing files:** it uses the distance excluding missing and unmatched tracks.

**Typed prototype (`CrescendarrTypedPartialProbe`):**
- Stock's album and track specifications are evaluated **one by one**: class name and accepted. The mapping is read directly (`MBExtra`, `LocalExtra`), and the album distance is recomputed with stock's `NormalizedDistanceExcluding("missing_tracks")`.
- **Prototype policy:**
  - every track specification accepts;
  - every album specification accepts, except `NoMissingOrUnmatchedTracksSpecification` when **only catalog tracks are missing** (`LocalExtra = 0`), and `CloseAlbumMatchSpecification` when the distance excluding missing tracks is within 0.20 and the worst staged track within 0.40.
- No rejection text is read. Nothing in the catalog is changed. Completeness is not faked: the other tracks stay missing.

**Evidence (two-disc album, disc 1 owned, disc 2 missing, two of the four disc-2 tracks staged; head `30ac324`):**

| Case | Typed evidence (stock specifications in the **new-download** context, as `ImportDecisionMaker` evaluates them) | Result |
|---|---|---|
| The completeness-preserving path (§5) | stock rejects with "Has missing tracks" | not executable |
| Typed partial set | missing catalog tracks 2, unmatched 0; album distance 0.066 (0.020 excluding missing tracks); worst track 0.000. **Album specification rejecting: only `NoMissingOrUnmatchedTracksSpecification`.** Track specifications rejecting: none | **accepted** by the typed policy |
| Same set plus an unrelated file | stock's one-to-one assignment mapped the file onto a missing slot (unmatched 0). Album specifications rejecting: `CloseAlbumMatchSpecification` and `NoMissingOrUnmatchedTracksSpecification`. Track specification rejecting: `CloseTrackMatchSpecification` (distance 0.567) | **refused** |
| Typed partial set, executed manual-import style | 2 new rows linked to disc-2 tracks 1–2, at the placed files' paths and sizes; disc-2 tracks 3–4 stay missing; the monitored release, source download, existing rows, files and lyrics are unchanged; nothing is recycled | **imported** |

**Correction recorded.** An earlier version of the probe evaluated the album specifications without stock's new-download flag (`LocalAlbumRelease.NewDownload`), so both new-download-only album specifications passed vacuously. The probe now sets the flag exactly as `ImportDecisionMaker` does. The figures above come from the corrected run.

**Assessment.** The partial set needs **exactly one** typed exception: `NoMissingOrUnmatchedTracksSpecification` when only catalog tracks are missing (`MBExtra > 0`, `LocalExtra = 0`). Stock's own `CloseAlbumMatchSpecification` already accepts it in the new-download context. A narrowly scoped partial-add policy can therefore preserve every other applicable stock specification at the specification level:
- **Track specifications:** all must accept.
- **Album completeness:** accepted only as "missing catalog tracks", never as "unmatched files".
- **Album distance:** stock's own distance with only the missing-track penalty removed, against stock's own thresholds.

It does this without faking completeness, mutating catalog state or using rejection text. Execution would follow stock's manual-import semantics (explicit decisions for the identified tracks), wrapped in the existing journal, staging, re-validation and recovery.

**Before any production use:**
- identity rules I1–I4 applied to each partial file;
- the same disposable lane set as §5;
- an explicit owner decision.

**This is research only. No production override exists.**
