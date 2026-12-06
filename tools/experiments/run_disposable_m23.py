#!/usr/bin/env python3
"""M23 (issue #58): Crescendarr on a REAL Linux kernel CIFS (SMB 3.1.1) library, disposable only.

The disposable root's library folder is a real `cifs` mount (cifs_fixture.py: loopback smbd, random account) checked
with findmnt before anything runs. Lidarr's database, Crescendarr's journal, album-lyric backups and staging stay on
LOCAL runner storage (a different failure domain from the library); the stock recycle bin is local too, so stock
"moves" between staging/library/recycle are cross-filesystem copies. Simulated crashes here are process SIGKILL and
SMB server SIGSTOP/SIGKILL/unmount: they are NOT physical power loss.

Lanes
  cifs-three          baseline 3-track selective import on CIFS, rescan idempotency, restart replay
  cifs-twelve         baseline 12-track selective import on CIFS
  cifs-sigkill-rescan SIGKILL inside stock Import after the move onto CIFS, before the row; restart; real stock
                      rescan (cascade) before recovery; recovery
  cifs-server-loss    SMB server frozen (SIGSTOP) at the post-move boundary; the operation must not report Completed;
                      server back; recovery reconciles only hash/identity-proven state
  cifs-unmounted      SIGKILL after the native upgrade, share UNMOUNTED (mountpoint becomes an empty local directory),
                      recovery must write nothing there and must not end sticky; remount; recovery completes
  cifs-readonly       share remounted read-only before an import: refused before any destructive step, zero change

Usage: run_disposable_m23.py <lidarr-bin> <crescendarr-dll> <seeder-dll> <lane>
"""
from __future__ import annotations

import json
import os
import re
import signal
import sys
import tempfile
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import run_disposable_m17 as m17  # noqa: E402
from cifs_fixture import CifsShare  # noqa: E402
from run_disposable_m17 import Failure, check, files_state, library_view, note, print_view, sha, status  # noqa: E402
from run_disposable_m18 import (Lane, check_cascade, crash_at_post_move, import_body, prepare, ready_plan, recover,  # noqa: E402
                                replay_and_restart, restart_after_kill, stock_scan, verify_consistent)

LANES = ("cifs-three", "cifs-twelve", "cifs-sigkill-rescan", "cifs-server-loss", "cifs-unmounted", "cifs-readonly", "cifs-72-resume", "cifs-72-kill", "cifs-72-other-album")
SHARE: CifsShare | None = None


def fstype(path: Path) -> str:
    import subprocess
    return subprocess.run(["findmnt", "-n", "-o", "FSTYPE", "--target", str(path)], capture_output=True, text=True).stdout.strip()


def storage_layout(lane: Lane) -> None:
    layout = {name: fstype(path) for name, path in {
        "library (artist root)": lane.artist_path, "download source": lane.watch, "staging + journal + lyric backups": lane.base,
        "recycle bin": lane.base / "recycle", "lidarr database": lane.data}.items()}
    note(f"STORAGE_LAYOUT {json.dumps(layout)}")
    check(layout["library (artist root)"] == "cifs", "the library is on a REAL kernel CIFS mount")
    check(all(v != "cifs" for k, v in layout.items() if k != "library (artist root)"), "journal, backups, staging, recycle bin and database are on local storage")


def lane_baseline(lane: Lane, upgrades: list[int], superior: int, added: list[int]) -> None:
    host = lane.boot()
    try:
        storage_layout(lane)
        plan = ready_plan(lane, host)
        result = host.command(import_body(plan))
        check(status(result) == "completed" and "outcome=Completed" in host.text(), "the selective import over CIFS completed")
        final = verify_consistent(lane, "after-cifs-import", upgrades, superior, added)
        recycled = [p.name for p in (lane.base / "recycle").rglob("*") if p.is_file()]
        check(not any(x.endswith(".lrc") for x in recycled), "no lyric was recycled")
        diagnose_known_filter(lane)
        scan = host.command({"name": "RescanFolders"})
        rescanned = lane.view("after-rescan")
        print_view("AFTER_RESCAN", rescanned)
        for n in sorted(final):
            if rescanned.get(n) != final[n]:
                note(f"RESCAN_CHANGED track={n} before={final[n]} after={rescanned.get(n)}")
        check(status(scan) == "completed" and rescanned == final, "stock rescan over CIFS changed nothing")
        time.sleep(8)  # past closetimeo/actimeo: what the SERVER now reports, not the client cache
        note("KNOWN_FILTER_AFTER_SETTLE (8 s later)")
        diagnose_known_filter(lane)
        host = replay_and_restart(lane, host, final, "after-replay")
    finally:
        host.stop()


