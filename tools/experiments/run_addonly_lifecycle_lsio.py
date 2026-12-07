#!/usr/bin/env python3
"""Guarded manual Add-only candidate lifecycle in the LinuxServer.io Lidarr 3.1.6.5079 container (disposable CI only).

  1. the PUBLISHED audit beta 2 asset (real GitHub release, pinned by SHA-256) is installed, configured and run;
  2. upgrade to the Add-only candidate: it loads INERT (safe default), creates no writer state, keeps the audit state;
  3. explicit release configuration; a proposal is approved with its code; the import is killed mid-add; while it is
     unresolved the health message carries the prominent DO-NOT-ROLL-BACK warning; the recovery code completes it;
  4. rollback to audit beta 2 (only after resolution; rollback with unresolved operations is unsupported): it runs, and
     every writer state file is preserved byte for byte;
  5. re-upgrade: the journal store reopens Present (same instance identity), nothing is lost;
  6. stock UninstallPlugin: no Crescendarr code runs afterwards; the library is unchanged; state files remain.

Writer prototype on a disposable runner; write-enabled stays NO-GO. Nothing is published.
Usage: run_addonly_lifecycle_lsio.py <host-lidarr-bin> <addonly-dll> <seeder-dll> <image>
"""
from __future__ import annotations

import hashlib
import io
import json
import os
import re
import shutil
import sys
import tempfile
import time
import zipfile
from pathlib import Path
from urllib.request import Request, urlopen

sys.path.insert(0, str(Path(__file__).resolve().parent))
import run_disposable_m17 as m17  # noqa: E402
from run_disposable_m17 import Failure, check, files_state, note, sha, status  # noqa: E402
from run_disposable_m18 import (addonly_settings, album_untouched, prepare, ready_plan, release_configure, writer_connect)  # noqa: E402
from run_disposable_m27 import NAME, DockerHost, URL, connect, cycle  # noqa: E402

BETA2_ZIP = "https://github.com/GQuX/lidarr-plugin-crescendarr/releases/download/v0.25.0-audit-beta.2/Crescendarr-v0.25.0-audit-beta.2.net8.0.zip"
BETA2_ZIP_SHA256 = "2ce2b0e4ee057d617104bdc7212fcf1ebe66d1e7b6b617ccb2f6fba5699bc4df"
BETA2_DLL_SHA256 = "c4f1434ea65599dee6b648179730a0437465170db8da1b09638a26f065edde16"


def tree(path: Path) -> dict[str, str]:
    return {str(p.relative_to(path)): sha(p) for p in sorted(path.rglob("*")) if p.is_file()} if path.exists() else {}


def put(dll: bytes, folder: Path) -> None:
    folder.mkdir(parents=True, exist_ok=True)
    (folder / "Lidarr.Plugin.Crescendarr.dll").write_bytes(dll)


