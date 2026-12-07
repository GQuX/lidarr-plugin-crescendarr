#!/usr/bin/env python3
"""Post-publication verification of the PUBLISHED v0.26.0-addonly-beta.2 against the REAL GitHub release API.

Disposable CI runner only: the digest-pinned LinuxServer.io Lidarr 3.1.6.5079 container with a throwaway /config.
  A. update discovery: the PUBLISHED audit beta 2 is installed and configured; Lidarr must offer v0.26.0-addonly-beta.2;
     the stock installer must download exactly the validated DLL; after restart the Add-only build is INERT (disabled by
     default) and creates no writer state; the audit state is untouched.
  B. fresh install: the installer gets exactly the validated DLL; it loads inert; the Connect defaults are Disabled with
     no opt-in.
Usage: run_postpublish_addonly.py <image>
"""
from __future__ import annotations

import hashlib
import io
import json
import os
import re
import sys
import tempfile
import zipfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import run_disposable_m17 as m17  # noqa: E402
from run_disposable_m17 import Failure, check, note, sha, status  # noqa: E402
from run_disposable_m27 import URL, add_client, connect, cycle, plugins  # noqa: E402
from run_postpublish_beta2 import build_ready, container, download, github, rate_limited, remove_container  # noqa: E402

REPO = "GQuX/lidarr-plugin-crescendarr"
TAG = "v0.26.0-addonly-beta.2"
COMMIT = "472902e9e9c379af1fabca7a75ac32cfba8f264d"
ZIP_SHA256 = "ded9773d75a6462ea439de875e96ae964beec6c848ad5d556938913cade210ab"
DLL_SHA256 = "5338d5f68ceac6450198a516659cb100efdcdfa9fc2c29719507ca0398797fc5"
BETA2_ZIP_SHA256 = "2ce2b0e4ee057d617104bdc7212fcf1ebe66d1e7b6b617ccb2f6fba5699bc4df"
PLUGIN_DIR = Path("plugins") / "GQuX" / "lidarr-plugin-crescendarr"


def published() -> bytes:
    releases = {r["tag_name"]: r for r in github(f"repos/{REPO}/releases")}
    rel = releases.get(TAG)
    check(rel is not None and rel["prerelease"] and not rel["draft"], "the Add-only beta is published on the real GitHub API as a pre-release")
    check((rel.get("target_commitish") or "").lower() == "main", "its target_commitish is main (discoverable by Lidarr)")
    check(sorted(a["name"] for a in rel["assets"]) == [f"Crescendarr-{TAG}.net8.0.zip", f"Crescendarr-{TAG}.net8.0.zip.sha256"], "exactly the native ZIP and its SHA-256 file")
    check(github(f"repos/{REPO}/commits/{TAG}")["sha"] == COMMIT, f"tag {TAG} points at the approved commit")
    check("Minimum Lidarr Version: 3.1.6.5079" in (rel.get("body") or ""), "the release body states the minimum Lidarr version")
    data = download([a for a in rel["assets"] if a["name"].endswith(".zip")][0]["browser_download_url"])
    check(hashlib.sha256(data).hexdigest() == ZIP_SHA256, "the public ZIP has the approved SHA-256")
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        check(z.namelist() == ["Lidarr.Plugin.Crescendarr.dll"] and hashlib.sha256(z.read("Lidarr.Plugin.Crescendarr.dll")).hexdigest() == DLL_SHA256, "the ZIP holds exactly the approved DLL")
    beta2 = releases["v0.25.0-audit-beta.2"]
    data = download([a for a in beta2["assets"] if a["name"].endswith(".zip")][0]["browser_download_url"])
    check(hashlib.sha256(data).hexdigest() == BETA2_ZIP_SHA256, "the public audit beta 2 ZIP has its published SHA-256")
    return zipfile.ZipFile(io.BytesIO(data)).read("Lidarr.Plugin.Crescendarr.dll")


def tree(path: Path) -> dict[str, str]:
    return {str(p.relative_to(path)): sha(p) for p in sorted(path.rglob("*")) if p.is_file()} if path.exists() else {}


