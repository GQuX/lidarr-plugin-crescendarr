#!/usr/bin/env python3
"""M31b-2 Phase 5: build the SYNTHETIC fingerprint corpus the pure comparison specs use (deterministic, committed).

Every variant is synthesised (no real music), encoded with ffmpeg, then fingerprinted by the PINNED fpcalc with exactly the
arguments the runner uses (-raw -json -algorithm 2 -length 120 -ignore-errors, plus the forced -format). Output: one JSON
file with, per variant, its relation to the reference, the catalog-style duration, the fpcalc duration and the raw items
as base64 little-endian uint32. Committed under tests/Crescendarr.Core.Spec/Fixtures so Core tests need no fpcalc.

Usage: fingerprint_corpus.py <fpcalc> <workdir> <out.json>
"""
from __future__ import annotations

import base64
import hashlib
import json
import struct
import subprocess
import sys
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parent))
from fingerprint_research import RATE, remaster, synth, write_wav  # noqa: E402


def run(cmd):
    return subprocess.run(cmd, check=True, capture_output=True, text=True).stdout


def resample_wav(src: Path, dst: Path, rate: int) -> None:
    run(["ffmpeg", "-y", "-v", "error", "-i", str(src), "-ar", str(rate), str(dst)])


def fingerprint(fpcalc: str, path: Path, fmt: str) -> tuple[list[int], float]:
    data = json.loads(run([fpcalc, "-raw", "-json", "-algorithm", "2", "-length", "120", "-ignore-errors", "-format", fmt, str(path)]))
    return [int(v) & 0xFFFFFFFF for v in data["fingerprint"]], float(data["duration"])


def main() -> int:
    fpcalc, work, out = sys.argv[1:4]
    w = Path(work)
    w.mkdir(parents=True, exist_ok=True)
    base = synth(1, seconds=200)
    variants: dict[str, tuple[str, np.ndarray | None, list[str], str]] = {}

    def add(name, relation, samples, codec, fmt):
        variants[name] = (relation, samples, codec, fmt)

    add("reference-flac", "reference", base, ["-c:a", "flac"], "flac")
    add("mp3-320", "same-master-encode", base, ["-c:a", "libmp3lame", "-b:a", "320k"], "mp3")
    add("mp3-128", "same-master-encode", base, ["-c:a", "libmp3lame", "-b:a", "128k"], "mp3")
    add("mp3-v5", "same-master-encode", base, ["-c:a", "libmp3lame", "-q:a", "5"], "mp3")
    add("aac-m4a-128", "same-master-encode", base, ["-c:a", "aac", "-b:a", "128k"], "mov")
    add("ogg-q3", "same-master-encode", base, ["-c:a", "libvorbis", "-q:a", "3"], "ogg")
    add("rate-22050", "same-master-encode", None, ["-c:a", "flac", "-ar", "22050"], "flac")
    add("rate-48000", "same-master-encode", None, ["-c:a", "flac", "-ar", "48000"], "flac")
    add("gain-minus6db", "same-master-gain", base * 0.5, ["-c:a", "flac"], "flac")
    add("remaster-light", "remaster", remaster(base, 0.5), ["-c:a", "flac"], "flac")
    add("remaster-heavy", "remaster", remaster(base, 1.5), ["-c:a", "flac"], "flac")
    add("lead-silence-2s", "same-master-offset", np.concatenate([np.zeros(2 * RATE), base]), ["-c:a", "flac"], "flac")
    add("lead-silence-6s", "same-master-offset", np.concatenate([np.zeros(6 * RATE), base]), ["-c:a", "flac"], "flac")
    add("trail-silence-10s", "same-master-offset", np.concatenate([base, np.zeros(10 * RATE)]), ["-c:a", "flac"], "flac")
    add("alternate-take", "different-recording", synth(1, seconds=200, jitter_ms=15, performance_seed=55), ["-c:a", "flac"], "flac")
    add("live", "different-recording", synth(1, seconds=200, tempo=116.4, jitter_ms=25, timbre=1, performance_seed=77), ["-c:a", "flac"], "flac")
    add("remix", "different-recording", synth(1, seconds=200, tempo=127.2, extra_drums=True), ["-c:a", "flac"], "flac")
    radio = np.concatenate([base[: 60 * RATE], base[100 * RATE:]])
    add("radio-edit", "different-edit", radio, ["-c:a", "flac"], "flac")
    extended = np.concatenate([base[: 90 * RATE], base[30 * RATE: 90 * RATE], base[90 * RATE:]])
    add("extended-version", "different-edit", extended, ["-c:a", "flac"], "flac")
    add("intro-cut-20s", "different-edit", base[20 * RATE:], ["-c:a", "flac"], "flac")
    add("truncated-90s", "same-master-truncated", base[: 90 * RATE], ["-c:a", "flac"], "flac")
    corrupt = base.copy()
    rng = np.random.default_rng(9)
    corrupt[50 * RATE: 52 * RATE] = rng.normal(0, 0.5, 2 * RATE)
    add("localized-noise-2s", "same-master-damaged", corrupt, ["-c:a", "flac"], "flac")
    add("different-song", "different-song", synth(2, seconds=200), ["-c:a", "flac"], "flac")
    add("different-song-b", "different-song", synth(3, seconds=200, tempo=96.0), ["-c:a", "flac"], "flac")
    short = synth(4, seconds=20)
    add("short-20s", "short-reference", short, ["-c:a", "flac"], "flac")
    add("short-20s-mp3", "same-master-encode-short", short, ["-c:a", "libmp3lame", "-b:a", "192k"], "mp3")
    loop = np.tile(synth(5, seconds=8), 25)
    add("repeated-loop", "repetitive-reference", loop, ["-c:a", "flac"], "flac")
    add("repeated-loop-offset", "repetitive-same-master-offset", np.concatenate([np.zeros(3 * RATE), loop]), ["-c:a", "flac"], "flac")
    add("silence", "low-information", np.zeros(200 * RATE), ["-c:a", "flac"], "flac")
    t = np.arange(200 * RATE) / RATE
    add("pure-tone", "low-information", 0.3 * np.sin(2 * np.pi * 440 * t), ["-c:a", "flac"], "flac")

    entries = {}
    for name, (relation, samples, codec, fmt) in variants.items():
        wav = w / f"{name}.wav"
        write_wav(wav, base if samples is None else samples)
        ext = {"flac": ".flac", "mp3": ".mp3", "mov": ".m4a", "ogg": ".ogg"}[fmt]
        enc = w / f"{name}{ext}"
        run(["ffmpeg", "-y", "-v", "error", "-i", str(wav), *codec, str(enc)])
        items, duration = fingerprint(fpcalc, enc, fmt)
        samples_len = (base if samples is None else samples).shape[0] / RATE
        entries[name] = {"relation": relation, "catalogMs": int(round(samples_len * 1000)), "fpcalcDuration": duration, "items": len(items),
                         "raw": base64.b64encode(struct.pack(f"<{len(items)}I", *items)).decode()}
        print(name, relation, len(items), duration, flush=True)

    version = run([fpcalc, "-version"]).strip()
    sha = hashlib.sha256(Path(fpcalc).read_bytes()).hexdigest()
    Path(out).write_text(json.dumps({"fpcalc": version, "sha256": sha, "algorithm": 2, "window": 120, "note": "synthetic audio only",
                                     "variants": entries}, indent=1))
    return 0


if __name__ == "__main__":
    sys.exit(main())
