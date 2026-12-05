#!/usr/bin/env python3
"""M31b RESEARCH ONLY (CI): how does Chromaprint (stock Lidarr's own bundled fpcalc) behave on controlled variants?

All audio is SYNTHESISED here (seeded additive "songs" with chords, melody and percussion); no real recording is used,
so results show the tool's behaviour on controlled transformations, not accuracy on real music. Variants of one base
song: lossless/lossy encodes, remaster-style processing, radio edit, shortened intro, remix (tempo + arrangement),
re-performed "live" take, alternate take, a different song, prepended silence, and truncations (first 30 s / 60 s).

Each file is fingerprinted with `fpcalc -raw -json` (default 120 s analysis window, as stock uses) and, separately,
the whole file (`-length 0`). Raw fingerprints are compared at the best alignment (+/- 12 s) by bit error rate (BER);
similarity = 1 - BER. Unrelated audio sits near 0.5 BER.

Usage: fingerprint_research.py <fpcalc> <ffmpeg> <workdir> <report.md> <report.json>
"""
from __future__ import annotations

import json
import subprocess
import sys
import wave
from pathlib import Path

import numpy as np

RATE = 44100


def synth(seed: int, seconds: float = 180, tempo: float = 120.0, jitter_ms: float = 0.0, timbre: int = 0, extra_drums: bool = False,
          performance_seed: int | None = None) -> np.ndarray:
    """A deterministic 'song': a 4-chord loop, a seeded melody, bass and drums. Same seed = same composition."""
    comp = np.random.default_rng(seed)
    perf = np.random.default_rng(performance_seed if performance_seed is not None else seed + 1000)
    n = int(seconds * RATE)
    out = np.zeros(n, dtype=np.float64)
    beat = 60.0 / tempo
    roots = comp.choice([0, 2, 3, 5, 7, 8, 10], size=4, replace=False) + 45
    melody = comp.integers(0, 12, size=512)
    harmonics = [(1.0, 0.5, 0.25, 0.12), (1.0, 0.2, 0.6, 0.05), (1.0, 0.7, 0.1, 0.3)][timbre]

    def tone(freq: float, start: float, length: float, amp: float) -> None:
        s = int((start + perf.normal(0, jitter_ms / 1000.0) if jitter_ms else start) * RATE)
        if s < 0 or s >= n:
            return
        e = min(n, s + int(length * RATE))
        t = np.arange(e - s) / RATE
        env = np.minimum(1.0, t * 40) * np.exp(-t * 3.0)
        wavef = sum(h * np.sin(2 * np.pi * freq * (k + 1) * t) for k, h in enumerate(harmonics))
        out[s:e] += amp * env * wavef

    beats = int(seconds / beat)
    for b in range(beats):
        chord = roots[(b // 8) % 4]
        start = b * beat
        if b % 2 == 0:
            for interval in (0, 4, 7):
                tone(440.0 * 2 ** ((chord + interval - 69) / 12), start, beat * 2, 0.08)
        tone(440.0 * 2 ** ((chord - 12 - 69) / 12), start, beat, 0.12)
        tone(440.0 * 2 ** ((chord + 12 + melody[b % len(melody)] - 69) / 12), start, beat * 0.9, 0.10)
        k = int(start * RATE)
        if k < n:  # kick on every beat, noise snare on 2 and 4
            length = min(n - k, int(0.12 * RATE))
            t = np.arange(length) / RATE
            out[k:k + length] += 0.3 * np.sin(2 * np.pi * 55 * t) * np.exp(-t * 30)
            if b % 2 == 1:
                out[k:k + length] += 0.08 * perf.normal(0, 1, length) * np.exp(-t * 25)
            if extra_drums:
                h = int((start + beat / 2) * RATE)
                if h < n:
                    hl = min(n - h, int(0.05 * RATE))
                    out[h:h + hl] += 0.06 * perf.normal(0, 1, hl) * np.exp(-np.arange(hl) / RATE * 60)
    return out / max(1e-9, np.max(np.abs(out))) * 0.7


def write_wav(path: Path, samples: np.ndarray) -> None:
    data = (np.clip(samples, -1, 1) * 32000).astype("<i2")
    with wave.open(str(path), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(RATE)
        w.writeframes(data.tobytes())


def remaster(x: np.ndarray, strength: float) -> np.ndarray:
    """EQ (low/high shelf), soft-knee limiting and loudness raise: what a remaster typically does to the signal."""
    low = np.convolve(x, np.ones(64) / 64, mode="same")
    high = x - np.convolve(x, np.ones(8) / 8, mode="same")
    y = x + 0.35 * strength * low + 0.5 * strength * high
    y = np.tanh(y * (1.0 + 1.5 * strength)) / np.tanh(1.0 + 1.5 * strength)
    return y / max(1e-9, np.max(np.abs(y))) * 0.95


def cut(x: np.ndarray, start: float, end: float) -> np.ndarray:
    a, b, fade = int(start * RATE), int(end * RATE), int(0.05 * RATE)
    head, tail = x[:a].copy(), x[b:].copy()
    head[-fade:] *= np.linspace(1, 0, fade)
    tail[:fade] *= np.linspace(0, 1, fade)
    return np.concatenate([head, tail])


def run(cmd: list[str]) -> str:
    return subprocess.run(cmd, check=True, capture_output=True, text=True).stdout


def fingerprint(fpcalc: str, path: Path, length: int) -> tuple[list[int], float]:
    data = json.loads(run([fpcalc, "-raw", "-json", "-length", str(length), str(path)]))
    return [int(v) & 0xFFFFFFFF for v in data["fingerprint"]], float(data["duration"])


def similarity(a: list[int], b: list[int], max_offset: int = 100, min_overlap: int = 40) -> tuple[float, int, int]:
    """Best-alignment similarity (1 - bit error rate) over +/- max_offset items (~8 items per second)."""
    best = (0.0, 0, 0)
    A = np.array(a, dtype=np.uint32)
    B = np.array(b, dtype=np.uint32)
    for off in range(-max_offset, max_offset + 1):
        if off >= 0:
            x, y = A[off:], B[:len(A) - off]
        else:
            x, y = A[:len(A) + off], B[-off:]
        m = min(len(x), len(y))
        if m < min_overlap:
            continue
        diff = np.bitwise_xor(x[:m], y[:m])
        bits = np.unpackbits(diff.view(np.uint8)).sum()
        sim = 1.0 - bits / (32.0 * m)
        if sim > best[0]:
            best = (float(sim), off, m)
    return best


def main() -> int:
    fpcalc, ffmpeg, work, report_md, report_json = sys.argv[1:6]
    work_dir = Path(work)
    work_dir.mkdir(parents=True, exist_ok=True)
    version = run([fpcalc, "-version"]).strip()
    base = synth(1)
    variants: dict[str, tuple[str, np.ndarray | None, list[str]]] = {
        "base (WAV source)": ("Reference", base, []),
        "FLAC encode": ("Same recording, lossless", base, ["-c:a", "flac"]),
        "MP3 320k": ("Same recording, lossy", base, ["-c:a", "libmp3lame", "-b:a", "320k"]),
        "MP3 128k": ("Same recording, lossy", base, ["-c:a", "libmp3lame", "-b:a", "128k"]),
        "MP3 V5 (VBR)": ("Same recording, lossy", base, ["-c:a", "libmp3lame", "-q:a", "5"]),
        "remaster (light)": ("Same recording, remastered", remaster(base, 0.5), ["-c:a", "flac"]),
        "remaster (heavy, loudness war)": ("Same recording, remastered", remaster(base, 1.5), ["-c:a", "flac"]),
        "2 s silence prepended": ("Same recording, offset", np.concatenate([np.zeros(2 * RATE), base]), ["-c:a", "flac"]),
        "radio edit (40 s removed at 60-100 s)": ("Different edit", cut(base, 60, 100), ["-c:a", "flac"]),
        "shortened intro (first 20 s removed)": ("Different edit", base[20 * RATE:], ["-c:a", "flac"]),
        "remix (+6% tempo, extra percussion)": ("Different recording", synth(1, tempo=127.2, extra_drums=True), ["-c:a", "flac"]),
        "re-performed 'live' (timing jitter, timbre, tempo -3%)": ("Different recording", synth(1, tempo=116.4, jitter_ms=25, timbre=1, performance_seed=77), ["-c:a", "flac"]),
        "alternate take (same arrangement, new performance)": ("Different recording", synth(1, jitter_ms=15, performance_seed=55), ["-c:a", "flac"]),
        "different song": ("Different song", synth(2), ["-c:a", "flac"]),
        "first 60 s only": ("Same recording, truncated", base[:60 * RATE], ["-c:a", "flac"]),
        "first 30 s only": ("Same recording, truncated", base[:30 * RATE], ["-c:a", "flac"]),
    }

    files: dict[str, Path] = {}
    for i, (name, (_, samples, codec)) in enumerate(variants.items()):
        wav = work_dir / f"v{i:02d}.wav"
        write_wav(wav, samples)
        if codec:
            ext = ".flac" if "flac" in codec else ".mp3"
            enc = work_dir / f"v{i:02d}{ext}"
            subprocess.run([ffmpeg, "-y", "-loglevel", "error", "-i", str(wav), *codec, str(enc)], check=True)
            files[name] = enc
        else:
            files[name] = wav

    rows = []
    ref120, _ = fingerprint(fpcalc, files["base (WAV source)"], 120)
    reffull, _ = fingerprint(fpcalc, files["base (WAV source)"], 0)
    for name, path in files.items():
        if name == "base (WAV source)":
            continue
        fp120, duration = fingerprint(fpcalc, path, 120)
        fpfull, _ = fingerprint(fpcalc, path, 0)
        s120, off120, n120 = similarity(ref120, fp120)
        sfull, offfull, nfull = similarity(reffull, fpfull)
        rows.append({"variant": name, "relation": variants[name][0], "durationS": round(duration, 1), "bytes": path.stat().st_size,
                     "similarity120": round(s120, 3), "offsetItems120": off120, "overlapItems120": n120,
                     "similarityFull": round(sfull, 3), "offsetItemsFull": offfull, "overlapItemsFull": nfull})
        print(json.dumps(rows[-1]), flush=True)

    Path(report_json).write_text(json.dumps({"fpcalc": version, "note": "synthetic audio only", "rows": rows}, indent=1))
    lines = [f"Chromaprint research with stock Lidarr's bundled `{version}` (synthetic audio only).", "",
             "| Variant | Relation | Length | Similarity, first 120 s | Similarity, whole file |", "|---|---|---|---|---|"]
    for r in rows:
        lines.append(f"| {r['variant']} | {r['relation']} | {r['durationS']} s | {r['similarity120']:.3f} (offset {r['offsetItems120']}) | {r['similarityFull']:.3f} (offset {r['offsetItemsFull']}) |")
    Path(report_md).write_text("\n".join(lines) + "\n")
    print("\n".join(lines))
    return 0


if __name__ == "__main__":
    sys.exit(main())
