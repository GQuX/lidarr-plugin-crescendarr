#!/usr/bin/env python3
"""M31b-2 RESEARCH ONLY (CI): calibrate a staged-prefix acceptance rule for the PINNED fpcalc (Lidarr 3.1.6.5079 bundle).

Question: given a prefix of an audio file (what M31b-2 would stage), how do we know it held enough decodable audio for
the requested window? fpcalc's JSON "duration" comes from the reader's reported media duration (container or header
metadata), not from a count of decoded samples, so it is NOT used. Instead this measures the raw fingerprint ITEM COUNT
against the audio that really decodes ("decodable seconds", counted by decoding the same bytes with ffmpeg to PCM).

Cases (all audio synthesised here; no real recording):
- formats: FLAC, FLAC with a 4+ MiB front-loaded picture, MP3 CBR 320, MP3 VBR V0 and V5 (Xing header), Ogg Vorbis,
  Opus, AAC in M4A (moov at end, and +faststart), ALAC in M4A;
- truncated prefixes at many byte fractions;
- corrupted audio (64 KiB of noise overwritten inside the window);
- tracks shorter than the 120 s window (20, 45, 90, 119 s) and slightly longer (130 s).

Usage: fingerprint_calibration.py <fpcalc> <ffmpeg> <workdir> <report.md> <report.json>
"""
from __future__ import annotations

import json
import math
import random
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from fingerprint_research import RATE, similarity, synth, write_wav  # noqa: E402

WINDOW = 120
FORMATS = {
    "flac": (".flac", ["-c:a", "flac"]),
    "flac+4MiB-picture": (".flac", ["-c:a", "flac"]),
    "mp3-cbr320": (".mp3", ["-c:a", "libmp3lame", "-b:a", "320k"]),
    "mp3-vbr-v0": (".mp3", ["-c:a", "libmp3lame", "-q:a", "0"]),
    "mp3-vbr-v5": (".mp3", ["-c:a", "libmp3lame", "-q:a", "5"]),
    "ogg-vorbis": (".ogg", ["-c:a", "libvorbis", "-q:a", "5"]),
    "opus": (".opus", ["-c:a", "libopus", "-b:a", "128k"]),
    "m4a-aac-moov-end": (".m4a", ["-c:a", "aac", "-b:a", "192k"]),
    "m4a-aac-faststart": (".m4a", ["-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart"]),
    "m4a-alac": (".m4a", ["-c:a", "alac"]),
}
FRACTIONS = [0.05, 0.1, 0.2, 0.3, 0.4, 0.45, 0.48, 0.5, 0.52, 0.55, 0.6, 0.75, 1.0]


def run(cmd: list[str], check: bool = True) -> subprocess.CompletedProcess:
    return subprocess.run(cmd, check=check, capture_output=True)


def fpcalc(fp: str, path: Path, length: int = WINDOW) -> dict:
    """Same arguments M31b-2 would use. Returns items, the JSON duration and the exit code; never raises."""
    p = run([fp, "-raw", "-json", "-algorithm", "2", "-length", str(length), "-ignore-errors", str(path)], check=False)
    try:
        data = json.loads(p.stdout.decode() or "{}")
    except json.JSONDecodeError:
        data = {}
    items = [int(v) & 0xFFFFFFFF for v in data.get("fingerprint", [])]
    return {"exit": p.returncode, "items": items, "jsonDuration": data.get("duration"), "stderr": p.stderr.decode()[-200:]}


def decodable_seconds(ffmpeg: str, path: Path) -> float:
    """Audio that really decodes from these bytes (errors ignored), as fpcalc's reader would see it."""
    p = run([ffmpeg, "-v", "quiet", "-err_detect", "ignore_err", "-i", str(path), "-f", "s16le", "-ac", "1", "-ar", "11025", "-"], check=False)
    return len(p.stdout) / 2 / 11025.0


def encode(ffmpeg: str, wav: Path, out: Path, codec: list[str], picture: Path | None) -> None:
    if picture is None:
        run([ffmpeg, "-y", "-v", "error", "-i", str(wav), *codec, str(out)])
    else:
        run([ffmpeg, "-y", "-v", "error", "-i", str(wav), "-i", str(picture), "-map", "0:a", "-map", "1:v", "-c:v", "png",
             "-disposition:v", "attached_pic", *codec, str(out)])


