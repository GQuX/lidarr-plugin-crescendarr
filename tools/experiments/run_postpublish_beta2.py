#!/usr/bin/env python3
"""Post-publication verification of the PUBLISHED v0.25.0-audit-beta.2 against the REAL GitHub release API.

Disposable CI runner only: the LinuxServer.io Lidarr 3.1.6.5079 container (digest-pinned), a throwaway /config, no real
library or account. Unlike M27 there is NO mock: Lidarr's own plugin code talks to the real api.github.com.

  A. upgrade path: the PUBLISHED beta 1 DLL (downloaded from its real release, pinned by its published SHA-256) is placed
     as an existing installation with a configured Connect entry. Lidarr must offer beta 2 as the update; the stock
     installer must download exactly the validated beta 2 DLL; after restart the build is audit-only, the Connect
     configuration is preserved, recording inventory is Off.
  B. fresh install: a new /config; the stock installer must find beta 2 directly and install exactly the validated DLL;
     a new Connect entry defaults to Disabled with recording inventory Off.

Usage: run_postpublish_beta2.py <image>
"""
from __future__ import annotations

import hashlib
import io
import json
import os
import re
import shutil
import sqlite3
import sys
import tempfile
import zipfile
from pathlib import Path
from urllib.request import Request, urlopen

sys.path.insert(0, str(Path(__file__).resolve().parent))
import run_disposable_m17 as m17  # noqa: E402
from run_disposable_m17 import Failure, check, note, sha, status  # noqa: E402
from run_disposable_m27 import NAME, PUBLISHED_V1_ZIP_SHA256, URL, DockerHost, add_client, connect, connect_fields, cycle, plugins  # noqa: E402

REPO = "GQuX/lidarr-plugin-crescendarr"
V1, V2 = "0.25.0-audit-beta.1", "0.25.0-audit-beta.2"
V2_COMMIT = "5a6f4e15e714cd2670d3ffe40497e4e54036192b"
V2_ZIP_SHA256 = "2ce2b0e4ee057d617104bdc7212fcf1ebe66d1e7b6b617ccb2f6fba5699bc4df"
V2_DLL_SHA256 = "c4f1434ea65599dee6b648179730a0437465170db8da1b09638a26f065edde16"
PLUGIN_DIR = Path("plugins") / "GQuX" / "lidarr-plugin-crescendarr"


def build_ready(host) -> str:
    """The WHOLE last AUDIT_BUILD_READY line (M27's helper keeps only 80 characters, which cuts off libraryWrites=...)."""
    lines = re.findall(r"CRESCENDARR AUDIT_BUILD_READY [^\n]*", host.text())
    return lines[-1] if lines else ""


def rate_limited(host, listed: dict) -> None:
    """Lidarr's own GitHub request is unauthenticated (60/h per runner IP, shared). A 403 rate-limit answer makes it report
    'unavailable': that is INCONCLUSIVE infrastructure, never evidence about the release."""
    if "unavailable" in (listed.get("availableVersion") or "") and "API rate limit exceeded" in host.text():
        note("POSTPUBLISH_INCONCLUSIVE Lidarr's unauthenticated GitHub request was rate-limited (HTTP 403) on this runner IP; re-run")
        raise Failure("INCONCLUSIVE (infrastructure): GitHub API rate limit for the runner IP; not evidence about the release")


def github(path: str):
    headers = {"Accept": "application/vnd.github+json", "User-Agent": "crescendarr-ci"}
    token = os.environ.get("GITHUB_TOKEN")
    if token:
        headers["Authorization"] = f"Bearer {token}"
    with urlopen(Request(f"https://api.github.com/{path}", headers=headers), timeout=60) as response:
        return json.loads(response.read())


def download(url: str) -> bytes:
    with urlopen(Request(url, headers={"User-Agent": "crescendarr-ci"}), timeout=120) as response:
        return response.read()


def stored_connect(data: Path) -> dict:
    connection = sqlite3.connect(f"file:{data / 'lidarr.db'}?mode=ro", uri=True, timeout=30)
    try:
        row = connection.execute('SELECT "Settings" FROM "Notifications" WHERE "Implementation" = ?', ("CrescendarrAuditConnect",)).fetchone()
    finally:
        connection.close()
    return json.loads(row[0]) if row else {}


def container(image: str, data: Path, base: Path, label: str) -> DockerHost:
    args = ["--network", "host", "-e", f"PUID={os.getuid()}", "-e", f"PGID={os.getgid()}", "-e", "TZ=Etc/UTC",
            "-e", f"Lidarr__Server__Port={m17.PORT}", "-e", "Lidarr__Server__BindAddress=127.0.0.1",
            "-v", f"{data}:/config", "-v", f"{base}:{base}"]
    return DockerHost(image, args, data, base / f"container-{label}.log")


