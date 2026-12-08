#!/usr/bin/env python3
"""Completeness-preserving SELECTIVE Add-only on the real daemon (disposable CI only; disposable Add-only build).

Fixture "identity": "Crescendarr Identity Album" (10 tracks, owned 1-5 MP3-192, missing 6-10) with production-like
downloads. Selective path: identity-qualified missing tracks only, stock NEW-download decisions forced onto the monitored
release with the album's existing files (IncludeExisting), staged copies, import of exactly the positively approved
non-existing staged decisions. Every lane verifies existing files, rows, lyrics, the source download and the monitored
release.
Lanes: add, cross-edition, interrupt, integrity, race, config, stale-download.
Usage: run_selective_addonly.py <lidarr-bin> <disposable-addonly-dll> <seeder-dll> <lane>
"""
from __future__ import annotations

import json
import os
import re
import shutil
import sqlite3
import sys
import tempfile
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import run_disposable_m17 as m17  # noqa: E402
from run_disposable_m17 import Failure, check, files_state, note, sha, status  # noqa: E402
from run_disposable_m18 import Lane, addonly_settings, prepare, recover, release_configure  # noqa: E402

ALBUM = "Crescendarr Identity Album"
LANES = ("add", "partial", "partial-fingerprint-gap", "partial-interrupt", "cross-edition", "interrupt", "integrity", "race", "config", "stale-download")


def db(lane: Lane, query: str, params: tuple = ()) -> list:
    connection = sqlite3.connect(f"file:{lane.data / 'lidarr.db'}?mode=ro", uri=True, timeout=30)
    try:
        return connection.execute(query, params).fetchall()
    finally:
        connection.close()


def snapshot(lane: Lane) -> dict:
    album = lane.seed["identity"]["albumId"]
    return {
        "monitored": db(lane, 'SELECT "Id","ForeignReleaseId" FROM "AlbumReleases" WHERE "AlbumId"=? AND "Monitored"=1', (album,)),
        "rows": {r[0]: r[1:] for r in db(lane, 'SELECT "Id","Path","Size" FROM "TrackFiles"')},
        "links": {r[0]: r[1] for r in db(lane, 'SELECT "Id","TrackFileId" FROM "Tracks"')},
        "lyrics": db(lane, 'SELECT "Id","RelativePath","TrackFileId" FROM "LyricFiles" ORDER BY "Id"'),
        "library": files_state(lane.library),
    }


def identity_tracks(lane: Lane) -> dict[int, tuple[int, int]]:
    rid = lane.seed["identity"]["releaseId"]
    return {n: (tid, fid) for tid, n, fid in db(lane, 'SELECT "Id","AbsoluteTrackNumber","TrackFileId" FROM "Tracks" WHERE "AlbumReleaseId"=?', (rid,))}


def verify_preserved(lane: Lane, before: dict, label: str, added: set[int]) -> None:
    after = snapshot(lane)
    check(after["monitored"] == before["monitored"], f"{label}: the monitored release is unchanged")
    check(all(after["rows"].get(k) == v for k, v in before["rows"].items()), f"{label}: every pre-existing TrackFile row is unchanged")
    new_rows = set(after["rows"]) - set(before["rows"])
    check(len(new_rows) == len(added), f"{label}: exactly {len(added)} new rows ({len(new_rows)})")
    tracks = identity_tracks(lane)
    changed_links = {k for k, v in after["links"].items() if before["links"].get(k) != v}
    check(changed_links == {tracks[n][0] for n in added}, f"{label}: only the added tracks gained links ({sorted(changed_links)})")
    check(after["lyrics"] == before["lyrics"], f"{label}: every lyric row is unchanged")
    check(all(after["library"].get(k) == v for k, v in before["library"].items()), f"{label}: every existing library file keeps its bytes")
    check(not any((lane.base / "recycle").rglob("*")), f"{label}: nothing was recycled")


