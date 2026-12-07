#!/usr/bin/env python3
"""M31b-2 RESEARCH (decoder isolation): what files and sockets does the PINNED fpcalc touch for hostile local inputs?

Run inside a DISPOSABLE Linux container with ffmpeg, strace and python3 (see m31b2-decoder-isolation.yml). Everything is
synthetic. Each case stages fixtures in a fresh directory and runs
    strace -f -qq -e trace=open,openat,openat2,socket,connect,execve,readlink fpcalc -raw -json -length 120 -ignore-errors <input>
then reports every path opened (other than the runtime's own) and every socket/connect/execve.

Cases:
  baseline-*         plain FLAC / MP3 / WAV / M4A
  mislabelled-*      content of one container named as another (probing decides, not the extension)
  mov-dref-sibling   a MOV whose audio track's data reference (QuickTime 'alis' dref) points at a SIBLING file in the
                     same directory (nlvl_from=1) - the demuxer's documented relative-reference behaviour
  mov-dref-parent    the same, one level up (nlvl_from=2)
  mov-dref-dotdot    a '..' path component
  image2-pattern     an input whose NAME contains a printf pattern (image2 demuxer sequence expansion)
  url-text           a text file of URLs named .mp3 (no network protocols should exist)
  forced-format      -format mp3 on a MOV input (does forced demuxer selection constrain probing?)

Usage: fpcalc_decoder_isolation.py <fpcalc> <workdir> <report.md> <report.json>
"""
from __future__ import annotations

import hashlib
import json
import os
import re
import shutil
import struct
import subprocess
import sys
from pathlib import Path

RUNTIME = re.compile(r"^/(etc|lib|lib64|usr|proc|sys|dev)/")


def run(cmd, **kw):
    return subprocess.run(cmd, capture_output=True, text=True, **kw)


def synth_wav(path: Path, seconds: int = 30, freq: float = 440.0) -> None:
    run(["ffmpeg", "-y", "-v", "error", "-f", "lavfi", "-i", f"sine=frequency={freq}:duration={seconds}:sample_rate=44100",
         "-f", "lavfi", "-i", f"anoisesrc=d={seconds}:c=pink:a=0.05", "-filter_complex", "amix=inputs=2", "-ac", "2", str(path)], check=True)


def encode(src: Path, dst: Path, *codec: str) -> None:
    run(["ffmpeg", "-y", "-v", "error", "-i", str(src), *codec, str(dst)], check=True)


# ---- minimal ISO-BMFF / QuickTime box editing --------------------------------------------------------------------
CONTAINERS = {b"moov", b"trak", b"mdia", b"minf", b"dinf", b"stbl", b"edts", b"udta"}


def parse(data: bytes, start: int = 0, end: int | None = None) -> list:
    end = len(data) if end is None else end
    boxes, i = [], start
    while i + 8 <= end:
        size, kind = struct.unpack(">I4s", data[i:i + 8])
        header = 8
        if size == 1:
            size = struct.unpack(">Q", data[i + 8:i + 16])[0]
            header = 16
        elif size == 0:
            size = end - i
        if kind in CONTAINERS:
            boxes.append([kind, parse(data, i + header, i + size)])
        elif kind == b"dref":
            boxes.append([kind, data[i + header:i + size]])
        else:
            boxes.append([kind, data[i + header:i + size]])
        i += size
    return boxes


def serialize(boxes: list) -> bytes:
    out = b""
    for kind, body in boxes:
        payload = serialize(body) if isinstance(body, list) else body
        out += struct.pack(">I4s", len(payload) + 8, kind) + payload
    return out


def alis_entry(path: str, nlvl_from: int, nlvl_to: int) -> bytes:
    """A QuickTime 'alis' data-reference entry in the layout FFmpeg's mov_read_dref() parses (flags 0 = external)."""
    filename = path.rsplit("/", 1)[-1].encode()
    rec = bytearray()
    rec += b"\0" * 10                                   # skipped
    vol = b"Volume"
    rec += bytes([len(vol)]) + vol.ljust(27, b"\0")     # volume name (len + 27)
    rec += b"\0" * 12                                   # skipped
    rec += bytes([min(len(filename), 63)]) + filename[:63].ljust(63, b"\0")
    rec += b"\0" * 16                                   # skipped
    rec += struct.pack(">HH", nlvl_from, nlvl_to)
    rec += b"\0" * 16                                   # skipped
    p = path.encode()
    if len(p) % 2:
        p += b"\0"
    rec += struct.pack(">HH", 2, len(path)) + p         # type 2: absolute path
    rec += struct.pack(">hH", -1, 0)                    # end
    body = b"\0\0\0\0" + bytes(rec)                     # version/flags 0 (NOT self-contained)
    return struct.pack(">I4s", len(body) + 8, b"alis") + body