def remove_container() -> None:
    import subprocess
    subprocess.run(["docker", "rm", "-f", NAME], capture_output=True)


def published_releases() -> bytes:
    releases = {r["tag_name"]: r for r in github(f"repos/{REPO}/releases")}
    note("REAL_RELEASES " + json.dumps({t: {"prerelease": r["prerelease"], "draft": r["draft"], "assets": [a["name"] for a in r["assets"]]} for t, r in releases.items()}))
    v2 = releases.get(f"v{V2}")
    check(v2 is not None and v2["prerelease"] and not v2["draft"], "beta 2 is published on the real GitHub API as a pre-release")
    check(sorted(a["name"] for a in v2["assets"]) == [f"Crescendarr-v{V2}.net8.0.zip", f"Crescendarr-v{V2}.net8.0.zip.sha256"], "beta 2 has exactly the native ZIP and its SHA-256 file")
    check("Minimum Lidarr Version: 3.1.6.5079" in (v2.get("body") or ""), "the release body states the minimum Lidarr version")
    # Lidarr 3.1.6.5079 PluginService.GetRemotePlugin keeps only releases whose target_commitish is a default tree name
    # (PluginVersion.DefaultTreeNames = master, main) when no tree is requested. A release whose target_commitish is a raw
    # commit SHA is INVISIBLE to the installer and to update checks, although its tag and assets are correct.
    check((v2.get("target_commitish") or "").lower() in ("main", "master"),
          f"beta 2's release target_commitish is a default tree ({v2.get('target_commitish')!r}); otherwise Lidarr cannot discover it")
    check(github(f"repos/{REPO}/commits/v{V2}")["sha"] == V2_COMMIT, f"tag v{V2} points at the validated commit {V2_COMMIT}")
    v2_zip = download([a for a in v2["assets"] if a["name"].endswith(".zip")][0]["browser_download_url"])
    check(hashlib.sha256(v2_zip).hexdigest() == V2_ZIP_SHA256, "the public beta 2 ZIP has the validated SHA-256")
    v1 = releases.get(f"v{V1}")
    check(v1 is not None, "beta 1 is still published")
    v1_zip = download([a for a in v1["assets"] if a["name"].endswith(".zip")][0]["browser_download_url"])
    check(hashlib.sha256(v1_zip).hexdigest() == PUBLISHED_V1_ZIP_SHA256, "the public beta 1 ZIP has its published SHA-256")
    with zipfile.ZipFile(io.BytesIO(v1_zip)) as z:
        check(z.namelist() == ["Lidarr.Plugin.Crescendarr.dll"], "beta 1 ZIP contains only the DLL")
        return z.read("Lidarr.Plugin.Crescendarr.dll")


