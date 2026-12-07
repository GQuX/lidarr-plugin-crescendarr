#!/usr/bin/env python3
"""Guarded manual Add-only on REAL kernel NFSv3 (disposable CI runner only).

Mirrors the reported NAS deployment with disposable fixtures: the library and the completed downloads are two separate
NFS exports ("nas-hdd", "nas-nvme") of the runner's own kernel nfsd, mounted by the kernel NFS client with the production
options vers=3,proto=tcp,hard,timeo=600,retrans=2 (nfs_fixture.py). Lidarr's AppData stays on local ext4. The official
SHA-256-pinned Lidarr 3.1.6.5079 runs the Add-only flavor under its RELEASE guard (explicit configuration).

Layouts (CRESCENDARR_M17_LAYOUT):
  nas-journal    data root on the library share (<share>/media, library <share>/media/music): journal + staging on NFS,
                 the only persistent choice the current release guard allows for this deployment
  local-journal  data root on local storage with the library share mounted INSIDE it (nested mounts): journal + staging
                 local, library paths unchanged (evaluation of decoupling; no code change)

Lanes:
  basic                       Add-only end to end (refusals, add, rescan stability, stale replay)          (m18 lane)
  recovery                    SIGKILL after the first of two additions, restart, recovery completes        (m18 lane)
  server-restart              NFS server restarted while stock's native import runs; hard mount: transparent
  freeze:<boundary>:<after>   the NAS stops answering at <boundary> of a two-addition operation; then
                              resume (NAS back) or kill (SIGKILL while frozen, NAS back, restart); then recovery
Write-enabled stays limited to the guarded manual Add-only release. No production host, NAS or media is involved.
Usage: run_addonly_nfs.py <lidarr-bin> <addonly-dll> <seeder-dll> <lane>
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
from nfs_fixture import NfsServer, fstype  # noqa: E402
from run_disposable_m17 import Failure, check, files_state, note, sha, status  # noqa: E402
from run_disposable_m18 import (SECOND, Lane, addonly_body, addonly_settings, album_untouched, approve, lane_addonly,  # noqa: E402
                                lane_addonly_recovery, prepare, propose, recover, second_plan, second_tracks)
from run_disposable_m23 import blocked_syscalls  # noqa: E402

LAYOUT = os.environ.get("CRESCENDARR_M17_LAYOUT", "")
BOUNDARIES = ("after-gate-1", "before-native-1", "after-native-1", "before-native-2")
LANE = re.compile(r"basic|recovery|server-restart|freeze:(" + "|".join(BOUNDARIES) + r"):(resume|kill)")
SERVER: NfsServer | None = None


def outcomes(text: str) -> list[str]:
    return re.findall(r"IMPORT_OUTCOME[^\n]*", text)


def storage_layout(lane: Lane) -> None:
    layout = {"library": fstype(lane.library), "completed downloads": fstype(lane.watch), "data root (journal + staging)": fstype(lane.root),
              "lidarr appdata": fstype(lane.data), "harness fault files": fstype(lane.faults)}
    note(f"STORAGE_LAYOUT layout={LAYOUT} {json.dumps(layout)} libraryRoot={lane.library} dataRoot={lane.root} downloads={lane.watch.parent}")
    check(layout["library"] == "nfs" and layout["completed downloads"] == "nfs", "the library and the completed downloads are on REAL kernel NFS mounts")
    mounts = {name: subprocess.run(["findmnt", "-n", "-o", "TARGET", "--target", str(path)], capture_output=True, text=True).stdout.strip()
              for name, path in (("library", lane.library), ("downloads", lane.watch))}
    check(mounts["library"] != mounts["downloads"], f"library and downloads are SEPARATE NFS mounts ({mounts})")
    check(layout["lidarr appdata"] not in ("nfs", "nfs4") and layout["harness fault files"] not in ("nfs", "nfs4"), "AppData (and the harness's fault files) are local")
    if LAYOUT == "nas-journal":
        check(layout["data root (journal + staging)"] == "nfs", "the data root (journal + staging) is on the library NFS share")
    else:
        check(layout["data root (journal + staging)"] not in ("nfs", "nfs4"), "the data root (journal + staging) is LOCAL; the library share is mounted inside it")
    for name in ("hdd", "nvme"):
        options = SERVER.mount_options(name)
        check({"vers=3", "hard", "proto=tcp", "timeo=600", "retrans=2"} <= options, f"the {name} mount uses the production NFSv3 options ({sorted(options)})")


def stall_sample(pid: int, label: str) -> dict:
    script = (f"for t in /proc/{pid}/task/*; do s=$(cut -d' ' -f3 $t/stat 2>/dev/null); w=$(cat $t/wchan 2>/dev/null); "
              "k=$(cat $t/stack 2>/dev/null | head -30 | sed 's/^\\[<0>\\] //' | tr '\\n' '<'); echo \"$(basename $t) $s $w $k\"; done")
    out = subprocess.run(["sudo", "-n", "sh", "-c", script], capture_output=True, text=True).stdout.splitlines()
    rows = [l.split(" ", 3) + [""] * (4 - len(l.split(" ", 3))) for l in out if l.strip()]
    blocked = [r for r in rows if r[1] == "D" or any(k in r[3] for k in ("nfs", "rpc_wait", "__rpc_execute"))]
    states: dict[str, int] = {}
    for r in rows:
        states[r[1]] = states.get(r[1], 0) + 1
    note(f"NFS_STALL_SAMPLE {label} pid={pid} alive={Path(f'/proc/{pid}').exists()} threads={len(rows)} states={json.dumps(states)} kernelWaits={len(blocked)} :: "
         + " || ".join(f"tid={r[0]} {r[1]} {r[2]} {r[3][:300]}" for r in blocked[:8]))
    return {"dstate": sum(1 for r in blocked if r[1] == "D"), "nfsFrames": sum(1 for r in blocked if "nfs" in r[3] or "rpc" in r[3])}


def wait_command(host, command: dict, deadline: float) -> str:
    limit = time.monotonic() + deadline
    state = "unknown"
    while time.monotonic() < limit:
        try:
            state = status(host.api("GET", f"command/{command['id']}"))
        except Exception as error:  # noqa: BLE001 - the API can itself stall behind frozen storage
            state = f"api-unavailable:{type(error).__name__}"
        if state in ("completed", "failed", "aborted", "cancelled", "orphaned"):
            return state
        time.sleep(5)
    return state


def settle(lane: Lane, host, label: str) -> str:
    """Recovery to the furthest SAFE state once the NAS answers again (retried while the storage latch still refuses)."""
    last = (outcomes(host.text()) or [""])[-1]
    if "outcome=Completed" in last and not lane_unresolved(lane):
        note(f"NFS_RECOVERY {label} not needed: {last[:200]}")
        return last
    state = "not-run"
    for round_ in range(3):
        for attempt in range(40):
            state, text = recover(host)
            if "RECOVERY_REFUSED" not in text and "StorageUnavailable" not in text:
                break
            note(f"NFS_RECOVERY_WAIT {label} round={round_ + 1} attempt={attempt + 1} {(re.findall(r'(?:RECOVERY_REFUSED|IMPORT_OUTCOME)[^\n]{0,200}', text) or [''])[-1]}")
            time.sleep(10)
        note(f"NFS_RECOVERY {label} round={round_ + 1} command={state} {' | '.join(o[:200] for o in outcomes(text))}")
        if "outcome=OperatorApprovalRequired" not in text:
            break
        op = lane.op_root().name
        for action in ("register-placed", "link-placed-row"):
            allowed, token, _ = propose(host, op, action)
            if allowed and token:
                result, _ = approve(host, op, action, token)
                note(f"NFS_OPERATOR_APPROVAL {label} action={action} {result}")
                break
    return (outcomes(host.text()) or ["(none)"])[-1]


def lane_unresolved(lane: Lane) -> bool:
    ops = list((lane.root / "crescendarr" / "ops").glob("*/"))
    return any(not (op / "outcome.json").exists() or json.loads((op / "outcome.json").read_text()).get("outcome") != "Completed" for op in ops)


def verify_final(lane: Lane, label: str, before: dict, incoming: dict, final: str, require_completed: bool) -> str:
    after = files_state(lane.library)
    changed = sorted(k for k, v in before.items() if after.get(k) != v)
    new = {k: v for k, v in after.items() if k not in before}
    note(f"NFS_LIBRARY_DELTA {label} changed={changed} new={json.dumps(new)}")
    check(not changed, "no existing library file changed or vanished")
    album_untouched(lane, label)
    tracks = second_tracks(lane)
    if "outcome=Completed" in final:
        check(all(f > 0 for _, f in tracks), f"both missing tracks were added ({tracks})")
        check(len(new) == 2 and set(new.values()) <= set(incoming.values()), "exactly the two incoming files were added, byte-identical; no stray file (partial copy, .nfs silly-rename) is left in the library")
        result = "Completed"
    else:
        check(not require_completed, f"{label}: the operation completes ({final[:200]})")
        check("outcome=Completed" not in final, "an unfinished operation never claims Completed")
        strays = sorted(k for k, v in new.items() if v not in set(incoming.values()))
        note(f"NFS_STRAYS {label} {strays}")
        result = f"NOT-COMPLETED honest ({final[:160]})"
    note(f"NFS_FINAL layout={LAYOUT} lane={label} result={result} additions={sum(1 for _, f in tracks if f > 0)}/2 existingUnchanged=True")
    return result


def setup_second(lane: Lane, host) -> tuple[str, dict, dict]:
    storage_layout(lane)
    plan = second_plan(lane, host)
    addonly_settings(host)
    incoming = {p.name: sha(p) for p in (lane.watch / SECOND).iterdir() if p.is_file()}
    return plan, incoming, files_state(lane.library)


def lane_freeze(lane: Lane, boundary: str, after: str) -> None:
    label = f"freeze-{boundary}-{after}"
    host = lane.boot()
    try:
        plan, incoming, before = setup_second(lane, host)
        (lane.faults / f"pause-{boundary}").write_text("armed\n")
        start = len(host.text())
        first = host.push(addonly_body(plan))
        host.wait_log(rf"FAULT_PAUSED {re.escape(boundary)}", deadline=300, start=start)
        SERVER.freeze()
        note(f"NFS_FROZEN at {boundary} (every packet to/from the NFS server dropped)")
        (lane.faults / f"release-{boundary}").write_text("go\n")
        frozen_at, pid = time.monotonic(), host.process.pid
        time.sleep(3)
        second = host.push(addonly_body(plan))
        for at in (10, 45, 90):
            while time.monotonic() - frozen_at < at:
                time.sleep(0.5)
            stall_sample(pid, f"t+{at}s")
        text = host.text()[start:]
        released = text.split("FAULT_RELEASED " + boundary, 1)[-1]
        if boundary.startswith("before-native"):
            blocked = blocked_syscalls(pid)
            note(f"NFS_NATIVE_IO_OVERLAP blocked={blocked} nativeReturned={'NATIVE_IMPORT' in released}")
            check(any(s != "(none)" for _, s, _ in blocked), "a thread is blocked in a filesystem system call while the NAS is frozen")
            check("NATIVE_IMPORT" not in released, "the freeze overlaps stock's own native import (it has not returned)")
        frozen_outcomes = outcomes(text)
        commands = {name: wait_command(host, cmd, 1) for name, cmd in (("first", first), ("second", second))}
        published = set(re.findall(r"OPERATION_PUBLISHED op=([0-9a-f-]+)", text))
        note(f"NFS_WHILE_FROZEN layout={LAYOUT} boundary={boundary} outcomes={[o[:180] for o in frozen_outcomes]} storageUnavailable={'STORAGE_UNAVAILABLE' in text} "
             f"published={len(published)} commands={commands} refusals={re.findall(r'IMPORT_REFUSED[^\n]{0,160}', text)[:2]}")
        check(not any("outcome=Completed" in o for o in frozen_outcomes), "while the NAS is frozen, nothing reported Completed")
        check(len(published) == 1, f"no second operation was published while the first is unresolved ({published})")

        if after == "resume":
            SERVER.thaw()
            thawed = time.monotonic()
            note("NFS_THAWED")
            states = {name: wait_command(host, cmd, 900) for name, cmd in (("first", first), ("second", second))}
            note(f"NFS_RESUMED commands={states} {time.monotonic() - thawed:.0f} s after the NAS answered; outcomes={[o[:200] for o in outcomes(host.text()[start:])]}")
        else:
            sent = time.monotonic()
            os.killpg(host.process.pid, signal.SIGKILL)
            try:
                host.process.wait(timeout=30)
                note(f"NFS_KILL exitedWhileFrozen=True after {time.monotonic() - sent:.1f} s")
            except subprocess.TimeoutExpired:
                stall_sample(pid, "after-sigkill")
                note("NFS_KILL exitedWhileFrozen=False within 30 s (process held in the kernel by the frozen hard mount)")
            SERVER.thaw()
            note("NFS_THAWED")
            host.process.wait(timeout=900)
            note(f"NFS_KILL process gone {time.monotonic() - sent:.0f} s after SIGKILL")
            host = lane.boot()
        final = settle(lane, host, label)
        check(len(set(re.findall(r"OPERATION_PUBLISHED op=([0-9a-f-]+)", host.text()))) <= 1, "no second operation was ever published")
        verify_final(lane, label, before, incoming, final, require_completed=False)
    finally:
        SERVER.thaw()
        host.stop()


def lane_server_restart(lane: Lane) -> None:
    host = lane.boot()
    try:
        plan, incoming, before = setup_second(lane, host)
        (lane.faults / "pause-before-native-1").write_text("armed\n")
        start = len(host.text())
        first = host.push(addonly_body(plan))
        host.wait_log(r"FAULT_PAUSED before-native-1", deadline=300, start=start)
        (lane.faults / "release-before-native-1").write_text("go\n")
        took = SERVER.restart()
        note(f"NFS_SERVER_RESTARTED during stock's native import ({took:.1f} s)")
        note(f"NFS_LOCKS_AFTER_RESTART ready after {SERVER.wait_for_locks(SERVER.mounts['hdd'])} s (lock manager grace period)")
        state = wait_command(host, first, 900)
        note(f"NFS_AFTER_RESTART command={state} outcomes={[o[:200] for o in outcomes(host.text()[start:])]}")
        final = settle(lane, host, "server-restart")
        verify_final(lane, "server-restart", before, incoming, final, require_completed=True)
    finally:
        host.stop()


def run(bin_dir: Path, plugin: Path, seeder: Path, name: str, base: Path, exports: Path) -> None:
    global SERVER
    SERVER = NfsServer({"hdd": exports / "nas-hdd", "nvme": exports / "nas-nvme"})
    SERVER.start()
    if LAYOUT == "local-journal":
        (base / "ssd").mkdir()
    SERVER.mount("hdd", base / "nas-hdd" if LAYOUT == "nas-journal" else base / "ssd" / "nas-hdd")
    SERVER.mount("nvme", base / "nas-nvme")
    note(f"NFS_EVIDENCE {json.dumps(SERVER.evidence())}")
    lane = prepare(bin_dir, plugin, seeder, base, "three" if name == "basic" else "three-second-album")
    if name == "basic":
        storage_layout(lane)
        lane_addonly(lane)
    elif name == "recovery":
        storage_layout(lane)
        lane_addonly_recovery(lane)
    elif name == "server-restart":
        lane_server_restart(lane)
    else:
        _, boundary, after = name.split(":")
        lane_freeze(lane, boundary, after)
    note(f"NFS_LANE_COMPLETE layout={LAYOUT} lane={name}")


def main() -> int:
    if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("CI") != "true":
        raise RuntimeError("Disposable CI runner required.")
    if LAYOUT not in ("nas-journal", "local-journal") or len(sys.argv) != 5 or not LANE.fullmatch(sys.argv[4]):
        raise ValueError(__doc__)
    bin_dir, plugin, seeder = (Path(a).resolve(strict=True) for a in sys.argv[1:4])
    name = sys.argv[4]
    slug = re.sub(r"[^a-z0-9-]", "_", name)
    runner = Path(os.environ["RUNNER_TEMP"]).resolve()
    base = Path(tempfile.mkdtemp(prefix=f"crescendarr-nfs-{LAYOUT}-{slug}-", dir=runner)).resolve()
    exports = Path(tempfile.mkdtemp(prefix="crescendarr-nfs-exports-", dir=runner)).resolve()
    try:
        run(bin_dir, plugin, seeder, name, base, exports)
        return 0
    except Failure as failure:
        note(f"NFS_FAILED: {failure}")
        print(f"NFS_FAILED: {failure}", file=sys.stderr)
        return 1
    finally:
        if SERVER:
            SERVER.teardown()
        for log in sorted(base.glob("boot*.log"), key=lambda p: int(re.sub(r"\D", "", p.name) or 0)):
            print(f"=== {log.name} (Crescendarr and error lines) ===")
            for line in log.read_text(encoding="utf-8", errors="replace").splitlines():
                if line.startswith("CRESCENDARR") or any(k in line for k in ("Exception", "[Error]", "[Fatal]", "DiskTransferService", "ImportApprovedTracks")):
                    print(line[:2000])
        (runner / f"nfs-{LAYOUT}-{slug}-evidence.txt").write_text("\n".join(m17.EVIDENCE) + "\n", encoding="utf-8")
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a", encoding="utf-8") as handle:
                handle.write(f"### Add-only on NFSv3 ({LAYOUT}, {name})\n\n```\n" + "\n".join(m17.EVIDENCE[-120:]) + "\n```\n")


if __name__ == "__main__":
    sys.exit(main())
