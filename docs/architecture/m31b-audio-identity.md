# M31b: opt-in audio identity evidence (technical plan and first increment)

**Status:** first increment (embedded tags) in a draft PR. Fingerprinting is researched here but **not** wired into the plugin yet (decision required, §2). Audit-only, recommendation-only. Write-enabled stays **NO-GO**, and #72 and the other recovery blockers remain open.

## Problems found in the M31 plan before coding

1. **Release IDs differ legitimately.** Embedded *release* and *release-track* IDs differ between an album copy and a single copy of the same recording, so only the **recording** ID, and the release-artist ID of the copy's **own** album, can corroborate or contradict. M29's provisional rules compare release IDs and are therefore not reused as-is for library copies.
2. **A single "Verified" copy says little on its own.** "Verified actionable" space now needs **both** the redundant copy and the preferred copy to be tag-verified.
3. **"Missing" vs "unknown".** A tag read that times out on a frozen share must be "inspection could not be completed", never "missing" or "contradicts". It also sends the recording to review, so no recommendation is built on a half-inspected group.
4. **Duration on short tracks.** As M29 found, one-letter interludes make duration useless for corroboration under 10 s. The same limit applies here.
5. **What tags cannot see.** Embedded tags cannot detect *different audio wrongly tagged with the same recording ID* unless its length differs. Only fingerprints can, which is why §2 exists.

## 1. Identity evidence rules (implemented, `Crescendarr.Core.Recordings.AudioIdentity`)

| State | Condition | Evidence tier | Effect on the recording |
|---|---|---|---|
| **Agrees** | The embedded recording ID equals the catalog recording, current or merged; the release-artist ID, if present, equals the copy's own album artist; the length is within min(3 s, 10%) when comparable | Verified | Corroborates |
| **Incomplete** | No embedded recording ID. **Not assumed wrong.** If the title tag and the length agree, the evidence is Provisional, otherwise NotRead. | Provisional / NotRead | No change |
| **Contradicts** | The embedded recording ID or release-artist ID points elsewhere | Unverified | **Review** (group Undecided) |
| **Ambiguous** | A malformed or multi-valued ID; or the ID agrees but the length differs (edit or mis-tag?); or untagged with a length mismatch | Unverified | **Review** |
| **InspectionFailed** | The file couldn't be parsed (corrupt or unsupported), or storage didn't answer in time | NotRead | **Review**, and never "missing" |
| **NotInspected** | Inspection off, or outside the budget | NotRead | M31a behaviour |

**Behaviour rules:**
- **No silent merging.** Evidence never merges recordings or changes a catalog verdict upward: different recording IDs are never merged.
- **Release evidence:** a release's `AudioEvidence` is the weakest evidence among its own copies and the preferred copies it relies on.
- **Never actionable:** `ActionEligibility` stays `NotEligible`.

## 2. Libraries and runtime dependencies

| Need | Choice | Why |
|---|---|---|
| **Tag reading** (implemented) | Stock Lidarr's `AudioTag`, which uses TagLib. | No new dependency. Its constructor only reads (the tag regions and stream header, not the audio). The audit DLL references only its constructor and getters; `audit-scan` would flag a `Write…` call. |
| **Fingerprinting** (researched, not wired in) | The **`fpcalc` bundled in the official Lidarr 3.1.6.5079 runtime**: a static build with FFmpeg 4.4.1 inside, supporting `-raw`, `-length` and `-json`. It is the same binary stock uses. | No new dependency. **It requires the audit DLL to start an external process.** That capability isn't in the build today. Reviewing it needs your decision, with a fixed path inside Lidarr's own folder, no shell, fixed arguments and a timeout. |
| **AcoustID** | **Not used.** | It needs separate explicit consent (it sends fingerprints to a third party). |

## 3. Fingerprint limitations and ambiguity

The research harness `tools/experiments/fingerprint_research.py` runs in CI (`m31b-fingerprint-research.yml`, run 47465290921) with Lidarr's bundled **fpcalc 1.5.1**, on **synthesised** audio only. It compares fingerprints at the best alignment by bit error rate, where unrelated audio scores about 0.5.

**Measured similarity** (1 − BER):

| Relationship | First 120 s | Whole file |
|---|---|---|
| Same audio: FLAC, MP3 320/128, MP3 V5 | **0.995–1.000** | 0.995–1.000 |
| Same audio with 2 s of silence prepended (alignment) | 0.979 | 0.979 |
| Remaster, light / heavy (EQ, limiting, loudness) | **0.972 / 0.926** | 0.972 / 0.926 |
| Alternate take, same arrangement, new performance | **0.869** | 0.864 |
| Radio edit (40 s removed at 60–100 s) | 0.773 | 0.744 |
| Shortened intro (first 20 s removed) | 0.701 | 0.705 |
| Re-performed "live" (timing, timbre, −3% tempo) | 0.621 | 0.588 |
| Remix (+6% tempo, extra percussion) | 0.593 | 0.566 |
| Different song | 0.560 | 0.554 |
| First 60 s / first 30 s only (truncated file) | 1.000 / 1.000 | 1.000 / 1.000 |