def upgrade_path(image: str, base: Path, v1_dll: bytes) -> None:
    data = base / "config-upgrade"
    folder = data / PLUGIN_DIR
    folder.mkdir(parents=True)
    (folder / "Lidarr.Plugin.Crescendarr.dll").write_bytes(v1_dll)
    watch, nzb = base / "downloads" / "bh-watch", base / "downloads" / "bh-nzb"
    watch.mkdir(parents=True)
    nzb.mkdir(parents=True)
    host = container(image, data, base, "upgrade")
    try:
        host.start("CRESCENDARR AUDIT_BUILD_READY")
        check(host.api("GET", "system/status")["version"] == "3.1.6.5079", "the container runs Lidarr 3.1.6.5079")
        check(f"version={V1}+" in build_ready(host) and "libraryWrites=impossible" in build_ready(host), "the existing installation runs the published beta 1")
        bh = add_client(host, "UsenetBlackhole", "Blackhole", {"nzbFolder": str(nzb), "watchFolder": str(watch)})
        connect(host, 1, [bh["id"]], str(watch))
        check("AUDIT_CYCLE_SUMMARY" in cycle(host), "beta 1 is in ordinary use (an audit cycle ran)")
        v1_settings = connect_fields(host)
        note(f"BETA1_CONNECT {json.dumps(v1_settings)}")

        listed = [p for p in plugins(host) if p["name"] == "lidarr-plugin-crescendarr"]
        check(len(listed) == 1 and listed[0]["installedVersion"] == "0.25.0.0 (audit-beta.1)", "System > Plugins shows the installed beta 1")
        rate_limited(host, listed[0])
        check(listed[0]["updateAvailable"] is True and listed[0]["availableVersion"] == "0.25.0.0 (audit-beta.2)",
              "against the REAL GitHub API, Lidarr offers beta 2 as the update to beta 1")

        result = host.command({"name": "InstallPlugin", "githubUrl": URL}, deadline=300)
        check(status(result) == "completed", "the stock installer completed the upgrade from the real GitHub release")
        check(re.search(r"Plugin \[GQuX/lidarr-plugin-crescendarr\] v0\.25\.0-audit-beta\.2 installed", host.text()), "stock installed v0.25.0-audit-beta.2")
        check(sorted(p.name for p in folder.iterdir()) == ["Lidarr.Plugin.Crescendarr.dll"] and sha(folder / "Lidarr.Plugin.Crescendarr.dll") == V2_DLL_SHA256,
              "the installer downloaded EXACTLY the validated beta 2 DLL (SHA-256 c4f1434e...)")
        host.restart("CRESCENDARR AUDIT_BUILD_READY")
        note("AFTER_RESTART " + build_ready(host))
        check(f"version={V2}+5a6f4e15e714" in build_ready(host) and "libraryWrites=impossible" in build_ready(host),
              "after restart the build identifies itself as audit-only beta 2 from the validated commit")
        v2_settings = connect_fields(host)
        note(f"BETA2_CONNECT {json.dumps(v2_settings)}")
        check(all(v2_settings.get(k) == v1_settings.get(k) for k in ("mode", "observedClients", "allowedDownloadFolders", "cycleMinutes")),
              "the existing Connect configuration is preserved (mode, clients, folders, interval)")
        check(v2_settings.get("recordingInventory") == 0 and v2_settings.get("audioInspection") == 0, "recording inventory and tag inspection are Off")
        check("AUDIT_RECORDINGS_SUMMARY" not in host.text().rsplit("AUDIT_BUILD_READY", 1)[-1], "no recording inventory ran by itself")
        summary = cycle(host)
        check("AUDIT_CYCLE_SUMMARY" in summary and "errors=0" in summary, "beta 2 runs an audit cycle without errors")
        listed = [p for p in plugins(host) if p["name"] == "lidarr-plugin-crescendarr"][0]
        check(listed["installedVersion"] == "0.25.0.0 (audit-beta.2)" and listed["updateAvailable"] is False, "System > Plugins shows beta 2 installed, no further update")
        check(not (data / "crescendarr" / "ops").exists() and not (data / "crescendarr-writer").exists(), "no writer state anywhere")
    finally:
        host.stop()
        remove_container()


def fresh_install(image: str, base: Path) -> None:
    data = base / "config-fresh"
    data.mkdir()
    host = container(image, data, base, "fresh")
    try:
        host.start("")
        check(status(host.command({"name": "InstallPlugin", "githubUrl": URL}, deadline=300)) == "completed", "fresh install from the real GitHub release completed")
        check(sha(data / PLUGIN_DIR / "Lidarr.Plugin.Crescendarr.dll") == V2_DLL_SHA256, "a fresh install gets EXACTLY the validated beta 2 DLL")
        host.restart("CRESCENDARR AUDIT_BUILD_READY")
        check(f"version={V2}+5a6f4e15e714" in build_ready(host) and "libraryWrites=impossible" in build_ready(host), "the fresh install starts as audit-only beta 2")
        schema = [s for s in host.api("GET", "notification/schema") if s.get("implementation") == "CrescendarrAuditConnect"][0]
        defaults = {f["name"]: f.get("value") for f in schema["fields"]}
        note(f"FRESH_DEFAULTS {json.dumps(defaults)}")
        check(defaults.get("mode") == 0 and defaults.get("recordingInventory") == 0 and defaults.get("audioInspection") == 0,
              "a new Connect entry defaults to Disabled, recording inventory Off, tag inspection Off")
    finally:
        host.stop()
        remove_container()


def main() -> int:
    if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("CI") != "true":
        raise RuntimeError("Disposable CI runner required.")
    if len(sys.argv) != 2:
        raise ValueError(__doc__)
    image = sys.argv[1]
    base = Path(tempfile.mkdtemp(prefix="crescendarr-postpublish-", dir=os.environ["RUNNER_TEMP"])).resolve()
    try:
        v1_dll = published_releases()
        upgrade_path(image, base, v1_dll)
        fresh_install(image, base)
        note("POSTPUBLISH_BETA2_OK published beta 2 verified through the real GitHub release API")
        return 0
    except Failure as failure:
        note(f"POSTPUBLISH_FAILED: {failure}")
        print(f"POSTPUBLISH_FAILED: {failure}", file=sys.stderr)
        return 1
    finally:
        remove_container()
        evidence = Path(os.environ["RUNNER_TEMP"]) / "postpublish-beta2-evidence.txt"
        evidence.write_text("\n".join(m17.EVIDENCE) + "\n", encoding="utf-8")
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a", encoding="utf-8") as handle:
                handle.write("### Post-publication verification (beta 2)\n\n```\n" + "\n".join(m17.EVIDENCE[-120:]) + "\n```\n")


if __name__ == "__main__":
    sys.exit(main())