def inject_dref(mov: bytes, entry: bytes) -> bytes:
    boxes = parse(mov)

    def walk(items):
        for box in items:
            if box[0] == b"dref":
                box[1] = b"\0\0\0\0" + struct.pack(">I", 1) + entry
            elif isinstance(box[1], list):
                walk(box[1])

    walk(boxes)
    # moov must stay AFTER mdat so sample offsets (stco) are unchanged by the larger moov.
    kinds = [b[0] for b in boxes]
    assert kinds.index(b"mdat") < kinds.index(b"moov"), kinds
    return serialize(boxes)


# ---- tracing --------------------------------------------------------------------------------------------------------
def trace(fpcalc: str, workdir: Path, target: Path, extra: list[str] | None = None) -> dict:
    log = workdir / "strace.log"
    args = [fpcalc, "-raw", "-json", "-length", "120", "-ignore-errors", *(extra or []), str(target)]
    proc = run(["strace", "-f", "-qq", "-o", str(log), "-e", "trace=open,openat,openat2,socket,connect,execve,readlink", *args],
               cwd=str(workdir), timeout=60)
    opened, sockets, execs = set(), [], []
    for line in log.read_text(errors="replace").splitlines():
        m = re.search(r'open(?:at2?)?\([^"]*"([^"]+)"', line)
        if m and "= -1" not in line and not RUNTIME.match(m.group(1)):
            opened.add(m.group(1))
        if re.search(r"\b(socket|connect)\(", line):
            sockets.append(line.strip())
        if "execve(" in line:
            execs.append(line.strip())
    attempted = sorted({m.group(1) for line in log.read_text(errors="replace").splitlines()
                        for m in [re.search(r'open(?:at2?)?\([^"]*"([^"]+)"', line)] if m and not RUNTIME.match(m.group(1))})
    items = None
    try:
        items = len(json.loads(proc.stdout or "{}").get("fingerprint", []))
    except json.JSONDecodeError:
        pass
    return {"exit": proc.returncode, "items": items, "opened": sorted(opened), "attempted": attempted,
            "sockets": sockets, "execve": execs[1:], "stderr": proc.stderr.strip()[-200:]}