def diagnose_known_filter(lane: Lane) -> None:
    """Exactly what stock FilterUnchangedFiles compares: disk length vs TrackFiles.Size, disk mtime vs TrackFiles.Modified."""
    import sqlite3
    m17.db_state(lane.data, "known-filter", lane.base)
    con = sqlite3.connect(lane.base / "db" / "known-filter" / "lidarr.db")
    try:
        rows = con.execute('SELECT "Id","Path","Size","Modified","DateAdded" FROM "TrackFiles" ORDER BY "Id"').fetchall()
    finally:
        con.close()
    on_disk = {str(p): p for p in lane.artist_path.rglob("*") if p.is_file()}
    for rid, path, size, modified, added in rows:
        p = Path(path)
        st = p.stat() if p.exists() else None
        note(f"KNOWN_FILTER row={rid} file={p.name} dbSize={size} diskSize={st.st_size if st else None} dbModified={modified} "
             f"diskMtime={time.strftime('%Y-%m-%d %H:%M:%S', time.gmtime(st.st_mtime)) + f'.{int(st.st_mtime % 1 * 1e6):06d}Z' if st else None} "
             f"listed={path in on_disk}")
    note(f"KNOWN_FILTER disk_files={sorted(p.name for p in on_disk.values())}")


def lane_sigkill_rescan(lane: Lane) -> None:
    host = lane.boot()
    try:
        storage_layout(lane)
        plan = ready_plan(lane, host)
        before = lane.state("before")
        crash_at_post_move(lane, host, plan, 1)
    except BaseException:
        host.stop()
        raise
    host = restart_after_kill(lane)
    try:
        scanned = stock_scan(lane, host, "scan-before-recovery")
        check_cascade(lane, before, scanned, [2])
        state, text = recover(host)
        check(state == "completed" and "outcome=Completed" in text, "recovery over CIFS completed after the crash and the stock cascade")
        final = verify_consistent(lane, "after-recovery", [1], 2, [3])
        host = replay_and_restart(lane, host, final, "after-replay")
    finally:
        host.stop()


def lane_server_loss(lane: Lane) -> None:
    host = lane.boot()
    tid = lane.track_id(1)
    try:
        storage_layout(lane)
        plan = ready_plan(lane, host)
        before_lyrics = {n: lane.track(n)["lyricSha"] for n in (1, 2)}
        (lane.base / "faults" / f"pause-post-move-{tid}").write_text("armed\n")
        start = len(host.text())
        host.push(import_body(plan))
        host.wait_log(rf"FAULT_PAUSED post-move-{tid}", deadline=180, start=start)
        SHARE.signal_server(signal.SIGSTOP)
        import subprocess
        states = subprocess.run(["ps", "-o", "pid,stat,args", "-C", "smbd"], capture_output=True, text=True).stdout
        note("SMB_SERVER_FROZEN (SIGSTOP) at the post-move/pre-row boundary: " + " | ".join(states.splitlines()))
        rows = [l.split() for l in states.splitlines()[1:] if l.strip()]
        check(rows and all(r[1].startswith("T") for r in rows), "every smbd process is stopped (state T)")
        (lane.base / "faults" / f"release-post-move-{tid}").write_text("go\n")
        outcome = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=420).group(0)
        note("OUTCOME_WHILE_UNREACHABLE " + outcome)
        check("outcome=Completed" not in outcome, "with the SMB server unreachable the operation did NOT report Completed")
        frozen_commands = [c for c in lane.state("while-unreachable")["commands"] if c[1] == "CrescendarrImport"]
        note(f"IMPORT_COMMAND {frozen_commands}")
        SHARE.signal_server(signal.SIGCONT)
        note("SMB_SERVER_RESUMED (SIGCONT)")
        time.sleep(5)
        state, text = recover(host)
        note("RECOVERY " + (re.findall(r"IMPORT_OUTCOME[^\n]*", text) or ["(none)"])[-1])
        check(state == "completed" and "outcome=Completed" in text, "after the server came back, recovery reconciled hash/identity-proven state to Completed")
        final = verify_consistent(lane, "after-reconnect-recovery", [1], 2, [3])
        check(all(sha(lane.lyric(n)) == s for n, s in before_lyrics.items()), "every album lyric still has its original bytes")
        host = replay_and_restart(lane, host, final, "after-replay")
    finally:
        SHARE.signal_server(signal.SIGCONT)
        host.stop()


