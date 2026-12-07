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