def selective_plan(lane: Lane, host, folder: str) -> dict:
    if not (lane.watch / folder).exists():
        shutil.move(str(lane.base / "prepared" / folder), str(lane.watch / folder))
    limit = time.monotonic() + 200
    while time.monotonic() < limit:
        start = len(host.text())
        host.command({"name": "CrescendarrPlan"})
        lines = [l for l in host.text()[start:].splitlines() if l.startswith("CRESCENDARR SELECTIVE_PLAN") and folder in l]
        if lines:
            line = lines[-1]
            note("SELECTIVE_PLAN_LINE " + line[:900])
            fields = dict(re.findall(r'(\w+)=("[^"]*"|\[[^\]]*\]|\S+)', line))
            return {k: v.strip('"') for k, v in fields.items()}
        time.sleep(5)
    raise Failure(f"no selective plan for {folder}")


def body(plan: dict) -> dict:
    return {"name": "CrescendarrImport", "downloadId": plan["download"], "planId": plan["planId"], "selective": True}


def boot(lane: Lane):
    host = lane.boot()
    release_configure(lane, host)
    addonly_settings(host)
    return host


def lane_add(lane: Lane) -> None:
    host = boot(lane)
    try:
        plan = selective_plan(lane, host, f"{ALBUM} [untagged flac]")
        check(plan["executable"] == "True" and plan["partial"] == "False" and plan["qualified"].count(".flac") == 5 and plan["notMissing"] == "5",
              "untagged download: 5 identity-qualified missing tracks, 5 owned not missing, executable with stock's positive approval")
        before = snapshot(lane)
        source = {p.name: sha(p) for p in (lane.watch / f"{ALBUM} [untagged flac]").iterdir()}
        start = len(host.text())
        result = host.command(body(plan), deadline=300)
        text = host.text()[start:]
        note("SELECTIVE_ADD " + " | ".join(re.findall(r"(?:ADD_ONLY|IMPORT_OUTCOME|NATIVE_IMPORT)[^\n]*", text))[:900])
        check(status(result) == "completed" and "outcome=Completed" in text, "the selective import completed")
        tracks = identity_tracks(lane)
        check(all(tracks[n][1] > 0 for n in range(6, 11)), "tracks 6-10 are now linked to files")
        verify_preserved(lane, before, "selective add", set(range(6, 11)))
        check({p.name: sha(p) for p in (lane.watch / f"{ALBUM} [untagged flac]").iterdir()} == source, "the source download is unchanged")
        op = json.loads(next((lane.root / "crescendarr" / "ops").glob("*/operation.json")).read_text())
        check(op["mode"] == "add-only-selective" and len(op["candidates"]) == 5, "the operation records the selective mode and exactly the 5 staged files")
    finally:
        host.stop()


def lane_partial(lane: Lane) -> None:
    host = boot(lane)
    try:
        plan = selective_plan(lane, host, f"{ALBUM} [incomplete]")
        check(plan["executable"] == "True" and plan["partial"] == "True" and plan["qualified"].count(".flac") == 3,
              "incomplete download (6-8 while 9-10 stay missing): executable under the typed partial-set exception only")
        before = snapshot(lane)
        source = {p.name: sha(p) for p in (lane.watch / f"{ALBUM} [incomplete]").iterdir()}
        start = len(host.text())
        result = host.command(body(plan), deadline=300)
        text = host.text()[start:]
        note("SELECTIVE_PARTIAL " + " | ".join(re.findall(r"(?:ADD_ONLY|IMPORT_OUTCOME|NATIVE_IMPORT)[^\n]*", text))[:900])
        check(status(result) == "completed" and "outcome=Completed" in text, "the partial-set import completed")
        tracks = identity_tracks(lane)
        check(all(tracks[n][1] > 0 for n in (6, 7, 8)) and tracks[9][1] == 0 and tracks[10][1] == 0, "6-8 added; 9-10 stay missing (completeness is never faked)")
        verify_preserved(lane, before, "partial set", {6, 7, 8})
        check({p.name: sha(p) for p in (lane.watch / f"{ALBUM} [incomplete]").iterdir()} == source, "the source download is unchanged")
    finally:
        host.stop()