def lane_unmounted(lane: Lane) -> None:
    host = lane.boot()
    try:
        storage_layout(lane)
        plan = ready_plan(lane, host)
        (lane.base / "faults" / "pause-after-native-1").write_text("armed\n")
        start = len(host.text())
        host.push(import_body(plan))
        host.wait_log(r"FAULT_PAUSED after-native-1", deadline=180, start=start)
        host.kill()
    except BaseException:
        host.stop()
        raise
    SHARE.umount(lazy=True)
    library = lane.base / "library"
    check(fstype(library) != "cifs" and not any(library.iterdir()), "share unmounted: the library path is now an EMPTY local directory")
    host = lane.boot()
    try:
        state, text = recover(host)
        note("RECOVERY_UNMOUNTED " + (re.findall(r"IMPORT_OUTCOME[^\n]*", text) or ["(none)"])[-1])
        written = sorted(str(p.relative_to(library)) for p in library.rglob("*"))
        check(not written, f"nothing was written into the unmounted mountpoint directory ({written})")
        check("outcome=Completed" not in text, "recovery did not report Completed while the library was unmounted")
        op = lane.op_root()
        check(not (op / "outcome.json").exists(), "the operation was NOT made terminal (no sticky review) by a storage outage")
        check(any("StorageUnavailable" in l or "storage unavailable" in l.lower() for l in text.splitlines()), "the reason names the storage outage")
        host.stop()
        SHARE.mount()
        check(fstype(library) == "cifs", "share remounted")
        host = lane.boot()
        state, text = recover(host)
        check(state == "completed" and "outcome=Completed" in text, "after remount, recovery completed the operation")
        final = verify_consistent(lane, "after-remount-recovery", [1], 2, [3])
        host = replay_and_restart(lane, host, final, "after-replay")
    finally:
        host.stop()


def lane_readonly(lane: Lane) -> None:
    host = lane.boot()
    try:
        storage_layout(lane)
        plan = ready_plan(lane, host)
        before, before_files = lane.view("before"), files_state(lane.artist_path)
        SHARE.umount(lazy=True)
        SHARE.mount(read_only=True)
        note("SHARE_REMOUNTED_READ_ONLY " + json.dumps(SHARE.evidence()["proc_mounts"]))
        start = len(host.text())
        result = host.command(import_body(plan))
        text = host.text()[start:]
        note("READONLY_RESULT " + status(result) + " " + (re.findall(r"CRESCENDARR (?:IMPORT_REFUSED|IMPORT_OUTCOME)[^\n]*", text) or ["(none)"])[-1][:600])
        check("outcome=Completed" not in text, "a read-only library never yields Completed")
        check("IMPORT_REFUSED" in text and "NATIVE_IMPORT" not in text, "refused BEFORE any destructive step (no native import)")
        check(lane.view("after") == before and files_state(lane.artist_path) == before_files, "zero row, link, lyric or byte change")
        check(not list((lane.base / "recycle").rglob("*.*")), "nothing was recycled")
    finally:
        host.stop()




# ---------------------------------------------------------------------------------------------------------- issue #72
# Deterministic reproduction of the post-import SMB stall (design docs/architecture/writer-w1-journal-root-and-72-plan.md,
# part B). The writer pauses at its own fault point AFTER the first native import and BEFORE the lyric relink; every smbd
# is then SIGSTOPped and the writer released, so it continues INTO the frozen share at exactly the reported boundary.
# While frozen, every Lidarr thread's state, wchan and kernel stack is sampled (sudo; disposable runner only).

def stall_sample(pid: int, label: str) -> dict:
    import subprocess
    script = (f"for t in /proc/{pid}/task/*; do s=$(cut -d' ' -f3 $t/stat 2>/dev/null); w=$(cat $t/wchan 2>/dev/null); "
              "k=$(cat $t/stack 2>/dev/null | head -40 | sed 's/^\\[<0>\\] //' | tr '\\n' '<'); echo \"$(basename $t) $s $w $k\"; done")
    out = subprocess.run(["sudo", "sh", "-c", script], capture_output=True, text=True).stdout.splitlines()
    rows = [l.split(" ", 3) + [""] * (4 - len(l.split(" ", 3))) for l in out if l.strip()]
    blocked = [r for r in rows if r[1] == "D" or any(k in r[3] for k in ("cifs", "smb2", "netfs", "folio_wait", "wait_for_response"))]
    states = {}
    for r in rows:
        states[r[1]] = states.get(r[1], 0) + 1
    exists = Path(f"/proc/{pid}").exists()
    note(f"STALL_SAMPLE {label} pid={pid} alive={exists} threads={len(rows)} states={json.dumps(states)} kernelWaits={len(blocked)} :: "
         + " || ".join(f"tid={r[0]} {r[1]} {r[2]} {r[3][:400]}" for r in blocked[:10]))
    return {"alive": exists, "dstate": sum(1 for r in blocked if r[1] == "D"), "cifsFrames": sum(1 for r in blocked if any(k in r[3] for k in ("cifs", "smb2")))}