def main() -> int:
    fp, ffmpeg, work, report_md, report_json = sys.argv[1:6]
    work_dir = Path(work)
    work_dir.mkdir(parents=True, exist_ok=True)
    version = run([fp, "-version"]).stdout.decode().strip()
    picture = work_dir / "cover.png"
    run([ffmpeg, "-y", "-v", "error", "-f", "lavfi", "-i", "nullsrc=s=1400x1400,geq=random(1)*255:random(1)*255:random(1)*255",
         "-frames:v", "1", str(picture)])

    rows: list[dict] = []
    lengths = {"240 s": 240, "130 s": 130, "119 s": 119, "90 s": 90, "45 s": 45, "20 s": 20}
    for label, seconds in lengths.items():
        wav = work_dir / f"src-{seconds}.wav"
        write_wav(wav, synth(1, seconds=seconds))
        formats = FORMATS if seconds == 240 else {k: FORMATS[k] for k in ("flac", "mp3-vbr-v0", "m4a-aac-moov-end")}
        for name, (ext, codec) in formats.items():
            src = work_dir / f"{name}-{seconds}{ext}"
            encode(ffmpeg, wav, src, codec, picture if "picture" in name else None)
            full_bytes = src.read_bytes()
            reference = fpcalc(fp, src)
            true_full = decodable_seconds(ffmpeg, src)
            fractions = FRACTIONS if seconds == 240 else [1.0]
            for fraction in fractions:
                prefix = work_dir / f"cut{ext}"
                prefix.write_bytes(full_bytes[: max(1, int(len(full_bytes) * fraction))])
                got = fpcalc(fp, prefix)
                dec = decodable_seconds(ffmpeg, prefix)
                sim = similarity(reference["items"], got["items"], max_offset=4, min_overlap=8)[0] if got["items"] and reference["items"] else None
                rows.append({"track": label, "format": name, "case": f"prefix {fraction:.0%}", "bytes": prefix.stat().st_size,
                             "trackSeconds": round(true_full, 2), "decodableSeconds": round(dec, 2), "jsonDuration": got["jsonDuration"],
                             "items": len(got["items"]), "exit": got["exit"], "similarityToFull": None if sim is None else round(sim, 4)})
            if seconds == 240 and name in ("flac", "mp3-vbr-v0", "mp3-cbr320", "ogg-vorbis"):
                for where in (0.15, 0.3):
                    damaged = bytearray(full_bytes)
                    start = int(len(damaged) * where)
                    rnd = random.Random(7)
                    damaged[start:start + 65536] = bytes(rnd.getrandbits(8) for _ in range(65536))
                    bad = work_dir / f"bad{ext}"
                    bad.write_bytes(bytes(damaged))
                    got = fpcalc(fp, bad)
                    sim = similarity(reference["items"], got["items"], max_offset=8, min_overlap=8)[0] if got["items"] else None
                    rows.append({"track": label, "format": name, "case": f"64 KiB noise at {where:.0%}", "bytes": len(damaged),
                                 "trackSeconds": round(true_full, 2), "decodableSeconds": round(decodable_seconds(ffmpeg, bad), 2),
                                 "jsonDuration": got["jsonDuration"], "items": len(got["items"]), "exit": got["exit"],
                                 "similarityToFull": None if sim is None else round(sim, 4)})
            print(f"{label} {name}: full items={len(reference['items'])} json={reference['jsonDuration']} decodable={true_full:.1f}", flush=True)

    # Fit items ~ a * min(window, decodable) - b on clean, complete-enough rows; report how each case sits against it.
    clean = [r for r in rows if r["case"].startswith("prefix") and r["items"] > 0 and r["decodableSeconds"] > 5]
    xs = [min(WINDOW, r["decodableSeconds"]) for r in clean]
    ys = [r["items"] for r in clean]
    n = len(xs)
    mx, my = sum(xs) / n, sum(ys) / n
    a = sum((x - mx) * (y - my) for x, y in zip(xs, ys)) / sum((x - mx) ** 2 for x in xs)
    b = a * mx - my
    for r in rows:
        expected_from_track = a * min(WINDOW, r["trackSeconds"]) - b
        r["coverage"] = round(r["items"] / expected_from_track, 4) if expected_from_track > 0 else None
        r["jsonVsDecodable"] = None if r["jsonDuration"] is None else round(float(r["jsonDuration"]) - r["decodableSeconds"], 1)

    result = {"fpcalc": version, "window": WINDOW, "fit": {"itemsPerSecond": round(a, 4), "offsetItems": round(b, 2)}, "rows": rows}
    Path(report_json).write_text(json.dumps(result, indent=1))
    lines = [f"Prefix calibration for `{version}` (synthetic audio). Fit: items = {a:.4f} x min(120, decodable s) - {b:.2f}.", "",
             "Coverage = items / expected items for min(120 s, the TRACK's full length) (what a staged prefix must reach).", "",
             "| Track | Format | Case | Decodable s | fpcalc JSON duration | Items | Coverage | Similarity to full |", "|---|---|---|---|---|---|---|---|"]
    for r in rows:
        lines.append(f"| {r['track']} | {r['format']} | {r['case']} | {r['decodableSeconds']} | {r['jsonDuration']} | {r['items']} | "
                     f"{r['coverage']} | {r['similarityToFull']} |")
    Path(report_md).write_text("\n".join(lines) + "\n")
    print("\n".join(lines))
    return 0


if __name__ == "__main__":
    sys.exit(main())
