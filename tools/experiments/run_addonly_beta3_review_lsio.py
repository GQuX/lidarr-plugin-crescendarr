#!/usr/bin/env python3
"""M32: the beta.3 production finding reproduced with the PUBLISHED v0.27.0-addonly-beta.3, and its supported recovery by the
candidate, in the LinuxServer.io Lidarr 3.1.6.5079 container (disposable CI only; synthetic album, no production data).

  1. The published beta.3 asset (real GitHub release, pinned by SHA-256) in release configuration, with the production shape:
     Settings > Metadata "Write Audio Tags" = New Files and "Embed Cover Art" on, AnyReleaseOk on, and a physical lyric already
     present for the missing track.
  2. The proposal is approved with its code. Beta.3 adds the correct missing track, stock rewrites its tags, and beta.3 reviews
     the operation exactly as production did: "interrupted add left an unexplained state", journal generation 3, the addition
     Planned and in flight, ADD_ONLY_RESULT state=NothingAdded, APPROVAL_OUTCOME OperationCreated. The audio payload is identical.
  3. As the production operator did: Crescendarr and Add-only disabled, the field empty. Upgrade to the candidate.
  4. Re-enable Crescendarr and Add-only (field empty) for the operator surface. Recovery does nothing (sticky review). A forged
     token is rejected. CrescendarrPropose action=reverify is allowed on the operation's own evidence; CrescendarrApprove with the
     token completes the journal (generation 4) and writes reverified.json. NOTHING in the library, Lidarr's rows, the edition,
     the lyrics or the download changes; no import and no scan run. System > Status no longer reports the operation.
  5. A later cycle records the download as Imported and offers nothing new for the album.

Usage: run_addonly_beta3_review_lsio.py <host-lidarr-bin> <candidate-addonly-dll> <seeder-dll> <image>
"""
from __future__ import annotations

import hashlib
import io
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import zipfile
from pathlib import Path
from urllib.request import Request, urlopen

sys.path.insert(0, str(Path(__file__).resolve().parent))
import run_disposable_m17 as m17  # noqa: E402
from run_disposable_m17 import Failure, check, files_state, note, sha  # noqa: E402
from run_disposable_m18 import (GOOD, addonly_settings, approve, edition_rows, mp3_payload, prepare, propose, ready_plan, recover,  # noqa: E402
                                registry_record, tag_writing, writer_connect)
from run_disposable_m27 import NAME, DockerHost  # noqa: E402

BETA3_ZIP = "https://github.com/GQuX/lidarr-plugin-crescendarr/releases/download/v0.27.0-addonly-beta.3/Crescendarr-v0.27.0-addonly-beta.3.net8.0.zip"
BETA3_ZIP_SHA256 = "7effb455b9c5df3f33381205dd47bfee58b8c9ca7882669a3bda67cc6925b7d6"
BETA3_DLL_SHA256 = "6363a0a6336717835abaca44d29c0e6fbbabbe04559953ef92beed5864a0d3a6"
LEGACY_REASON = "interrupted add left an unexplained state (conflicting destination, partial transfer or changed rows)"


def journal(op: Path) -> dict:
    return json.loads((op / "journal.json").read_text())["payload"]


def health(host: DockerHost) -> list[str]:
    host.command({"name": "CheckHealth"})
    return [h.get("message", "") for h in host.api("GET", "health")]