def recover_after_latch(host, attempts: int = 12) -> tuple[str, str]:
    """Recovery, retried only while the #72 latch refuses it (the stuck probe thread returns once the share is back)."""
    for attempt in range(attempts):
        state, text = recover(host)
        if "RECOVERY_REFUSED a storage probe" not in text:
            return state, text
        note(f"STALL_LATCH recovery refused while the probe thread is still blocked (attempt {attempt + 1})")
        time.sleep(5)
    return state, text


def blocked_syscalls(pid: int) -> list[tuple[int, str, str]]:
    """(tid, syscall, wchan) for every thread of <pid> in uninterruptible sleep (D), read from its kernel stack."""
    import subprocess
    script = (f"for t in /proc/{pid}/task/*; do s=$(cut -d' ' -f3 $t/stat 2>/dev/null); [ \"$s\" = D ] || continue; "
              "w=$(cat $t/wchan 2>/dev/null); k=$(cat $t/stack 2>/dev/null | grep -o '__x64_sys_[a-z0-9_]*' | head -1); echo \"$(basename $t) $k $w\"; done")
    out = subprocess.run(["sudo", "sh", "-c", script], capture_output=True, text=True).stdout.split("\n")
    rows = []
    for line in out:
        parts = line.split()
        if len(parts) >= 2:
            rows.append((int(parts[0]), parts[1].replace("__x64_sys_", "") if parts[1].startswith("__x64_sys_") else "(none)", parts[2] if len(parts) > 2 else ""))
    return rows


def lane_72(lane: Lane, after: str) -> None:
    mode = "hard" if os.environ.get("CRESCENDARR_CIFS_HARD") == "1" else "soft"
    note(f"STALL_SETUP mount={mode} after={after} boundary=after-native-1 (post native import, before lyric relink)")
    host = lane.boot()
    try:
        storage_layout(lane)
        plan = ready_plan(lane, host)
        before_lyrics = {n: lane.track(n)["lyricSha"] for n in (1, 2)}
        (lane.base / "faults" / "pause-after-native-1").write_text("armed\n")
        start = len(host.text())
        host.push(import_body(plan))
        host.wait_log(r"FAULT_PAUSED after-native-1", deadline=180, start=start)
        native = re.findall(r"NATIVE_IMPORT[^\n]*", host.text()[start:])
        note("STALL_NATIVE " + (native[-1][:300] if native else "(no NATIVE_IMPORT line yet)"))
        SHARE.signal_server(signal.SIGSTOP)
        (lane.base / "faults" / "release-after-native-1").write_text("go\n")
        frozen_at = time.monotonic()
        pid = host.process.pid
        samples, outcome_at = {}, None
        for at in (2, 10, 60, 170):
            while time.monotonic() - frozen_at < at:
                if outcome_at is None and re.search(r"IMPORT_OUTCOME", host.text()[start:]):
                    outcome_at = time.monotonic() - frozen_at
                time.sleep(0.5)
            samples[at] = stall_sample(pid, f"t+{at}s")
            if after == "kill" and at == 10:
                break
        text = host.text()[start:]
        outcome = re.findall(r"IMPORT_OUTCOME[^\n]*", text)
        last = re.findall(r"CRESCENDARR [A-Z_]+[^\n]*", text)
        note(f"STALL_WHILE_FROZEN outcome={'none' if not outcome else outcome[-1][:240]} outcomeAfterSeconds={outcome_at} lastCrescendarrLine={(last[-1][:240] if last else '(none)')}")
        classification = ("returned while frozen" if outcome else
                          "kernel wait in CIFS (thread in D)" if any(s["dstate"] for s in samples.values()) else
                          "kernel wait in CIFS (interruptible)" if any(s["cifsFrames"] for s in samples.values()) else
                          "no kernel wait observed: blocked or slow managed code")
        note(f"STALL_CLASSIFICATION mount={mode} {classification}")
        check(not outcome or "outcome=Completed" not in outcome[-1], "while the share was frozen the operation did NOT report Completed")
        gate = re.findall(r"STORAGE_UNAVAILABLE[^\n]*gate=[^\n]*", text)
        note("STALL_GATE " + (gate[-1][:300] if gate else "(no gate line)"))
        if after == "resume":
            # #72 fix: the bounded pre-step probe returns the command while the share is still frozen.
            check(bool(outcome) and "StorageUnavailable" in outcome[-1] and outcome_at is not None and outcome_at < 60,
                  f"the import returned StorageUnavailable WHILE frozen, within the gate deadline (after {outcome_at} s)")

        if after == "kill":
            killed_at = time.monotonic()
            host.process.kill()   # SIGKILL while the share is still frozen
            try:
                host.process.wait(timeout=20)
                note(f"STALL_KILL exited while frozen after {time.monotonic() - killed_at:.1f} s (the wait was killable)")
                killable = True
            except Exception:  # noqa: BLE001 - subprocess.TimeoutExpired
                killable = False
                stall_sample(pid, "after-SIGKILL-still-frozen")
                note("STALL_KILL did NOT exit within 20 s of SIGKILL while frozen (unkillable kernel wait)")
            SHARE.signal_server(signal.SIGCONT)
            note("SMB_SERVER_RESUMED (SIGCONT)")
            if not killable:
                host.process.wait(timeout=180)
                note(f"STALL_KILL exited after the share resumed ({time.monotonic() - killed_at:.1f} s after SIGKILL)")
            host = lane.boot()
            state, recovered = recover_after_latch(host)
            note("STALL_RECOVERY " + (re.findall(r"IMPORT_OUTCOME[^\n]*", recovered) or ["(none)"])[-1][:300] + f" command={state}")
        else:
            SHARE.signal_server(signal.SIGCONT)
            note("SMB_SERVER_RESUMED (SIGCONT)")
            resumed = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=420).group(0)
            note(f"STALL_AFTER_RESUME {resumed[:300]} totalSecondsSinceFreeze={time.monotonic() - frozen_at:.1f}")
            state, recovered = recover_after_latch(host)
            note("STALL_RECOVERY " + (re.findall(r"IMPORT_OUTCOME[^\n]*", recovered) or ["(none)"])[-1][:300] + f" command={state}")
        final = verify_consistent(lane, f"after-72-{after}", [1], 2, [3])
        check(all(sha(lane.lyric(n)) == s for n, s in before_lyrics.items()), "every album lyric still has its original bytes")
        note(f"STALL_FINAL consistent=True lyricsPreserved=True mount={mode} after={after}")
    finally:
        SHARE.signal_server(signal.SIGCONT)
        host.stop()