def update_path(image: str, base: Path, beta2: bytes) -> None:
    data = base / "config-update"
    folder = data / PLUGIN_DIR
    folder.mkdir(parents=True)
    (folder / "Lidarr.Plugin.Crescendarr.dll").write_bytes(beta2)
    watch, nzb = base / "downloads" / "watch", base / "downloads" / "nzb"
    watch.mkdir(parents=True)
    nzb.mkdir(parents=True)
    host = container(image, data, base, "update")
    try:
        host.start("CRESCENDARR AUDIT_BUILD_READY")
        check("version=0.25.0-audit-beta.2+" in build_ready(host), "the existing installation runs the published audit beta 2")
        bh = add_client(host, "UsenetBlackhole", "Blackhole", {"nzbFolder": str(nzb), "watchFolder": str(watch)})
        connect(host, 1, [bh["id"]], str(watch))
        check("AUDIT_CYCLE_SUMMARY" in cycle(host), "audit beta 2 is in ordinary use")
        listed = [p for p in plugins(host) if p["name"] == "lidarr-plugin-crescendarr"]
        rate_limited(host, listed[0])
        note(f"UPDATE_OFFER {listed[0]}")
        check(listed[0]["updateAvailable"] is True and "addonly-beta.2" in (listed[0].get("availableVersion") or ""),
              "against the REAL GitHub API, Lidarr offers v0.26.0-addonly-beta.2 as the update to audit beta 2")
        check(status(host.command({"name": "InstallPlugin", "githubUrl": URL}, deadline=300)) == "completed", "the stock installer installed the update")
        check(sorted(p.name for p in folder.iterdir()) == ["Lidarr.Plugin.Crescendarr.dll"] and sha(folder / "Lidarr.Plugin.Crescendarr.dll") == DLL_SHA256,
              "the installer downloaded EXACTLY the approved DLL")
        # Baseline once Lidarr has STOPPED: audit beta 2 keeps running its own scheduled cycles until the restart.
        host.stop()
        audit_state = tree(data / "crescendarr-audit")
        host.start("CRESCENDARR READY")
        ready = re.findall(r"CRESCENDARR (?:WRITER_BUILD_READY|READY)[^\n]*", host.text())
        note("UPDATED_READY " + " | ".join(r[:200] for r in ready[-2:]))
        check(any("WRITER_BUILD_READY flavor=\"guarded manual Add-only\"" in r for r in ready) and "READY configured=false" in ready[-1],
              "after the update the Add-only build is INERT (disabled by default)")
        check(not (data / "crescendarr-writer" / "journal-store.json").exists() and not (base / "crescendarr").exists(), "the update created no writer state")
        check(tree(data / "crescendarr-audit") == audit_state, "the audit state is untouched")
        installed = [p for p in plugins(host) if p['name'] == 'lidarr-plugin-crescendarr']
        note(f"UPDATE_INSTALLED_LISTING {installed}")
        check(len(installed) == 1 and installed[0].get("owner") == "GQuX" and installed[0].get("installedVersion") == "0.26.0.0 (addonly-beta.2)",
              "System > Plugins lists the updated build as GQuX/lidarr-plugin-crescendarr 0.26.0.0 (addonly-beta.2)")
    finally:
        host.stop()
        remove_container()


def fresh_install(image: str, base: Path) -> None:
    data = base / "config-fresh"
    data.mkdir()
    host = container(image, data, base, "fresh")
    try:
        host.start("")
        result = host.command({"name": "InstallPlugin", "githubUrl": URL}, deadline=300)
        check(status(result) == "completed", "fresh install from the real GitHub release completed")
        check(sha(data / PLUGIN_DIR / "Lidarr.Plugin.Crescendarr.dll") == DLL_SHA256, "a fresh install gets EXACTLY the approved DLL")
        host.restart("CRESCENDARR READY")
        check("READY configured=false" in host.text().rsplit("WRITER_BUILD_READY", 1)[-1], "the fresh install is INERT")
        schema = [s for s in host.api("GET", "notification/schema") if s.get("implementation") == "CrescendarrConnect"][0]
        defaults = {f["name"]: f.get("value") for f in schema["fields"]}
        note(f"FRESH_DEFAULTS {json.dumps(defaults)}")
        check(defaults.get("mode") == 0 and defaults.get("enableAddOnly") in (False, None), "Connect defaults: Disabled, no Add-only opt-in")
    finally:
        host.stop()
        remove_container()


def main() -> int:
    if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("CI") != "true":
        raise RuntimeError("Disposable CI runner required.")
    image = sys.argv[1]
    base = Path(tempfile.mkdtemp(prefix="crescendarr-postpublish-addonly-", dir=os.environ["RUNNER_TEMP"])).resolve()
    try:
        beta2 = published()
        update_path(image, base, beta2)
        fresh_install(image, base)
        note("POSTPUBLISH_ADDONLY_OK published Add-only beta verified through the real GitHub release API")
        return 0
    except Failure as failure:
        note(f"POSTPUBLISH_FAILED: {failure}")
        print(f"POSTPUBLISH_FAILED: {failure}", file=sys.stderr)
        return 1
    finally:
        remove_container()
        (Path(os.environ["RUNNER_TEMP"]) / "postpublish-addonly-evidence.txt").write_text("\n".join(m17.EVIDENCE) + "\n", encoding="utf-8")
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a", encoding="utf-8") as handle:
                handle.write("### Post-publication verification (Add-only beta)\n\n```\n" + "\n".join(m17.EVIDENCE[-80:]) + "\n```\n")


if __name__ == "__main__":
    sys.exit(main())