def run(bin_dir: Path, candidate_dll: Path, seeder: Path, image: str, base: Path) -> None:
    with urlopen(Request(BETA3_ZIP, headers={"User-Agent": "crescendarr-ci"}), timeout=120) as response:
        archive = response.read()
    check(hashlib.sha256(archive).hexdigest() == BETA3_ZIP_SHA256, "the published v0.27.0-addonly-beta.3 asset has its published SHA-256")
    beta3 = zipfile.ZipFile(io.BytesIO(archive)).read("Lidarr.Plugin.Crescendarr.dll")
    check(hashlib.sha256(beta3).hexdigest() == BETA3_DLL_SHA256, "beta.3 DLL identity (the DLL installed in production)")
    candidate = candidate_dll.read_bytes()

    lane = prepare(bin_dir, candidate_dll, seeder, base, "three")
    lane.sql('UPDATE "Albums" SET "AnyReleaseOk" = 1 WHERE "Id" = ?', (lane.seed["albumId"],))
    lyric = lane.lyric(3)
    lyric.write_text("[00:00.00] pre-existing lyric of the missing track\n", encoding="utf-8")
    lyric_sha = sha(lyric)
    for installed in list((lane.data / "plugins").iterdir()):
        shutil.rmtree(installed)
    folder = lane.data / "plugins" / "GQuX" / "lidarr-plugin-crescendarr"   # the stock installer's location
    folder.mkdir(parents=True)
    (folder / "Lidarr.Plugin.Crescendarr.dll").write_bytes(beta3)
    args = ["--network", "host", "-e", f"PUID={os.getuid()}", "-e", f"PGID={os.getgid()}", "-e", "TZ=Etc/UTC",
            "-e", f"Lidarr__Server__Port={m17.PORT}", "-e", "Lidarr__Server__BindAddress=127.0.0.1",
            "-e", "CRESCENDARR_M17_OPT_IN=DISPOSABLE_SYNTHETIC_ONLY", "-e", "CI=true", "-e", "GITHUB_ACTIONS=true",
            "-v", f"{lane.data}:/config", "-v", f"{base}:{base}"]
    host = DockerHost(image, args, lane.data, base / "container.log")
    writer = lane.data / "crescendarr-writer"
    try:
        # 1-2. beta.3, the production shape, one approved import.
        host.start("CRESCENDARR READY")
        listed = [p for p in host.api("GET", "system/plugins") if p.get("name") == "lidarr-plugin-crescendarr"]
        check(sha(folder / "Lidarr.Plugin.Crescendarr.dll") == BETA3_DLL_SHA256 and "WRITER_BUILD_READY" in host.text()
              and [p.get("installedVersion") for p in listed] == ["0.27.0.0 (addonly-beta.3)"],
              "the published beta.3 (exact DLL) runs in the LinuxServer.io container, listed as 0.27.0.0 (addonly-beta.3)")
        ready_plan(lane, host)
        addonly_settings(host)
        tag_writing(host, "newFiles", True)
        library_before, editions = files_state(lane.library), edition_rows(lane)
        host.command({"name": "CrescendarrCycle", "reason": "m32-propose"})
        proposals = json.loads((writer / "proposals.json").read_text())
        check(len(proposals) == 1, "one Add-only proposal with a code")
        code = proposals[0]["Code"]
        writer_connect(host, 1, code)
        start = len(host.text())
        host.push({"name": "CrescendarrCycle", "reason": "m32-approve"})
        host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=300)
        host.wait_log(r"APPROVAL_OUTCOME code=" + code + r"[^\n]*", start=start, deadline=120)
        text = host.text()[start:]
        note("BETA3_PRODUCTION_SHAPE " + " | ".join(m for m in text.splitlines() if any(k in m for k in
             ("OPERATION_PUBLISHED", "NATIVE_BOUNDARY", "NATIVE_IMPORT", "JOURNAL gen", "ADD_ONLY_RESULT", "APPROVAL_OUTCOME")))[:2000])
        check("outcome=RequiresReview" in text and LEGACY_REASON in text, "beta.3 reviewed the correct add with the production reason")
        check("state=NothingAdded" in text and "NATIVE_IMPORT kind=add" in text and "results=[Imported:]" in text,
              "and reported NothingAdded although stock imported the track (the misleading report)")
        check(f"APPROVAL_OUTCOME code={code}" in text and "outcome=OperationCreated" in text, "the approval outcome is OperationCreated")
        op = lane.op_root()
        reviewed = journal(op)
        note(f"BETA3_JOURNAL status={reviewed['status']} generation={reviewed['generation']} additions={reviewed['additions']}")
        check(reviewed["status"] == "RequiresReview" and reviewed["generation"] == 3 and reviewed["additions"][0]["phase"] == "Planned"
              and reviewed["additions"][0]["inFlight"] is True, "journal generation 3, the addition Planned and in flight (as in production)")
        added, incoming = lane.audio(3), lane.watch / GOOD / lane.audio(3).name
        view = lane.view("beta3-reviewed")
        check(view[3]["trackFileId"] > 0 and Path(view[3]["path"]) == added, "the correct missing track is linked to its new file")
        check(sha(added) != lane.incoming[added.name] and mp3_payload(added) == mp3_payload(incoming),
              "whole-file SHA-256 differs, PAYLOADS_IDENTICAL (the production forensics)")
        note(f"BETA3_FORENSICS incoming={incoming.stat().st_size} imported={added.stat().st_size} payload={len(mp3_payload(added))}")
        check(not (op / "addition-evidence.json").exists(), "beta.3 recorded no payload evidence")

        # 3. The production operator's state, then the upgrade.
        writer_connect(host, 0, "", extra={"enableAddOnly": False})
        host.stop()
        library_reviewed, rows_reviewed, editions_reviewed = files_state(lane.library), lane.view("before-upgrade"), edition_rows(lane)
        check(editions_reviewed == editions, "the monitored edition and AnyReleaseOk are unchanged")
        check({k for k in library_reviewed if library_reviewed.get(k) != library_before.get(k)} == {str(added.relative_to(lane.library))},
              "exactly one new library file (the added track); every original file and lyric is unchanged")
        (folder / "Lidarr.Plugin.Crescendarr.dll").write_bytes(candidate)
        host.start("CRESCENDARR READY")
        check("READY configured=false" in host.text().rsplit("WRITER_BUILD_READY", 1)[-1], "the candidate loads inert while Crescendarr is disabled")

        # 4. The supported operator mechanism.
        writer_connect(host, 1, "", extra={"enableAddOnly": True})
        start = len(host.text())
        host.command({"name": "CrescendarrOperatorStatus"})
        text = host.text()[start:]
        note("CANDIDATE_STATUS " + " | ".join(m for m in text.splitlines() if "OPERATOR_STATUS" in m)[:600])
        check(f"op={op.name} state=RequiresReview albumConsistent=True" in text, "the candidate sees the album consistent under the metadata-aware contract")
        state, text = recover(host)
        check("NATIVE_IMPORT" not in text and journal(op)["generation"] == 3, "recovery leaves the sticky review alone")
        rejected, _ = approve(host, op.name, "reverify", "0" * 32)
        check(rejected == "rejected" and journal(op)["generation"] == 3, "a forged token changes nothing")
        allowed, token, line = propose(host, op.name, "reverify")
        check(allowed and token, "reverify is allowed on the operation's own evidence")
        check("MetadataOnlyChange" in line and "derived from the whole-file-verified completed download" in line and "native result recorded: True" in line,
              "the proposal names the metadata-only change and its evidence")
        start = len(host.text())
        applied, text = approve(host, op.name, "reverify", token)
        note("CANDIDATE_REVERIFY " + " | ".join(m for m in text.splitlines() if any(k in m for k in ("APPROVAL_", "ADD_ONLY_RESULT", "NATIVE")))[:900])
        check(applied == "applied" and "mutations=journal-only" in text and "state=Completed verifiedAfterReview=true" in text, "re-verification applied")
        check("NATIVE_IMPORT" not in text and "REGISTER_PLACED" not in text and "LINK_PLACED" not in text, "no import, no registration, no link")
        completed = journal(op)
        check(completed["status"] == "Completed" and completed["generation"] == 4 and completed["additions"][0]["phase"] == "Added"
              and completed["additions"][0]["newTrackFileId"] == view[3]["trackFileId"] and LEGACY_REASON in " ".join(completed["reviewReasons"]),
              "journal Completed at generation 4, the addition recorded at its row, the review reason kept as history")
        record = json.loads((op / "reverified.json").read_text())
        check(record["importCompleted"] is True and record["downloadSettled"] is False and record["previousOutcome"] == "RequiresReview", "reverified.json")
        check(json.loads((op / "outcome.json").read_text())["outcome"] == "RequiresReview", "the original review outcome is kept, never rewritten")
        check(files_state(lane.library) == library_reviewed and lane.view("reverified") == rows_reviewed and edition_rows(lane) == editions_reviewed,
              "NOTHING changed: library files, Lidarr's rows and links, the edition")
        check(sha(lyric) == lyric_sha and {p.name: sha(p) for p in (lane.watch / GOOD).iterdir()} == lane.incoming, "lyrics and the download are unchanged")
        messages = health(host)
        note(f"CANDIDATE_HEALTH {[m[:300] for m in messages if 'Crescendarr' in m]}")
        check(not any("need an operator" in m or "did not complete" in m for m in messages), "System > Status no longer reports the operation")
        again, _ = approve(host, op.name, "reverify", token)
        check(again == "rejected", "a second re-verification is refused (already re-verified)")

        # 5. The registry and proposals afterwards.
        # After the container restart stock's blackhole client lists the download again only after its own refresh: cycle (bounded)
        # until the download is observed, then the registry decision is checked.
        for attempt in range(10):
            start = len(host.text())
            host.command({"name": "CrescendarrCycle", "reason": f"m32-after-{attempt}"})
            if "CYCLE_SUMMARY observed=1" in host.text()[start:]:
                break
            time.sleep(15)
        note("AFTER_CYCLE " + " | ".join(m for m in host.text()[start:].splitlines() if "CYCLE_DOWNLOAD" in m or "CYCLE_SUMMARY" in m)[:700])
        check(registry_record(lane)["state"] == "Imported", "the download is recorded Imported")
        check(json.loads((writer / "proposals.json").read_text()) == [], "nothing new is proposed for the album")
        check(files_state(lane.library) == library_reviewed, "the cycle changed nothing")
        note("ADDONLY_BETA3_REVIEW_COMPLETE published beta.3 -> tagged add reviewed -> candidate -> reverify -> Completed, zero library change")
    finally:
        host.stop()
        subprocess.run(["docker", "rm", "-f", NAME], capture_output=True)


def main() -> int:
    if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("CI") != "true":
        raise RuntimeError("Disposable CI runner required.")
    bin_dir, candidate, seeder = (Path(a).resolve(strict=True) for a in sys.argv[1:4])
    runner = Path(os.environ["RUNNER_TEMP"]).resolve()
    base = Path(tempfile.mkdtemp(prefix="crescendarr-addonly-beta3-review-", dir=runner)).resolve()
    try:
        run(bin_dir, candidate, seeder, sys.argv[4], base)
        return 0
    except Failure as failure:
        note(f"BETA3_REVIEW_FAILED: {failure}")
        print(f"BETA3_REVIEW_FAILED: {failure}", file=sys.stderr)
        return 1
    finally:
        (runner / "addonly-beta3-review-evidence.txt").write_text("\n".join(m17.EVIDENCE) + "\n", encoding="utf-8")
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a", encoding="utf-8") as handle:
                handle.write("### beta.3 production finding and its recovery (LinuxServer.io)\n\n```\n" + "\n".join(m17.EVIDENCE[-120:]) + "\n```\n")


if __name__ == "__main__":
    sys.exit(main())