# ------------------------------------------------------------------------------------------ issue #72: extended matrix
# Boundaries (writer fault points): after-gate-1 (a probe just ANSWERED), before-native-1 (the freeze lands inside stock's
# own file operations), before-relink-<tid> (lyric relink), before-finish (final verification / outcome write).
# After actions: resume | kill (SIGKILL) | sigterm (docker-stop semantics: SIGTERM, 30 s grace, then SIGKILL) |
# journal (the journal folder becomes inaccessible during the stall, then the share resumes).
# While frozen, a second manual import and an automatic cycle are pushed (concurrent writer commands).

def finish_recovery(lane: Lane, host, label: str) -> tuple[str, str]:
    """Recovery to the furthest SAFE state: completes, or follows the typed register-placed approval, or reports review."""
    state, text = recover_after_latch(host)
    if "outcome=OperatorApprovalRequired" in text:
        from run_disposable_m18 import approve, propose
        op = lane.op_root().name
        allowed, token, _ = propose(host, op, "register-placed")
        if allowed and token:
            result, text2 = approve(host, op, "register-placed", token)
            note(f"MATRIX_APPROVAL {label} {result}")
            text += text2
            state = "completed" if "outcome=Completed" in host.text() else state
    final = (re.findall(r"IMPORT_OUTCOME[^\n]*", host.text()) or ["(none)"])[-1]
    note(f"MATRIX_RECOVERY {label} command={state} last={final[:240]}")
    return state, final