def lane_partial_fingerprint_gap(lane: Lane) -> None:
    """The production setting (Allow Fingerprinting = All Files). A partial set (9-10 stay missing) makes stock ask for
    acoustic evidence; the AcoustID web service has no entry for synthetic audio (or is unreachable), so stock's lookup
    yields nothing. Crescendarr never treats that as identity evidence: not executable, nothing imported, with the reason.
    Control: the SAME bytes and library with fingerprinting off (stock asks for no evidence) are executable."""
    host = boot(lane)
    try:
        folder = f"{ALBUM} [incomplete]"
        before = snapshot(lane)
        blocked = selective_plan(lane, host, folder)
        note(f"FINGERPRINT_GAP executable={blocked.get('executable')} blocked={blocked.get('blocked', '')[:500]}")
        check(blocked["executable"] == "False", "allFiles: the partial set is not executable without acoustic evidence")
        check("fingerprint:EVIDENCE_UNAVAILABLE" in blocked["blocked"] or "CloseAlbumMatchSpecification" in blocked["blocked"],
              "the refusal names the missing fingerprint evidence (or stock's own rejection if AcoustID answered)")
        check(snapshot(lane) == before and all(identity_tracks(lane)[n][1] == 0 for n in (6, 7, 8)), "nothing imported; library unchanged")
        media = host.api("GET", "config/mediamanagement")
        media["allowFingerprinting"] = "never"
        host.api("PUT", f"config/mediamanagement/{media['id']}", media)
        control = selective_plan(lane, host, folder)
        check(control["executable"] == "True" and control["partial"] == "True", "control: fingerprinting off, the same set is executable (typed partial-set exception)")
        check(snapshot(lane) == before, "planning changed nothing")
    finally:
        host.stop()


def lane_partial_interrupt(lane: Lane) -> None:
    host = boot(lane)
    try:
        plan = selective_plan(lane, host, f"{ALBUM} [incomplete]")
        check(plan["partial"] == "True", "partial-set proposal")
        before = snapshot(lane)
        (lane.faults / "pause-after-native-1").write_text("armed\n")
        start = len(host.text())
        host.push(body(plan))
        host.wait_log(r"FAULT_PAUSED after-native-1", deadline=300, start=start)
        host.kill()
    except BaseException:
        host.stop()
        raise
    host = lane.boot()
    try:
        state, text = recover(host)
        note("SELECTIVE_PARTIAL_RECOVERY " + " | ".join(re.findall(r"(?:RECOVERY_DECISIONS|RECOVERY_REVIEW|IMPORT_OUTCOME|ADD_ONLY_RESULT)[^\n]*", text))[:700])
        check("outcome=Completed" in text, "recovery (same executability rule: the typed partial-set exception) completed the remaining additions")
        tracks = identity_tracks(lane)
        check(all(tracks[n][1] > 0 for n in (6, 7, 8)) and tracks[9][1] == 0 and tracks[10][1] == 0, "6-8 added after recovery; 9-10 stay missing")
        verify_preserved(lane, before, "partial interrupted + recovered", {6, 7, 8})
    finally:
        host.stop()


def lane_cross_edition(lane: Lane) -> None:
    host = boot(lane)
    try:
        plan = selective_plan(lane, host, f"{ALBUM} [deluxe tagged]")
        check(plan["executable"] == "True" and plan["qualified"].count(".flac") == 5, "deluxe sibling edition: tracks 6-10 qualified and executable on the monitored release")
        before = snapshot(lane)
        start = len(host.text())
        host.command(body(plan), deadline=300)
        check("outcome=Completed" in host.text()[start:], "cross-edition selective import completed")
        verify_preserved(lane, before, "cross-edition", set(range(6, 11)))
    finally:
        host.stop()


def lane_interrupt(lane: Lane) -> None:
    host = boot(lane)
    try:
        plan = selective_plan(lane, host, f"{ALBUM} [untagged flac]")
        before = snapshot(lane)
        (lane.faults / "pause-after-native-2").write_text("armed\n")
        start = len(host.text())
        host.push(body(plan))
        host.wait_log(r"FAULT_PAUSED after-native-2", deadline=300, start=start)
        host.kill()
    except BaseException:
        host.stop()
        raise
    host = lane.boot()
    try:
        state, text = recover(host)
        note("SELECTIVE_RECOVERY " + " | ".join(re.findall(r"(?:RECOVERY_DECISIONS|IMPORT_OUTCOME|ADD_ONLY_RESULT)[^\n]*", text))[:700])
        check("outcome=Completed" in text, "recovery (same selective decision mode) completed the remaining additions")
        verify_preserved(lane, before, "interrupted + recovered", set(range(6, 11)))
    finally:
        host.stop()