def main() -> int:
    fpcalc, work, report_md, report_json = sys.argv[1:5]
    work_dir = Path(work)
    shutil.rmtree(work_dir, ignore_errors=True)
    work_dir.mkdir(parents=True)
    version = run([fpcalc, "-version"]).stdout.strip()
    sha = hashlib.sha256(Path(fpcalc).read_bytes()).hexdigest()
    src = work_dir / "source.wav"
    synth_wav(src)
    other = work_dir / "other.wav"
    synth_wav(other, freq=660.0)

    cases: dict[str, dict] = {}

    def case(name: str, files: dict[str, bytes], target: str, extra: list[str] | None = None, parent_files: dict[str, bytes] | None = None):
        root = work_dir / name
        inner = root / "staging"
        inner.mkdir(parents=True)
        for fname, data in (parent_files or {}).items():
            (root / fname).write_bytes(data)
        for fname, data in files.items():
            (inner / fname).write_bytes(data)
        result = trace(fpcalc, inner, inner / target, extra)
        result["target"] = target
        result["outsideTarget"] = [p for p in result["opened"] if Path(p).name != target]
        cases[name] = result
        print(name, json.dumps(result)[:400], flush=True)

    flac, mp3, m4a, mov = (work_dir / n for n in ("a.flac", "a.mp3", "a.m4a", "a.mov"))
    encode(src, flac, "-c:a", "flac")
    encode(src, mp3, "-c:a", "libmp3lame", "-b:a", "192k")
    encode(src, m4a, "-c:a", "aac", "-b:a", "128k")
    encode(src, mov, "-c:a", "pcm_s16le", "-f", "mov")
    other_mov = work_dir / "other.mov"
    encode(other, other_mov, "-c:a", "pcm_s16le", "-f", "mov")

    for name, path in (("flac", flac), ("mp3", mp3), ("m4a", m4a), ("wav", src)):
        case(f"baseline-{name}", {"0123456789abcdef0123456789abcdef" + path.suffix: path.read_bytes()}, "0123456789abcdef0123456789abcdef" + path.suffix)
    case("mislabelled-mp3-as-flac", {"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.flac": mp3.read_bytes()}, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.flac")
    case("mislabelled-mov-as-mp3", {"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.mp3": mov.read_bytes()}, "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.mp3")

    target_name = "cccccccccccccccccccccccccccccccc.m4a"
    sibling = "dddddddddddddddddddddddddddddddd.m4a"
    hostile = inject_dref(mov.read_bytes(), alis_entry("/Volume/staging/" + sibling, 1, 1))
    case("mov-dref-sibling", {target_name: hostile, sibling: other_mov.read_bytes()}, target_name)
    hostile_parent = inject_dref(mov.read_bytes(), alis_entry("/Volume/x/secret.mov", 2, 1))
    case("mov-dref-parent", {target_name: hostile_parent}, target_name, parent_files={"secret.mov": other_mov.read_bytes()})
    hostile_dotdot = inject_dref(mov.read_bytes(), alis_entry("/Volume/staging/../secret.mov", 1, 2))
    case("mov-dref-dotdot", {target_name: hostile_dotdot}, target_name, parent_files={"secret.mov": other_mov.read_bytes()})
    case("forced-format-mp3-on-mov", {target_name: hostile}, target_name, extra=["-format", "mp3"])
    case("image2-pattern", {"img%03d.wav": src.read_bytes(), "img001.wav": src.read_bytes()}, "img%03d.wav")
    case("url-text", {"eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee.mp3": b"#EXTM3U\nhttp://127.0.0.1:9/x.mp3\nfile:///etc/passwd\nconcat:/etc/passwd\n"},
         "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee.mp3")

    # Forced demuxer selection (-format): does the matching format decode identically, and a mismatching one refuse?
    ogg = work_dir / "a.ogg"
    encode(src, ogg, "-c:a", "libvorbis")
    forced = {}
    for path, right, wrong in ((flac, "flac", "mp3"), (mp3, "mp3", "flac"), (src, "wav", "flac"), (m4a, "mov", "mp3"), (ogg, "ogg", "flac")):
        name = "ffffffffffffffffffffffffffffffff" + path.suffix
        d = work_dir / ("forced-" + path.suffix.strip("."))
        d.mkdir()
        (d / name).write_bytes(path.read_bytes())
        probe = trace(fpcalc, d, d / name)
        ok = trace(fpcalc, d, d / name, ["-format", right])
        bad = trace(fpcalc, d, d / name, ["-format", wrong])
        forced[path.suffix] = {"probed": probe["items"], "forcedRight": ok["items"], "forcedRightExit": ok["exit"], "forcedWrongExit": bad["exit"], "forcedWrongItems": bad["items"]}
        print("forced", path.suffix, forced[path.suffix], flush=True)

    result = {"fpcalc": version, "sha256": sha, "cases": cases, "forcedFormat": forced}
    Path(report_json).write_text(json.dumps(result, indent=1))
    lines = [f"Decoder isolation trace for `{version}` (sha256 `{sha}`), synthetic inputs, strace in a disposable container.", "",
             "| Case | Exit | Items | Files opened besides the input | Sockets / execve |", "|---|---|---|---|---|"]
    for name, r in cases.items():
        lines.append(f"| {name} | {r['exit']} | {r['items']} | {', '.join(r['outsideTarget']) or '-'} | {len(r['sockets'])} / {len(r['execve'])} |")
    lines += ["", "| Input | Probed items | `-format` matching: exit / items | `-format` mismatching: exit / items |", "|---|---|---|---|"]
    for suffix, f in forced.items():
        lines.append(f"| {suffix} | {f['probed']} | {f['forcedRightExit']} / {f['forcedRight']} | {f['forcedWrongExit']} / {f['forcedWrongItems']} |")
    Path(report_md).write_text("\n".join(lines) + "\n")
    print("\n".join(lines))

    # Assertions (CI): any of these would invalidate the local-only conclusion for this binary.
    problems = []
    for name, r in cases.items():
        if r["sockets"]:
            problems.append(f"{name}: socket/connect syscalls {r['sockets'][:2]}")
        if r["execve"]:
            problems.append(f"{name}: started a process {r['execve'][:2]}")
        if r["outsideTarget"] or any(Path(p).name != r["target"] for p in r["attempted"]):
            problems.append(f"{name}: touched other files {r['attempted']}")
    for name in ("mov-dref-sibling", "mov-dref-parent", "mov-dref-dotdot"):
        if cases[name]["items"]:
            problems.append(f"{name}: decoded audio through an external reference")
    for suffix, f in forced.items():
        if f["forcedRight"] != f["probed"] or f["forcedWrongExit"] == 0:
            problems.append(f"forced {suffix}: {f}")
    print("DECODER_ISOLATION_OK" if not problems else "DECODER_ISOLATION_PROBLEMS\n" + "\n".join(problems))
    return 0 if not problems else 1


if __name__ == "__main__":
    sys.exit(main())