def lane_72m(lane: Lane, boundary: str, after: str) -> None:
    import subprocess
    mode = "hard" if os.environ.get("CRESCENDARR_CIFS_HARD") == "1" else "soft"
    host = lane.boot()
    try:
        storage_layout(lane)
        plan = ready_plan(lane, host)
        point = boundary.replace("{tid}", str(lane.track_id(1)))
        note(f"MATRIX_SETUP mount={mode} boundary={point} after={after}")
        before_lyrics = {n: lane.track(n)["lyricSha"] for n in (1, 2)}
        (lane.base / "faults" / f"pause-{point}").write_text("armed\n")
        start = len(host.text())
        first = host.push(import_body(plan))
        host.wait_log(rf"FAULT_PAUSED {re.escape(point)}", deadline=240, start=start)
        SHARE.signal_server(signal.SIGSTOP)
        (lane.base / "faults" / f"release-{point}").write_text("go\n")
        frozen_at = time.monotonic()
        pid = host.process.pid
        time.sleep(3)
        second = host.push(import_body(plan))
        cycle = host.push({"name": "CrescendarrCycle", "reason": "72-matrix"})
        for at in (5, 25, 60):
            while time.monotonic() - frozen_at < at:
                time.sleep(0.5)
            stall_sample(pid, f"t+{at}s")
        text = host.text()[start:]
        outcomes = re.findall(r"IMPORT_OUTCOME[^\n]*", text)
        if point.startswith("before-native"):
            # The freeze must overlap STOCK's own filesystem I/O inside ImportApprovedTracks.Import, not merely sit near the
            # fault point: a thread in D inside a filesystem syscall, stock's Import has not returned (no NATIVE_IMPORT), and
            # no Crescendarr gate ran after the release (between this fault point and the importer call there is none).
            released = text.split("FAULT_RELEASED " + point, 1)[-1]
            blocked = blocked_syscalls(pid)
            note(f"NATIVE_IO_OVERLAP blocked={blocked} nativeReturned={'NATIVE_IMPORT' in released} gateAfterRelease={'STORAGE_UNAVAILABLE' in released}")
            check(any(s != "(none)" for _, s, _ in blocked), "a thread is in D inside a filesystem system call while frozen")
            check("NATIVE_IMPORT" not in released and "STORAGE_UNAVAILABLE" not in released,
                  "the blocked call is inside stock's Import (it has not returned, and no Crescendarr probe ran after the release)")
        commands = {}
        for name, cmd in (("first", first), ("second", second), ("cycle", cycle)):
            try:
                commands[name] = status(host.api("GET", f"command/{cmd['id']}"))
            except Exception as error:  # noqa: BLE001 - the API itself may be stuck behind frozen storage
                commands[name] = f"api-unavailable:{type(error).__name__}"
        note(f"MATRIX_WHILE_FROZEN boundary={point} outcomes={[o[:160] for o in outcomes]} published={text.count('OPERATION_PUBLISHED')} "
             f"natives={text.count('NATIVE_IMPORT ')} commands={commands} refusals={re.findall(r'(?:IMPORT_REFUSED|CYCLE_REFUSED|WRITER_REFUSED)[^\n]{0,160}', text)}")
        # before-finish: every mutation finished BEFORE the freeze; a verified Completed is honest there, nowhere else.
        if not point.startswith("before-finish"):
            check(not any("outcome=Completed" in o for o in outcomes), "while frozen, nothing reported Completed")
        published = set(re.findall(r"OPERATION_PUBLISHED op=([0-9a-f-]+)", text))   # every line is logged twice
        check(len(published) == 1, f"while the first operation is unresolved, no second operation was published ({published})")

        if after == "resume":
            SHARE.signal_server(signal.SIGCONT)
            note("SMB_SERVER_RESUMED")
            host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=420)
            time.sleep(5)
        elif after in ("kill", "sigterm"):
            sent = time.monotonic()
            host.process.send_signal(signal.SIGKILL if after == "kill" else signal.SIGTERM)
            grace = 20 if after == "kill" else 30
            try:
                host.process.wait(timeout=grace)
                note(f"MATRIX_STOP {after} exited while frozen after {time.monotonic() - sent:.1f} s")
            except subprocess.TimeoutExpired:
                stall_sample(pid, f"after-{after}")
                note(f"MATRIX_STOP {after} did NOT exit within {grace} s while frozen" + ("; escalating to SIGKILL (docker stop)" if after == "sigterm" else ""))
                if after == "sigterm":
                    host.process.kill()
            SHARE.signal_server(signal.SIGCONT)
            note("SMB_SERVER_RESUMED")
            host.process.wait(timeout=240)
            note(f"MATRIX_STOP {after} process gone {time.monotonic() - sent:.1f} s after the signal")
            host = lane.boot()
        elif after == "journal":
            journal = lane.base / "crescendarr"
            # Only an outcome produced AFTER the journal became inaccessible is judged (at before-finish the operation may
            # already have completed, honestly, before this point).
            finished_before = re.findall(r"IMPORT_OUTCOME[^\n]*", host.text()[start:])
            os.chmod(journal, 0)
            mark = len(host.text())
            note("MATRIX_JOURNAL journal folder made inaccessible (mode 000) during the stall")
            SHARE.signal_server(signal.SIGCONT)
            note("SMB_SERVER_RESUMED")
            if finished_before:
                note("MATRIX_JOURNAL_OUTCOME (finished before the journal became inaccessible) " + finished_before[-1][:240])
            else:
                outcome = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=mark, deadline=420).group(0)
                note("MATRIX_JOURNAL_OUTCOME " + outcome[:300])
                check("outcome=Completed" not in outcome, "with the journal inaccessible, the operation did NOT report Completed")
            time.sleep(5)
            os.chmod(journal, 0o755)
            note("MATRIX_JOURNAL journal folder accessible again")

        state, final = finish_recovery(lane, host, f"{point}-{after}")
        text = host.text()
        check(len(set(re.findall(r"OPERATION_PUBLISHED op=([0-9a-f-]+)", text))) <= 1, "no second operation was ever published")
        check(all(sha(lane.lyric(n)) == s for n, s in before_lyrics.items()), "every album lyric still has its original bytes")
        op = lane.op_root()
        journal_state = json.loads((op / "outcome.json").read_text()).get("outcome") if (op / "outcome.json").exists() else "(no terminal outcome)"
        note(f"MATRIX_JOURNAL_STATE boundary={point} after={after} outcome={journal_state}")
        if "outcome=Completed" in final:
            verify_consistent(lane, f"after-72m-{point}-{after}", [1], 2, [3])
            note(f"MATRIX_FINAL boundary={point} after={after} result=Completed consistent=True lyricsPreserved=True")
        else:
            check("outcome=Completed" not in final, "an unfinished operation never claims Completed")
            note(f"MATRIX_FINAL boundary={point} after={after} result=NOT-COMPLETED ({final[:160]}) lyricsPreserved=True: honest review state")
    finally:
        try:
            os.chmod(lane.base / "crescendarr", 0o755)
        except OSError:
            pass
        SHARE.signal_server(signal.SIGCONT)
        host.stop()



