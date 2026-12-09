#!/usr/bin/env python3
"""Post-publication verification of the PUBLISHED v0.27.0-addonly-beta.3 against the REAL GitHub release API.

Disposable CI runner only: the digest-pinned LinuxServer.io Lidarr 3.1.6.5079 container with a throwaway /config.
  A. update discovery: the PUBLISHED v0.27.0-addonly-beta.2 is installed (inert, listed in System > Plugins); Lidarr must
     offer v0.27.0-addonly-beta.3; the stock installer must download exactly the validated DLL; after restart the build is
     INERT, creates no writer state and is listed as 0.27.0.0 (addonly-beta.3).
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
from run_disposable_m27 import URL, plugins  # noqa: E402
from run_postpublish_beta2 import container, download, github, rate_limited, remove_container  # noqa: E402

REPO = "GQuX/lidarr-plugin-crescendarr"
TAG = "v0.27.0-addonly-beta.3"
COMMIT = "a53e9418ebc54dd8d2b3c1d8390ac4d954a00e16"
ZIP_SHA256 = "7effb455b9c5df3f33381205dd47bfee58b8c9ca7882669a3bda67cc6925b7d6"
DLL_SHA256 = "6363a0a6336717835abaca44d29c0e6fbbabbe04559953ef92beed5864a0d3a6"
EMBEDDED_VERSION = b"0.27.0-addonly-beta.3+a53e9418ebc5"   # <version>+<12-char validated commit>, stamped by CI
PREVIOUS_TAG = "v0.27.0-addonly-beta.2"
PREVIOUS_ZIP_SHA256 = "efd0a24fd2933af3cee38672c49d3ac849fa201f9713c020f043e4aaaa5b5b78"
PREVIOUS_DLL_SHA256 = "c7cb8129809573fb0fffa7c05ff2270ce8aeb8f73aaff6d35b73a637c3355dfe"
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
    previous = releases[PREVIOUS_TAG]
    data = download([a for a in previous["assets"] if a["name"].endswith(".zip")][0]["browser_download_url"])
    check(hashlib.sha256(data).hexdigest() == PREVIOUS_ZIP_SHA256, "the public v0.27.0-addonly-beta.2 ZIP has its published SHA-256")
    dll = zipfile.ZipFile(io.BytesIO(data)).read("Lidarr.Plugin.Crescendarr.dll")
    check(hashlib.sha256(dll).hexdigest() == PREVIOUS_DLL_SHA256, "v0.27.0-addonly-beta.2 DLL identity")
    return dll


def tree(path: Path) -> dict[str, str]:
    return {str(p.relative_to(path)): sha(p) for p in sorted(path.rglob("*")) if p.is_file()} if path.exists() else {}


def listing(host) -> dict:
    entries = [p for p in plugins(host) if p["name"] == "lidarr-plugin-crescendarr"]
    check(len(entries) == 1, f"System > Plugins lists the plugin exactly once ({entries})")
    return entries[0]


def update_path(image: str, base: Path, previous: bytes) -> None:
    data = base / "config-update"
    folder = data / PLUGIN_DIR
    folder.mkdir(parents=True)
    (folder / "Lidarr.Plugin.Crescendarr.dll").write_bytes(previous)
    host = container(image, data, base, "update")
    try:
        host.start("CRESCENDARR READY")
        check("READY configured=false" in host.text().rsplit("WRITER_BUILD_READY", 1)[-1], "the existing installation runs v0.27.0-addonly-beta.2, inert")
        before = listing(host)
        rate_limited(host, before)
        note(f"UPDATE_OFFER {before}")
        check(before.get("installedVersion") == "0.27.0.0 (addonly-beta.2)", "the installed version is the published v0.27.0-addonly-beta.2")
        check(before["updateAvailable"] is True and "0.27.0.0 (addonly-beta.3)" == (before.get("availableVersion") or ""),
              "against the REAL GitHub API, Lidarr offers v0.27.0-addonly-beta.3 as the update to v0.27.0-addonly-beta.2")
        check(status(host.command({"name": "InstallPlugin", "githubUrl": URL}, deadline=300)) == "completed", "the stock installer installed the update")
        check(sorted(p.name for p in folder.iterdir()) == ["Lidarr.Plugin.Crescendarr.dll"] and sha(folder / "Lidarr.Plugin.Crescendarr.dll") == DLL_SHA256,
              "the installer downloaded EXACTLY the approved DLL")
        check(EMBEDDED_VERSION in (folder / "Lidarr.Plugin.Crescendarr.dll").read_bytes(), "the installed DLL embeds " + EMBEDDED_VERSION.decode())
        host.restart("CRESCENDARR READY")
        ready = re.findall(r"CRESCENDARR (?:WRITER_BUILD_READY|READY)[^\n]*", host.text())
        note("UPDATED_READY " + " | ".join(r[:200] for r in ready[-2:]))
        check(any("WRITER_BUILD_READY flavor=\"guarded manual Add-only\"" in r for r in ready) and "READY configured=false" in ready[-1],
              "after the update the Add-only build is INERT (disabled by default)")
        check(not (data / "crescendarr-writer" / "journal-store.json").exists() and not (base / "crescendarr").exists(), "the update created no writer state")
        after = listing(host)
        note(f"UPDATE_INSTALLED_LISTING {after}")
        check(after.get("installedVersion") == "0.27.0.0 (addonly-beta.3)" and after.get("owner") == "GQuX",
              "System > Plugins lists the updated build as GQuX/lidarr-plugin-crescendarr 0.27.0.0 (addonly-beta.3)")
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
        previous = published()
        update_path(image, base, previous)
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
