# M31b: opt-in audio identity evidence (technical plan and first increment)

**Status:** M31b-1 (embedded tags) in draft PR #77, corrected after review. M31b-2 (fingerprinting) is approved for planning and disposable implementation only, and starts after M31b-1 is reviewed (§2, §3).

> **Embedded-tag agreement verifies metadata consistency, not the audio waveform.** A tag-verified copy carries the catalog's recording ID in its tags; its audio has not been compared with anything. Audit-only, recommendation-only. Write-enabled stays **NO-GO**, and #72 and the other recovery blockers remain open.

## Problems found in the M31 plan before coding

1. **Release IDs differ legitimately.** Embedded *release* and *release-track* IDs differ between an album copy and a single copy of the same recording, so only the **recording** ID, and the release-artist ID of the copy's **own** album, can corroborate or contradict. M29's provisional rules compare release IDs and are therefore not reused as-is for library copies.
2. **A single "Verified" copy says little on its own.** "Tag-verified potential savings" (formerly "verified actionable") need **both** the redundant copy and the preferred copy to be tag-verified. They are **not** action-eligible: a separate *action-eligible* figure is always 0, so no number in the report reads as permission to delete.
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
- **Never actionable:** `ActionEligibility` stays `NotEligible`; the action-eligible space figure is always 0.
- **Truthful reports:** the JSON notice, the audio axis and the Markdown banner depend on the mode. With inspection off they say no audio file was opened; with embedded tags they say tags were read and that tags are metadata, not audio (`InventoryWording`, spec A13).

## 2. Libraries and runtime dependencies

| Need | Choice | Why |
|---|---|---|
| **Tag reading** (implemented) | Stock Lidarr's `AudioTag`, which uses TagLib. | No new dependency. Its constructor only reads (the tag regions and stream header, not the audio). The audit DLL references only its constructor and getters; `audit-scan` would flag a `Write…` call. |
| **Fingerprinting** (M31b-2, approved for planning and disposable implementation; not started) | The **`fpcalc` bundled in the official Lidarr 3.1.6.5079 runtime**: a static build with FFmpeg 4.4.1 inside, supporting `-raw`, `-length` and `-json`. It is the same binary stock uses. | No new dependency. Explicitly opt-in. Conditions: an exact validated executable path, no shell, fixed arguments, bounded stdout/stderr, a hard timeout, process-tree cleanup, care with processes stuck in kernel CIFS I/O, and **no replacement process while an earlier one is unresolved**. The audit-only DLL scan must allow exactly this capability, not process execution in general. No network requests, no AcoustID. |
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

**Provisional fingerprint bands for M31b-2** (starting hypotheses, **not final**; still only evidence, never authority). Before they become operational they must be tested against labelled **real** recordings on a disposable local copy (normal encodes, remasters, alternate takes, edits, remixes, live), never against the production NAS directly. Default window 120 s; opt-in whole-file comparison for ambiguous cases; cache keyed by algorithm, fpcalc version, analysis window and file identity.

| Similarity | Verdict |
|---|---|
| **≥ 0.95**, with the same recording ID and agreeing length | **corroborates** |
| **0.80–0.95** | **inconclusive**, never a contradiction: the remaster vs alternate-take zone |
| **< 0.80** for copies sharing one recording ID | **may send the recording to review**; it cannot prove which file is wrong |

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
  - **Deadlines:** 10 s per file and 120 s per run. Each wait is the **smaller** of 10 s and what is left of the run's budget, so a slow share cannot push a run past 120 s. A file cut short by the run budget is *not inspected* (not "storage unavailable"), the worker is not latched, and nothing else is queued behind the unfinished call; a later run starts nothing until it returns.
  - **Stuck latch:** an overrun latches the worker as stuck. The rest of the run and later runs issue **no** storage call until the blocked call returns.
  - **Unknown, not missing:** a frozen share yields `InspectionFailed`, never "missing".
- **Cache:** `crescendarr-audit/recordings/audio-evidence-cache.json`, stored in Lidarr AppData and never on the share.
  - **Key:** file ID, path, size and modification time; a stat validates the entry, so an unchanged file is **not opened again**.
  - **What is cached:** unreadable files are cached as unreadable; a vanished file is evicted.
  - **Invalidation:** a policy version (`embedded-tags-v1`) invalidates everything when the rules change.
  - **Crashes:** the file is written only at the end of a run, so a crash mid-run keeps the previous cache.
- **Size and modification-time race safeguards (M31b-1.1):**
  - **Before reading:** the file's size must equal **Lidarr's recorded size** (the size the inventory and M31a's probe used). If it differs, the tags are not read, the cache is not used, the entry is evicted, and the copy's availability is downgraded from `Available` to `SizeMismatch`.
  - **Cache hits** also require the cached size to equal Lidarr's record, not just the current stat.
  - **After reading:** the file is re-stat'ed. If it is confirmed gone (`Missing`), changed size (`SizeMismatch`) or changed modification time at the same size (`Unavailable`, i.e. not confirmed), the reading is discarded and not cached.
  - **Missing versus unknown:** "file not exists" is not proof of absence; access denied, I/O errors and disconnected or unmounted shares look the same to `FileInfo.Exists`. A file is **confirmed `Missing`** only when the OS reports *not found* for the file itself **and** its folder is reachable, lists without error and still holds other entries. Everything else is **unknown storage**:
    - a filesystem error or access denied;
    - an unreachable folder;
    - an empty folder (possibly an unmounted mount point);
    - a folder that can't be listed.

    Unknown storage gives `StorageUnavailable` and availability `Unavailable`. The cache entry is kept, the recording goes to review, and the copy claims no space.
  - **Effect:** the status is `Changed`, which maps to `InspectionFailed`, sending the recording to **review**. The copy claims no space of any kind. Counted as `copiesChangedDuringInspection`.

## 5. Tests and acceptance

| Layer | Coverage |
|---|---|
| **Core specs** | A01–A14: agree (MP3 and FLAC), merged ID, contradiction, the copy's own release artist (Various Artists on compilations), malformed IDs and length mismatches, untagged files, corrupt files and storage failures, short tracks, review downgrades, verified-both, weakest-evidence propagation, a small candidate fraction; mode-dependent report wording (A13); tag-verified potential savings never action-eligible (A14) |
| **Disk specs** | The inspector on real files: cache hits, mtime and size invalidation, read budget, a **frozen read** (returns within the deadline, latches stuck, then no further calls), a corrupt or vanished file, a reader exception, an interrupted run, a policy change; **the run's total deadline bounds every wait** (slow share and a read blocking past the budget: no overrun, no latch, nothing new started while unresolved) |
| **Real stock daemon (M25 lanes)** | Fixture copies with full tags, without tags, with a wrong recording ID and corrupt. Checked: off by default (nothing read); on, the exact states and review downgrades; tag-verified potential savings equal the two EP copies, action-eligible 0, report wording truthful in both modes; the second run is all cache hits; one changed mtime gives exactly one re-read; library, database and settings are unchanged. On **kernel CIFS** with the server frozen there are no contradictions and the command still completes. |
| **Native Lidarr** | The Core inventory with the new evidence types compiles and runs inside Lidarr's test project |
| **Research** | `fpcalc` on the synthetic variants (§3) |