def lane_integrity(lane: Lane) -> None:
    host = boot(lane)
    try:
        plan = selective_plan(lane, host, f"{ALBUM} [untagged flac]")
        check(plan["executable"] == "True", "baseline: executable")
        owned = Path(lane.seed["identity"]["owned"][0]["path"])
        original = owned.read_bytes()
        cases = []
        # missing: the row stays, the file is gone
        owned.rename(owned.with_suffix(".moved"))
        cases.append("missing")
        p = selective_plan(lane, host, f"{ALBUM} [untagged flac]")
        note(f"INTEGRITY missing -> {p['blocked'][:160]}")
        check(p["executable"] == "False" and "EXISTING_FILES_UNVERIFIED" in p["blocked"], "a row whose file is MISSING never satisfies completeness")
        owned.with_suffix(".moved").rename(owned)
        # changed: different size
        owned.write_bytes(original + b"\0" * 1024)
        p = selective_plan(lane, host, f"{ALBUM} [untagged flac]")
        note(f"INTEGRITY changed -> {p['blocked'][:160]}")
        check(p["executable"] == "False" and "changed size" in p["blocked"], "a row whose file CHANGED never satisfies completeness")
        owned.write_bytes(original)
        # inaccessible: the folder cannot be read
        os.chmod(owned.parent, 0)
        try:
            p = selective_plan(lane, host, f"{ALBUM} [untagged flac]")
        finally:
            os.chmod(owned.parent, 0o755)
        note(f"INTEGRITY inaccessible -> {p['blocked'][:160]}")
        check(p["executable"] == "False", "a row whose file is INACCESSIBLE never satisfies completeness")
        # ambiguous: the row is shared by a track of another album
        tid1 = identity_tracks(lane)[1]
        foreign = lane.seed["foreign"]["tracks"][0]["trackId"]
        foreign_link = db(lane, 'SELECT "TrackFileId" FROM "Tracks" WHERE "Id"=?', (foreign,))[0][0]
        lane.sql('UPDATE "Tracks" SET "TrackFileId"=? WHERE "Id"=?', (tid1[1], foreign))
        p = selective_plan(lane, host, f"{ALBUM} [untagged flac]")
        lane.sql('UPDATE "Tracks" SET "TrackFileId"=? WHERE "Id"=?', (foreign_link, foreign))
        note(f"INTEGRITY shared -> {p['blocked'][:160]}")
        check(p["executable"] == "False" and "shared" in p["blocked"], "a row SHARED with another album (foreign ownership) never satisfies completeness")
        # the stale approval from the baseline plan is refused while the premise is broken
        owned.rename(owned.with_suffix(".moved"))
        before = snapshot(lane)
        start = len(host.text())
        host.command(body(plan), deadline=300)
        owned.with_suffix(".moved").rename(owned)
        text = host.text()[start:]
        check("OPERATION_PUBLISHED" not in text and "IMPORT_REFUSED" in text, "the earlier approval is refused while an existing file is missing (nothing imported)")
        check(all(identity_tracks(lane)[n][1] == 0 for n in range(6, 11)), "no track was added")
    finally:
        host.stop()


def lane_race(lane: Lane) -> None:
    host = boot(lane)
    try:
        plan = selective_plan(lane, host, f"{ALBUM} [untagged flac]")
        owned = Path(lane.seed["identity"]["owned"][0]["path"])
        (lane.faults / "pause-before-native-2").write_text("armed\n")
        start = len(host.text())
        host.push(body(plan))
        host.wait_log(r"FAULT_PAUSED before-native-2", deadline=300, start=start)
        owned.rename(owned.with_suffix(".moved"))
        (lane.faults / "release-before-native-2").write_text("go\n")
        outcome = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=300).group(0)
        text = host.text()[start:]
        note("SELECTIVE_RACE " + outcome[:200] + " | " + (re.findall(r"completeness premise broken[^\n]{0,80}", text) or ["(no refusal)"])[0])
        check("completeness premise broken" in text and "outcome=Completed" not in outcome, "an existing file vanishing mid-operation stops the next add; never Completed")
        added = [n for n in range(6, 11) if identity_tracks(lane)[n][1] > 0]
        check(len(added) == 1, f"exactly the one addition made before the race exists ({added})")
        owned.with_suffix(".moved").rename(owned)
    finally:
        host.stop()


