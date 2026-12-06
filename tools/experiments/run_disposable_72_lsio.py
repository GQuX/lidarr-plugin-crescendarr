#!/usr/bin/env python3
"""Issue #72 matrix: a REAL disposable LinuxServer.io Lidarr container is stopped and restarted DURING a stall.

Writer prototype on a disposable CI runner only (write-enabled stays NO-GO). The library is a loopback Samba share
mounted by the kernel CIFS client (soft or hard: CRESCENDARR_CIFS_HARD) and bind-mounted into the digest-pinned
LinuxServer.io Lidarr 3.1.6.5079 container with the experimental writer plugin. The writer pauses at before-native-1, every
smbd is SIGSTOPped and the writer released, so stock's own file operations inside ImportApprovedTracks.Import meet the
frozen share. Then `docker stop -t 30` (SIGTERM, 30 s grace, SIGKILL) is issued WHILE frozen and its completion timed;
the share resumes; `docker start`; recovery; final consistency, lyric bytes, journal state and honest outcome.

Usage: run_disposable_72_lsio.py <host-lidarr-bin> <crescendarr-dll> <seeder-dll> <image>
"""
from __future__ import annotations

import json
import os
import re
import signal
import subprocess
import sys
import tempfile
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import run_disposable_m17 as m17  # noqa: E402
import run_disposable_m23 as m23  # noqa: E402
from cifs_fixture import CifsShare  # noqa: E402
from run_disposable_m17 import Failure, check, note, sha  # noqa: E402
from run_disposable_m18 import import_body, prepare, ready_plan, verify_consistent  # noqa: E402
from run_disposable_m27 import NAME, DockerHost  # noqa: E402


def lidarr_pid() -> int | None:
    out = subprocess.run(["pgrep", "-f", "/app/lidarr/bin/Lidarr"], capture_output=True, text=True).stdout.split()
    return int(out[0]) if out else None


def container_state() -> str:
    return subprocess.run(["docker", "inspect", "-f", "{{.State.Status}} exit={{.State.ExitCode}} oom={{.State.OOMKilled}}", NAME],
                          capture_output=True, text=True).stdout.strip()