SECOND = "Crescendarr Second Album [good]"


def lane_other_album(lane: Lane) -> None:
    """#72 matrix: a DIFFERENT album with its own valid completed download while an earlier operation is unresolved. The
    first command has RETURNED (the storage gate) so Lidarr's command queue is free, and a restart replaces the OS lock:
    only the durable unresolved-operation rule can refuse the second album."""
    from run_disposable_m18 import approve, propose
    from run_disposable_m17 import field, plan_until_completed
    import shutil
    check(lane.seed.get("second"), "the fixture seeded a second album with its own completed download")
    host = lane.boot()
    try:
        storage_layout(lane)
        plan = ready_plan(lane, host)
        shutil.move(str(lane.base / "prepared" / SECOND), str(lane.watch / SECOND))
        (lane.base / "faults" / "pause-after-native-1").write_text("armed\n")
        start = len(host.text())
        host.push(import_body(plan))
        host.wait_log(r"FAULT_PAUSED after-native-1", deadline=240, start=start)
        SHARE.signal_server(signal.SIGSTOP)
        (lane.base / "faults" / "release-after-native-1").write_text("go\n")
        first = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=120).group(0)
        note("OTHER_FIRST_WHILE_FROZEN " + first[:240])
        check("outcome=StorageUnavailable" in first, "the first command RETURNED (StorageUnavailable) while frozen: Lidarr's queue is free")
        SHARE.signal_server(signal.SIGCONT)
        note("SMB_SERVER_RESUMED (the first operation stays unresolved in the journal)")
        time.sleep(8)

        library = lane.base / "library"
        def attempt(label: str, h) -> str:
            second = plan_until_completed(h, SECOND)
            check(field(second, "disposition") == "Ready", f"{label}: the second album's download has a Ready plan of its own")
            mark = len(h.text())
            before = files_state(library)
            h.command({"name": "CrescendarrImport", "downloadId": field(second, "download"), "planId": field(second, "planId")})
            text = h.text()[mark:]
            note(f"OTHER_{label.upper()} " + (re.findall(r"(?:IMPORT_REFUSED|IMPORT_OUTCOME)[^\n]*", text) or ["(none)"])[-1][:360])
            return text, before

        text, before = attempt("after-resume", host)
        check("IMPORT_REFUSED" in text and "an earlier writer operation is unresolved" in text and "OPERATION_PUBLISHED" not in text,
              "a different album is refused by the GLOBAL unresolved-operation rule (not the album block, not the queue)")
        check(files_state(library) == before, "zero library change")
        host.stop()

        host = lane.boot()   # a new process: the OS lock of the first process is gone
        text, before = attempt("after-restart", host)
        check("an earlier writer operation is unresolved" in text and "OPERATION_PUBLISHED" not in text and files_state(library) == before,
              "after a restart (new lock owner) the different album is STILL refused: the block is durable, not the lock")

        state, recovered = recover_after_latch(host)
        if "outcome=OperatorApprovalRequired" in recovered:
            op = lane.op_root().name
            allowed, token, _ = propose(host, op, "register-placed")
            approve(host, op, "register-placed", token)
        check("outcome=Completed" in host.text(), "the first operation was recovered to Completed")
        verify_consistent(lane, "after-first-recovered", [1], 2, [3])

        text, before = attempt("after-recovery", host)
        check("outcome=Completed" in text and "OPERATION_PUBLISHED" in text, "with nothing unresolved the second album imports (the refusal was the rule, not a blanket failure)")
        note("OTHER_ALBUM_COMPLETE globalExclusion=durable queueIndependent=True lockIndependent=True")
    finally:
        SHARE.signal_server(signal.SIGCONT)
        host.stop()