def lane_config(lane: Lane) -> None:
    host = boot(lane)
    try:
        plan = selective_plan(lane, host, f"{ALBUM} [untagged flac]")
        (lane.faults / "pause-before-native-1").write_text("armed\n")
        start = len(host.text())
        host.push(body(plan))
        host.wait_log(r"FAULT_PAUSED before-native-1", deadline=300, start=start)
        media = host.api("GET", "config/mediamanagement")
        media.update({"watchLibraryForChanges": True})
        host.api("PUT", f"config/mediamanagement/{media['id']}", media)
        (lane.faults / "release-before-native-1").write_text("go\n")
        outcome = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=300).group(0)
        check("outcome=Completed" not in outcome and "stock settings changed after approval" in host.text()[start:], "a stock setting changed after approval: refused, nothing added")
        check(all(identity_tracks(lane)[n][1] == 0 for n in range(6, 11)), "nothing was added")
    finally:
        host.stop()


def lane_stale_download(lane: Lane) -> None:
    host = boot(lane)
    try:
        plan = selective_plan(lane, host, f"{ALBUM} [untagged flac]")
        target = lane.watch / f"{ALBUM} [untagged flac]" / "07 - Silver Thread.flac"
        target.write_bytes(target.read_bytes() + b"\0" * 512)
        start = len(host.text())
        result = host.command(body(plan), deadline=300)
        text = host.text()[start:]
        note(f"STALE_DOWNLOAD command={status(result)} " + (re.findall(r"IMPORT_REFUSED[^\n]{0,200}", text) or ["(command failed before planning)"])[0])
        # Refused either as a stale plan (IMPORT_REFUSED) or before planning (the client no longer reports it complete).
        check("OPERATION_PUBLISHED" not in text and ("IMPORT_REFUSED" in text or status(result) == "failed"), "the download changed after the plan: the stale approval is refused")
        check(all(identity_tracks(lane)[n][1] == 0 for n in range(6, 11)), "nothing was added")
    finally:
        host.stop()


def main() -> int:
    if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("CI") != "true":
        raise RuntimeError("Disposable CI runner required.")
    if len(sys.argv) != 5 or sys.argv[4] not in LANES:
        raise ValueError(__doc__)
    bin_dir, plugin, seeder = (Path(a).resolve(strict=True) for a in sys.argv[1:4])
    name = sys.argv[4]
    runner = Path(os.environ["RUNNER_TEMP"]).resolve()
    base = Path(tempfile.mkdtemp(prefix=f"crescendarr-selective-{name}-", dir=runner)).resolve()
    try:
        lane = prepare(bin_dir, plugin, seeder, base, "identity", "allFiles" if name == "partial-fingerprint-gap" else "never")
        {"add": lane_add, "partial": lane_partial, "partial-fingerprint-gap": lane_partial_fingerprint_gap, "partial-interrupt": lane_partial_interrupt, "cross-edition": lane_cross_edition, "interrupt": lane_interrupt, "integrity": lane_integrity,
         "race": lane_race, "config": lane_config, "stale-download": lane_stale_download}[name](lane)
        note(f"SELECTIVE_LANE_COMPLETE {name}")
        return 0
    except Failure as failure:
        note(f"SELECTIVE_FAILED: {failure}")
        print(f"SELECTIVE_FAILED: {failure}", file=sys.stderr)
        return 1
    finally:
        (runner / f"selective-{name}-evidence.txt").write_text("\n".join(m17.EVIDENCE) + "\n", encoding="utf-8")
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a", encoding="utf-8") as handle:
                handle.write(f"### Selective Add-only: {name}\n\n```\n" + "\n".join(m17.EVIDENCE[-80:]) + "\n```\n")


if __name__ == "__main__":
    sys.exit(main())