**What this shows** (synthetic; real music still needs sampling):
- **Codecs don't matter:** MP3 and FLAC of the same master are indistinguishable.
- **Remasters vs alternate takes don't separate cleanly:** remasters stay high but are not separated from an *alternate take with the same arrangement* by a wide margin (0.926 vs 0.869). **Fingerprints cannot tell a heavy remaster from a near-identical alternate take**, so they can never be the deciding evidence there.
- **Edits are partly invisible:** an edit whose changes come after the analysed window matches perfectly inside it, and only the whole-file comparison and **length** reveal it. A truncated file matched 1.000 on its first 30 or 60 s. **Reading only the first part proves "same opening", not "same recording".**
- **Different recordings are clearly lower:** remixes, re-performances and different songs sit near the unrelated level (0.55–0.62).

**Proposed fingerprint rule for M31b-2** (still only evidence, never authority):

| Similarity | Verdict |
|---|---|
| **≥ 0.95**, with the same recording ID and agreeing length | **corroborates** |
| **0.80–0.95** | **uncertain**: the remaster vs alternate-take zone |
| **< 0.80** for copies sharing one recording ID | **challenges** them, sending the recording to review: a likely mis-link or edit |

Different recording IDs are never merged, whatever the score.

**What the design assumes, until those measurements and real-library samples confirm it:**
- **Encodes:** FLAC and MP3 copies of one master should match very closely.
- **Remasters:** a remaster usually still matches strongly, so fingerprints **cannot** prove or disprove a different mastering.
- **Radio edits:** an edit that keeps the first 120 s matches in the default window. Only the **whole-file** comparison, or the length, separates them, so length must always be compared alongside.
- **Remixes, re-performed live versions and alternate takes** should fall well below the same-recording level. Where they don't, the result is **uncertain**, never a match.
- **Reading only the first part:** `fpcalc`'s default window is the first 120 s, which bounds the read to about the first 120 s of audio. It cannot see differences after that point (edits, fades, hidden tracks). A 30 s or 60 s window is measured as well.

**Proposed evidence rule for fingerprints (M31b-2, after review):**
- **Corroborate only when all of these hold:** the same recording ID, the first-120 s similarity is at least the measured same-recording floor, and the lengths agree.
- **Challenge** (Ambiguous, sending the recording to review) when the same recording ID scores below the different-recording ceiling.
- **Uncertain** in between.
- **Never** merge different recording IDs, and never authorise an action.

## 4. Cache and SMB I/O architecture (implemented)

- **Opt-in:** Settings > Connect > Crescendarr > *Audio inspection*. Off by default; the alternative is *Embedded tags*. There is also a budget of files read per run (default 100).
- **Only duplicate candidates:** available, single-recording copies of recordings held more than once (`RecordingInventory.InspectionCandidates`). In a 1,020-file test only 39 qualify. Nothing else is ever opened.
- **One worker:** every stat and tag read runs on M31a's single storage worker, one at a time, never on Lidarr's command thread.
  - **Deadlines:** 10 s per file and 120 s per run.
  - **Stuck latch:** an overrun latches the worker as stuck. The rest of the run and later runs issue **no** storage call until the blocked call returns.
  - **Unknown, not missing:** a frozen share yields `InspectionFailed`, never "missing".
- **Cache:** `crescendarr-audit/recordings/audio-evidence-cache.json`, stored in Lidarr AppData and never on the share.
  - **Key:** file ID, path, size and modification time; a stat validates the entry, so an unchanged file is **not opened again**.
  - **What is cached:** unreadable files are cached as unreadable; a vanished file is evicted.
  - **Invalidation:** a policy version (`embedded-tags-v1`) invalidates everything when the rules change.
  - **Crashes:** the file is written only at the end of a run, so a crash mid-run keeps the previous cache.

## 5. Tests and acceptance

| Layer | Coverage |
|---|---|
| **Core specs** | A01–A12: agree (MP3 and FLAC), merged ID, contradiction, the copy's own release artist (Various Artists on compilations), malformed IDs and length mismatches, untagged files, corrupt files and storage failures, short tracks, review downgrades, verified-both, weakest-evidence propagation, a small candidate fraction |
| **Disk specs** | The inspector on real files: cache hits, mtime and size invalidation, read budget, a **frozen read** (returns within the deadline, latches stuck, then no further calls), a corrupt or vanished file, a reader exception, an interrupted run, a policy change |
| **Real stock daemon (M25 lanes)** | Fixture copies with full tags, without tags, with a wrong recording ID and corrupt. Checked: off by default (nothing read); on, the exact states and review downgrades; verified actionable equals the two EP copies; the second run is all cache hits; one changed mtime gives exactly one re-read; library, database and settings are unchanged. On **kernel CIFS** with the server frozen there are no contradictions and the command still completes. |
| **Native Lidarr** | The Core inventory with the new evidence types compiles and runs inside Lidarr's test project |
| **Research** | `fpcalc` on the synthetic variants (§3) |