def run(bin_dir: Path, plugin: Path, seeder: Path, image: str, base: Path, export: Path, state: Path) -> None:
    share = CifsShare(export, base / "library", state)
    m23.SHARE = share
    share.configure()
    share.start_server()
    share.mount()
    note(f"CIFS_EVIDENCE {json.dumps(share.evidence())}")
    lane = prepare(bin_dir, plugin, seeder, base, "three")
    mode = "hard" if os.environ.get("CRESCENDARR_CIFS_HARD") == "1" else "soft"
    args = ["--network", "host", "-e", f"PUID={os.getuid()}", "-e", f"PGID={os.getgid()}", "-e", "TZ=Etc/UTC",
            "-e", f"Lidarr__Server__Port={m17.PORT}", "-e", "Lidarr__Server__BindAddress=127.0.0.1",
            "-e", "CRESCENDARR_M17_OPT_IN=DISPOSABLE_SYNTHETIC_ONLY", "-e", f"CRESCENDARR_M17_ROOT={base}",
            "-e", "CI=true", "-e", "GITHUB_ACTIONS=true", "-v", f"{lane.data}:/config", "-v", f"{base}:{base}"]
    host = DockerHost(image, args, lane.data, base / "container.log")
    try:
        host.start("CRESCENDARR READY")
        check(host.api("GET", "system/status")["isDocker"] is True, "the writer runs inside the LinuxServer.io container")
        m23.storage_layout(lane)
        plan = ready_plan(lane, host)
        before_lyrics = {n: lane.track(n)["lyricSha"] for n in (1, 2)}
        (lane.base / "faults" / "pause-before-native-1").write_text("armed\n")
        start = len(host.text())
        host.push(import_body(plan))
        host.wait_log(r"FAULT_PAUSED before-native-1", deadline=240, start=start)
        share.signal_server(signal.SIGSTOP)
        (lane.base / "faults" / "release-before-native-1").write_text("go\n")
        frozen_at = time.monotonic()
        pid = lidarr_pid()
        check(pid is not None, "the container's Lidarr process is visible on the host")
        time.sleep(8)
        m23.stall_sample(pid, "frozen+8s")
        blocked = m23.blocked_syscalls(pid)
        released = host.text()[start:].split("FAULT_RELEASED before-native-1", 1)[-1]
        note(f"LSIO_NATIVE_IO_OVERLAP mount={mode} blocked={blocked} nativeReturned={'NATIVE_IMPORT' in released}")
        check(any(s != "(none)" for _, s, _ in blocked) and "NATIVE_IMPORT" not in released, "the container's import is blocked inside stock file I/O on the frozen share")

        stop_started = time.monotonic()
        try:
            stopped = subprocess.run(["docker", "stop", "-t", "30", NAME], capture_output=True, text=True, timeout=150)
            stop_seconds = time.monotonic() - stop_started
            note(f"LSIO_DOCKER_STOP mount={mode} returned rc={stopped.returncode} after {stop_seconds:.1f} s state={container_state()} pidAlive={Path(f'/proc/{pid}').exists()}")
        except subprocess.TimeoutExpired:
            note(f"LSIO_DOCKER_STOP mount={mode} did NOT complete within 150 s while frozen (state={container_state()}, pidAlive={Path(f'/proc/{pid}').exists()})")
            m23.stall_sample(pid, "docker-stop-hung")
        if Path(f"/proc/{pid}").exists():
            m23.stall_sample(pid, "after-docker-stop")

        share.signal_server(signal.SIGCONT)
        note("SMB_SERVER_RESUMED")
        waited = subprocess.run(["docker", "wait", NAME], capture_output=True, text=True, timeout=300)
        note(f"LSIO_CONTAINER_EXITED code={waited.stdout.strip()} {time.monotonic() - frozen_at:.1f} s after the freeze; state={container_state()}")
        check(not Path(f"/proc/{pid}").exists(), "the stalled Lidarr process is gone after the share resumed")

        host.start("CRESCENDARR READY")   # docker start: a NEW container process, the same /config
        state_text = m23.finish_recovery(lane, host, "lsio-restart")
        final = state_text[1]
        check(all(sha(lane.lyric(n)) == s for n, s in before_lyrics.items()), "every album lyric still has its original bytes")
        op = lane.op_root()
        outcome = json.loads((op / "outcome.json").read_text()).get("outcome") if (op / "outcome.json").exists() else "(no terminal outcome)"
        note(f"LSIO_JOURNAL_STATE outcome={outcome}")
        if "outcome=Completed" in final:
            verify_consistent(lane, "after-lsio-restart", [1], 2, [3])
            note(f"LSIO_FINAL mount={mode} result=Completed consistent=True lyricsPreserved=True")
        else:
            check("outcome=Completed" not in final, "an unfinished operation never claims Completed")
            note(f"LSIO_FINAL mount={mode} result=NOT-COMPLETED ({final[:160]}) lyricsPreserved=True: honest review state")
    finally:
        share.signal_server(signal.SIGCONT)
        host.stop()
        subprocess.run(["docker", "rm", "-f", NAME], capture_output=True)


def main() -> int:
    if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("CI") != "true":
        raise RuntimeError("Disposable CI runner required.")
    if len(sys.argv) != 5:
        raise ValueError(__doc__)
    bin_dir, plugin, seeder = (Path(a).resolve(strict=True) for a in sys.argv[1:4])
    runner = Path(os.environ["RUNNER_TEMP"]).resolve()
    base = Path(tempfile.mkdtemp(prefix="crescendarr-72-lsio-", dir=runner)).resolve()
    export = Path(tempfile.mkdtemp(prefix="crescendarr-72-lsio-export-", dir=runner)).resolve()
    state = Path(tempfile.mkdtemp(prefix="crescendarr-72-lsio-samba-", dir=runner)).resolve()
    try:
        run(bin_dir, plugin, seeder, sys.argv[4], base, export, state)
        note("LSIO_72_LANE_COMPLETE")
        return 0
    except Failure as failure:
        note(f"LSIO_72_FAILED: {failure}")
        print(f"LSIO_72_FAILED: {failure}", file=sys.stderr)
        return 1
    finally:
        if m23.SHARE:
            m23.SHARE.teardown()
        (runner / "lsio-72-evidence.txt").write_text("\n".join(m17.EVIDENCE) + "\n", encoding="utf-8")
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a", encoding="utf-8") as handle:
                handle.write("### #72 LinuxServer.io stop/restart during a stall\n\n```\n" + "\n".join(m17.EVIDENCE[-120:]) + "\n```\n")


if __name__ == "__main__":
    sys.exit(main())
