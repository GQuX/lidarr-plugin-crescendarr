#!/usr/bin/env python3
"""M31b-2 Phase 7: the GENUINE kernel D-state experiment (fresh disposable GitHub-hosted VM ONLY).

A loopback Samba server and a real kernel CIFS **hard** mount (a frozen server blocks reads in uninterruptible sleep
until it resumes). Part 1 runs the REAL runner on the pinned fpcalc with a staged file deliberately placed on the share
(production never does this) and freezes the server mid-read:
  - the runner must return Unresolved with the fpcalc process in state D;
  - a NEW process (a restart) must refuse to launch;
  - after SIGCONT the process must exit and a new process must be allowed again.
Part 2 stages a library file from the frozen share through the stager: the worker must latch stuck within its deadline,
never add a thread, and leave no staged file.

Usage: dstate_experiment.py <fpcalc dir> <Disk.Spec dll> <workdir>
"""
from __future__ import annotations

import json
import os
import signal
import struct
import subprocess
import sys
import time
import wave
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from cifs_fixture import CifsShare  # noqa: E402

failures: list[str] = []


def check(condition: bool, what: str) -> None:
    print(("CHECK_OK " if condition else "CHECK_FAILED ") + what, flush=True)
    if not condition:
        failures.append(what)


def write_wav(path: Path, seconds: int) -> None:
    rate = 44100
    with wave.open(str(path), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(rate)
        block = b"".join(struct.pack("<h", int(12000 * ((i * 7) % 200 - 100) / 100)) for i in range(rate))
        for _ in range(seconds):
            w.writeframes(block)


def driver(dll: str, *args: str, env: dict | None = None, timeout: float = 120) -> dict:
    proc = subprocess.Popen(["dotnet", dll, "dstate", *args], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                            env={**os.environ, **(env or {})})
    deadline = time.monotonic() + timeout
    for line in proc.stdout:
        print("  driver:", line.rstrip()[:400], flush=True)
        if line.startswith("RESULT "):
            payload = line[len("RESULT "):].strip()
            try:
                return json.loads(payload)
            except json.JSONDecodeError:
                return {"error": payload}
        if time.monotonic() > deadline:
            break
    return {"error": "no result"}


def read_result(proc: subprocess.Popen, seconds: float) -> dict:
    import selectors
    sel = selectors.DefaultSelector()
    sel.register(proc.stdout, selectors.EVENT_READ)
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if not sel.select(timeout=max(0.1, deadline - time.monotonic())):
            continue
        line = proc.stdout.readline()
        if not line:
            break
        print("  driver:", line.rstrip()[:600], flush=True)
        if line.startswith("RESULT "):
            return json.loads(line[len("RESULT "):])
    return {}


def dump(pid: int, label: str) -> None:
    for task in sorted(Path(f"/proc/{pid}/task").glob("*")) if Path(f"/proc/{pid}/task").exists() else []:
        tid = task.name
        def read(name: str) -> str:
            r = subprocess.run(["sudo", "-n", "cat", f"/proc/{pid}/task/{tid}/{name}"], capture_output=True, text=True)
            return (r.stdout or r.stderr).strip().replace(chr(10), " <- ")
        comm, wchan, stat = read("comm"), read("wchan"), read("stat")
        state = stat[stat.rfind(")") + 2] if ")" in stat else "?"
        stack = read("stack")
        if label.endswith("-in-D") or state != "S" or "futex" not in stack:
            print(f"DUMP {label} pid {pid} tid {tid} comm={comm} state={state} wchan={wchan} stack={stack[:600]}", flush=True)


def proc_state(pid: int) -> str | None:
    try:
        text = Path(f"/proc/{pid}/stat").read_text()
        return text[text.rindex(")") + 2]
    except (FileNotFoundError, ProcessLookupError, OSError):
        return None


def fpcalc_pids(marker: str) -> list[int]:
    """Only real fpcalc processes (exact process name), not the driver whose command line also contains the name."""
    out = subprocess.run(["pgrep", "-x", "fpcalc"], capture_output=True, text=True).stdout.split()
    return [int(p) for p in out if marker in Path(f"/proc/{p}/cmdline").read_bytes().decode(errors="replace")]


def stacks(pid: int) -> str:
    out = []
    for task in sorted(Path(f"/proc/{pid}/task").glob("*")) if Path(f"/proc/{pid}/task").exists() else []:
        r = subprocess.run(["sudo", "-n", "cat", f"/proc/{pid}/task/{task.name}/stack"], capture_output=True, text=True)
        out.append(r.stdout.strip().replace(chr(10), " <- "))
    return " || ".join(out)


READ_PATH = ("cifs_readv", "cifs_strict_readv", "cifs_file_read_iter", "netfs_", "filemap_read", "filemap_get_pages",
             "smb2_async_readv", "cifs_readpage", "cifs_read", "folio_wait", "wait_on_page", "cifs_readahead")


def mid_read(dll: str, fpcalc_dir: str, root: Path, share, store: Path) -> None:
    name = "fedcba9876543210fedcba9876543210.wav"
    write_wav(root / "export" / "staging" / name, 1500)
    cifs_staging = root / "mnt" / "staging"
    for _ in range(50):
        if (cifs_staging / name).exists():
            break
        time.sleep(0.2)
    go = root / "go-midread"
    go.write_text("go")                                           # no pause before the launch
    proc = subprocess.Popen(["dotnet", dll, "dstate", "launch", fpcalc_dir, str(cifs_staging), str(store), name, str(go)],
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    pid, frozen_after = None, None
    deadline = time.monotonic() + 30
    while time.monotonic() < deadline and frozen_after is None:
        if pid is None:
            pids = fpcalc_pids(name)
            pid = pids[0] if pids else None
            time.sleep(0.002)
            continue
        try:
            io = dict(l.split(": ") for l in Path(f"/proc/{pid}/io").read_text().splitlines())
            held = any(os.readlink(f"/proc/{pid}/fd/{fd}").endswith(name) for fd in os.listdir(f"/proc/{pid}/fd"))
        except OSError:
            break                                                 # it already finished
        if held and int(io.get("rchar", "0")) > 0:
            share.signal_server(signal.SIGSTOP)
            frozen_after = int(io["rchar"])
    print(f"MIDREAD fpcalc pid {pid}; server frozen after {frozen_after} bytes read by fpcalc", flush=True)
    # Observe WHILE frozen and before the runner's 8 s timeout: where is fpcalc blocked?
    blocked_state, blocked_stack = None, ""
    if frozen_after is not None:
        time.sleep(2)
        blocked_state = proc_state(pid)
        blocked_stack = stacks(pid) if blocked_state in ("D", "S") else ""
    print(f"MIDREAD while frozen (2 s): fpcalc state {blocked_state}; stack={blocked_stack[:900]}", flush=True)
    result = read_result(proc, 40)
    if not result:
        print("MIDREAD runner did not return within 40 s", flush=True)
        dump(proc.pid, "midread-driver")
    state = proc_state(pid) if pid else None
    print(f"MIDREAD runner {result.get('Status')} in {result.get('seconds')} s; fpcalc state afterwards {state}", flush=True)
    in_read = blocked_state == "D" and any(s in blocked_stack for s in READ_PATH) and "path_openat" not in blocked_stack
    if frozen_after is None or not in_read:
        print(f"MIDREAD_INCONCLUSIVE fpcalc was not shown blocked in a read path (frozen_after={frozen_after}, state while frozen={blocked_state}); "
              "the mid-read case remains UNVERIFIED", flush=True)
    else:
        print("MIDREAD_PROVEN fpcalc was in uninterruptible sleep inside a CIFS read, after reading", flush=True)
        check(result.get("seconds", 99) < 8 + 4 + 3, f"mid-read: the runner returns within its bound ({result.get('seconds')} s)")
        if result.get("Status") == "Unresolved":
            print("MIDREAD_OUTCOME unkillable read wait: Unresolved", flush=True)
            restarted = driver(dll, "check", fpcalc_dir, str(store))
            check(restarted.get("MayLaunch") is False, f"mid-read: a NEW process refuses to launch ({restarted.get('Reason')})")
        else:
            # A killable wait (TASK_KILLABLE shows D but dies on SIGKILL): safe only if the runner reports the kill AND the
            # process is really gone while the share is STILL frozen.
            print(f"MIDREAD_OUTCOME killable read wait: {result.get('Status')}, fpcalc state {state} while the share is still frozen", flush=True)
            check(result.get("Status") in ("TimedOut", "UnexpectedDescendant") and state in (None, "Z"),
                  f"mid-read: SIGKILL ended the blocked read and the runner reports the kill ({result.get('Status')}, state {state})")
            free = driver(dll, "check", fpcalc_dir, str(store))
            check(free.get("MayLaunch") is True, f"mid-read: with fpcalc confirmed gone, the slot is free even while frozen ({free.get('Reason')})")
    share.signal_server(signal.SIGCONT)
    for _ in range(300):
        if pid is None or proc_state(pid) in (None, "Z"):
            break
        time.sleep(0.2)
    try:
        proc.wait(timeout=30)
    except subprocess.TimeoutExpired:
        proc.kill()
    if pid is not None:
        check(proc_state(pid) in (None, "Z"), "mid-read: after the server resumes, fpcalc ends")
    time.sleep(1)
    cleared = driver(dll, "check", fpcalc_dir, str(store))
    check(cleared.get("MayLaunch") is True, f"mid-read: once confirmed gone, a new launch is allowed ({cleared.get('Reason')})")


def main() -> int:
    fpcalc_dir, dll, work = sys.argv[1:4]
    root = Path(work)
    share = CifsShare(root / "export", root / "mnt", root / "samba")
    share.options = share.options.replace("soft,", "hard,")
    try:
        share.configure()
        share.start_server()
        share.mount()
        cifs_lines = [l for l in Path("/proc/mounts").read_text().splitlines() if l.split()[2:3] == ["cifs"]]
        print("cifs mounts: " + " | ".join(cifs_lines), flush=True)
        check(share.fstype() == "cifs" and len(cifs_lines) == 1 and "hard" in cifs_lines[0].split()[3].split(","),
              "a real kernel CIFS HARD mount (the 'hard' option on the CIFS mount itself)")

        # ---- part 1: fpcalc in D state -----------------------------------------------------------------------------
        name = "0123456789abcdef0123456789abcdef.wav"
        (root / "export" / "staging").mkdir(parents=True, exist_ok=True)
        os.chmod(root / "export" / "staging", 0o777)
        write_wav(root / "export" / "staging" / name, 1500)          # 25 minutes: the whole-file read lasts
        store = root / "store"
        cifs_staging = root / "mnt" / "staging"
        for _ in range(50):
            if (cifs_staging / name).exists():
                break
            time.sleep(0.2)
        go = root / "go-freeze"
        proc = subprocess.Popen(["dotnet", dll, "dstate", "launch", fpcalc_dir, str(cifs_staging), str(store), name, str(go)],
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        for line in proc.stdout:
            print("  driver:", line.rstrip()[:400], flush=True)
            if line.startswith("READY_TO_FREEZE"):
                break
        share.signal_server(signal.SIGSTOP)
        time.sleep(3)                                    # past the attribute cache (actimeo=1): the next access must reach the server
        print("SMB server frozen (SIGSTOP) before fpcalc opens its input", flush=True)
        go.write_text("go")
        pid = None
        for _ in range(200):
            pids = fpcalc_pids(name)
            if pids:
                pid = pids[0]
                break
            time.sleep(0.05)
        check(pid is not None, "the real fpcalc started on the frozen share")
        result = read_result(proc, 40)
        if not result:
            # The runner did not return within its own bounds: record exactly where every thread is blocked.
            print("RUNNER_DID_NOT_RETURN within 40 s; kernel state of the driver and fpcalc follows", flush=True)
            dump(proc.pid, "driver")
            if pid:
                dump(pid, "fpcalc")
            share.signal_server(signal.SIGCONT)
            print("SMB server resumed (SIGCONT) to release the driver", flush=True)
            result = read_result(proc, 60)
            check(False, f"the runner returned within its deadline while the share was frozen (it returned only after resume: {result.get('Status')})")
            failures_summary = True
        try:
            proc.wait(timeout=30)
        except subprocess.TimeoutExpired:
            proc.kill()
        state = proc_state(pid) if pid else None
        print(f"fpcalc pid {pid} state after the runner returned: {state}", flush=True)
        check(result.get("seconds", 99) < 8 + 4 + 3, f"the runner returned within the timeout plus the shared cleanup allowance ({result.get('seconds')} s)")
        status = result.get("Status")
        if status == "Unresolved":
            # Outcome (a): the kernel wait was NOT killable; SIGKILL stays pending while the share is frozen.
            print("OBSERVED_OUTCOME unkillable-wait: fpcalc stayed in the kernel after SIGKILL", flush=True)
            check("did not exit after SIGKILL" in result.get("Detail", ""), f"Unresolved for the right reason ({result.get('Detail')})")
            check(state == "D", f"the killed fpcalc is genuinely in uninterruptible sleep (state {state})")
            dump(pid, "fpcalc-in-D")             # where in the kernel it is blocked (evidence, not a check)
            record = json.loads(result.get("record") or "{}")
            check(record.get("State") == "Unresolved" and record.get("Fpcalc", {}).get("Pid") == pid, "the reservation records it as Unresolved with its identity")
            restarted = driver(dll, "check", fpcalc_dir, str(store))
            check(restarted.get("MayLaunch") is False and "state D" in restarted.get("Reason", ""),
                  f"a NEW process (restart) refuses to launch while it is in D state ({restarted.get('Reason')})")
            share.signal_server(signal.SIGCONT)
            print("SMB server resumed (SIGCONT)", flush=True)
            for _ in range(300):
                if proc_state(pid) in (None, "Z"):
                    break
                time.sleep(0.2)
            check(proc_state(pid) in (None, "Z"), "after the server resumes, the pending SIGKILL ends the process")
            time.sleep(1)
            cleared = driver(dll, "check", fpcalc_dir, str(store))
            check(cleared.get("MayLaunch") is True, f"once it is confirmed gone, a new process may launch again ({cleared.get('Reason')})")
        else:
            # Outcome (b): the kernel wait was KILLABLE (TASK_KILLABLE shows as D but dies on SIGKILL).
            print(f"OBSERVED_OUTCOME killable-wait: fpcalc died on SIGKILL while the share was frozen (runner status {status})", flush=True)
            check(status in ("TimedOut", "UnexpectedDescendant") and state in (None, "Z"), f"the process is gone and the runner reports a kill ({status}, state {state})")
            free = driver(dll, "check", fpcalc_dir, str(store))
            check(free.get("MayLaunch") is True, f"with the process confirmed gone, the slot is free ({free.get('Reason')})")
            share.signal_server(signal.SIGCONT)
            print("SMB server resumed (SIGCONT)", flush=True)

        # ---- part 1b: freeze MID-READ (after fpcalc's first successful read) --------------------------------------------
        # Part 1 freezes before the open, so fpcalc blocks in path lookup. Here fpcalc opens the file and reads from it
        # first; the server is frozen as soon as its read counter moves. Only a kernel stack in a READ path counts as
        # proof; anything else is reported INCONCLUSIVE (never a pass, never silently).
        mid_read(dll, fpcalc_dir, root, share, store)

        # ---- part 2: staging from the frozen share -------------------------------------------------------------------
        library_file = root / "export" / "library.wav"
        write_wav(library_file, 600)
        cifs_file = root / "mnt" / "library.wav"
        for _ in range(50):
            if cifs_file.exists():
                break
            time.sleep(0.2)
        stat = os.stat(cifs_file)
        ticks = int(stat.st_mtime_ns // 100) + 621355968000000000       # .NET ticks
        share.signal_server(signal.SIGSTOP)
        time.sleep(3)                                                   # let the attribute cache expire (actimeo=1)
        staged = driver(dll, "stage", str(cifs_file), str(root / "state2"),
                        env={"EXPERIMENT_SIZE": str(stat.st_size), "EXPERIMENT_MTIME_TICKS": str(ticks)}, timeout=60)
        check(staged.get("first") == "StorageUnavailable" and staged.get("firstSeconds", 99) < 3 + 2,
              f"staging from the frozen share stops within its 3 s deadline ({staged.get('first')}, {staged.get('firstSeconds')} s)")
        check(staged.get("stuck") is True and staged.get("threads") == 1, "the worker latched stuck; no replacement thread")
        check(staged.get("second") == "StorageUnavailable" and staged.get("threads") == 1, "a second attempt issues nothing and adds no thread")
        check(staged.get("stagedFiles") == 0 and staged.get("attempts") == 0, "no staged file was created or left recorded")
        share.signal_server(signal.SIGCONT)
    finally:
        try:
            share.signal_server(signal.SIGCONT)
        except Exception:  # noqa: BLE001
            pass
        share.teardown()

    print("DSTATE_EXPERIMENT_OK" if not failures else "DSTATE_EXPERIMENT_FAILED " + "; ".join(failures), flush=True)
    return 0 if not failures else 1


if __name__ == "__main__":
    sys.exit(main())
