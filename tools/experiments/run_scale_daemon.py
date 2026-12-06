#!/usr/bin/env python3
"""Audit beta 2 scale validation on a REAL stock Lidarr daemon (disposable CI runner only).

The stock-seeded M25 "three-recordings" library (artist, albums, releases, tracks, track files and lyrics written by
Lidarr's OWN services through the test seeder) is cloned N times in the disposable SQLite database. Every MusicBrainz id
is remapped deterministically per clone, which keeps the fixture's overlap structure, and every clone file is a HARDLINK
to the real seeded file (same size, real tags, no extra disk). The beta 2 audit DLL then runs the recording inventory
inside the real Lidarr while this harness samples:
  - Lidarr's resident memory (/proc/<pid>/status VmRSS, every 0.25 s) and the peak;
  - API responsiveness (GET /api/v1/system/status latency, every 0.5 s), versus an idle baseline;
  - stock command responsiveness (a pushed RefreshMonitoredDownloads, queued to completed), versus an idle baseline;
  - the inventory's own database and total seconds, availability coverage and tag-cache counters over successive runs.

Usage: run_scale_daemon.py <lidarr-bin> <audit-dll-dir> <seeder-dll> <tracks> [runs]
Never point this at a real Lidarr: it rewrites the disposable database it creates.
"""
from __future__ import annotations

import json
import os
import re
import sqlite3
import statistics
import sys
import tempfile
import threading
import time
import uuid
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import run_disposable_m17 as m17  # noqa: E402
from run_disposable_m17 import Failure, check, note, status  # noqa: E402
from run_disposable_m18 import prepare  # noqa: E402
from run_disposable_m25 import boot, connect, state_dir  # noqa: E402

ORDER = ["ArtistMetadata", "Artists", "Albums", "AlbumReleases", "TrackFiles", "Tracks", "LyricFiles"]
FOREIGN_KEYS = {"ArtistMetadataId": "ArtistMetadata", "ArtistId": "Artists", "AlbumId": "Albums", "AlbumReleaseId": "AlbumReleases", "TrackFileId": "TrackFiles"}
NAMESPACE = uuid.UUID("6c1f5a52-7c0e-4b1e-9a51-3c5e1f0b2d11")


