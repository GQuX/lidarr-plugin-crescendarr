# M29: provisional identity preview, weak-match diagnosis, MP3 failure diagnostics (audit-only)

**Status:** draft PR #70. Nothing has been published, and `v0.25.0-audit-beta.1` is unchanged. Write-enabled mode stays **NO-GO**.

## Production findings: causes vs hypotheses

These seven downloads come from the operator's real audit report, with the facts as reported. Release structure comes from the public MusicBrainz API. Crescendarr behaviour comes from the code at `525c97e`. **No production file was accessed.** Every test below is synthetic and shows how Crescendarr reasons about those facts. None of it proves what the real files contain.

| Case | What happened | Cause | Status |
|---|---|---|---|
| **Toxicity** (15 FLAC) | Every track `UNVERIFIED_IDENTITY` | The strict rule requires all four embedded MusicBrainz IDs (recording, release track, release, release artist). Tracks 1 and 15 had none. Lidarr's release match came from its own fuzzy distance (length with 10 s free, title, position), which is an inference and not identity evidence. | **Confirmed in code.** Tracks 2–14 were not inspected. |
| **Coltrane** (11-track compilation) | `EDITION_MISMATCH` against *Soultrane* | Crescendarr runs stock identification without an override. Stock searches the artist's library albums by the album tag. The compilation is not in the library, so the 1987 *Soultrane* CD (`4d635bf1`) was the nearest candidate at 33%, and stock **rejected** it. Both Soultrane releases have the same five recordings, so this is not an edition question. | **Confirmed.** Whether stock's own Completed Download Handling also linked it through a grab was not checked (operator side). |
| **Sprinter** (1 MP3) | `UNVERIFIED_IDENTITY`; current "Unknown" | MusicBrainz credits the release to **Dave & Central Cee** (two artist IDs). Lidarr's album artist is one artist. Stock rejected the album at 72% (artist, country, label). The release ID "match" is the host's guess within a rejected match. "Unknown" current quality is either stock `Quality.Unknown` or a track file recorded under another album. The report now tells the two apart. | Rejection **confirmed** from the reported text. The source of "Unknown" is **not confirmed**. |
| **Everyday Life** | `EDITION_MISMATCH`; tracks 9–16 and 25 Missing | The monitored JP CD (`549cc3b6`, 25 tracks) splits the interlude into **8** tiny tracks G, O, D, =, L, O, V, E (4–10 s) and adds the bonus track "Flags". The candidate digital edition (`a51b5f7c`, 22 tracks) has **6** "Sunrise/Sunset Interlude #1–6" tracks with **different recording IDs**. The 16 main recordings are shared. Stock rejected the worst track at 50% on title. The Missing rows are **accurate**: those recordings are not in the download. | **Confirmed** structurally. The exact file titles in the download are unknown. |
| **Talk** (DVD single) | Album match 71.4%, the three remixes Missing | The monitored *Talk: Remixes* (3 remix recordings, 8–12 min) and the candidate *Talk* (radio edit + Gravity) are different releases in the same release group with no shared recordings. | **Confirmed.** It must stay Review. |
| **Rocks Off** MP3 | `lost MPEG frame sync at byte 6489442 after 10351 frames` | **The operator inspected the real file:** it is 6,489,622 bytes, so exactly 180 bytes follow the break: a 52-byte Lyrics3 v2 block (`LYRICSBEGININD0000200CRC0000873C14A3C000037LYRICS200`, declared size 37, consistent) and a 128-byte ID3v1 tag. | **Confirmed:** the break is an unsupported trailing Lyrics3 v2 tag, not a mid-stream hole. This does **not** prove every audio frame is intact. Spec P20 reproduces the exact trailer. Acceptance is handled separately (M30). |
| **WE PRAY** MP3 | `lost MPEG frame sync at byte 9343393 after 8938 frames` | 9343393 / 8938 ≈ 1045 bytes per frame (320 kbps CBR). 8938 frames ≈ 233.5 s. | **Not investigated** (bytes not inspected). It has the same shape as Rocks Off, but that is not evidence. |
| **Call Me a Spaceman** MP3 | another frame-sync refusal | Bytes not inspected. | **Not investigated.** |

### Expanded dataset (19 downloads)