def run(bin_dir: Path, addonly: Path, seeder: Path, image: str, base: Path) -> None:
    with urlopen(Request(BETA2_ZIP, headers={"User-Agent": "crescendarr-ci"}), timeout=120) as response:
        archive = response.read()
    check(hashlib.sha256(archive).hexdigest() == BETA2_ZIP_SHA256, "the published audit beta 2 asset has its published SHA-256")
    beta2 = zipfile.ZipFile(io.BytesIO(archive)).read("Lidarr.Plugin.Crescendarr.dll")
    check(hashlib.sha256(beta2).hexdigest() == BETA2_DLL_SHA256, "audit beta 2 DLL identity")
    candidate = addonly.read_bytes()

    lane = prepare(bin_dir, addonly, seeder, base, "three")
    for installed in list((lane.data / "plugins").iterdir()):
        shutil.rmtree(installed)
    folder = lane.data / "plugins" / "GQuX" / "lidarr-plugin-crescendarr"   # the stock installer's location
    put(beta2, folder)
    args = ["--network", "host", "-e", f"PUID={os.getuid()}", "-e", f"PGID={os.getgid()}", "-e", "TZ=Etc/UTC",
            "-e", f"Lidarr__Server__Port={m17.PORT}", "-e", "Lidarr__Server__BindAddress=127.0.0.1",
            # disposable test hooks only (fault points); the release guard itself does not read these
            "-e", "CRESCENDARR_M17_OPT_IN=DISPOSABLE_SYNTHETIC_ONLY", "-e", "CI=true", "-e", "GITHUB_ACTIONS=true",
            "-v", f"{lane.data}:/config", "-v", f"{base}:{base}"]
    host = DockerHost(image, args, lane.data, base / "container.log")
    library = base / "library"
    try:
        # 1. audit beta 2 in ordinary use
        host.start("CRESCENDARR AUDIT_BUILD_READY")
        check("version=0.25.0-audit-beta.2+" in host.text(), "audit beta 2 runs in the LinuxServer.io container")
        client = [c["id"] for c in host.api("GET", "downloadclient") if c.get("name", "").startswith("Crescendarr Synthetic")]
        connect(host, 1, client, str(base / "downloads"))
        check("AUDIT_CYCLE_SUMMARY" in cycle(host), "audit beta 2 ran an audit cycle")

        # 2. upgrade to the Add-only candidate: inert by default (baseline taken once Lidarr has STOPPED: audit beta 2
        #    may still finish its own startup cycle after the explicit one)
        host.stop()
        audit_state = tree(lane.data / "crescendarr-audit")
        library_before = files_state(library)
        put(candidate, folder)
        host.start("CRESCENDARR READY")
        text = host.text().rsplit("WRITER_BUILD_READY", 1)[-1]
        note("LIFECYCLE_UPGRADED " + (re.findall(r"CRESCENDARR READY[^\n]*", host.text()) or ["(none)"])[-1][:240])
        check("READY configured=false" in text, "after the upgrade the Add-only build is INERT until the operator opts in (safe default)")
        check(not (base / "crescendarr").exists() and not (lane.data / "crescendarr-writer" / "journal-store.json").exists(), "no writer state was created by the upgrade")
        check(tree(lane.data / "crescendarr-audit") == audit_state and files_state(library) == library_before, "audit state and library unchanged by the upgrade")
        listed = host.api("GET", "notification")
        note(f"LIFECYCLE_NOTIFICATIONS {[n.get('implementation') for n in listed]}")
        # Regression (beta 1 published without its repository identity): the installed Add-only build must be listed in
        # System > Plugins with the repository identity and its version, so stock can offer its future updates.
        installed = [p for p in host.api("GET", "system/plugins") if p.get("name") == "lidarr-plugin-crescendarr"]
        note(f"LIFECYCLE_PLUGIN_LISTING {installed}")
        check(len(installed) == 1 and installed[0].get("owner") == "GQuX" and installed[0].get("githubUrl") == "https://github.com/GQuX/lidarr-plugin-crescendarr"
              and installed[0].get("installedVersion") == "0.26.0.0 (addonly-beta.3)",
              "System > Plugins lists the installed Add-only build as GQuX/lidarr-plugin-crescendarr 0.26.0.0 (addonly-beta.3)")

        # 3. explicit configuration, approval, an interrupted add, the rollback warning, recovery
        plan = ready_plan(lane, host)          # performs the operator's release configuration (release guard)
        downloads, library_root = (base / "downloads").resolve(), library.resolve()
        check(not str(downloads).startswith(str(library_root) + "/") and not str(library_root).startswith(str(downloads) + "/"),
              "the completed-download root and the library root are SEPARATE trees (as in SABnzbd deployments)")
        check(not (library_root / "downloads").exists(), "no completed download lives inside the library root")
        addonly_settings(host)
        host.command({"name": "CrescendarrCycle", "reason": "lifecycle-propose"})
        proposals = json.loads((lane.data / "crescendarr-writer" / "proposals.json").read_text())
        check(len(proposals) == 1, "one Add-only proposal")
        (lane.faults / "pause-after-native-1").write_text("armed\n")
        writer_connect(host, 1, proposals[0]["Code"])
        start = len(host.text())
        host.push({"name": "CrescendarrCycle", "reason": "lifecycle-approve"})
        host.wait_log(r"FAULT_PAUSED after-native-1", deadline=300, start=start)
        host.kill()
        host.start("CRESCENDARR READY")
        host.command({"name": "CrescendarrCycle", "reason": "lifecycle-recovery-code"})
        host.command({"name": "CheckHealth"})
        health = " | ".join(h.get("message", "") for h in host.api("GET", "health"))
        note("LIFECYCLE_UNRESOLVED_HEALTH " + health[:600])
        check("DO NOT roll back" in health, "while an operation is unresolved the health message warns prominently against rollback")
        code = re.search(r"To run recovery, type code ([0-9A-F]{6})", health)
        check(code is not None, "the health message offers a recovery code")
        writer_connect(host, 1, code.group(1))
        start = len(host.text())
        host.command({"name": "CrescendarrCycle", "reason": "lifecycle-recover"})
        host.wait_log(r"IMPORT_OUTCOME[^\n]*outcome=Completed", start=start, deadline=300)
        album_untouched(lane, "lifecycle-recovered")
        check(lane.view("lifecycle-recovered")[3]["trackFileId"] > 0, "track 3 was added after recovery")
        host.command({"name": "CheckHealth"})
        check(not any("operation(s) need an operator" in h.get("message", "") for h in host.api("GET", "health")), "nothing is unresolved before the rollback")
        writer_state = tree(lane.data / "crescendarr-writer")
        journal = tree(base / "crescendarr")
        library_added = files_state(library)

        # 4. rollback to audit beta 2 (resolved state only)
        host.stop()
        put(beta2, folder)
        host.start("CRESCENDARR AUDIT_BUILD_READY")
        check("AUDIT_CYCLE_SUMMARY" in cycle(host), "audit beta 2 runs again after the rollback")
        check(tree(lane.data / "crescendarr-writer") == writer_state and tree(base / "crescendarr") == journal, "the rollback preserved every writer state file")
        check(files_state(library) == library_added, "the rollback changed nothing in the library")

        # 5. re-upgrade: the journal reopens
        host.stop()
        put(candidate, folder)
        host.start("CRESCENDARR READY")
        check("READY configured=true" in host.text().rsplit("WRITER_BUILD_READY", 1)[-1], "the re-upgraded build is configured (settings kept)")
        start = len(host.text())
        host.command({"name": "CrescendarrOperatorStatus"})
        check("journalStore=Present" in host.text()[start:], "the journal store reopens Present after the re-upgrade (same instance)")

        # 6. uninstall through the stock command
        check(status(host.command({"name": "UninstallPlugin", "githubUrl": URL}, deadline=120)) == "completed", "stock UninstallPlugin completed")
        check(not folder.exists(), "the plugin folder was removed")
        host.restart("")
        time.sleep(20)
        after = host.text().rsplit("Application started", 1)[-1] if "Application started" in host.text() else host.text()[-20000:]
        check("WRITER_BUILD_READY" not in after.split("CONTAINER_STOPPED")[-1], "no Crescendarr code runs after uninstall")
        check(files_state(library) == library_added, "uninstall changed nothing in the library")
        check(tree(lane.data / "crescendarr-writer") != {} and tree(base / "crescendarr") != {}, "writer state files remain after uninstall (the operator decides)")
        note("ADDONLY_LIFECYCLE_COMPLETE beta2 -> addonly (inert) -> approve -> interrupted -> recovery -> rollback -> re-upgrade -> uninstall")
    finally:
        host.stop()
        import subprocess
        subprocess.run(["docker", "rm", "-f", NAME], capture_output=True)


def main() -> int:
    if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("CI") != "true":
        raise RuntimeError("Disposable CI runner required.")
    if len(sys.argv) != 5:
        raise ValueError(__doc__)
    bin_dir, addonly, seeder = (Path(a).resolve(strict=True) for a in sys.argv[1:4])
    runner = Path(os.environ["RUNNER_TEMP"]).resolve()
    base = Path(tempfile.mkdtemp(prefix="crescendarr-addonly-lifecycle-", dir=runner)).resolve()
    try:
        run(bin_dir, addonly, seeder, sys.argv[4], base)
        return 0
    except Failure as failure:
        note(f"ADDONLY_LIFECYCLE_FAILED: {failure}")
        print(f"ADDONLY_LIFECYCLE_FAILED: {failure}", file=sys.stderr)
        return 1
    finally:
        (runner / "addonly-lifecycle-evidence.txt").write_text("\n".join(m17.EVIDENCE) + "\n", encoding="utf-8")
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a", encoding="utf-8") as handle:
                handle.write("### Add-only lifecycle (LinuxServer.io)\n\n```\n" + "\n".join(m17.EVIDENCE[-120:]) + "\n```\n")


if __name__ == "__main__":
    sys.exit(main())