def clone(db: Path, library: Path, target_tracks: int) -> dict:
    """Clone the seeded rows until the database holds about `target_tracks` tracks. Returns counts."""
    con = sqlite3.connect(str(db))
    con.row_factory = sqlite3.Row
    try:
        template = {t: [dict(r) for r in con.execute(f'SELECT * FROM "{t}" ORDER BY "Id"')] for t in ORDER}
        columns = {t: [r[1] for r in con.execute(f'PRAGMA table_info("{t}")')] for t in ORDER}
        unique = {t: set() for t in ORDER}
        for t in ORDER:
            for index in con.execute(f'PRAGMA index_list("{t}")'):
                if index[2]:
                    unique[t].update(r[2] for r in con.execute(f'PRAGMA index_info("{index[1]}")'))
        per_clone = len(template["Tracks"])
        check(per_clone > 0 and template["TrackFiles"], "the stock-seeded template has tracks and files")
        clones = max(0, -(-target_tracks // per_clone) - 1)
        artist_paths = [a["Path"] for a in template["Artists"]]
        links = 0

        def foreign(k: int, value):
            return str(uuid.uuid5(NAMESPACE, f"{k}:{value}")) if value else value

        for k in range(1, clones + 1):
            ids = {t: {} for t in ORDER}
            for t in ORDER:
                for row in template[t]:
                    new = dict(row)
                    old_id = new.pop("Id")
                    for c in columns[t]:
                        v = new.get(c)
                        if c in FOREIGN_KEYS and isinstance(v, int) and v > 0:
                            new[c] = ids[FOREIGN_KEYS[c]].get(v, v)
                        elif c.startswith("Foreign") and c.endswith("Id") and isinstance(v, str):
                            new[c] = foreign(k, v)
                        elif c.startswith("OldForeign") and isinstance(v, str) and v.startswith("["):
                            new[c] = json.dumps([foreign(k, x) for x in json.loads(v)])
                        elif c == "Path" and isinstance(v, str):
                            for p in artist_paths:
                                if v == p or v.startswith(p.rstrip("/") + "/"):
                                    new[c] = p.rstrip("/") + f" {k:05d}" + v[len(p.rstrip("/")):]
                                    break
                        elif c in unique[t] and isinstance(v, str) and c not in ("Path",):
                            new[c] = f"{v} {k:05d}"
                    cols = ", ".join(f'"{c}"' for c in new)
                    cur = con.execute(f'INSERT INTO "{t}" ({cols}) VALUES ({", ".join("?" for _ in new)})', list(new.values()))
                    ids[t][old_id] = cur.lastrowid
                    if t == "TrackFiles":
                        source = Path(row["Path"])
                        target = Path(new["Path"])
                        target.parent.mkdir(parents=True, exist_ok=True)
                        if source.exists() and not target.exists():
                            os.link(source, target)
                            links += 1
            if k % 200 == 0:
                con.commit()
        con.commit()
        counts = {t: con.execute(f'SELECT COUNT(*) FROM "{t}"').fetchone()[0] for t in ORDER}
    finally:
        con.close()
    counts.update({"clones": clones, "perClone": per_clone, "hardlinks": links})
    note("SCALE_SEEDED " + json.dumps(counts))
    return counts


class Sampler(threading.Thread):
    def __init__(self, host, pid: int):
        super().__init__(daemon=True)
        self.host, self.pid = host, pid
        self.stop_event = threading.Event()
        self.rss: list[int] = []
        self.api: list[float] = []
        self.commands: list[float] = []

    def run(self) -> None:
        last_api = last_cmd = 0.0
        while not self.stop_event.is_set():
            try:
                for line in Path(f"/proc/{self.pid}/status").read_text().splitlines():
                    if line.startswith("VmRSS:"):
                        self.rss.append(int(line.split()[1]) * 1024)
            except OSError:
                pass
            now = time.monotonic()
            if now - last_api >= 0.5:
                last_api = now
                started = time.monotonic()
                try:
                    self.host.api("GET", "system/status")
                    self.api.append(time.monotonic() - started)
                except Failure:
                    self.api.append(float("inf"))
            if now - last_cmd >= 5:
                last_cmd = now
                started = time.monotonic()
                try:
                    result = self.host.command({"name": "RefreshMonitoredDownloads"}, deadline=120)
                    self.commands.append(time.monotonic() - started if status(result) == "completed" else float("inf"))
                except Failure:
                    self.commands.append(float("inf"))
            time.sleep(0.25)


def stats(values: list[float]) -> dict:
    finite = sorted(v for v in values if v != float("inf"))
    if not finite:
        return {"n": len(values), "failed": len(values)}
    return {"n": len(values), "failed": len(values) - len(finite), "median_ms": round(statistics.median(finite) * 1000, 1),
            "p95_ms": round(finite[min(len(finite) - 1, int(len(finite) * 0.95))] * 1000, 1), "max_ms": round(finite[-1] * 1000, 1)}


def measure(host, seconds: float) -> dict:
    sampler = Sampler(host, host.process.pid)
    sampler.start()
    time.sleep(seconds)
    sampler.stop_event.set()
    sampler.join()
    return {"rssMiB": round(max(sampler.rss) / 1048576, 1) if sampler.rss else None, "api": stats(sampler.api), "stockCommand": stats(sampler.commands)}


def run(bin_dir: Path, artifact: Path, seeder: Path, tracks: int, runs: int, base: Path) -> None:
    lane = prepare(bin_dir, artifact, seeder, base, "three-recordings")
    seeded = clone(lane.data / "lidarr.db", lane.base / "library", tracks)
    host = boot(lane)
    try:
        client = host.api("GET", "downloadclient")[0]
        connect(host, 1, [client["id"]], str(lane.watch), cycle=1440,
                extra={"recordingInventory": 1, "audioInspection": 1, "audioInspectionBudget": 100})
        idle = measure(host, 20)
        note("SCALE_IDLE " + json.dumps(idle))
        for i in range(1, runs + 1):
            sampler = Sampler(host, host.process.pid)
            sampler.start()
            start = len(host.text())
            began = time.monotonic()
            result = host.command({"name": "CrescendarrRecordingInventory", "reason": f"scale-{i}"}, deadline=3600)
            elapsed = time.monotonic() - began
            sampler.stop_event.set()
            sampler.join()
            check(status(result) == "completed", f"run {i}: the inventory completed ({elapsed:.1f} s)")
            data = json.loads((state_dir(lane) / "recordings" / "inventory.json").read_text())
            summary = re.findall(r"CRESCENDARR AUDIT_RECORDINGS_SUMMARY [^\n]*", host.text()[start:])
            result_line = {
                "tracks": seeded["Tracks"], "files": seeded["TrackFiles"], "run": i, "wallSeconds": round(elapsed, 1),
                "databaseSeconds": round(data["probe"]["databaseSeconds"], 1), "inventorySeconds": round(data["probe"]["totalSeconds"], 1),
                "probed": data["probe"]["performed"], "coverage": data.get("availabilityCoverage"),
                "audio": {k: data["audio"].get(k) for k in ("candidates", "reads", "cacheHits", "failures", "budgetExhausted")} if isinstance(data.get("audio"), dict) else None,
                "undecidedRecordings": data["counters"].get("undecidedRecordings"), "actionEligible": data["counters"].get("actionEligible"),
                "peakRssMiB": round(max(sampler.rss) / 1048576, 1) if sampler.rss else None, "idleRssMiB": idle["rssMiB"],
                "api": stats(sampler.api), "apiIdle": idle["api"], "stockCommand": stats(sampler.commands), "stockCommandIdle": idle["stockCommand"],
                "reportBytes": (state_dir(lane) / "recordings" / "inventory.json").stat().st_size,
            }
            note("SCALE_RESULT " + json.dumps(result_line))
            check(result_line["actionEligible"] == 0, "nothing is ever action-eligible")
            if summary:
                note("SCALE_SUMMARY " + summary[-1][:400])
    finally:
        host.stop()


def main() -> int:
    if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("CI") != "true":
        raise RuntimeError("Disposable CI runner required.")
    runner = Path(os.environ["RUNNER_TEMP"]).resolve()
    bin_dir, artifact, seeder = (Path(a).resolve(strict=True) for a in sys.argv[1:4])
    tracks = int(sys.argv[4])
    runs = int(sys.argv[5]) if len(sys.argv) > 5 else 3
    base = Path(tempfile.mkdtemp(prefix=f"crescendarr-scale-{tracks}-", dir=runner)).resolve()
    try:
        run(bin_dir, artifact, seeder, tracks, runs, base)
        return 0
    except Failure as failure:
        print(f"SCALE_FAILED: {failure}", file=sys.stderr)
        note(f"SCALE_FAILED: {failure}")
        return 1
    finally:
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a", encoding="utf-8") as handle:
                handle.write(f"### Beta 2 scale on a running Lidarr: {tracks} tracks\n\n```\n" + "\n".join(
                    e for e in m17.EVIDENCE if e.startswith(("SCALE_", "SEED", "CONNECT"))) + "\n```\n")
        for log in sorted(base.glob("boot*.log")):
            for line in log.read_text(encoding="utf-8", errors="replace").splitlines():
                if any(k in line for k in ("Exception", "[Fatal]", "OutOfMemory")):
                    print(line[:1500])


if __name__ == "__main__":
    sys.exit(main())