def run(bin_dir: Path, plugin: Path, seeder: Path, name: str, base: Path, export: Path, state: Path) -> None:
    global SHARE
    SHARE = CifsShare(export, base / "library", state)
    SHARE.configure()
    SHARE.start_server()
    SHARE.mount()
    note(f"CIFS_EVIDENCE {json.dumps(SHARE.evidence())}")
    lane = prepare(bin_dir, plugin, seeder, base, "twelve" if name == "cifs-twelve" else "three-second-album" if name == "cifs-72-other-album" else "three")
    {"cifs-three": lambda: lane_baseline(lane, [1], 2, [3]), "cifs-twelve": lambda: lane_baseline(lane, list(range(1, 12)), 12, []),
     "cifs-sigkill-rescan": lambda: lane_sigkill_rescan(lane), "cifs-server-loss": lambda: lane_server_loss(lane),
     "cifs-unmounted": lambda: lane_unmounted(lane), "cifs-readonly": lambda: lane_readonly(lane),
     "cifs-72-resume": lambda: lane_72(lane, "resume"), "cifs-72-kill": lambda: lane_72(lane, "kill"),
     "cifs-72-other-album": lambda: lane_other_album(lane)}[name]() if not name.startswith("cifs-72m:") \
        else lane_72m(lane, name.split(":")[1], name.split(":")[2])
    note(f"M23_LANE_COMPLETE {name}")


def main() -> int:
    if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("CI") != "true":
        raise RuntimeError("Disposable CI runner required.")
    runner = Path(os.environ["RUNNER_TEMP"]).resolve()
    if len(sys.argv) != 5 or (sys.argv[4] not in LANES and not re.fullmatch(r"cifs-72m:(after-gate-1|before-native-1|before-relink-\{tid\}|before-finish):(resume|kill|sigterm|journal)", sys.argv[4])):
        raise ValueError(__doc__)
    bin_dir, plugin, seeder = (Path(a).resolve(strict=True) for a in sys.argv[1:4])
    name = sys.argv[4]
    base = Path(tempfile.mkdtemp(prefix=f"crescendarr-m23-{re.sub(r'[^a-z0-9-]', '_', name)}-", dir=runner)).resolve()
    export = Path(tempfile.mkdtemp(prefix="crescendarr-m23-export-", dir=runner)).resolve()
    state = Path(tempfile.mkdtemp(prefix="crescendarr-m23-samba-", dir=runner)).resolve()
    try:
        run(bin_dir, plugin, seeder, name, base, export, state)
        return 0
    except Failure as failure:
        print(f"M23_FAILED: {failure}", file=sys.stderr)
        note(f"M23_FAILED: {failure}")
        return 1
    finally:
        if SHARE:
            SHARE.teardown()
        for log in sorted(base.glob("boot*.log"), key=lambda p: int(re.sub(r"\D", "", p.name) or 0)):
            print(f"=== {log.name} (Crescendarr and error lines) ===")
            for line in log.read_text(encoding="utf-8", errors="replace").splitlines():
                if line.startswith("CRESCENDARR") or any(k in line for k in ("Exception", "[Error]", "[Fatal]", "RecycleBin", "DiskScanService", "ImportApprovedTracks", "MediaFileTableCleanup", "TrackFileMovingService")):
                    print(line[:2000])
        (runner / f"m23-{re.sub(r'[^a-z0-9-]', '_', name)}-evidence.txt").write_text("\n".join(m17.EVIDENCE) + "\n", encoding="utf-8")
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a", encoding="utf-8") as handle:
                handle.write(f"### M23 {name}\n\n```\n" + "\n".join(m17.EVIDENCE[-150:]) + "\n```\n")


if __name__ == "__main__":
    sys.exit(main())
