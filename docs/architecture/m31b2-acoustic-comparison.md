# M31b-2c: pure acoustic comparison engine (experimental)

**Status:** implemented as a pure Core component (`Crescendarr.Core.Recordings.AcousticComparison`), with no filesystem, network, process or Lidarr dependency. It is **not wired to any operational path**. Its thresholds are **experimental** and await real-audio validation (design §7.3).

## Calibration (only the pinned x64 binary may supply evidence)
- **Policy:** `chromaprint-1.5.1-alg2-x64-v1`, bound to fpcalc SHA-256 `085a1adf…`, algorithm 2, a 120 s window and raw items.
- **Expected items:** `round(8.080 × min(120, catalog s) − 21.7)`; acceptance is `items ≥ expected − 8`. Insufficient decoded audio is **NotCompared**, never Challenges.
- **Verified against the corpus:** every variant is within ±1 item of the formula (948 for full windows, 705 for 90 s, 140 for 20 s).
- **Uncalibrated builds:** arm64 and arm are **not** calibrated. Their samples are `NotCompared`.

## Algorithm
1. **Structural refusals (`NotCompared`):**
   - different recording IDs (**never** compared);
   - the same file;
   - an uncalibrated binary, policy, algorithm or window;
   - an empty or missing fingerprint;
   - a catalog duration under 10 s;
   - insufficient items;
   - **low-information** audio (fewer than 10 % distinct items, or under 1 changed bit per item: silence, steady tones).
2. **Alignment:** `1 − bit error rate` at the best offset within ±100 items (about 12 s). The overlap must be at least max(40, half the shorter fingerprint).
3. **Profile:** similarity in 81-item segments (about 10 s) at that offset.
4. **Ambiguous alignment:** if, **with a real peak (≥ 0.80)**, a clearly different offset scores within 0.02, the result is **Inconclusive** (repeated passages). Below the peak level every offset scores about 0.5, so ambiguity is not considered there.
5. **Verdicts (experimental bands):**

   | Condition | Verdict |
   |---|---|
   | ≥ 0.95 and catalog lengths within min(3 s, 10 %) | **Supports** (advisory) |
   | ≥ 0.95, lengths disagree | **Inconclusive** (edit or truncation after the window) |
   | < 0.80 and ≥ 70 % of segments < 0.80 | **Challenges** |
   | < 0.80 otherwise | **Inconclusive** (a localised difference) |
   | Between 0.80 and 0.95 | **Inconclusive** |

## Evidence policy (non-negotiable; enforced in `RecordingInventory`)
- **`Supports` is never read by the inventory.** It can't make anything redundant, preferred, verified or actionable (spec X05: the space figures, decisions and verdicts are identical with and without it).
- **`Challenges` only sends the recording to review** (`Undecided`). It can't select which copy is right, merge IDs, override metadata, add space, or make anything action-eligible. **Action-eligible stays 0.**

## Synthetic corpus
- **What it is:** `tests/Crescendarr.Core.Spec/Fixtures/acoustic-corpus-x64.json`, 30 variants. It was produced by `tools/experiments/fingerprint_corpus.py` with the pinned binary and the runner's exact arguments, including `-format`.
- **Determinism:** the Core specs use this committed corpus, so they're deterministic.
- **Regeneration check:** `m31b2c-acoustic-corpus.yml` regenerates the corpus with the CI runner's own ffmpeg (different encodes) and re-runs the specs on it.

**Verdicts against the reference** (committed corpus, x64):

| Variant (relation) | Similarity | Verdict |
|---|---|---|
| MP3 320/128/V5, AAC 128, Ogg q3, 22.05/48 kHz, −6 dB (same master) | 0.991–1.000 | Supports |
| Light remaster | 0.972 | Supports |
| Heavy remaster | 0.926 | Inconclusive |
| 2 s leading silence | 0.979 | Supports |
| 6 s leading silence | 0.937 | **Inconclusive** (false negative: partial-frame misalignment) |
| 10 s trailing silence | 1.000 | **Inconclusive** (catalog lengths differ by 10 s) |
| Alternate take | 0.869 | Inconclusive |
| Live re-performance | 0.621 | Challenges |
| Remix | 0.593 | Challenges |
| Radio edit (40 s cut at 60–100 s) | 0.773 | Inconclusive (localised) |
| Extended version | 0.878 | Inconclusive |
| Intro cut by 20 s | 0.701 | **Challenges** (an edit; edits are separate recordings in MusicBrainz practice, so review is appropriate) |
| Truncated to 90 s | 1.000 | Inconclusive (lengths differ) |
| 2 s of noise inside the window | 0.990 | Supports (same recording, damaged; advisory) |
| Different songs | 0.53–0.56 | Challenges |
| Silence, pure tone | – | NotCompared (low information) |
| 20 s track, FLAC vs MP3 | 1.000 | Supports |
| Looped material offset by 3 s | 0.977 | Inconclusive (ambiguous alignment) |

**Safety properties (asserted in X02 and X04):**
- **False Supports: 0**, across alternate take, live, remix, all edits, truncation and different songs.
- **False Challenges: 0** for clean encodes, gain, offsets, remasters and localised damage.

**Recorded false negatives** (same master, not supported): the 6 s offset, 10 s trailing silence, and the heavy remaster. They are Inconclusive, the safe direction.

**What the corpus can't show:** real music has different statistics (vocals, dynamics, long repeats). The bands stay experimental until the §7.3 validation on labelled real recordings.

## Not done here
- Wiring the engine into a scan (the orchestration increment, with a synthetic provider first).
- arm64 and arm calibration: they need a native arm host. That's possible with QEMU emulation in CI, but measurements under emulation must be validated before marking them calibrated.