| Case | Modelled as | Result |
|---|---|---|
| Slipknot *All Hope Is Gone* (24-bit reissue vs monitored edition with extra tracks), Smash Mouth *Fush Yu Mang* (standard vs bonus edition), Beatles *I Am the Walrus* (MP3-320 vs existing FLAC 24-bit, other edition) | Alternate edition | `AlternateEdition`; never provisional; no tentative comparison across editions (P22) |
| Gorillaz (same release, unmatched tracks, worst track shown 60% vs 60%) | Weak match on the monitored release | `WeakHostMatch`; the summary explains that a score displayed equal to its threshold was rounded and was below it (P21) |
| Ofenbach *Overdrive* (artist folder Absent) | Library unavailable | Wording now separates a never-created folder (root reachable, no files for the artist), a moved folder and a disconnected share. The preview is still stopped (P25) |
| Ye *Stronger*/*Power*, joint credits | Alias / collaboration | `ARTIST_TAG_MISMATCH` / `COLLABORATIVE_ARTIST_CREDIT`; aliases are not resolved (P23) |
| Daft Punk *Get Lucky* remix | Remix single | `TITLE_MISMATCH` (+ `DURATION_MISMATCH`) (P24) |

**Common MP3 pattern (a hypothesis, not proof):** both files break after an apparently complete constant-bitrate stream, near the track's nominal length. Frame counts cannot tell a trailing tag (Lyrics3, appended ID3v2, junk) from a truncated or damaged ending. The new diagnosis (below) will tell them apart from the bytes themselves. You can check without changing anything, on your own machine:

```sh
stat -c %s "<file>.mp3"
tail -c +<offset+1> "<file>.mp3" | head -c 96 | xxd      # offset 6489442 (Rocks Off) / 9343393 (WE PRAY)
```

## Where stock Lidarr decisions can mislead

- **"Lidarr identified release X"** can come from fuzzy distance alone. A tagless track's distance uses only length (the first 10 s of difference are free), title similarity and position. The album needs 80% and the worst track only 60%.
- **Stock always picks a best guess,** even when it then rejects it (Coltrane 33%, Sprinter 72%). The candidate release ID is populated either way.
- **Candidates come only from library albums** that fuzzily match the album tag. Compilations and singles not in the library are compared with whatever is nearest.
- **Stock's quality comparer ranks `Unknown` lowest,** so on its own it would call anything an upgrade over a file of unknown quality (proven in the native fixture).
- **Stock accepts remixes as the original.** On the real daemon (M25 lane), stock accepted the tagless "Synthetic Track N (Club Remix)" files as the original tracks (81.2% per track; only rejection "not an upgrade"). Crescendarr reported `TITLE_MISMATCH` and showed no tentative row.
- **A merged (old) recording ID** satisfies stock (`OldForeignRecordingIds`) but not Crescendarr's strict rule. It now counts as Provisional, never Verified.

## Design: two tiers, one write boundary

```
stock decisions ──► HostAdapter.BuildPlan ──► MergePlanner (UNCHANGED) ──► verified plan, plan ID, disposition ──► (writer only)
                         │
                         └─ audit build only ─► ProvisionalFacts ─► ProvisionalIdentity.Assess ─► ProvisionalProjection
                                                                    IdentificationDiagnoser         (what-if copy, discarded)
                                                                                                     ▼
                                                                                    TentativeComparison rows in the report
```

- **Verified:** exactly the existing rule. `IncomingFile.IdentityVerified`, `MergePlanner`, `TrackDecision.Action`, `PlanDisposition` and verified plan IDs are unchanged.
- **Provisional** requires **all** of the following:
  - Lidarr **positively accepted** the match: the decision is approved, or its only rejection is "not an upgrade", and a track distance exists.
  - The candidate release **is** the monitored release.
  - Each file maps to exactly one track whose recording appears exactly once on the release, with one file per track.
  - No embedded ID is malformed or conflicting. An ID that is present and agrees, or is a merged old ID, counts as supporting evidence only.
  - The tag title, normalised (case, accents and punctuation folded; any script kept), equals the track title. The title is not symbol-only and is not repeated on the release.
  - The tag track number equals the position. The disc number equals the medium, and is required when the release has more than one medium.
  - The track is at least 10 s long, and the length differs by at most min(3 s, 10%).
  - The album tag equals the album or release title. The artist tag equals the library artist; a joint credit is reported as `COLLABORATIVE_ARTIST_CREDIT` and is never treated as the library artist.
  - The download has no more files than the release has tracks.
- **Tentative actions:** the **unchanged** planner is re-run on an in-memory copy in which only Provisional files count as identified. Every other rule still applies: edition, duplicates, global track-file ownership, existing-file verification, stock eligibility, the quality profile and lyrics. Only per-file `TentativeComparison` records leave the projection. They carry no plan ID, no disposition and no track-file binding, and the fingerprint is `provisional-…`.
- **Unknown quality** (`Quality.Unknown`) is `Incomparable` in `StockQualityPolicy`, so no Upgrade or Keep is ever inferred from it, verified or tentative.
- **Diagnosis:** `WeakHostMatch` (stock thresholds failed; an edition difference is reported as a *guess*), `AlternateEdition` (confident match to another edition), `Identified` or `Unidentified`. This is reporting only. Safety dispositions are unchanged.
- **MP3:** `AudioIntegrity.Diagnose` explains a refusal: the break offset, frames read, whether valid frames resume later (damage inside the audio), the bytes at the break (Lyrics3, ID3, APE or a zero run), and any LAME/Xing frame count. `Mp3Problem` is byte-for-byte unchanged (the diff adds lines only), and **no new structure is accepted.**

### Review clarifications

- **Positive stock acceptance.** Stock defines `ImportDecision.Approved` as `Rejections.Empty()`, and the list has no public setter, so an unapproved decision always has at least one rejection. The native test `stock_import_decision_is_approved_exactly_when_it_has_no_rejection` pins this. Both acceptance sites still state the rule explicitly, so an empty list is never accepted by itself:
  - `HostAdapter`'s stock-eligibility flag;
  - `ProvisionalFacts`' host acceptance.

  The rule is: either stock approved the decision with no rejection, or there is at least one rejection and every one is the quality-only `Not an upgrade for existing track file(s)` text.
- **Shared quality policy (intentionally stricter).** `MergePlanner`, the verified planner, is **unchanged**. `StockQualityPolicy`, the host policy the planner calls in both the audit build and the write-enabled prototype, now returns `Incomparable` when either quality is `Quality.Unknown`. For the writer prototype this is a deliberate tightening: an Upgrade or Keep that stock's comparer would have produced over an Unknown file now becomes Review (`HOST_QUALITY_COMPARISON_UNAVAILABLE`). Nothing becomes more permissive. Coverage:
  - the native fixture runs the real policy source against stock's comparer, in both directions, with an MP3-320 vs MP3-256 control;
  - Core P03 and P15 show that the planner turns `Incomparable` into Review with no Upgrade or Keep;
  - the writer lanes M17–M24 are green with the change.
- **Bounded MP3 diagnosis.** `Diagnose` runs only after `Mp3Problem` has refused a file. It examines at most `ResyncScanBudgetBytes` (4 MiB) after the break, checking at most four headers per probe, and says when the search stopped at that limit. P26 covers a malformed file just over 4 MiB. `Mp3Problem` is unchanged.

### Why uncertain identity cannot authorise a write

1. Provisional files keep `IdentityVerified = false` in the real snapshot, so the verified plan sends them to Review and the plan can never be Ready. Spec P16 checks every combination of verified flags, tiers, existing state and quality.
2. The projection runs on a copy and returns a different type. Specs P01 and P17 show that the input is unmodified and the verified plan ID and disposition are identical before and after.
3. The preview types live in `Crescendarr.Core.Preview` and are only used by the audit build's `ProvisionalFacts`. CI (`core.yml`) fails if the writer plugin, the recovery lab, the planner, journal, registry, domain, inventory or policy code references them.
4. The audit DLL still passes `tools/audit-scan` (`AUDIT_SCAN_OK`). The writer DLL still fails it, as the control.

## Tests

- **Core (`tests/Crescendarr.Core.Spec`, 70 specs).** P01–P05 model the identity cases and P06 the MP3 shapes. P07–P19 cover:
  - partially tagged files, and merged or conflicting or malformed IDs;
  - duplicate recordings and repeated titles;
  - partial downloads and extra files;
  - multi-disc releases, short tracks and lengths;
  - host acceptance, the strict Verified rule, the projection's rules and its isolation;
  - the diagnosis (culture-tolerant parsing) and title normalisation.
- **Real stock daemon (M25 audit lane).** The seeder writes three downloads with no release IDs through Lidarr's own tag writer: tagless FLAC, a tagless "Club Remix" set and a set with a conflicting recording ID. The assertions:
  - **tagless FLAC:** Identified and Provisional. Tentative Upgrade over MP3-192, Keep for the equal FLAC, Add for the missing track. The verified planner still says `UNVERIFIED_IDENTITY`.
  - **remix and conflicting-ID sets:** never Provisional, with no tentative rows.
  - **counters:** only the verified good download counts as a would-be change.
  - **report output:** schema 2, separated Markdown columns and the redacted tiers.
- **Native Lidarr (pinned source).** `CrescendarrIdentificationEvidenceCharacterizationFixture` runs **stock** `CloseAlbumMatchSpecification` and parses its **real** rejection text with the same diagnosis source. It also shows that stock's comparer ranks Unknown lowest, while the real `StockQualityPolicy` source refuses to compare it.
- **Existing lanes:** M17–M24, M25 (both lanes), M27 and the specs run unchanged on this PR.

## Limitations

- **A Tentative row is not proof.** A different recording with the same title, position and length (for example a remaster) passes. Fingerprints are out of scope.
- **Strict titles mean more Review.** "feat." suffixes, alternative spellings and translations are not reconciled.
- **Joint credits are always Review.** Lidarr models one album artist, so a legitimately credited collaboration is never Provisional.
- **Some MP3 cases need your files.** The two failures are not resolved without the bytes at the break. Acceptance stays unchanged until validated real examples exist.
- **Stock Completed Download Handling** still imports on its own and can delete a file previewed as Keep, verified or tentative.
