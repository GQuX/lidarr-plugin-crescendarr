#!/usr/bin/env python3
"""M18 (issue #48): real stock-daemon crash/data-integrity lanes for the ONE Crescendarr plugin.

CI-only, Linux. Same disposable host as M17: official SHA-256-pinned Lidarr v3.1.6.5079, fresh data folder under
RUNNER_TEMP, synthetic tagged audio, stock Usenet Blackhole client with Completed Download Handling OFF. Reuses the
M17 harness primitives (separate seeder boot, then exactly one Crescendarr plugin). Every check reads DB rows from a
COPY of lidarr.db (+WAL) and file bytes from disk; log lines are used only to locate events.

Lanes
  three-postmove-upgrade  SIGKILL inside stock Import after the upgrade's file move, before its TrackFile row insert;
                          restart; real stock RescanFolders (album-wide cascade) BEFORE recovery; recover
  three-postmove-add      same boundary during the missing-track ADD
  three-postmove-noscan   same boundary (upgrade); recovery WITHOUT a scan must stop for operator approval with
                          zero mutations; an approved, targeted stock registration then completes with no cascade
  three-alias             a foreign album's track is linked to the operation's FRESH TrackFile row mid-operation
  three-lyric-negatives   from the post-scan state: conflicting bytes, corrupt/missing backup, dangling own link,
                          stale lyric row (each sticky RequiresReview, zero mutations), then a clean control recovery,
                          replay and restart replay
  three-guards            dangling symlinks, file/directory links and out-of-root aliases refused before any write
  twelve-postmove         the boundary mid-album (track 6 of 12): characterizes the remaining fail-closed review

Usage: run_disposable_m18.py <lidarr-bin> <crescendarr-dll> <seeder-dll> <lane>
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
from dataclasses import dataclass, field as dc_field
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import run_disposable_m17 as m17  # noqa: E402
from run_disposable_m17 import (Failure, Host, check, configure_and_seed, db_state, environment, field, files_state,  # noqa: E402
                                install, library_view, note, plan_until_completed, print_view, sha, status, STATUS)

LANES = ("three-postmove-upgrade", "three-postmove-add", "three-postmove-noscan", "three-alias", "three-lyric-negatives",
         "three-guards", "twelve-postmove", "three-journal-removed", "three-journal-replaced", "three-journal-admission", "three-addonly", "three-addonly-history-ambiguous", "three-addonly-config-change",
         "three-addonly-rescan-queued", "three-addonly-partial", "three-addonly-recovery", "three-addonly-never-upgrade", "three-addonly-approval", "three-addonly-stale-approval", "three-addonly-stranded-staging",
         "three-addonly-foreign-journal", "three-addonly-tamper", "three-addonly-ui", "three-addonly-sibling-root",
         "three-addonly-identity-boundary", "three-addonly-identity-duration", "three-addonly-any-edition", "three-addonly-edition-change",
         "three-addonly-revocation", "three-addonly-disable-midway", "three-addonly-refresh-race", "three-addonly-tagging", "three-addonly-tagging-crash")
GOOD = "Crescendarr Synthetic Album [good]"
MP3_256, FLAC = 3, 6


@dataclass
class Lane:
    bin_dir: Path
    plugin: Path
    base: Path
    seed: dict
    data: Path
    home: Path
    incoming: dict = dc_field(default_factory=dict)
    boots: int = 0
    release: bool = False   # the Add-only build's release guard: its root is the LIBRARY root, not the disposable base

    @property
    def root(self) -> Path:
        return m17.data_root(self.base)   # release: the Crescendarr data root contains the library (and <root>/crescendarr)

    @property
    def library(self) -> Path:
        return m17.library_dir(self.base)

    @property
    def faults(self) -> Path:
        folder = self.base / "faults"   # always local (the plugin reads CRESCENDARR_M17_FAULT_ROOT in the NFS layouts)
        folder.mkdir(parents=True, exist_ok=True)
        return folder

    @property
    def release_id(self) -> int:
        return self.seed["releaseId"]

    @property
    def artist_path(self) -> Path:
        return Path(self.seed["artistPath"])

    @property
    def watch(self) -> Path:
        return m17.downloads_dir(self.base) / "watch"

    def track(self, n: int) -> dict:
        return [t for t in self.seed["tracks"] if t["n"] == n][0]

    def track_id(self, n: int) -> int:
        return self.track(n)["trackId"]

    def audio(self, n: int, ext: str = ".mp3") -> Path:
        return self.artist_path / f"{n:02d} - Synthetic Track {n}{ext}"

    def lyric(self, n: int) -> Path:
        return self.artist_path / f"{n:02d} - Synthetic Track {n}.lrc"

    def state(self, label: str) -> dict:
        return db_state(self.data, label, self.base)

    def view(self, label: str) -> dict:
        return library_view(self.state(label), self.seed, self.release_id)

    def boot(self, crescendarr: bool = True, marker: str = "CRESCENDARR READY") -> Host:
        self.boots += 1
        host = Host(self.bin_dir, self.data, environment(self.base, self.home, crescendarr=crescendarr, seeder=False),
                    self.base / f"boot{self.boots}.log")
        host.start(marker)
        return host

    def op_root(self) -> Path:
        ops = sorted((self.root / "crescendarr" / "ops").glob("*/"))
        check(len(ops) == 1, f"exactly one operation directory exists ({[p.name for p in ops]})")
        return ops[0]

    def sql(self, statement: str, params: tuple = ()) -> None:
        connection = sqlite3.connect(self.data / "lidarr.db", timeout=30)
        try:
            connection.execute(statement, params)
            connection.commit()
        finally:
            connection.close()
        note(f"TEST_SQL {statement} {params}")


def prepare(bin_dir: Path, plugin: Path, seeder: Path, base: Path, fixture: str, fingerprinting: str = "never") -> Lane:
    """fingerprinting: stock's Allow Fingerprinting ("never", "newFiles", "allFiles"). The runtime bundles fpcalc, so with
    fingerprinting allowed stock calls the AcoustID web service, which has no entry for synthetic audio: stock then never has
    acoustic evidence, and Crescendarr (correctly) refuses every set for which stock asks for it. Lanes that test other
    properties pin "never" (deterministic, no network); lanes that test that refusal pass the production value."""
    data, home = base / "config", base / "home"
    library = m17.library_dir(base)
    for d in (data, home, library, m17.downloads_dir(base) / "nzb", m17.downloads_dir(base) / "watch", base / "recycle", base / "faults"):
        d.mkdir(parents=True, exist_ok=d == library)  # M23: the library may already be a mountpoint
    (base / ".crescendarr-disposable-host").write_text("CRESCENDARR_DISPOSABLE_HOST_V1\n", encoding="utf-8")
    seeder_dir = install(seeder, data, "CrescendarrFixtureSeeder")
    boot0 = Host(bin_dir, data, environment(base, home, crescendarr=False, seeder=True), base / "boot0.log")
    boot0.start("")
    try:
        seed = configure_and_seed(boot0, base, fixture)
        media = boot0.api("GET", "config/mediamanagement")
        media["allowFingerprinting"] = fingerprinting
        boot0.api("PUT", f"config/mediamanagement/{media['id']}", media)
        check(boot0.api("GET", "config/mediamanagement")["allowFingerprinting"] == fingerprinting, f"Allow Fingerprinting is {fingerprinting}")
        note(f"ALLOW_FINGERPRINTING {fingerprinting}")
    finally:
        boot0.stop()
    shutil.rmtree(seeder_dir)
    install(plugin, data, "Crescendarr")
    note(f"SEED {json.dumps(seed)[:2000]}")
    return Lane(bin_dir, plugin, base, seed, data, home)


def ready_plan(lane: Lane, host: Host) -> str:
    if not (lane.watch / GOOD).exists():
        shutil.move(str(lane.base / "prepared" / GOOD), str(lane.watch / GOOD))
        lane.incoming = {p.name: sha(p) for p in (lane.watch / GOOD).iterdir()}
    if "WRITER_BUILD_READY" in host.text():
        release_configure(lane, host)
    plan = plan_until_completed(host, GOOD)
    check(field(plan, "disposition") == "Ready", "real observed download produced a Ready plan")
    return plan


def release_configure(lane: Lane, host: Host) -> None:
    """The Add-only build's release guard: the operator's explicit configuration (default is Disabled)."""
    clients = [c["id"] for c in host.api("GET", "downloadclient") if c.get("name", "").startswith("Crescendarr Synthetic")]
    writer_connect(host, 1, extra={"enableAddOnly": True, "libraryRoot": str(lane.library), "dataRoot": str(lane.root),
                                   "observedClients": clients, "allowedDownloadFolders": str(m17.downloads_dir(lane.base))})
    lane.release = True
    note(f"RELEASE_CONFIGURED clients={clients} libraryRoot={lane.library} dataRoot={lane.root}")


def import_body(plan: str) -> dict:
    return {"name": "CrescendarrImport", "downloadId": field(plan, "download"), "planId": field(plan, "planId")}


def recover(host: Host, approve: str | None = None) -> tuple[str, str]:
    start = len(host.text())
    body = {"name": "CrescendarrRecover"}
    if approve:
        body["approve"] = approve
    result = host.command(body)
    return status(result), host.text()[start:]


def propose(host: Host, op: str, action: str) -> tuple[bool, str | None, str]:
    """M19 dry run: returns (allowed, token, PROPOSAL line). Nothing is changed."""
    start = len(host.text())
    host.command({"name": "CrescendarrPropose", "operationId": op, "action": action})
    line = host.wait_log(rf"CRESCENDARR PROPOSAL op={op} action={re.escape(action)} [^\n]*", start=start).group(0)
    note("PROPOSAL_LINE " + line[:1500])
    token = re.search(r"token=(\w+)", line).group(1)
    return "allowed=True" in line, (None if token == "none" else token), line


def approve(host: Host, op: str, action: str, token: str) -> tuple[str, str]:
    """M19 typed approval: returns ('applied' | 'rejected', log text since the command)."""
    start = len(host.text())
    host.command({"name": "CrescendarrApprove", "operationId": op, "action": action, "token": token})
    text = host.text()[start:]
    if f"APPROVAL_APPLIED op={op} action={action}" in text:
        return "applied", text
    check(f"APPROVAL_REJECTED op={op} action={action}" in text, f"approval of {action} reports applied or rejected")
    return "rejected", text


def foreign_rows(lane: Lane, state: dict) -> list:
    foreign = lane.seed.get("foreign")
    if not foreign:
        return []
    ids = {t["trackId"] for t in foreign["tracks"]}
    return [r for r in state["tracks"] if r[0] in ids]


# ------------------------------------------------------------------ the native post-move / pre-row boundary

def crash_at_post_move(lane: Lane, host: Host, plan: str, n: int) -> dict:
    """Pause INSIDE stock ImportApprovedTracks.Import after the file move, before AddMany, then SIGKILL the daemon."""
    tid = lane.track_id(n)
    (lane.faults / f"pause-post-move-{tid}").write_text("armed\n")
    start = len(host.text())
    host.push(import_body(plan))
    host.wait_log(rf"FAULT_PAUSED post-move-{tid}", deadline=180, start=start)
    boundary = host.wait_log(rf"NATIVE_BOUNDARY post-move pre-row kind=(\w+) track={tid} rowId=(\d+) placed=(\w+)[^\n]*", start=start)
    note("BOUNDARY " + boundary.group(0))
    check(boundary.group(2) == "0" and boundary.group(3) == "True",
          f"track {n}: stock passed the post-move boundary with the file in place and NO row id yet (CreateAfterTrackImport)")
    at_kill = lane.state("at-sigkill")
    dest = lane.audio(n)
    print_view("AT_SIGKILL", library_view(at_kill, lane.seed, lane.release_id))
    check(dest.exists() and sha(dest) == lane.incoming[dest.name], f"track {n}: incoming bytes already moved to the library destination")
    check(not any(r[1] == str(dest) for r in at_kill["files"]), f"track {n}: no TrackFile row exists for the moved file (pre-row)")
    check([r[3] for r in at_kill["tracks"] if r[0] == tid] == [0], f"track {n}: the track is not linked to any TrackFile")
    original = lane.track(n)
    if original.get("owned"):
        check(not any(r[0] == original["trackFileId"] for r in at_kill["files"]), f"track {n}: stock already deleted the original TrackFile row")
        recycled = [p for p in (lane.base / "recycle").rglob(dest.name)]
        check(any(sha(p) == original["sha"] for p in recycled), f"track {n}: stock already recycled the original audio bytes")
    host.kill()
    return at_kill


def restart_after_kill(lane: Lane) -> Host:
    host = lane.boot()
    imports = [c for c in lane.state("after-restart")["commands"] if c[1] == "CrescendarrImport"]
    note(f"RESTART_COMMANDS {imports}")
    check(any(STATUS.get(c[2]) == "orphaned" for c in imports), "stock Orphaned the interrupted plugin import; it never resumes")
    check("NATIVE_IMPORT" not in host.text() and "NATIVE_BOUNDARY" not in host.text(), "nothing resumed from the stock Commands table")
    return host


def stock_scan(lane: Lane, host: Host, label: str) -> dict:
    scan = host.command({"name": "RescanFolders"})
    check(status(scan) == "completed", "a real queued stock RescanFolders ran BEFORE the recovery command")
    state = lane.state(label)
    print_view(label.upper(), library_view(state, lane.seed, lane.release_id))
    return state


def check_cascade(lane: Lane, before: dict, after: dict, recycled_lyrics: list[int]) -> None:
    """The scan with an unregistered audio file re-imports the album: fresh rows, registered lyrics recycled."""
    b = library_view(before, lane.seed, lane.release_id)
    a = library_view(after, lane.seed, lane.release_id)
    flac = lane.track(2)
    check(a[2]["trackFileId"] not in (0, b[2]["trackFileId"]), "destructive rescan: the UNSELECTED superior FLAC got a fresh TrackFile row")
    check(a[2]["sha"] == flac["sha"] and Path(a[2]["path"]) == Path(flac["path"]), "destructive rescan: superior FLAC audio bytes survived in place")
    for n in recycled_lyrics:
        lyric = lane.lyric(n)
        recycled = [p for p in (lane.base / "recycle").rglob(lyric.name)]
        check(not lyric.exists() and any(sha(p) == lane.track(n)["lyricSha"] for p in recycled),
              f"destructive rescan: stock physically RECYCLED track {n}'s registered lyric")
    note(f"CASCADE_OBSERVED rows_before={[(k, v['trackFileId']) for k, v in sorted(b.items())]} rows_after={[(k, v['trackFileId']) for k, v in sorted(a.items())]}")


def verify_consistent(lane: Lane, label: str, upgrades: list[int], superior: int, added: list[int]) -> dict:
    """Rotation-tolerant end state: identity, path, bytes, link and lyric registration (never stored row IDs)."""
    state = lane.state(label)
    view = library_view(state, lane.seed, lane.release_id)
    print_view(label.upper(), view)
    for n in upgrades:
        v, name = view[n], lane.audio(n).name
        check(v["trackFileId"] > 0 and Path(v["path"]) == lane.audio(n) and v["quality"] == MP3_256 and v["sha"] == lane.incoming[name],
              f"track {n}: linked to a row at its destination holding the incoming MP3-256 bytes")
        check(v["lyrics"] == [(v["lyrics"][0][0], lane.lyric(n).name)] if v["lyrics"] else False, f"track {n}: exactly its lyric is registered to its CURRENT TrackFile")
        check(sha(lane.lyric(n)) == lane.track(n)["lyricSha"], f"track {n}: lyric bytes are the original bytes")
    s, flac = view[superior], lane.track(superior)
    check(s["trackFileId"] > 0 and Path(s["path"]) == Path(flac["path"]) and s["sha"] == flac["sha"] and s["quality"] == FLAC,
          f"superior track {superior}: original FLAC bytes linked at their original path")
    check(s["lyrics"] == [(s["lyrics"][0][0], lane.lyric(superior).name)] if s["lyrics"] else False,
          f"superior track {superior}: its lyric is registered to its CURRENT TrackFile")
    check(sha(lane.lyric(superior)) == flac["lyricSha"], f"superior track {superior}: lyric bytes are the original bytes")
    for n in added:
        v = view[n]
        check(v["trackFileId"] > 0 and Path(v["path"]) == lane.audio(n) and v["sha"] == lane.incoming[lane.audio(n).name],
              f"missing track {n}: added from the incoming bytes")
    releases = {r[0]: r for r in state["releases"]}
    check(releases[lane.release_id][2] == 1 and releases[lane.seed["alternateReleaseId"]][2] == 0, "monitored edition unchanged")
    check({p.name: sha(p) for p in (lane.watch / GOOD).iterdir()} == lane.incoming, "completed download left intact")
    check(not any("/crescendarr/" in r[1] for r in state["files"]), "no TrackFile row points into operation-owned staging")
    ids = [v["trackFileId"] for v in view.values() if v["trackFileId"] > 0]
    check(len(ids) == len(set(ids)), "no two album tracks share a TrackFile")
    return view


def replay_and_restart(lane: Lane, host: Host, expected: dict, label: str) -> Host:
    state, text = recover(host)
    check("RECOVERY_SKIP" in text and "NATIVE_IMPORT" not in text, "identical replay: a second recovery does nothing")
    host.stop()
    host = lane.boot()
    state, text = recover(host)
    check("RECOVERY_SKIP" in text and "NATIVE_IMPORT" not in text, "restart replay: recovery after another restart does nothing")
    scan = host.command({"name": "RescanFolders"})
    check(status(scan) == "completed", "stock rescan after recovery completed")
    check(lane.view(label) == expected, "stock rescan after recovery changed no row, link or lyric (no cascade left)")
    return host


def review_summary(lane: Lane, status_text: str) -> dict:
    path = lane.op_root() / "review.json"
    check(path.exists(), "an inspectable operator summary (review.json) was written")
    summary = json.loads(path.read_text())
    note(f"REVIEW_SUMMARY {json.dumps(summary)[:3000]}")
    check(summary.get("status") == status_text and summary.get("settled") is False and summary.get("success") is False,
          f"summary: status {status_text}, download NOT settled, NOT success")
    check(all(k in summary for k in ("reasons", "tracks", "albumLyrics")), "summary lists reasons, per-track identity/rows/hashes and album lyric linkage")
    return summary


# ------------------------------------------------------------------ lanes

def lane_postmove(lane: Lane, n: int, recycled: list[int]) -> None:
    host = lane.boot()
    try:
        plan = ready_plan(lane, host)
        before = lane.state("before")
        crash_at_post_move(lane, host, plan, n)
    except BaseException:
        host.stop()
        raise
    host = restart_after_kill(lane)
    try:
        scanned = stock_scan(lane, host, "scan-before-recovery")
        check_cascade(lane, before, scanned, recycled)
        state, text = recover(host)
        note("RECOVERY " + host.wait_log(r"IMPORT_OUTCOME[^\n]*").group(0))
        check(state == "completed" and "outcome=Completed" in text, "recovery completed the WHOLE operation from the journal and fresh observation")
        for r in recycled:
            check(re.search(rf"RESTORE_ALBUM_LYRIC[^\n]*{re.escape(lane.lyric(r).name)}", text) is not None, f"track {r}'s recycled lyric restored from its verified backup")
        final = verify_consistent(lane, "after-recovery", [1], 2, [3])
        host = replay_and_restart(lane, host, final, "after-replay")
    finally:
        host.stop()


def lane_noscan(lane: Lane) -> None:
    host = lane.boot()
    try:
        plan = ready_plan(lane, host)
        crash_at_post_move(lane, host, plan, 1)
    except BaseException:
        host.stop()
        raise
    host = restart_after_kill(lane)
    try:
        frozen, frozen_files = lane.view("before-unapproved"), files_state(lane.artist_path)
        state, text = recover(host)
        check(state == "failed" and "outcome=OperatorApprovalRequired" in text, "without a scan, recovery stops for OPERATOR APPROVAL (placed file has no row)")
        check(lane.view("after-unapproved") == frozen and files_state(lane.artist_path) == frozen_files, "unapproved recovery changed no row, link, lyric or byte")
        summary = review_summary(lane, "OperatorApprovalRequired")
        check("InsertFreshTrackFileForIncoming" in json.dumps(summary.get("proposal")), "the proposal names the exact host action")
        # A NEW import for the same album must not start while this operation is unfinished.
        fresh = plan_until_completed(host, GOOD)
        start = len(host.text())
        host.command({"name": "CrescendarrImport", "downloadId": field(fresh, "download"), "planId": field(fresh, "planId") or "none"})
        check("IMPORT_REFUSED" in host.text()[start:], f"a second import for the blocked album is refused (fresh disposition={field(fresh, 'disposition')})")
        check(lane.view("after-second-import") == frozen, "the refused second import changed nothing")
        op = lane.op_root().name
        # M19: approval is a typed token bound to the operation, journal generation, action and FRESH snapshot.
        check(approve(host, op, "register-placed", "0" * 32)[0] == "rejected", "a forged/stale approval token is rejected")
        check(lane.view("after-forged-approval") == frozen, "the rejected approval changed nothing")
        allowed, token, _ = propose(host, op, "register-placed")
        check(allowed and token, "dry-run proposal for register-placed is allowed and yields a token")
        result, text = approve(host, op, "register-placed", token)
        note("RECOVERY " + host.wait_log(r"IMPORT_OUTCOME[^\n]*outcome=Completed[^\n]*").group(0))
        check(result == "applied" and "REGISTER_PLACED" in text, "approved targeted stock registration + recovery completed the operation")
        final = verify_consistent(lane, "after-recovery", [1], 2, [3])
        check(final[2]["trackFileId"] == lane.track(2)["trackFileId"], "no cascade: the superior FLAC kept its ORIGINAL TrackFile row")
        check(not any(p.name.endswith(".lrc") for p in (lane.base / "recycle").rglob("*")), "no lyric was ever recycled on this path")
        host = replay_and_restart(lane, host, final, "after-replay")
    finally:
        host.stop()


def lane_alias(lane: Lane) -> None:
    foreign = lane.seed["foreign"]
    f3 = [t for t in foreign["tracks"] if t["n"] == 3][0]["trackId"]
    host = lane.boot()
    try:
        plan = ready_plan(lane, host)
        (lane.faults / "pause-after-native-1").write_text("armed\n")
        start = len(host.text())
        host.push(import_body(plan))
        host.wait_log(r"FAULT_PAUSED after-native-1", deadline=180, start=start)
        paused = lane.state("paused-after-upgrade")
        fresh = [r[3] for r in paused["tracks"] if r[0] == lane.track_id(1)][0]
        check(fresh not in (0, lane.track(1)["trackFileId"]), "track 1 linked to a fresh TrackFile row by the native upgrade")
        lane.sql('UPDATE "Tracks" SET "TrackFileId" = ? WHERE "Id" = ?', (fresh, f3))
        (lane.faults / "release-after-native-1").write_text("go\n")
        outcome = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start).group(0)
        note("OUTCOME " + outcome)
        text = host.text()[start:]
        check("outcome=RequiresReview" in outcome, "a foreign album track aliasing the FRESH row forces RequiresReview")
        check("created by this operation is linked to another track" in text, "the M13 reconciler names the fresh-row alias")
        after = lane.state("after-alias-review")
        view = library_view(after, lane.seed, lane.release_id)
        check(view[3]["trackFileId"] == 0 and not lane.audio(3).exists(), "the pending missing-track add was NOT imported")
        check(view[1]["lyrics"] == [] and sha(lane.lyric(1)) == lane.track(1)["lyricSha"], "track 1's detached lyric was NOT relinked; its bytes are intact")
        check(view[2]["trackFileId"] == lane.track(2)["trackFileId"] and view[2]["sha"] == lane.track(2)["sha"], "superior FLAC untouched")
        check([r[3] for r in after["tracks"] if r[0] == f3] == [fresh], "the foreign alias was not 'repaired' by the plugin")
        rows = {r[0]: r[3] for r in foreign_rows(lane, after)}
        shared = foreign["sharedTrackFileId"]
        check([rows[t["trackId"]] for t in foreign["tracks"] if t["n"] in (1, 2)] == [shared, shared], "unrelated foreign sharing untouched")
        review_summary(lane, "RequiresReview")
        state, text = recover(host)
        check("RECOVERY_SKIP" in text and "NATIVE_IMPORT" not in text, "RequiresReview is sticky")
    finally:
        host.stop()


def lane_negatives(lane: Lane) -> None:
    host = lane.boot()
    try:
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
    finally:
        host.stop()
    snapshot = lane.base.with_name(lane.base.name + "-snapshot")
    shutil.copytree(lane.base, snapshot, symlinks=True, ignore=shutil.ignore_patterns("db", "boot*.log", "logs", "clr-debug-pipe-*", "dotnet-diagnostic-*"))
    lyrics = json.loads((lane.op_root() / "album-lyrics.json").read_text())
    backup2 = Path([l for l in lyrics if l["RelativePath"] == lane.lyric(2).name][0]["backup"])
    original_lyric_bytes = (lane.base / "recycle").rglob(lane.lyric(2).name).__next__().read_bytes()

    def restore() -> None:
        for child in list(lane.base.iterdir()):
            if child.name == "db" or child.name.startswith(("boot", "clr-debug-pipe-", "dotnet-diagnostic-")):
                continue
            shutil.rmtree(child) if child.is_dir() and not child.is_symlink() else child.unlink()
        for child in snapshot.iterdir():
            target = lane.base / child.name
            shutil.copytree(child, target, symlinks=True) if child.is_dir() else shutil.copy2(child, target)

    cases = [
        ("conflicting bytes at the recycled lyric path", lambda: lane.lyric(2).write_bytes(b"[00:00.00] SOMEONE ELSE'S LYRIC\n"),
         r"unrelated bytes occupy the lyric path"),
        ("corrupt album-lyric backup", lambda: backup2.write_bytes(b"corrupt"), r"lyric missing and backup unverifiable"),
        ("missing album-lyric backup", lambda: backup2.unlink(), r"lyric missing and backup unverifiable"),
        ("dangling nonzero link on the pending add", lambda: lane.sql('UPDATE "Tracks" SET "TrackFileId" = 987654 WHERE "Id" = ?', (lane.track_id(3),)),
         r"dangling"),
        ("stale lyric row pointing at a deleted TrackFile", lambda: (lane.lyric(2).write_bytes(original_lyric_bytes), lane.sql(
            'INSERT INTO "LyricFiles" ("ArtistId","AlbumId","TrackFileId","RelativePath","Extension","Added","LastUpdated") VALUES (?,?,?,?,?,?,?)',
            (lane.seed["artistId"], lane.seed["albumId"], lane.track(2)["trackFileId"], lane.lyric(2).name, ".lrc", "2026-01-01 00:00:00Z", "2026-01-01 00:00:00Z"))),
         r"stale lyric row"),
    ]
    for name, mutate, reason in cases:
        restore()
        mutate()
        host = lane.boot()
        try:
            frozen = lane.state(f"neg-before-{lane.boots}")
            frozen_files, frozen_lyric = files_state(lane.artist_path), (lane.lyric(2).read_bytes() if lane.lyric(2).exists() else None)
            state, text = recover(host)
            check(state == "failed" and "outcome=RequiresReview" in text, f"{name}: sticky RequiresReview")
            check(re.search(reason, text, re.IGNORECASE) is not None, f"{name}: reason names the hazard ({reason})")
            after = lane.state(f"neg-after-{lane.boots}")
            check(after["tracks"] == frozen["tracks"] and after["files"] == frozen["files"], f"{name}: zero TrackFile or link changes")
            # M19: entering review runs the protective lyric-only salvage for OTHER, unambiguous lyrics. The hazard itself
            # is never touched, nothing is overwritten, and every change must be one the salvage logged.
            salvage = re.search(r"SALVAGE op=\S+ restored=\[([^\]]*)\] bound=\[([^\]]*)\]", text)
            restored = salvage.group(1) if salvage else ""
            bound = salvage.group(2) if salvage else ""
            note(f"NEGATIVE_SALVAGE case={name!r} restored=[{restored}] bound=[{bound}]")
            check(set(frozen["lyrics"]) <= set(after["lyrics"]), f"{name}: no lyric row removed")
            check(all(row[2] in bound for row in set(after["lyrics"]) - set(frozen["lyrics"])), f"{name}: every new lyric row is a logged salvage bind")
            changed = {k for k in set(files_state(lane.artist_path)) | set(frozen_files) if files_state(lane.artist_path).get(k) != frozen_files.get(k)}
            check(all(k in restored and k not in frozen_files for k in changed), f"{name}: the only library byte changes are logged restores of MISSING lyrics (nothing overwritten)")
            hazard_on_lyric2 = "dangling" not in reason
            if hazard_on_lyric2:
                check((lane.lyric(2).read_bytes() if lane.lyric(2).exists() else None) == frozen_lyric and lane.lyric(2).name not in restored + bound,
                      f"{name}: the hazardous lyric was neither overwritten, restored nor registered")
            review_summary(lane, "RequiresReview")
            state, text = recover(host)
            check("RECOVERY_SKIP" in text, f"{name}: a second recovery does nothing (sticky)")
        finally:
            host.stop()

    restore()
    host = lane.boot()
    try:
        state, text = recover(host)
        check(state == "completed" and "outcome=Completed" in text, "control: the unmodified post-scan state recovers to Completed")
        final = verify_consistent(lane, "control-after-recovery", [1], 2, [3])
        host = replay_and_restart(lane, host, final, "control-after-replay")
    finally:
        host.stop()


def lane_guards(lane: Lane) -> None:
    outside = Path(tempfile.mkdtemp(prefix="crescendarr-m18-outside-", dir=lane.base.parent))
    hold = lane.base / "hold"
    hold.mkdir()
    host = lane.boot()
    try:
        ready_plan(lane, host)
        base_view, base_files = lane.view("guards-before"), files_state(lane.artist_path)
        ops = lane.root / "crescendarr" / "ops"

        def case(name: str, setup, undo, hazard: Path | None) -> None:
            setup()
            outside_before = files_state(outside)
            ops_before = sorted(p.name for p in ops.glob("*")) if ops.exists() else []
            plan = plan_until_completed(host, GOOD)
            start = len(host.text())
            result = host.command({"name": "CrescendarrImport", "downloadId": field(plan, "download"), "planId": field(plan, "planId") or "none"})
            text = host.text()[start:]
            note(f"GUARD_CASE {name} status={status(result)} refused={'IMPORT_REFUSED' in text}")
            check("IMPORT_REFUSED" in text or status(result) == "failed", f"{name}: import refused")
            check("NATIVE_IMPORT" not in text and "NATIVE_BOUNDARY" not in text, f"{name}: no native import was attempted")
            check(lane.view(f"guard-{name[:12]}") == base_view, f"{name}: no DB row, link or lyric change")
            now = {k: v for k, v in files_state(lane.artist_path).items() if hazard is None or k != hazard.name}
            expected = {k: v for k, v in base_files.items() if hazard is None or k != hazard.name}
            check(now == expected, f"{name}: no library byte change")
            check(files_state(outside) == outside_before, f"{name}: nothing was written outside the disposable root")
            check((sorted(p.name for p in ops.glob("*")) if ops.exists() else []) == ops_before, f"{name}: no operation was published")
            undo()

        lyric2 = lane.lyric(2)
        case("dangling symlink at a registered lyric",
             lambda: (shutil.move(str(lyric2), str(hold / lyric2.name)), os.symlink("/nonexistent-crescendarr-m18/lyric.lrc", lyric2)),
             lambda: (lyric2.unlink(), shutil.move(str(hold / lyric2.name), str(lyric2))), lyric2)
        candidate = lane.watch / GOOD / "02 - Synthetic Track 2.mp3"
        case("download candidate is a file link to outside the root",
             lambda: (shutil.move(str(candidate), str(outside / candidate.name)), os.symlink(outside / candidate.name, candidate)),
             lambda: (candidate.unlink(), shutil.move(str(outside / candidate.name), str(candidate))), None)
        artist = lane.artist_path
        case("artist folder aliased to a copy outside the root",
             lambda: (shutil.move(str(artist), str(hold / "artist")), shutil.copytree(hold / "artist", outside / "artist-copy"), os.symlink(outside / "artist-copy", artist)),
             lambda: (artist.unlink(), shutil.rmtree(outside / "artist-copy"), shutil.move(str(hold / "artist"), str(artist))), None)
        staging = lane.root / "crescendarr" / "staging"
        staging.parent.mkdir(parents=True, exist_ok=True)
        (outside / "staging-target").mkdir()
        case("operation staging directory is a link to outside the root",
             lambda: os.symlink(outside / "staging-target", staging), lambda: staging.unlink(), None)
        dangling = lane.audio(3)
        case("dangling symlink at the add-missing destination",
             lambda: os.symlink("/nonexistent-crescendarr-m18/03.mp3", dangling), lambda: dangling.unlink(), dangling)

        plan = plan_until_completed(host, GOOD)
        result = host.command(import_body(plan))
        check(status(result) == "completed" and "outcome=Completed" in host.text(), "control: with every hazard removed the import completes")
        verify_consistent(lane, "guards-control", [1], 2, [3])
    finally:
        host.stop()
        shutil.rmtree(outside, ignore_errors=True)


def lane_twelve_postmove(lane: Lane) -> None:
    host = lane.boot()
    try:
        plan = ready_plan(lane, host)
        crash_at_post_move(lane, host, plan, 6)
    except BaseException:
        host.stop()
        raise
    host = restart_after_kill(lane)
    try:
        stock_scan(lane, host, "scan-before-recovery")
        state, text = recover(host)
        outcome = host.wait_log(r"IMPORT_OUTCOME[^\n]*").group(0)
        note("RECOVERY " + outcome)
        after = lane.state("after-recovery")
        view = library_view(after, lane.seed, lane.release_id)
        lyrics = json.loads((lane.op_root() / "album-lyrics.json").read_text())
        for n in range(1, 13):
            path, backup = lane.lyric(n), Path([l for l in lyrics if l["RelativePath"] == lane.lyric(n).name][0]["backup"])
            seeded = lane.track(n)["lyricSha"]
            check((path.exists() and sha(path) == seeded) or (not path.exists() and sha(backup) == seeded),
                  f"track {n}: lyric present with original bytes, or absent with a hash-verified album backup (never overwritten)")
        check(view[12]["sha"] == lane.track(12)["sha"], "superior FLAC 12 audio bytes survived")
        check(not any("/crescendarr/" in r[1] for r in after["files"]), "no TrackFile row points into staging")
        if "outcome=Completed" in outcome:
            verify_consistent(lane, "twelve-final", list(range(1, 12)), 12, [])
            note("TWELVE_POSTMOVE_RESULT Completed")
        else:
            check("outcome=RequiresReview" in outcome, "mid-album cascade ends Completed or sticky RequiresReview (never false success)")
            review_summary(lane, "RequiresReview")
            state, text = recover(host)
            check("RECOVERY_SKIP" in text, "RequiresReview is sticky")
            note("TWELVE_POSTMOVE_RESULT RequiresReview (documented residual)")
    finally:
        host.stop()


def lane_journal_lost(lane: Lane, mode: str) -> None:
    """W1: crash at the post-move boundary, then the journal store is REMOVED or REPLACED by an empty folder before the
    restart. Recovery, the automation cycle and new imports must all refuse (zero library change), health must show an
    error; once the original journal is restored, recovery completes as usual."""
    host = lane.boot()
    plan = ready_plan(lane, host)
    crash_at_post_move(lane, host, plan, 1)
    ops = lane.root / "crescendarr" / "ops"
    hold = lane.base / "held-ops"
    shutil.move(str(ops), str(hold))
    if mode == "replaced":
        ops.mkdir()
    note(f"JOURNAL_{mode.upper()} ops folder {'replaced by an EMPTY folder' if mode == 'replaced' else 'removed'} between the crash and the restart")
    library = lane.library
    before = files_state(library)
    host = restart_after_kill(lane)
    try:
        state, text = recover(host)
        note("RECOVERY_WITH_JOURNAL_" + mode.upper() + " " + state + " " + (re.findall(r"RECOVERY_REFUSED[^\n]*", text) or ["(no RECOVERY_REFUSED line)"])[-1][:300])
        check(state == "failed" and "RECOVERY_REFUSED" in text, "recovery refused with the journal store " + mode)
        check(("Lost" if mode == "removed" else "Unreadable") in text, "the refusal names the typed store state")

        host.command({"name": "CheckHealth"})
        health = [h.get("message", "") for h in (host.api("GET", "health") or [])]
        note(f"HEALTH {[m[:200] for m in health if 'Crescendarr' in m]}")
        check(any("journal store" in m for m in health), "health shows a journal-store error")

        fresh = plan_until_completed(host, GOOD)
        start = len(host.text())
        result = host.command({"name": "CrescendarrImport", "downloadId": field(fresh, "download"), "planId": field(fresh, "planId") or "none"})
        attempt = host.text()[start:]
        note("IMPORT_WHILE_UNRESOLVED " + status(result) + " " + (re.findall(r"IMPORT_REFUSED[^\n]*", attempt) or ["(none)"])[-1][:300])
        check(f"journal store {'Lost' if mode == 'removed' else 'Unreadable'}" in attempt and "IMPORT_REFUSED" in attempt,
              f"a FRESH import for the album is refused because of the journal store (fresh disposition={field(fresh, 'disposition')})")
        check("NATIVE_IMPORT" not in attempt and "OPERATION_PUBLISHED" not in attempt, "a new import for the album was not started")
        check(files_state(library) == before, "zero library change while the journal store is " + mode)
        check(not (ops / "store.json").exists(), "the replacement folder was never initialized as a new journal")
        host.stop()

        if mode == "replaced":
            ops.rmdir()
        shutil.move(str(hold), str(ops))
        note("JOURNAL_RESTORED original ops folder moved back")
        host = lane.boot()
        # With the journal back, the established M18/M19 path resumes: the placed file has no row, so recovery stops for
        # typed operator approval (no scan was run), and the approved register-placed completes the operation.
        state, text = recover(host)
        check(state == "failed" and "outcome=OperatorApprovalRequired" in text, "with the original journal restored, recovery resumes and stops for operator approval")
        op = lane.op_root().name
        allowed, token, _ = propose(host, op, "register-placed")
        check(allowed and token, "register-placed is proposable on the restored journal")
        result, text = approve(host, op, "register-placed", token)
        note("RECOVERY " + host.wait_log(r"IMPORT_OUTCOME[^\n]*outcome=Completed[^\n]*").group(0))
        check(result == "applied", "the approved registration completed the operation")
        final = verify_consistent(lane, f"after-journal-{mode}-restore", [1], 2, [3])
        host = replay_and_restart(lane, host, final, "after-replay")
    finally:
        host.stop()


def lane_journal_admission(lane: Lane) -> None:
    """W1 review C/B on the real daemon: the operation folder is intact but the AppData journal marker is CORRUPT. Every
    mutation-capable command, including operator approval (register-placed), must be refused with zero change. Then the
    marker is restored and a FAKE (empty) resolution.json is planted: it must not release the album block. Finally the
    genuine approval path completes the operation."""
    host = lane.boot()
    plan = ready_plan(lane, host)
    crash_at_post_move(lane, host, plan, 1)
    host = restart_after_kill(lane)
    marker = lane.data / "crescendarr-writer" / "journal-store.json"
    library = lane.library
    try:
        check(marker.exists(), "the writer recorded its journal marker in Lidarr's AppData")
        original = marker.read_bytes()
        marker.write_bytes(original[: len(original) // 2])   # torn / corrupt marker
        before, frozen = files_state(library), lane.view("before-admission")
        op = lane.op_root().name
        start = len(host.text())
        state, _ = recover(host)
        proposed = host.command({"name": "CrescendarrPropose", "operationId": op, "action": "register-placed"})
        approved = host.command({"name": "CrescendarrApprove", "operationId": op, "action": "register-placed", "token": "0" * 32})
        check(status(proposed) == "failed" and status(approved) == "failed", "the propose and approve COMMANDS fail")
        fresh = plan_until_completed(host, GOOD)
        host.command({"name": "CrescendarrImport", "downloadId": field(fresh, "download"), "planId": field(fresh, "planId") or "none"})
        text = host.text()[start:]
        note("ADMISSION " + " | ".join(re.findall(r"(?:WRITER_REFUSED|RECOVERY_REFUSED|IMPORT_REFUSED)[^\n]*", text))[:900])
        check(state == "failed" and "RECOVERY_REFUSED" in text, "recovery refused with a corrupt marker")
        # Every CRESCENDARR line is logged twice (stdout and Lidarr's logger): presence, not a count.
        check("WRITER_REFUSED command=propose" in text and "WRITER_REFUSED command=approve" in text,
              "operator propose AND approve are refused by the journal admission (no bypass through operator actions)")
        check("REGISTER_PLACED" not in text and "APPROVAL_APPLIED" not in text and "NATIVE_IMPORT" not in text, "no operator or import mutation ran")
        check(files_state(library) == before and lane.view("after-admission") == frozen, "zero library and row change")

        marker.write_bytes(original)
        resolution = lane.op_root() / "resolution.json"
        resolution.write_text("{}")
        start = len(host.text())
        fresh = plan_until_completed(host, GOOD)
        host.command({"name": "CrescendarrImport", "downloadId": field(fresh, "download"), "planId": field(fresh, "planId") or "none"})
        text = host.text()[start:]
        note("FAKE_RESOLUTION " + (re.findall(r"IMPORT_REFUSED[^\n]*", text) or ["(none)"])[-1][:300])
        check("IMPORT_REFUSED" in text and "operation-unreadable" in text and "NATIVE_IMPORT" not in text,
              "a fake (invalid) resolution.json does NOT release the album block: everything stays blocked")
        resolution.unlink()

        allowed, token, _ = propose(host, op, "register-placed")
        check(allowed and token, "with the genuine marker restored, register-placed is proposable")
        result, text = approve(host, op, "register-placed", token)
        note("RECOVERY " + host.wait_log(r"IMPORT_OUTCOME[^\n]*outcome=Completed[^\n]*").group(0))
        check(result == "applied", "the approved registration completed the operation")
        final = verify_consistent(lane, "after-admission-restore", [1], 2, [3])
        host = replay_and_restart(lane, host, final, "after-replay")
    finally:
        host.stop()


def lane_addonly(lane: Lane) -> None:
    """Guarded manual Add-only (design docs/architecture/writer-guarded-manual-addonly.md) on the real daemon.
    Fixture: track 1 upgradable (MP3-256 incoming), track 2 superior FLAC (kept), track 3 missing (added)."""
    host = lane.boot()
    try:
        plan = ready_plan(lane, host)
        body = dict(import_body(plan), addOnly=True)
        library = lane.library
        recycle = lane.base / "recycle"
        staging = lane.root / "crescendarr" / "staging"

        # 1. Stock defaults (RescanAfterRefresh=Always, WatchLibraryForChanges=on): refused BEFORE anything is staged.
        before, frozen = files_state(library), lane.view("addonly-before")
        start = len(host.text())
        result = host.command(body)
        text = host.text()[start:]
        note("ADDONLY_PREFLIGHT " + (re.findall(r"IMPORT_REFUSED[^\n]*", text) or ["(none)"])[-1][:400])
        check("RescanAfterRefresh" in text and "WatchLibraryForChanges" in text and "IMPORT_REFUSED" in text, "Add-only refuses with the exact stock setting names")
        check(files_state(library) == before and lane.view("addonly-refused") == frozen and not (staging.exists() and any(staging.iterdir())),
              "the pre-flight refusal changed nothing and staged nothing")

        media = host.api("GET", "config/mediamanagement")
        media.update({"rescanAfterRefresh": "never", "watchLibraryForChanges": False, "autoUnmonitorPreviouslyDownloadedTracks": False})
        host.api("PUT", f"config/mediamanagement/{media['id']}", media)
        note("ADDONLY_SETTINGS rescanAfterRefresh=never watchLibraryForChanges=false autoUnmonitorPreviouslyDownloadedTracks=false recycleBin=set")

        # 2. The guarded add: only the missing track; nothing replaced or recycled.
        recycled_before = sorted(str(p.relative_to(recycle)) for p in recycle.rglob("*") if p.is_file()) if recycle.exists() else []
        start = len(host.text())
        result = host.command(body)
        text = host.text()[start:]
        note("ADDONLY " + " | ".join(re.findall(r"(?:ADD_ONLY|IMPORT_OUTCOME)[^\n]*", text))[:600])
        check(status(result) == "completed" and "outcome=Completed" in text, "the Add-only import completed")
        check("replaced=0 recycled=0" in text and "upgradesSkipped=[" in text and "upgradesSkipped=[]" not in text, "the plan's upgrade was skipped and reported")
        view = lane.view("addonly-after")
        one, two = lane.track(1), lane.track(2)
        check(view[1]["sha"] == one["sha"] and Path(view[1]["path"]) == Path(one["path"]) and view[1]["trackFileId"] == one["trackFileId"],
              "track 1 (upgradable) keeps its ORIGINAL bytes, path and track-file row")
        check(view[2]["sha"] == two["sha"] and view[2]["trackFileId"] == two["trackFileId"], "track 2 (superior FLAC) is untouched")
        check(all(sha(lane.lyric(n)) == lane.track(n)["lyricSha"] for n in (1, 2)), "every existing lyric keeps its original bytes")
        check(view[3]["trackFileId"] > 0 and Path(view[3]["path"]) == lane.audio(3) and view[3]["sha"] == lane.incoming[lane.audio(3).name], "track 3 (missing) was added from the incoming bytes")
        recycled_after = sorted(str(p.relative_to(recycle)) for p in recycle.rglob("*") if p.is_file()) if recycle.exists() else []
        check(recycled_after == recycled_before, f"nothing was recycled ({recycled_after})")
        check({p.name: sha(p) for p in (lane.watch / GOOD).iterdir()} == lane.incoming, "the completed download is left intact (no settlement)")

        # 3. A stock rescan afterwards changes nothing else.
        settled = files_state(library)
        stock_scan(lane, host, "addonly-after-scan")
        rescanned = lane.view("addonly-rescanned")
        check(files_state(library) == settled and all(rescanned[n]["sha"] == view[n]["sha"] and rescanned[n]["lyrics"] == view[n]["lyrics"] for n in (1, 2, 3)),
              "a stock rescan after the add changes no file, row or lyric registration")

        # 4. The same (now stale) approval cannot be replayed.
        start = len(host.text())
        host.command(body)
        text = host.text()[start:]
        note("ADDONLY_STALE " + (re.findall(r"IMPORT_REFUSED[^\n]*", text) or ["(none)"])[-1][:300])
        check("IMPORT_REFUSED" in text and "OPERATION_PUBLISHED" not in text and files_state(library) == settled, "a stale Add-only approval is refused with zero change")
        note("ADDONLY_COMPLETE added=[3] kept=[1,2] replaced=0 recycled=0 lyricsPreserved=True rescanStable=True")
    finally:
        host.stop()


AMBIGUOUS = "Crescendarr Synthetic Album [ambiguous]"
SECOND = "Crescendarr Second Album [good]"


def addonly_settings(host: Host) -> None:
    media = host.api("GET", "config/mediamanagement")
    media.update({"rescanAfterRefresh": "never", "watchLibraryForChanges": False, "autoUnmonitorPreviouslyDownloadedTracks": False})
    host.api("PUT", f"config/mediamanagement/{media['id']}", media)


def addonly_body(plan: str) -> dict:
    return dict(import_body(plan), addOnly=True)


def album_untouched(lane: Lane, label: str) -> None:
    view = lane.view(label)
    for n in (1, 2):
        t = lane.track(n)
        check(view[n]["sha"] == t["sha"] and Path(view[n]["path"]) == Path(t["path"]) and view[n]["trackFileId"] == t["trackFileId"], f"{label}: track {n} keeps its original audio and row")
        check(sha(lane.lyric(n)) == t["lyricSha"], f"{label}: track {n} keeps its original lyric bytes")


def insert_history(lane: Lane, download_id: str, event_type: int) -> None:
    """Simulates stock having imported a download: a History row as stock writes it (disposable database only)."""
    connection = sqlite3.connect(str(lane.data / "lidarr.db"), timeout=30)
    try:
        columns = connection.execute('PRAGMA table_info("History")').fetchall()
        values = {}
        for _, name, kind, notnull, default, pk in columns:
            if pk:
                continue
            if name == "EventType":
                values[name] = event_type
            elif name == "DownloadId":
                values[name] = download_id
            elif name == "AlbumId":
                values[name] = lane.seed["albumId"]
            elif name == "ArtistId":
                values[name] = lane.seed["artistId"]
            elif name == "Date":
                values[name] = "2026-12-06 00:00:00Z"
            elif name in ("Data",):
                values[name] = "{}"
            elif name == "Quality":
                values[name] = '{"quality": 3, "revision": {"version": 1, "real": 0, "isRepack": false}}'
            elif notnull and default is None:
                values[name] = 0 if "INT" in (kind or "").upper() else ""
        names = ", ".join(f'"{n}"' for n in values)
        connection.execute(f'INSERT INTO "History" ({names}) VALUES ({", ".join("?" for _ in values)})', list(values.values()))
        connection.commit()
    finally:
        connection.close()


def lane_addonly_history_ambiguous(lane: Lane) -> None:
    host = lane.boot()
    try:
        plan = ready_plan(lane, host)
        addonly_settings(host)
        library = lane.library
        before = files_state(library)
        insert_history(lane, field(plan, "download"), 8)   # DownloadImported
        start = len(host.text())
        host.command(addonly_body(plan))
        text = host.text()[start:]
        note("ADDONLY_HISTORY " + (re.findall(r"IMPORT_REFUSED[^\n]*", text) or ["(none)"])[-1][:300])
        # Either refusal is safe: the planner itself turns NeedsReview on stock History, or the Add-only History check fires.
        check("IMPORT_REFUSED" in text and ("already imported this download" in text or "disposition=NeedsReview" in text) and "OPERATION_PUBLISHED" not in text,
              "stock History showing the download imported refuses Add-only")
        check(files_state(library) == before, "zero change")

        shutil.move(str(lane.base / "prepared" / AMBIGUOUS), str(lane.watch / AMBIGUOUS))
        ambiguous = plan_until_completed(host, AMBIGUOUS)
        note(f"ADDONLY_AMBIGUOUS disposition={field(ambiguous, 'disposition')} blocked={field(ambiguous, 'blocked')}")
        start = len(host.text())
        host.command({"name": "CrescendarrImport", "downloadId": field(ambiguous, "download"), "planId": field(ambiguous, "planId") or "none", "addOnly": True})
        text = host.text()[start:]
        check("OPERATION_PUBLISHED" not in text and "NATIVE_IMPORT" not in text and files_state(library) == before,
              "an ambiguous candidate set (two files claim one track) never imports and changes nothing")
        album_untouched(lane, "history-ambiguous")
    finally:
        host.stop()


def lane_addonly_config_change(lane: Lane) -> None:
    host = lane.boot()
    try:
        plan = ready_plan(lane, host)
        addonly_settings(host)
        (lane.faults / "pause-before-native-1").write_text("armed\n")
        start = len(host.text())
        host.push(addonly_body(plan))
        host.wait_log(r"FAULT_PAUSED before-native-1", deadline=240, start=start)
        media = host.api("GET", "config/mediamanagement")
        media.update({"rescanAfterRefresh": "always"})
        host.api("PUT", f"config/mediamanagement/{media['id']}", media)
        note("ADDONLY_CONFIG_CHANGED rescanAfterRefresh=always while the approved operation was paused before its native add")
        (lane.faults / "release-before-native-1").write_text("go\n")
        outcome = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=240).group(0)
        text = host.text()[start:]
        note("ADDONLY_CONFIG " + " | ".join(re.findall(r"(?:ADD_ONLY_RESULT|IMPORT_OUTCOME|JOURNAL_REVIEW)[^\n]*", text))[:600])
        check("outcome=RequiresReview" in outcome and "settings changed after approval" in text and "NATIVE_IMPORT" not in text,
              "a configuration change after approval stops the operation BEFORE the native add")
        check("state=NothingAdded" in text and lane.view("config-change")[3]["trackFileId"] == 0, "honest result: nothing was added")
        album_untouched(lane, "config-change")
        check({p.name: sha(p) for p in (lane.watch / GOOD).iterdir()} == lane.incoming, "the download is left intact")
    finally:
        host.stop()


def lane_addonly_rescan_queued(lane: Lane) -> None:
    host = lane.boot()
    try:
        plan = ready_plan(lane, host)
        addonly_settings(host)
        (lane.faults / "pause-before-native-1").write_text("armed\n")
        start = len(host.text())
        host.push(addonly_body(plan))
        host.wait_log(r"FAULT_PAUSED before-native-1", deadline=240, start=start)
        rescan = host.push({"name": "RescanFolders"})
        time.sleep(10)
        queued = status(host.api("GET", f"command/{rescan['id']}"))
        note(f"ADDONLY_RESCAN_DURING status={queued}")
        check(queued == "queued", "a stock RescanFolders pushed during the Add-only operation stays QUEUED (no in-process race)")
        (lane.faults / "release-before-native-1").write_text("go\n")
        host.wait_log(r"IMPORT_OUTCOME[^\n]*outcome=Completed", start=start, deadline=240)
        deadline = time.monotonic() + 240
        while status(host.api("GET", f"command/{rescan['id']}")) != "completed" and time.monotonic() < deadline:
            time.sleep(2)
        check(status(host.api("GET", f"command/{rescan['id']}")) == "completed", "the queued rescan ran after the operation")
        album_untouched(lane, "rescan-after")
        view = lane.view("rescan-after")
        check(view[3]["trackFileId"] > 0 and view[3]["sha"] == lane.incoming[lane.audio(3).name], "track 3 added, and the later rescan changed nothing")
    finally:
        host.stop()


def second_plan(lane: Lane, host: Host) -> str:
    check(lane.seed.get("second"), "the fixture seeded a second album")
    if "WRITER_BUILD_READY" in host.text():
        release_configure(lane, host)
    if not (lane.watch / SECOND).exists():
        shutil.move(str(lane.base / "prepared" / SECOND), str(lane.watch / SECOND))
    plan = plan_until_completed(host, SECOND)
    check(field(plan, "disposition") == "Ready", "the second album's download has a Ready plan (two missing tracks)")
    return plan


def second_tracks(lane: Lane) -> list[tuple[int, int]]:
    """(trackId, trackFileId) of the second album's tracks, from the live database."""
    connection = sqlite3.connect(f"file:{lane.data / 'lidarr.db'}?mode=ro", uri=True, timeout=30)
    try:
        return connection.execute('SELECT "Id", "TrackFileId" FROM "Tracks" WHERE "AlbumReleaseId" = ? ORDER BY "AbsoluteTrackNumber"',
                                  (lane.seed["second"]["releaseId"],)).fetchall()
    finally:
        connection.close()


def lane_addonly_partial(lane: Lane) -> None:
    host = lane.boot()
    try:
        plan = second_plan(lane, host)
        addonly_settings(host)
        (lane.faults / "pause-before-native-2").write_text("armed\n")
        start = len(host.text())
        host.push(addonly_body(plan))
        host.wait_log(r"FAULT_PAUSED before-native-2", deadline=240, start=start)
        media = host.api("GET", "config/mediamanagement")
        media.update({"watchLibraryForChanges": True})
        host.api("PUT", f"config/mediamanagement/{media['id']}", media)
        (lane.faults / "release-before-native-2").write_text("go\n")
        host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=240)
        text = host.text()[start:]
        note("ADDONLY_PARTIAL " + " | ".join(re.findall(r"(?:ADD_ONLY_RESULT|IMPORT_OUTCOME)[^\n]*", text))[:600])
        tracks = second_tracks(lane)
        check(sum(1 for _, f in tracks if f > 0) == 1, f"exactly one of the two additions has a file ({tracks})")
        check("state=PartialApplied" in text and "outcome=RequiresReview" in text, "honest partial state: PartialApplied under review, never Completed")
        album_untouched(lane, "partial")
    finally:
        host.stop()


def lane_addonly_identity_duration(lane: Lane) -> None:
    """Regression (beta 3 review): the duration corroboration must use the file's freshly DECODED length on every path,
    including an operator action where no stock decision (no cached ParsedTrackInfo) exists. Stock moves the missing track
    into the library and the daemon is killed before the row; after the restart the track's catalog LENGTH changes (title
    and number unchanged); register-placed must be refused for DURATION_MISMATCH and must create no row."""
    host = lane.boot()
    tid = lane.track_id(3)
    try:
        plan = ready_plan(lane, host)
        addonly_settings(host)
        (lane.faults / f"pause-post-move-{tid}").write_text("armed\n")
        start = len(host.text())
        host.push(addonly_body(plan))
        host.wait_log(rf"FAULT_PAUSED post-move-{tid}", deadline=240, start=start)
        check(lane.audio(3).exists(), "the file was placed in the library before the row (post-move crash point)")
        host.kill()
    except BaseException:
        host.stop()
        raise
    lane.sql('UPDATE "Tracks" SET "Duration" = "Duration" + 60000 WHERE "Id" = ?', (tid,))
    host = lane.boot()
    try:
        state, text = recover(host)
        note("IDENTITY_DURATION_RECOVERY " + " | ".join(re.findall(r"IMPORT_OUTCOME[^\n]*", text))[:300])
        check("outcome=OperatorApprovalRequired" in text or "outcome=RequiresReview" in text, "recovery stops for the operator (placed file without a row)")
        op = lane.op_root().name
        allowed, token, line = propose(host, op, "register-placed")
        refused_text = line
        if allowed and token:
            result, approve_text = approve(host, op, "register-placed", token)
            refused_text += " " + approve_text
            note(f"IDENTITY_DURATION_APPROVE {result}")
        note("IDENTITY_DURATION_OPERATOR " + " | ".join(re.findall(r"(?:REGISTER_PLACED_REFUSED|PROPOSAL op=)[^\n]{0,300}", refused_text + host.text()))[-700:])
        check("DURATION_MISMATCH" in host.text(), "the operator action is refused for DURATION_MISMATCH (fresh decoded length, no cached parse)")
        check(lane.view("duration-operator")[3]["trackFileId"] == 0, "no row was created for the placed file")
        album_untouched(lane, "duration-operator")
    finally:
        host.stop()


def lane_addonly_identity_boundary(lane: Lane) -> None:
    """Swapped-ID rule at the EXECUTION and RECOVERY boundary: after approval, immediately before the native add, the target
    track's catalog title changes so the staged file no longer corroborates it. The step check must refuse (nothing added),
    and recovery after a restart must refuse as well."""
    host = lane.boot()
    tid = lane.track_id(3)
    try:
        plan = ready_plan(lane, host)
        addonly_settings(host)
        before = files_state(lane.library)
        (lane.faults / "pause-before-native-1").write_text("armed\n")
        start = len(host.text())
        host.push(addonly_body(plan))
        host.wait_log(r"FAULT_PAUSED before-native-1", deadline=240, start=start)
        lane.sql('UPDATE "Tracks" SET "Title" = ? WHERE "Id" = ?', ("A Different Recording", tid))
        (lane.faults / "release-before-native-1").write_text("go\n")
        outcome = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=240).group(0)
        text = host.text()[start:]
        note("IDENTITY_BOUNDARY_EXECUTION " + outcome[:300] + " | " + (re.findall(r"does not corroborate[^\n]{0,160}", text) or ["(no refusal text)"])[0])
        check("does not corroborate" in text and "outcome=Completed" not in outcome and "NATIVE_IMPORT" not in text,
              "execution boundary: the step check refused the add because the file no longer corroborates the track; no native import ran")
        check(lane.view("boundary")[3]["trackFileId"] == 0 and files_state(lane.library) == before, "nothing was added and the library is unchanged")
        host.kill()
    except BaseException:
        host.stop()
        raise
    host = lane.boot()
    try:
        state, text = recover(host)
        note("IDENTITY_BOUNDARY_RECOVERY " + " | ".join(re.findall(r"(?:IMPORT_OUTCOME|RECOVERY_REFUSED)[^\n]*", text))[:400])
        check("NATIVE_IMPORT" not in text and "outcome=Completed" not in text, "recovery boundary: recovery adds nothing for a file that does not corroborate its track")
        check(lane.view("boundary-recovered")[3]["trackFileId"] == 0 and files_state(lane.library) == before, "after recovery nothing was added")
        album_untouched(lane, "boundary")
    finally:
        host.stop()


def lane_addonly_recovery(lane: Lane) -> None:
    host = lane.boot()
    try:
        plan = second_plan(lane, host)
        addonly_settings(host)
        (lane.faults / "pause-after-native-1").write_text("armed\n")
        start = len(host.text())
        host.push(addonly_body(plan))
        host.wait_log(r"FAULT_PAUSED after-native-1", deadline=240, start=start)
        mid = second_tracks(lane)
        note(f"ADDONLY_CRASH_STATE {mid}")
        check(sum(1 for _, f in mid if f > 0) == 1, "crash point: one addition done, one pending")
        host.kill()
    except BaseException:
        host.stop()
        raise
    host = lane.boot()
    try:
        op = json.loads((lane.op_root() / "operation.json").read_text())
        check(op.get("mode") == "add-only", "the Add-only restriction is persisted with the operation")
        state, text = recover(host)
        note("ADDONLY_RECOVERY " + " | ".join(re.findall(r"(?:ADD_ONLY_RESULT|IMPORT_OUTCOME)[^\n]*", text))[:600])
        check("outcome=Completed" in text and "state=Completed" in text, "recovery after a restart completed the remaining addition under Add-only")
        check(all(f > 0 for _, f in second_tracks(lane)), "both additions now have files")
        album_untouched(lane, "recovered")
    finally:
        host.stop()


def lane_addonly_never_upgrade(lane: Lane) -> None:
    host = lane.boot()
    try:
        plan = ready_plan(lane, host)          # the plan holds an UPGRADE (track 1) and an ADD (track 3)
        addonly_settings(host)
        (lane.faults / "pause-after-native-1").write_text("armed\n")
        start = len(host.text())
        host.push(addonly_body(plan))
        host.wait_log(r"FAULT_PAUSED after-native-1", deadline=240, start=start)
        host.kill()
    except BaseException:
        host.stop()
        raise
    host = lane.boot()
    try:
        state, text = recover(host)
        note("ADDONLY_NEVER_UPGRADE " + " | ".join(re.findall(r"(?:ADD_ONLY_RESULT|IMPORT_OUTCOME|NATIVE_IMPORT)[^\n]*", text))[:600])
        check("kind=upgrade" not in host.text(), "no native UPGRADE ever ran, before or after the restart")
        album_untouched(lane, "never-upgrade")
        check(lane.view("never-upgrade")[3]["trackFileId"] > 0, "the missing track was added")
    finally:
        host.stop()


def writer_connect(host: Host, mode: int, approve: str = "", extra: dict | None = None) -> dict:
    existing = [n for n in host.api("GET", "notification") if n.get("implementation") == "CrescendarrConnect"]
    resource = existing[0] if existing else [s for s in host.api("GET", "notification/schema") if s.get("implementation") == "CrescendarrConnect"][0]
    for f in resource["fields"]:
        if f["name"] == "mode":
            f["value"] = mode
        if f["name"] == "approveCode":
            f["value"] = approve
        if extra and f["name"] in extra:
            f["value"] = extra[f["name"]]
    resource.update({"name": "Crescendarr", "onHealthIssue": False, "tags": resource.get("tags") or []})
    if existing:
        return host.api("PUT", f"notification/{resource['id']}", resource)
    return host.api("POST", "notification", resource)


def lane_addonly_approval(lane: Lane) -> None:
    """The guarded manual Add-only BUILD (CrescendarrAddOnlyBuild) and its operator surface on the real daemon: a read-only
    cycle proposes; the health message shows what would be added, untouched and excluded, with a code; the code typed into
    the Connect settings queues exactly that plan's Add-only import; codes work once; injected commands cannot widen it."""
    host = lane.boot()
    try:
        check("WRITER_BUILD_READY flavor=\"guarded manual Add-only\"" in host.text(), "the daemon runs the Add-only BUILD (not a parameter)")
        plan = ready_plan(lane, host)
        addonly_settings(host)
        library = lane.library
        # Stock validates Connect settings only for providers with notification events enabled, so mode 2 (GuardedAuto,
        # automatic imports) can be STORED. The plugin validates at every use: invalid settings make it inert.
        writer_connect(host, 2)
        mark = len(host.text())
        host.command({"name": "CrescendarrCycle", "reason": "guardedauto-injected"})
        injected = host.text()[mark:]
        check("NATIVE_IMPORT" not in injected and "OPERATION_PUBLISHED" not in injected and "APPROVAL_ACCEPTED" not in injected,
              "a stored GuardedAuto mode runs nothing (invalid settings are inert in the Add-only build)")
        note("ADDONLY_GUARDEDAUTO_INERT stored mode=2 ran nothing")
        writer_connect(host, 1)
        start = len(host.text())
        host.command({"name": "CrescendarrCycle", "reason": "approval-lane"})
        check("NATIVE_IMPORT" not in host.text()[start:] and "OPERATION_PUBLISHED" not in host.text()[start:], "the cycle is read-only: it proposes, it never imports")
        proposals = json.loads((lane.data / "crescendarr-writer" / "proposals.json").read_text())
        note(f"ADDONLY_PROPOSALS {json.dumps(proposals)[:600]}")
        check(len(proposals) == 1 and any(a.startswith("3 ") for a in proposals[0]["Add"]), "one proposal: add missing track 3")
        if "Files" in proposals[0]:   # beta 3 approval report: per source file, its own embedded title, target, identity, outcome
            rows = {f["File"]: f for f in proposals[0]["Files"]}
            three = [f for f in rows.values() if f["Outcome"].startswith("WILL ADD")]
            check(len(three) == 1 and three[0]["Target"].startswith("3 ") and three[0]["EmbeddedTitle"] == "Synthetic Track 3" and three[0]["Tier"].startswith("verified")
                  and any(a.endswith(f'"{three[0]["File"]}"') for a in proposals[0]["Add"]),
                  "the approval report names the source file, its embedded title, the target track and the identity tier")
            check(all(f["Outcome"].startswith("excluded") for f in rows.values() if f is not three[0]), "every other file is listed with its exclusion reason")
            md = (lane.data / "crescendarr-writer" / "proposals.md").read_text()
            check("| Source file | Embedded title | Target track | Identity | Outcome |" in md, "proposals.md carries the per-file table")
        check(any(u.startswith("1 ") for u in proposals[0]["Untouched"]), "track 1 is listed as untouched")
        if proposals[0].get("Files"):   # selective proposals: every other file is listed with its reason
            check(any(f["Outcome"].startswith("excluded") and f["File"].startswith("01") for f in proposals[0]["Files"]), "track 1's file is listed as excluded (Add-only never replaces)")
        else:
            check(any(u.startswith("1 ") for u in proposals[0]["UpgradesExcluded"]), "track 1's upgrade is listed as excluded")
        code = proposals[0]["Code"]
        host.command({"name": "CheckHealth"})
        health = [h.get("message", "") for h in host.api("GET", "health")]
        note(f"ADDONLY_HEALTH {[m[:400] for m in health if 'Add-only' in m]}")
        check(any(code in m and "can ADD" in m and "upgrades excluded" in m for m in health), "the health message shows the code and what would be added, untouched and excluded")
        before = files_state(library)

        writer_connect(host, 1, "ABCDEF" if code != "ABCDEF" else "123456")
        start = len(host.text())
        host.command({"name": "CrescendarrCycle", "reason": "stale-code"})
        check("APPROVAL_CODE_STALE" in host.text()[start:] and files_state(library) == before, "a code that matches no current proposal does nothing")

        writer_connect(host, 1, code)
        start = len(host.text())
        host.command({"name": "CrescendarrCycle", "reason": "approve"})
        check("APPROVAL_ACCEPTED code=" + code in host.text()[start:], "the typed code was accepted and queued the import")
        outcome = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=300).group(0)
        note("ADDONLY_APPROVED " + outcome[:240])
        check("outcome=Completed" in outcome, "the approved Add-only import completed")
        album_untouched(lane, "approved")
        check(lane.view("approved")[3]["trackFileId"] > 0, "track 3 was added")

        start = len(host.text())
        host.command({"name": "CrescendarrCycle", "reason": "replay"})
        text = host.text()[start:]
        check(("APPROVAL_CODE_ALREADY_USED" in text or "APPROVAL_CODE_STALE" in text) and "OPERATION_PUBLISHED" not in text, "a code works once")

        # Injection attempts against the Add-only BUILD.
        op = lane.op_root().name
        allowed, token, line = propose(host, op, "salvage-lyrics")
        check(not allowed, "salvage-lyrics (rewrites existing lyrics) does not exist in the Add-only build")
        fresh = plan_until_completed(host, GOOD)
        start = len(host.text())
        host.command({"name": "CrescendarrImport", "downloadId": field(fresh, "download"), "planId": field(fresh, "planId") or "none", "addOnly": False, "replaceExisting": True})
        text = host.text()[start:]
        note("ADDONLY_INJECTION " + (re.findall(r"IMPORT_REFUSED[^\n]*", text) or ["(none)"])[-1][:300])
        check("NATIVE_IMPORT" not in text and "kind=upgrade" not in host.text(), "an injected full import (addOnly=false, replaceExisting=true) for an upgrade-only plan replaces nothing")
        album_untouched(lane, "after-injection")
        note("ADDONLY_APPROVAL_LANE_COMPLETE")
    finally:
        host.stop()


def swap_plugin(lane: Lane, dll: Path) -> None:
    target = next((lane.data / "plugins").rglob("Lidarr.Plugin.Crescendarr.dll"))
    shutil.copyfile(dll, target)
    note(f"PLUGIN_SWAPPED {dll.name} sha={sha(target)[:12]}")


def lane_addonly_foreign_journal(lane: Lane) -> None:
    """Finding 1: the Add-only build recovers ONLY Add-only operations. An interrupted operation in the release root is
    re-labelled as a FULL-writer operation ("mode": "full", as the full writer stores it); recovery, register-placed and
    link-placed-row must all refuse it with zero change."""
    host = lane.boot()
    try:
        plan = ready_plan(lane, host)
        addonly_settings(host)
        (lane.faults / "pause-after-native-1").write_text("armed\n")
        start = len(host.text())
        host.push(addonly_body(plan))
        host.wait_log(r"FAULT_PAUSED after-native-1", deadline=240, start=start)
        host.kill()
    except BaseException:
        host.stop()
        raise
    operation = lane.op_root() / "operation.json"
    record = json.loads(operation.read_text())
    record["mode"] = "full"
    operation.write_text(json.dumps(record))
    note("FOREIGN_JOURNAL the interrupted operation now carries mode=full (a full-writer operation)")
    host = lane.boot()
    try:
        library = lane.library
        before, frozen = files_state(library), lane.view("foreign-before")
        start = len(host.text())
        recover(host)
        op = lane.op_root().name
        host.command({"name": "CrescendarrApprove", "operationId": op, "action": "register-placed", "token": "0" * 32})
        host.command({"name": "CrescendarrApprove", "operationId": op, "action": "link-placed-row", "token": "0" * 32})
        text = host.text()[start:]
        note("FOREIGN_JOURNAL " + " | ".join(re.findall(r"(?:JOURNAL_REVIEW|RECOVERY_[A-Z]+|REGISTER_PLACED[A-Z_]*|LINK_PLACED[A-Z_]*|APPROVAL_[A-Z]+|IMPORT_OUTCOME)[^\n]*", text))[:900])
        check("only Add-only operations" in text, "the Add-only build refuses to recover a full-writer operation")
        check("NATIVE_IMPORT" not in text and "REGISTER_PLACED op=" not in text and "APPROVAL_APPLIED" not in text, "no native import, registration or link ran")
        check(files_state(library) == before and lane.view("foreign-after") == frozen, "zero library and row change")
    finally:
        host.stop()


def lane_addonly_tamper(lane: Lane) -> None:
    """Finding 3: Completed only after final verification; a linked row alone is not proof. The added file's bytes are
    replaced just before the final verification: the result must not be Completed."""
    host = lane.boot()
    try:
        plan = ready_plan(lane, host)
        addonly_settings(host)
        (lane.faults / "pause-before-finish").write_text("armed\n")
        start = len(host.text())
        host.push(addonly_body(plan))
        host.wait_log(r"FAULT_PAUSED before-finish", deadline=240, start=start)
        added = lane.audio(3)
        check(added.exists(), "track 3 was placed before the final verification")
        added.write_bytes(added.read_bytes()[:-512] + b"\0" * 512)
        note("TAMPER track 3 bytes replaced after its row was linked")
        (lane.faults / "release-before-finish").write_text("go\n")
        host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=240)
        text = host.text()[start:]
        note("TAMPER_RESULT " + " | ".join(re.findall(r"(?:ADD_ONLY_RESULT|IMPORT_OUTCOME)[^\n]*", text))[:500])
        check("outcome=Completed" not in text and "state=Completed" not in text, "a linked row with the wrong bytes is NOT reported Completed")
        # M32: a file WAS added and linked; its integrity is not proven. That is never "nothing added".
        check(f"addedUnverified=[{lane.track_id(3)}]" in text and "state=AddedIntegrityUnproven" in text and "state=NothingAdded" not in text,
              "the placed-but-unproven addition is reported as added with unproven integrity, never as nothing added")
    finally:
        host.stop()


def ui_page():
    from playwright.sync_api import sync_playwright
    play = sync_playwright().start()
    browser = play.chromium.launch()
    return play, browser, browser.new_page()


def ui_goto(page, path: str) -> None:
    """Runs 48186159087 / 48194894211: "networkidle" can fail to settle within 30 s (Lidarr's live-update connection), so load
    the page, then give the network a bounded chance to go idle; the callers' own element waits decide readiness."""
    page.goto(f"http://127.0.0.1:{m17.PORT}{path}", wait_until="load", timeout=90000)
    try:
        page.wait_for_load_state("networkidle", timeout=15000)
    except Exception:
        pass


def ui_health_text(page) -> str:
    ui_goto(page, "/system/status")
    page.wait_for_timeout(1500)
    for _ in range(60):   # the health list renders asynchronously: wait (bounded) until Crescendarr's message is shown
        text = page.inner_text("body")
        if "Crescendarr" in text:
            return text
        page.wait_for_timeout(1000)
    return page.inner_text("body")


def ui_type_code(page, code: str) -> None:
    """Settings > Connect > Crescendarr: type the code into "Approve Add-only (code)" and Save, as an operator does."""
    ui_goto(page, "/settings/connect")
    # Run 47702982640: get_by_text(...).first resolved to a HIDDEN copy of the name; click only the VISIBLE card.
    card = page.locator('[class*="Notification-name"]:visible', has_text="Crescendarr")
    try:
        # Run 47705427160: the one card is visible and uncovered (screenshot), but Playwright's "stable" actionability check
        # never settles on it. force=True skips only that wait (the mouse click still lands on the element); that the
        # click really opened the settings is proven by the code field appearing, and later by APPROVAL_ACCEPTED.
        card.first.click(force=True, timeout=60000)
        page.locator('input[name="approveCode"]').wait_for(state="visible", timeout=30000)
    except Exception:
        page.screenshot(path=str(Path(os.environ.get("RUNNER_TEMP", "/tmp")) / "ui-connect-failure.png"), full_page=True)
        names = page.locator('[class*="Notification-name"]')
        note(f"UI_CONNECT_DIAGNOSTIC cards={names.count()} texts={names.all_inner_texts()} visible={[names.nth(i).is_visible() for i in range(names.count())]}")
        raise
    page.locator('input[name="approveCode"]').fill(code)
    page.get_by_role("button", name="Save").click(force=True)
    page.locator('input[name="approveCode"]').wait_for(state="hidden", timeout=30000)   # the modal closed: saved
    page.wait_for_timeout(1500)


def lane_addonly_ui(lane: Lane) -> None:
    """The approval AND recovery interface through the actual Lidarr web UI (headless Chromium): System > Status shows the
    proposal and its code; the operator types it in Settings > Connect > Crescendarr; after an interrupted add the health
    message shows a recovery code, typed the same way."""
    host = lane.boot()
    play = browser = None
    try:
        plan = ready_plan(lane, host)
        addonly_settings(host)
        writer_connect(host, 1)
        play, browser, page = ui_page()
        host.command({"name": "CrescendarrCycle", "reason": "ui-propose"})
        host.command({"name": "CheckHealth"})
        status_text = ui_health_text(page)
        code = re.search(r"approve with code ([0-9A-F]{6})", status_text)
        note("UI_STATUS " + (re.findall(r"Crescendarr Add-only:[^\n]*", status_text) or ["(none)"])[0][:400])
        check(code is not None and "can ADD" in status_text and "upgrades excluded" in status_text, "System > Status shows what would be added, untouched, excluded, and the code")
        (lane.faults / "pause-after-native-1").write_text("armed\n")
        ui_type_code(page, code.group(1))
        start = len(host.text())
        host.push({"name": "CrescendarrCycle", "reason": "ui-approve"})
        host.wait_log(r"FAULT_PAUSED after-native-1", deadline=300, start=start)
        check("APPROVAL_ACCEPTED code=" + code.group(1) in host.text()[start:], "the code typed in the UI approved exactly that proposal")
        host.kill()
    except BaseException:
        if browser:
            browser.close()
            play.stop()
        host.stop()
        raise
    host = lane.boot()
    try:
        host.command({"name": "CrescendarrCycle", "reason": "ui-recovery-code"})
        host.command({"name": "CheckHealth"})
        status_text = ui_health_text(page)
        recovery = re.search(r"To run recovery, type code ([0-9A-F]{6})", status_text)
        note("UI_RECOVERY_STATUS " + (re.findall(r"Crescendarr: \d+ operation[^\n]*", status_text) or ["(none)"])[0][:400])
        check(recovery is not None, "System > Status shows the interrupted operation and a recovery code")
        ui_type_code(page, recovery.group(1))
        start = len(host.text())
        host.command({"name": "CrescendarrCycle", "reason": "ui-recover"})
        check("RECOVERY_APPROVED code=" + recovery.group(1) in host.text()[start:], "the recovery code typed in the UI queued the recovery")
        host.wait_log(r"IMPORT_OUTCOME[^\n]*outcome=Completed", start=start, deadline=300)
        check("state=Completed" in host.text()[start:], "recovery completed the Add-only operation (verified)")
        album_untouched(lane, "ui-recovered")
        check(lane.view("ui-recovered")[3]["trackFileId"] > 0, "track 3 was added")
        note("UI_LANE_COMPLETE approval and recovery through the Lidarr web UI")
    finally:
        browser.close()
        play.stop()
        host.stop()


def lane_addonly_sibling_root(lane: Lane) -> None:
    """Release boundary: two SIBLING Lidarr root folders inside the data root, only one approved. The album lives in the
    unapproved one: planning-based imports and recovery must refuse it with zero change."""
    host = lane.boot()
    try:
        plan = ready_plan(lane, host)               # approves <base>/library
        addonly_settings(host)
        (lane.faults / "pause-after-native-1").write_text("armed\n")
        start = len(host.text())
        host.push(addonly_body(plan))
        host.wait_log(r"FAULT_PAUSED after-native-1", deadline=240, start=start)
        host.kill()                                  # an interrupted add inside <base>/library
    except BaseException:
        host.stop()
        raise
    host = lane.boot()
    try:
        sibling = lane.base / "library2"
        sibling.mkdir()
        existing = host.api("GET", "rootfolder")[0]
        body = {k: existing[k] for k in ("defaultMetadataProfileId", "defaultQualityProfileId", "defaultMonitorOption", "defaultNewItemMonitorOption", "defaultTags") if k in existing}
        body.update({"name": "Sibling library", "path": str(sibling)})
        host.api("POST", "rootfolder", body)
        writer_connect(host, 1, extra={"libraryRoot": str(sibling)})   # only the SIBLING is approved now
        note(f"SIBLING_ROOTS approved={sibling} album lives in {lane.base / 'library'} (not approved)")
        library = lane.library
        before, frozen = files_state(library), lane.view("sibling-before")
        start = len(host.text())
        recover(host)
        fresh = plan_until_completed(host, GOOD)
        host.command({"name": "CrescendarrImport", "downloadId": field(fresh, "download"), "planId": field(fresh, "planId") or "none"})
        text = host.text()[start:]
        note("SIBLING_REFUSALS " + " | ".join(re.findall(r"(?:JOURNAL_REVIEW|IMPORT_REFUSED|IMPORT_OUTCOME)[^\n]*", text))[:700])
        check("outside the approved library root" in text, "the unapproved sibling library is refused (recovery and import)")
        check("NATIVE_IMPORT" not in text and "OPERATION_PUBLISHED" not in text, "no native import, no new operation")
        check(files_state(library) == before and lane.view("sibling-after") == frozen, "zero change in the unapproved library")
    finally:
        host.stop()


AUDIO = {".mp2", ".mp3", ".m4a", ".m4b", ".m4p", ".ogg", ".oga", ".opus", ".wma", ".wav", ".wv", ".flac", ".ape", ".aif", ".aiff", ".aifc"}


def source_digest(folder: Path) -> str:
    """The registry's source identity, recomputed independently: EVERY audio file in the download (stock's audio
    extensions, all subfolders) by relative path and SHA-256, whether or not stock can parse, match or import it."""
    import hashlib
    rows = sorted((p.relative_to(folder).as_posix(), sha(p)) for p in folder.rglob("*") if p.is_file() and p.suffix.lower() in AUDIO)
    return hashlib.sha256(chr(10).join(f"{k}:{v}" for k, v in rows).encode("utf-8")).hexdigest()


def registry_record(lane: Lane) -> dict:
    records = sorted((lane.root / "crescendarr" / "downloads").glob("*.json"))
    check(len(records) == 1, f"exactly one download registry record ({len(records)})")
    return json.loads(records[0].read_text())


def lane_addonly_stale_approval(lane: Lane) -> None:
    """A selective Ready proposal that turns Blocked and back with UNCHANGED download bytes (the reported production shape;
    here the Blocked cycle is induced by moving one owned library file aside for exactly one cycle). (1) The registry's
    source identity is the download's complete inventory, independent of the planner's selection: a changed verdict is a
    re-evaluation, never "the download source changed". (2) A code typed for the shown proposal, refused because the
    proposal is gone at the next cycle, is refused explicitly (log and System > Status) and is NOT accepted later on its
    own when the same proposal returns. (3) After clearing the field, the shown code approves exactly that plan, and the
    next cycle records the completed import for the same source (Imported, not an identity conflict)."""
    host = lane.boot()
    try:
        check("WRITER_BUILD_READY flavor=\"guarded manual Add-only\"" in host.text(), "the daemon runs the Add-only BUILD")
        writer_state = lane.data / "crescendarr-writer"

        def cycle(reason: str) -> str:
            start = len(host.text())
            host.command({"name": "CrescendarrCycle", "reason": reason})
            return host.text()[start:]

        def health() -> list[str]:
            host.command({"name": "CheckHealth"})
            return [h.get("message", "") for h in host.api("GET", "health")]

        # A code already in the field when Add-only is first enabled (as left over from beta 1, which kept no approval
        # state) is refused. The mode and the code are saved in ONE settings update, so no cycle can see the field empty first.
        addonly_settings(host)
        clients = [c["id"] for c in host.api("GET", "downloadclient") if c.get("name", "").startswith("Crescendarr Synthetic")]
        writer_connect(host, 1, "ABC123", extra={"enableAddOnly": True, "libraryRoot": str(lane.library), "dataRoot": str(lane.root),
                                                  "observedClients": clients, "allowedDownloadFolders": str(m17.downloads_dir(lane.base))})
        check(not (writer_state / "approval-ledger.json").exists(), "no approval state exists before the first cycle")
        text = cycle("stale-0-leftover-code")
        note("STALE_LEFTOVER " + " | ".join(re.findall(r"APPROVAL_[A-Z_]+[^\n]*", text))[:300])
        check("APPROVAL_CODE_STALE code=ABC123" in text and "before Crescendarr first saw the approval field empty" in text, "a code present before the field was ever seen empty is refused")
        check(json.loads((writer_state / "approval-status.json").read_text())["Verdict"] == "Refused", "the leftover refusal is recorded")

        ready_plan(lane, host)
        addonly_settings(host)
        writer_connect(host, 1)
        library = lane.library
        before = files_state(library)

        cycle("stale-1-ready")
        proposals = json.loads((writer_state / "proposals.json").read_text())
        check(len(proposals) == 1, "cycle 1: one Ready proposal is shown")
        code = proposals[0]["Code"]
        first = registry_record(lane)
        check(first["state"] == "AwaitingApproval" and first["inventoryDigest"], "cycle 1: AwaitingApproval, with a source digest")
        download = lane.watch / GOOD
        check(first["inventoryDigest"] == source_digest(download), "the source digest covers every audio file of the download (recomputed independently)")
        incoming = sorted(lane.incoming)
        note(f"STALE_CYCLE1 state={first['state']} digest={first['inventoryDigest'][:12]} files={len(incoming)} code={code}")

        # The operator types the shown code; before the next cycle the proposal stops being executable.
        writer_connect(host, 1, code)
        track2 = Path(lane.track(2)["path"])
        aside = lane.base / "aside-owned-track"
        os.replace(track2, aside)
        try:
            text = cycle("stale-2-blocked")
        finally:
            os.replace(aside, track2)
        blocked = registry_record(lane)
        note(f"STALE_CYCLE2 state={blocked['state']} reason={blocked['reason']!r} blocked={str(blocked['blocked'])[:160]!r}")
        check(blocked["state"] == "Blocked", "cycle 2: Blocked")
        check(blocked["inventoryDigest"] == first["inventoryDigest"], "cycle 2: the source digest is unchanged (complete inventory, not the selection)")
        check("source changed" not in blocked["reason"], "cycle 2: not reported as a changed download source")
        check(f"APPROVAL_CODE_STALE code={code}" in text and "APPROVAL_ACCEPTED" not in text, "cycle 2: the typed code is refused explicitly")
        verdict = json.loads((writer_state / "approval-status.json").read_text())
        check(verdict["Verdict"] == "Refused" and verdict["Code"] == code, "cycle 2: the refusal is recorded durably")
        messages = health()
        note(f"STALE_HEALTH {[m[:300] for m in messages if 'Crescendarr' in m]}")
        check(any(f"approval code {code} was NOT accepted" in m for m in messages), "System > Status shows the refusal, not only the log")

        # The same proposal returns for two cycles. Before this fix, cycle 4 (shown in 3, current in 4) ACCEPTED the code.
        for n in (3, 4):
            text = cycle(f"stale-{n}-ready-again")
            record = registry_record(lane)
            again = json.loads((writer_state / "proposals.json").read_text())
            check(record["state"] == "AwaitingApproval" and len(again) == 1 and again[0]["Code"] == code, f"cycle {n}: the same proposal (same code) is Ready again")
            check(record["inventoryDigest"] == first["inventoryDigest"] and "source changed" not in record["reason"], f"cycle {n}: same source; a re-evaluation, not a source change")
            check("APPROVAL_ACCEPTED" not in text and f"APPROVAL_CODE_STALE code={code}" in text and "refused in an earlier cycle" in text,
                  f"cycle {n}: the refused code stays refused (never accepted later on its own)")
            check("NATIVE_IMPORT" not in text and "OPERATION_PUBLISHED" not in text, f"cycle {n}: nothing imported")
        check(files_state(library) == before, "the library is byte-identical after the refused approval")
        check(not (lane.root / "crescendarr" / "ops").exists() or not any((lane.root / "crescendarr" / "ops").iterdir()), "no writer operation was created")

        # Clear, one cycle, type the current code: exactly that plan is approved and imported.
        writer_connect(host, 1, "")
        cycle("stale-5-cleared")
        check(json.loads((writer_state / "approval-status.json").read_text())["Verdict"] == "None", "clearing the field ends the refusal")
        check(not any("was NOT accepted" in m for m in health()), "System > Status no longer shows the refusal")
        writer_connect(host, 1, code)
        start = len(host.text())
        text = cycle("stale-6-approve")
        check(f"APPROVAL_ACCEPTED code={code}" in text, "after clearing, the shown code is accepted")
        outcome = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=300).group(0)
        note("STALE_APPROVED " + outcome[:240])
        check("outcome=Completed" in outcome, "the approved Add-only import completed")
        album_untouched(lane, "stale-approved")
        check(lane.view("stale-approved")[3]["trackFileId"] > 0, "track 3 was added")
        op = json.loads((lane.op_root() / "operation.json").read_text())
        check(len(op["candidates"]) < len(incoming) and op["sourceDigest"] == first["inventoryDigest"],
              "the operation binds the staged subset AND the download's complete-inventory source digest")

        text = cycle("stale-7-after-import")
        done = registry_record(lane)
        note(f"STALE_AFTER_IMPORT state={done['state']} reason={done['reason']!r}")
        check(done["state"] == "Imported" and done["inventoryDigest"] == first["inventoryDigest"], "the completed import is recorded for the same source (Imported)")
        check(not any("need review in the download registry" in m for m in health()), "no identity-conflict review after a selective import")

        # Source completeness: an audio file stock cannot parse or match still changes the source identity.
        (download / "99 - unparsable.flac").write_bytes(b"not audio " * 4096)
        # Stock blackhole reports a changed folder as still downloading for its grace period: cycle until it is completed again.
        limit = time.monotonic() + 180
        while True:
            cycle("stale-8-unparsable-added")
            changed = registry_record(lane)
            if changed["inventoryDigest"] != first["inventoryDigest"] or time.monotonic() > limit:
                break
            time.sleep(10)
        note(f"STALE_UNPARSABLE state={changed['state']} reason={changed['reason']!r} digest={changed['inventoryDigest'][:12]}")
        check(changed["inventoryDigest"] == source_digest(download) and changed["inventoryDigest"] != first["inventoryDigest"],
              "an unparsable, unmatched audio file is part of the source digest")
        check(changed["state"] == "IdentityConflict", "an imported download whose audio changed goes to review (never re-planned silently)")

        # A refusal stays visible when another warning (the registry review) takes priority.
        writer_connect(host, 1, "ABCDEF" if code != "ABCDEF" else "123456")
        text = cycle("stale-9-refused-under-review")
        check("APPROVAL_CODE_STALE" in text, "the stale code is refused explicitly")
        messages = [m for m in health() if "Crescendarr" in m]
        note(f"STALE_PRIORITY {[m[:400] for m in messages]}")
        check(any("was NOT accepted" in m and "need review in the download registry" in m for m in messages),
              "the refusal is shown together with the higher-priority registry review warning")
    finally:
        host.stop()

    # Established approval state lost: the used-code list disappears after a successful approval; after a RESTART the
    # consumed code must not become usable again, and System > Status says why (both ledger copies exist).
    check((writer_state / "approval-ledger.json").exists() and (lane.root / "crescendarr" / "approval-ledger.json").exists(), "the approval ledger exists in AppData and the data root")
    (writer_state / "approvals.json").unlink()
    host = lane.boot()
    try:
        writer_connect(host, 1, code)
        text = cycle("stale-10-used-list-lost")
        note("STALE_LIST_LOST " + " | ".join(re.findall(r"APPROVAL_[A-Z_]+[^\n]*", text))[:400])
        check(f"APPROVAL_CODE_STALE code={code}" in text and "missing although approval history exists" in text and "APPROVAL_ACCEPTED" not in text,
              "after a restart with the used-code list lost, the consumed code is refused")
        check(any("no approval code is accepted" in m and "RESET-USED-CODES" in m for m in health()), "System > Status explains the lost list and the explicit reset")
        note("ADDONLY_STALE_APPROVAL_LANE_COMPLETE")
    finally:
        host.stop()


def staging_state(lane: Lane) -> dict[str, str]:
    """Every staging folder and claim under the data root: path -> SHA-256 (files) or "dir"."""
    staging = lane.root / "crescendarr" / "staging"
    if not staging.exists():
        return {}
    return {str(p.relative_to(staging)): ("dir" if p.is_dir() else sha(p)) for p in sorted(staging.rglob("*"))}


def ops_present(lane: Lane) -> bool:
    # Operation DIRECTORIES only: the journal identity file lives in the ops folder from the first MarkInUse on.
    ops = lane.root / "crescendarr" / "ops"
    return ops.exists() and any(p.is_dir() for p in ops.iterdir())


def lane_addonly_stranded_staging(lane: Lane) -> None:
    """Staging copies stranded BEFORE any operation exists (follow-up to #115). (1) A failure after the copies (the staged
    re-observation no longer reproduces the plan) releases exactly the claimed, verified copies; the retry is possible.
    (2) A crash at the same point leaves copies and their claim; a tampered staging folder (an unclaimed file) is refused and
    left untouched; once it holds only the claimed copies, the retry releases them and the import completes."""
    host = lane.boot()
    try:
        plan = ready_plan(lane, host)
        addonly_settings(host)
        library = lane.library
        before = files_state(library)

        # (1) In-process failure before the operation exists.
        (lane.faults / "pause-after-staging-copies").write_text("armed\n")
        start = len(host.text())
        host.push(addonly_body(plan))
        host.wait_log(r"FAULT_PAUSED after-staging-copies", deadline=240, start=start)
        claimed = staging_state(lane)
        check(any(k.endswith(".staging.json") for k in claimed) and not ops_present(lane), "copies and their claim exist; no operation yet")
        track2 = Path(lane.track(2)["path"])
        aside = lane.base / "aside-owned-track"
        os.replace(track2, aside)   # the staged re-observation will no longer reproduce the approved plan
        (lane.faults / "release-after-staging-copies").write_text("go\n")
        line = host.wait_log(r"STAGING_(?:RELEASED|KEPT)[^\n]*", deadline=240, start=start).group(0)
        os.replace(aside, track2)
        note("STRANDED_FAILURE " + line[:300])
        check("STAGING_RELEASED" in line and "when=failed-before-operation" in line and "outcome=Released" in line, "the failed attempt released its own verified copies")
        check(staging_state(lane) == {} and not ops_present(lane), "no staging copies, no claim, no operation remain")
        check(files_state(library) == before, "the library is byte-identical")

        # (2) Crash at the same point. The fault hook consumes its arm file but not the release file: remove it, or the
        # second pause would end immediately.
        (lane.faults / "release-after-staging-copies").unlink()
        (lane.faults / "pause-after-staging-copies").write_text("armed\n")
        start = len(host.text())
        host.push(addonly_body(plan))
        host.wait_log(r"FAULT_PAUSED after-staging-copies", deadline=240, start=start)
        host.kill()
    except BaseException:
        host.stop()
        raise
    stranded = staging_state(lane)
    check(any(k.endswith(".staging.json") for k in stranded) and len(stranded) >= 3 and not ops_present(lane), "after the crash: copies and claim, no operation")
    folder = next(lane.root / "crescendarr" / "staging" / k for k, v in stranded.items() if v == "dir")
    (folder / "operator-note.txt").write_text("not a claimed copy\n")
    tampered = staging_state(lane)
    host = lane.boot()
    try:
        plan = plan_until_completed(host, GOOD)
        start = len(host.text())
        host.command(addonly_body(plan))
        text = host.text()[start:]
        note("STRANDED_TAMPERED " + " | ".join(re.findall(r"(?:STAGING_[A-Z]+|IMPORT_REFUSED)[^\n]*", text))[:500])
        check("STAGING_KEPT" in text and "not one of the claimed copies" in text and "IMPORT_REFUSED" in text, "an unclaimed file: nothing released, the import is refused")
        check(staging_state(lane) == tampered and not ops_present(lane) and files_state(library) == before, "everything left exactly in place")

        (folder / "operator-note.txt").unlink()   # the operator removed what they added
        start = len(host.text())
        host.push(addonly_body(plan))
        outcome = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=300).group(0)
        text = host.text()[start:]
        note("STRANDED_RETRY " + " | ".join(re.findall(r"STAGING_[A-Z]+[^\n]*", text))[:300] + " | " + outcome[:200])
        check("STAGING_RELEASED" in text and "when=earlier-attempt" in text, "the stranded, proven copies were released")
        check("outcome=Completed" in outcome, "the retried import completed")
        album_untouched(lane, "stranded-retry")
        check(lane.view("stranded-retry")[3]["trackFileId"] > 0, "track 3 was added")
        check(not any(k.endswith(".staging.json") for k in staging_state(lane)), "no claim remains once the operation was published")
        note("ADDONLY_STRANDED_STAGING_LANE_COMPLETE")
    finally:
        host.stop()


def edition_rows(lane: Lane) -> dict:
    """The album's edition state as stored: every release row (id, MBID, monitored) and the album's Monitored/AnyReleaseOk."""
    connection = sqlite3.connect(f"file:{lane.data / 'lidarr.db'}?mode=ro", uri=True, timeout=30)
    try:
        album = lane.seed["albumId"]   # the fixture database holds other albums too; only the seeded album is the subject
        return {"releases": connection.execute('SELECT "Id","ForeignReleaseId","Monitored" FROM "AlbumReleases" WHERE "AlbumId" = ? ORDER BY "Id"', (album,)).fetchall(),
                "albums": connection.execute('SELECT "Id","Monitored","AnyReleaseOk" FROM "Albums" WHERE "Id" = ?', (album,)).fetchall()}
    finally:
        connection.close()


def addonly_cycle_tools(lane: Lane, host: Host):
    def cycle(reason: str) -> str:
        start = len(host.text())
        host.command({"name": "CrescendarrCycle", "reason": reason})
        return host.text()[start:]

    def health() -> list[str]:
        host.command({"name": "CheckHealth"})
        return [h.get("message", "") for h in host.api("GET", "health")]

    def proposals() -> list[dict]:
        return json.loads((lane.data / "crescendarr-writer" / "proposals.json").read_text())

    return cycle, health, proposals


def lane_addonly_any_edition(lane: Lane) -> None:
    """The production shape on the real daemon: the album allows ANY edition (AnyReleaseOk on, stock's default for added
    albums) and has two editions, one monitored. (1) Eligibility is decided at proposal time by the same edition gate the
    executor runs: an ineligible proposal (here: the album unmonitored) is Blocked with EDITION_BLOCKED and listed under "Not
    importable now" WITHOUT a code; it is re-evaluated when the album changes. (2) An accepted code whose import is then refused
    before any change is used up, reported in System > Status, never acts again, and the plan is offered a NEW code.
    (3) The new code adds exactly the missing track: the monitored edition and AnyReleaseOk are unchanged, every original file,
    row, link and lyric is unchanged, nothing is recycled, the download is intact, and the operation records the preference."""
    lane.sql('UPDATE "Albums" SET "AnyReleaseOk" = 1 WHERE "Id" = ?', (lane.seed["albumId"],))
    host = lane.boot()
    try:
        cycle, health, proposals = addonly_cycle_tools(lane, host)
        writer_state = lane.data / "crescendarr-writer"
        ready_plan(lane, host)
        addonly_settings(host)
        writer_connect(host, 1)
        library = lane.library
        before = files_state(library)
        editions = edition_rows(lane)
        note(f"ANY_EDITION_START editions={editions}")
        check(len(editions["releases"]) == 2 and sum(r[2] for r in editions["releases"]) == 1 and all(a[2] == 1 for a in editions["albums"]),
              "two editions of the album, exactly one monitored, AnyReleaseOk on")

        # (1) Not eligible: no code, the edition blocker named, re-evaluated when the album changes.
        lane.sql('UPDATE "Albums" SET "Monitored" = 0 WHERE "Id" = ?', (lane.seed["albumId"],))
        cycle("any-edition-1-unmonitored")
        record = registry_record(lane)
        md = (writer_state / "proposals.md").read_text()
        note(f"ANY_EDITION_INELIGIBLE state={record['state']} blocked={str(record.get('blocked'))[:240]!r}")
        check(record["state"] == "Blocked" and "EDITION_BLOCKED:AlbumUnmonitored" in json.dumps(record), "an ineligible proposal is Blocked with the edition blocker")
        check(proposals() == [], "no approval code is offered for an import already known to be refused")
        check("Not importable now" in md and "EDITION_BLOCKED:AlbumUnmonitored" in md and "(code " not in md, "proposals.md lists it with the blocker and no code")
        lane.sql('UPDATE "Albums" SET "Monitored" = 1 WHERE "Id" = ?', (lane.seed["albumId"],))
        text = cycle("any-edition-2-eligible")
        record = registry_record(lane)
        shown = proposals()
        check(record["state"] == "AwaitingApproval" and len(shown) == 1, "re-evaluated when the album changed: now a proposal with a code")
        check("edition=\"ExactEditionConfirmed policy=PreserveMonitoredEdition anyReleaseOk=True" in text, "the cycle log records the edition verdict and the preference")
        code, plan_id = shown[0]["Code"], shown[0]["PlanId"]
        note(f"ANY_EDITION_PROPOSAL code={code}")

        # (2) Accepted, then refused before any change (the staged copies no longer reproduce the plan, as in the stranded lane).
        (lane.faults / "pause-after-staging-copies").write_text("armed\n")
        writer_connect(host, 1, code)
        start = len(host.text())
        text = cycle("any-edition-3-approve")
        check(f"APPROVAL_ACCEPTED code={code}" in text, "the shown code is accepted")
        host.wait_log(r"FAULT_PAUSED after-staging-copies", deadline=240, start=start)
        track2 = Path(lane.track(2)["path"])
        aside = lane.base / "aside-owned-track"
        os.replace(track2, aside)
        try:
            (lane.faults / "release-after-staging-copies").write_text("go\n")
            line = host.wait_log(r"APPROVAL_OUTCOME[^\n]*", deadline=240, start=start).group(0)
        finally:
            os.replace(aside, track2)
        note("ANY_EDITION_REFUSED " + line[:300])
        check(f"APPROVAL_OUTCOME code={code}" in line and "outcome=RefusedBeforeChange" in line, "the approval's end is recorded: refused before any change")
        recorded = json.loads((writer_state / "approval-outcomes.json").read_text())
        check(recorded[-1]["Code"] == code and recorded[-1]["Outcome"] == "RefusedBeforeChange", "durably, in approval-outcomes.json")
        check(files_state(library) == before and not ops_present(lane) and edition_rows(lane) == editions, "nothing changed: library, operations, editions")
        messages = health()
        note(f"ANY_EDITION_HEALTH {[m[:300] for m in messages if 'Crescendarr' in m]}")
        check(any(f"approval code {code} was accepted, but its import was refused before it changed anything" in m for m in messages),
              "System > Status says the accepted code's import was refused (not a silent 'Accepted')")

        text = cycle("any-edition-4-code-left-in-field")
        shown = proposals()
        check(f"APPROVAL_CODE_ALREADY_USED code={code}" in text and "APPROVAL_ACCEPTED" not in text and "NATIVE_IMPORT" not in text,
              "the used code left in the field never acts again")
        check(len(shown) == 1 and shown[0]["Code"] != code and shown[0]["PlanId"] == plan_id, "the same plan is offered a NEW code")
        new_code = shown[0]["Code"]
        note(f"ANY_EDITION_NEW_CODE old={code} new={new_code}")

        # (3) Explicit re-approval: clear, one cycle, type the NEW code.
        writer_connect(host, 1, "")
        cycle("any-edition-5-cleared")
        writer_connect(host, 1, new_code)
        start = len(host.text())
        text = cycle("any-edition-6-approve-new-code")
        check(f"APPROVAL_ACCEPTED code={new_code}" in text, "the new code is accepted")
        outcome = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=300).group(0)
        host.wait_log(r"APPROVAL_OUTCOME code=" + new_code + r"[^\n]*", start=start, deadline=120)
        text = host.text()[start:]
        note("ANY_EDITION_IMPORTED " + outcome[:240])
        check("outcome=Completed" in outcome and "replaced=0 recycled=0" in text, "the Add-only import completed without replacing or recycling")
        album_untouched(lane, "any-edition-imported")
        view = lane.view("any-edition-imported")
        check(view[3]["trackFileId"] > 0 and view[3]["sha"] == lane.incoming[lane.audio(3).name], "exactly the missing track was added, from the incoming bytes")
        check(edition_rows(lane) == editions, "the monitored edition, every release row and AnyReleaseOk are unchanged")
        check({p.name: sha(p) for p in (lane.watch / GOOD).iterdir()} == lane.incoming, "the completed download is left intact")
        op = json.loads((lane.op_root() / "operation.json").read_text())
        check(op["albumPreferences"]["anyReleaseOk"] is True and op["albumPreferences"]["editionPolicy"] == "PreserveMonitoredEdition",
              "the operation records the owner's preference and the edition policy")
        recorded = json.loads((writer_state / "approval-outcomes.json").read_text())
        check(recorded[-1]["Code"] == new_code and recorded[-1]["Outcome"] == "Completed", "the approval's end is recorded: Completed")
        check(not any("was accepted, but its import" in m for m in health()), "System > Status no longer reports a refused import")
        note("ADDONLY_ANY_EDITION_LANE_COMPLETE")
    finally:
        host.stop()


def lane_addonly_edition_change(lane: Lane) -> None:
    """AnyReleaseOk on. (1) The monitored edition changes after the proposal was shown: the shown code approves nothing.
    (2) The owner changes the album's edition preference AFTER approval, while the operation is paused immediately before its
    native add: the operation stops for review before adding anything; Crescendarr does not revert the owner's change."""
    lane.sql('UPDATE "Albums" SET "AnyReleaseOk" = 1 WHERE "Id" = ?', (lane.seed["albumId"],))
    host = lane.boot()
    try:
        cycle, health, proposals = addonly_cycle_tools(lane, host)
        ready_plan(lane, host)
        addonly_settings(host)
        writer_connect(host, 1)
        library = lane.library
        before = files_state(library)
        editions = edition_rows(lane)
        (monitored,) = [r[0] for r in editions["releases"] if r[2] == 1]
        (alternate,) = [r[0] for r in editions["releases"] if r[2] == 0]
        cycle("change-1-proposal")
        code = proposals()[0]["Code"]

        # (1) Edition switched after the proposal (as a metadata refresh or an owner edit would).
        lane.sql('UPDATE "AlbumReleases" SET "Monitored" = CASE WHEN "Id" = ? THEN 1 ELSE 0 END WHERE "AlbumId" = ?', (alternate, lane.seed["albumId"]))
        writer_connect(host, 1, code)
        text = cycle("change-2-edition-switched")
        note("CHANGE_SWITCHED " + " | ".join(re.findall(r"APPROVAL_[A-Z_]+[^\n]*", text))[:300])
        check(f"APPROVAL_ACCEPTED code={code}" not in text and "NATIVE_IMPORT" not in text and "OPERATION_PUBLISHED" not in text,
              "a code shown for the previous edition approves nothing")
        check(files_state(library) == before and not ops_present(lane), "nothing changed")
        lane.sql('UPDATE "AlbumReleases" SET "Monitored" = CASE WHEN "Id" = ? THEN 1 ELSE 0 END WHERE "AlbumId" = ?', (monitored, lane.seed["albumId"]))
        check(edition_rows(lane) == editions, "edition restored by the test")
        writer_connect(host, 1, "")
        cycle("change-3-cleared")
        cycle("change-3b-shown")
        code = proposals()[0]["Code"]

        # (2) Preference changed after approval, during execution.
        (lane.faults / "pause-before-native-1").write_text("armed\n")
        writer_connect(host, 1, code)
        start = len(host.text())
        text = cycle("change-4-approve")
        check(f"APPROVAL_ACCEPTED code={code}" in text, "the current code is accepted")
        host.wait_log(r"FAULT_PAUSED before-native-1", deadline=240, start=start)
        lane.sql('UPDATE "Albums" SET "AnyReleaseOk" = 0 WHERE "Id" = ?', (lane.seed["albumId"],))
        (lane.faults / "release-before-native-1").write_text("go\n")
        outcome = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=240).group(0)
        host.wait_log(r"APPROVAL_OUTCOME code=" + code + r"[^\n]*", start=start, deadline=120)
        text = host.text()[start:]
        note("CHANGE_DURING " + " | ".join(re.findall(r"(?:IMPORT_OUTCOME|APPROVAL_OUTCOME|JOURNAL_REVIEW)[^\n]*", text))[:600])
        check("outcome=RequiresReview" in outcome and "edition preference changed after approval" in text and "NATIVE_IMPORT" not in text,
              "a preference change after approval stops the operation BEFORE the native add")
        check(lane.view("edition-change")[3]["trackFileId"] == 0, "nothing was added")
        album_untouched(lane, "edition-change")
        rows = edition_rows(lane)
        check(rows["releases"] == editions["releases"] and all(a[2] == 0 for a in rows["albums"]), "the edition is unchanged and the owner's new preference is kept (never reverted)")
        check("outcome=OperationCreated" in text, "the approval's end is recorded: an operation exists and the journal owns it (no new code)")
        check({p.name: sha(p) for p in (lane.watch / GOOD).iterdir()} == lane.incoming, "the download is left intact")
        note("ADDONLY_EDITION_CHANGE_LANE_COMPLETE")
    finally:
        host.stop()


def rearm(lane: Lane, point: str) -> None:
    """Arm a fault pause; the hook consumes its arm file but not the release file, so a stale release is removed first."""
    release = lane.faults / f"release-{point}"
    if release.exists():
        release.unlink()
    (lane.faults / f"pause-{point}").write_text("armed\n")


def lane_addonly_revocation(lane: Lane) -> None:
    """Review item 1: stale settings never authorize a mutation. The cycle captures its settings when it starts; the approval
    step re-reads them immediately before acting (fault point before-approval). An accepted, queued import re-reads them at
    command admission (fault point before-import-admission). Cases: (a) field cleared during the cycle; (b) Add-only disabled
    during the cycle; (c) Crescendarr disabled during the cycle; (d) field cleared after acceptance, before execution; (e) Add-only
    disabled after acceptance, before execution; (f) Crescendarr disabled after acceptance, before execution. Nothing changes in
    any case; a code typed before a disable stays inert after re-enabling until the field is cleared; a revoked import is recorded
    (RefusedBeforeChange) and the plan is offered a new code; finally the current code still imports normally."""
    host = lane.boot()
    try:
        cycle, health, proposals = addonly_cycle_tools(lane, host)
        writer_state = lane.data / "crescendarr-writer"
        ready_plan(lane, host)
        addonly_settings(host)
        writer_connect(host, 1)
        library = lane.library
        before = files_state(library)

        def unchanged(label: str) -> None:
            check(files_state(library) == before and not ops_present(lane), f"{label}: nothing changed, no operation")

        def current_code(reason: str) -> str:
            writer_connect(host, 1, "", extra={"enableAddOnly": True})
            cycle(reason + "-cleared")
            cycle(reason + "-shown")
            return proposals()[0]["Code"]

        def paused_cycle(point: str, code: str, reason: str):
            rearm(lane, point)
            writer_connect(host, 1, code)
            start = len(host.text())
            host.push({"name": "CrescendarrCycle", "reason": reason})
            host.wait_log(r"FAULT_PAUSED " + point, deadline=240, start=start)
            return start

        # (a)-(c): settings change while the cycle is paused before its approval step.
        for label, change in (("a-cleared", lambda c: writer_connect(host, 1, "")),
                              ("b-addonly-off", lambda c: writer_connect(host, 1, c, extra={"enableAddOnly": False})),
                              ("c-crescendarr-off", lambda c: writer_connect(host, 0, c))):
            code = current_code("revoke-" + label)
            start = paused_cycle("before-approval", code, "revoke-" + label)
            change(code)
            (lane.faults / "release-before-approval").write_text("go\n")
            line = host.wait_log(r"APPROVAL_DEFERRED[^\n]*", deadline=240, start=start).group(0)
            host.wait_log(r"CYCLE_SUMMARY", deadline=240, start=start)
            text = host.text()[start:]
            note(f"REVOKE_{label} " + line[:300])
            check("APPROVAL_ACCEPTED" not in text and "OPERATION_PUBLISHED" not in text, f"({label}) a code captured before the change authorizes nothing")
            if label != "a-cleared":
                verdict = json.loads((writer_state / "approval-status.json").read_text())
                check(verdict["Verdict"] == "Refused" and verdict["Code"] == code, f"({label}) the captured code is refused durably")
                # Re-enabled with the code still in the field: still never acted on.
                writer_connect(host, 1, code, extra={"enableAddOnly": True})
                text = cycle(f"revoke-{label}-reenabled")
                check("APPROVAL_ACCEPTED" not in text and f"APPROVAL_CODE_STALE code={code}" in text, f"({label}) after re-enabling, the code left in the field stays inert")
            unchanged(label)

        # (d)-(f): accepted and queued; the approval is withdrawn before the import starts.
        used = set()
        for label, change in (("d-cleared", lambda c: writer_connect(host, 1, "")),
                              ("e-addonly-off", lambda c: writer_connect(host, 1, c, extra={"enableAddOnly": False})),
                              ("f-crescendarr-off", lambda c: writer_connect(host, 0, c))):
            code = current_code("revoke-" + label)
            check(code not in used, f"({label}) a fresh code is shown ({code})")
            rearm(lane, "before-import-admission")
            writer_connect(host, 1, code)
            start = len(host.text())
            text = cycle("revoke-" + label + "-approve")
            check(f"APPROVAL_ACCEPTED code={code}" in text, f"({label}) accepted and queued")
            host.wait_log(r"FAULT_PAUSED before-import-admission", deadline=240, start=start)
            change(code)
            (lane.faults / "release-before-import-admission").write_text("go\n")
            line = host.wait_log(r"APPROVAL_OUTCOME code=" + code + r"[^\n]*", deadline=240, start=start).group(0)
            text = host.text()[start:]
            note(f"REVOKE_{label} " + line[:300])
            check("outcome=RefusedBeforeChange" in line and "revoked before it started" in text and "IMPORT_REFUSED" in text,
                  f"({label}) the queued import is refused at admission and recorded as refused before any change")
            check("STAGING_" not in text and "OPERATION_PUBLISHED" not in text, f"({label}) nothing was staged or published")
            unchanged(label)
            used.add(code)

        # The lifecycle still works: the current code imports exactly the missing track.
        code = current_code("revoke-final")
        check(code not in used, "after three revoked imports the plan shows yet another new code")
        writer_connect(host, 1, code)
        start = len(host.text())
        text = cycle("revoke-final-approve")
        check(f"APPROVAL_ACCEPTED code={code}" in text, "the current code is accepted")
        outcome = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=300).group(0)
        check("outcome=Completed" in outcome, "and its import completes")
        album_untouched(lane, "revocation-final")
        check(lane.view("revocation-final")[3]["trackFileId"] > 0, "track 3 was added")
        note("ADDONLY_REVOCATION_LANE_COMPLETE")
    finally:
        host.stop()


def lane_addonly_disable_midway(lane: Lane) -> None:
    """Review item 1, last case: Crescendarr is disabled DURING a two-track Add-only operation (paused immediately before the
    second native add). The operation stops before the next add, never inside a step: the first addition stays, the second is
    not made, the state is an honest PartialApplied under review, and System > Status still shows the operation while disabled."""
    host = lane.boot()
    try:
        plan = second_plan(lane, host)
        addonly_settings(host)
        rearm(lane, "before-native-2")
        start = len(host.text())
        host.push(addonly_body(plan))
        host.wait_log(r"FAULT_PAUSED before-native-2", deadline=240, start=start)
        writer_connect(host, 0)
        note("DISABLE_MIDWAY Crescendarr mode=Disabled while paused before the second native add")
        (lane.faults / "release-before-native-2").write_text("go\n")
        outcome = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=240).group(0)
        text = host.text()[start:]
        note("DISABLE_MIDWAY " + " | ".join(re.findall(r"(?:ADD_ONLY_RESULT|IMPORT_OUTCOME|JOURNAL_REVIEW)[^\n]*", text))[:600])
        tracks = second_tracks(lane)
        check("outcome=RequiresReview" in outcome and "disabled during the operation" in text, "disabling stops the operation before the next add")
        check(sum(1 for _, f in tracks if f > 0) == 1, f"exactly the first addition was made ({tracks})")
        check("state=PartialApplied" in text, "honest partial state, never Completed")
        album_untouched(lane, "disable-midway")
        host.command({"name": "CheckHealth"})
        messages = [h.get("message", "") for h in host.api("GET", "health")]
        note(f"DISABLE_MIDWAY_HEALTH {[m[:200] for m in messages if 'Crescendarr' in m]}")
        check(any("need an operator" in m or "unresolved" in m for m in messages), "while disabled, System > Status still shows the unresolved operation")
        note("ADDONLY_DISABLE_MIDWAY_LANE_COMPLETE")
    finally:
        host.stop()


def lane_addonly_refresh_race(lane: Lane) -> None:
    """Review item 3 on the real daemon: a stock RefreshAlbum of the album runs inside the add window (while the approved
    operation is paused at its last point before the native add). Final monitored-release equality would not reveal an
    intervening change (stock SetMonitored would set the bound release back; characterized natively), so the overlap itself,
    read from Lidarr's command list, stops the operation for review BEFORE the add. Nothing is added; the edition is unchanged."""
    lane.sql('UPDATE "Albums" SET "AnyReleaseOk" = 1 WHERE "Id" = ?', (lane.seed["albumId"],))
    host = lane.boot()
    try:
        plan = ready_plan(lane, host)
        addonly_settings(host)
        editions = edition_rows(lane)
        rearm(lane, "before-native-1")
        start = len(host.text())
        host.push(addonly_body(plan))
        host.wait_log(r"FAULT_PAUSED before-native-1", deadline=240, start=start)
        refresh = host.command({"name": "RefreshAlbum", "albumId": lane.seed["albumId"]}, deadline=300)
        note(f"REFRESH_RACE RefreshAlbum status={status(refresh)} (ran while the operation was paused inside its add window)")
        (lane.faults / "release-before-native-1").write_text("go\n")
        outcome = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=240).group(0)
        text = host.text()[start:]
        note("REFRESH_RACE " + " | ".join(re.findall(r"(?:IMPORT_OUTCOME|JOURNAL_REVIEW)[^\n]*", text))[:600])
        check("outcome=RequiresReview" in outcome and "metadata refresh (RefreshAlbum" in text and "overlapped the add window" in text,
              "the overlapping refresh is detected from the command list and stops the operation for review")
        check("NATIVE_IMPORT" not in text and lane.view("refresh-race")[3]["trackFileId"] == 0, "nothing was added")
        album_untouched(lane, "refresh-race")
        rows = edition_rows(lane)
        check(rows["releases"] == editions["releases"], "the monitored edition is unchanged")
        note("ADDONLY_REFRESH_RACE_LANE_COMPLETE")
    finally:
        host.stop()


# ------------------------------------------------------------------ M32: stock "Write Audio Tags" on the added file

def tag_writing(host: Host, mode: str = "newFiles", cover: bool = True) -> None:
    """Lidarr's Settings > Metadata > "Write Audio Tags" (default No) and "Embed Cover Art", as on the production host."""
    config = host.api("GET", "config/metadataprovider")
    config.update({"writeAudioTags": mode, "embedCoverArt": cover, "scrubAudioTags": False})
    host.api("PUT", f"config/metadataprovider/{config['id']}", config)
    now = host.api("GET", "config/metadataprovider")
    check(now["writeAudioTags"] == mode and now["embedCoverArt"] == cover, f"Lidarr Write Audio Tags = {mode}, Embed Cover Art = {cover}")


def mp3_payload(path: Path) -> bytes:
    """Independent of the plugin: the bytes left after removing a leading ID3v2 tag and trailing APEv2 / ID3v1 tags."""
    data = path.read_bytes()
    start = 0
    if data[:3] == b"ID3":
        start = 10 + ((data[6] & 0x7F) << 21 | (data[7] & 0x7F) << 14 | (data[8] & 0x7F) << 7 | (data[9] & 0x7F)) + (10 if data[5] & 0x10 else 0)
    end = len(data)
    if end - start >= 128 and data[end - 128:end - 125] == b"TAG":
        end -= 128
    if end - start >= 32 and data[end - 32:end - 24] == b"APETAGEX":
        end -= int.from_bytes(data[end - 20:end - 16], "little") + (32 if data[end - 9] & 0x80 else 0)
    return data[start:end]


def tagged_addition_verified(lane: Lane, label: str, library_before: dict, editions: dict, lyric: Path, lyric_sha: str) -> None:
    """The production finding, end to end: the added file differs as a whole, its audio is byte-identical, and the operation
    proves it from its own records; nothing else in the album, the edition or the download changed."""
    added, incoming = lane.audio(3), lane.watch / GOOD / lane.audio(3).name
    view = lane.view(label)
    check(view[3]["trackFileId"] > 0 and Path(view[3]["path"]) == added, f"{label}: the missing track is linked to a row at its destination")
    check(sha(added) != lane.incoming[added.name], f"{label}: stock rewrote the added file's tags (whole-file SHA-256 differs from the incoming copy)")
    check(mp3_payload(added) == mp3_payload(incoming), f"{label}: PAYLOADS_IDENTICAL (independent ID3-stripping comparison)")
    note(f"TAGGING_FORENSICS {label} incoming={incoming.stat().st_size} imported={added.stat().st_size} payload={len(mp3_payload(added))} "
         f"metadataDelta={added.stat().st_size - incoming.stat().st_size}")
    op = lane.op_root()
    evidence = json.loads((op / "addition-evidence.json").read_text())
    entry = [e for e in evidence["Additions"] if e["TrackId"] == lane.track_id(3)][0]
    check(entry["IncomingSha256"] == lane.incoming[added.name] and entry["Container"] == "Mp3" and entry["PayloadLength"] == len(mp3_payload(incoming)),
          f"{label}: the operation recorded the incoming payload identity before it was published")
    boundary = json.loads((op / f"boundary-{lane.track_id(3)}.json").read_text())
    check(boundary["placedSha"] == sha(added), f"{label}: the post-move boundary recorded exactly the final native bytes (after stock's tag write)")
    after = files_state(lane.library)
    changed = {k for k in set(after) | set(library_before) if after.get(k) != library_before.get(k)}
    check(changed == {str(added.relative_to(lane.library))}, f"{label}: exactly one library file changed, the added track: {sorted(changed)}")
    album_untouched(lane, label)
    check(sha(lyric) == lyric_sha, f"{label}: the missing track's pre-existing physical lyric is unchanged")
    check(edition_rows(lane) == editions, f"{label}: the monitored edition and AnyReleaseOk are unchanged")
    check({p.name: sha(p) for p in (lane.watch / GOOD).iterdir()} == lane.incoming, f"{label}: the completed download is intact")


def lane_addonly_tagging(lane: Lane) -> None:
    """M32 production finding on the real daemon: "Write Audio Tags" = New Files with an embedded cover, AnyReleaseOk on, a physical
    lyric already present for the missing track. The Add-only import adds the track, stock rewrites its tags, and the operation
    COMPLETES: the added file is proven by its audio payload (recorded before publication) and the boundary's native result."""
    lane.sql('UPDATE "Albums" SET "AnyReleaseOk" = 1 WHERE "Id" = ?', (lane.seed["albumId"],))
    lyric = lane.lyric(3)
    lyric.write_text("[00:00.00] pre-existing lyric of the missing track\n", encoding="utf-8")
    lyric_sha = sha(lyric)
    host = lane.boot()
    try:
        plan = ready_plan(lane, host)
        addonly_settings(host)
        tag_writing(host, "newFiles", True)
        before, editions = files_state(lane.library), edition_rows(lane)
        start = len(host.text())
        host.push(addonly_body(plan))
        outcome = host.wait_log(r"IMPORT_OUTCOME[^\n]*", start=start, deadline=300).group(0)
        text = host.text()[start:]
        note("TAGGING " + " | ".join(re.findall(r"(?:JOURNAL gen|ADD_ONLY_RESULT|IMPORT_OUTCOME|NATIVE_IMPORT)[^\n]*", text))[:900])
        check("outcome=Completed" in outcome, "the Add-only import with stock tag writing COMPLETED")
        check(f"added=[{lane.track_id(3)}] addedUnverified=[] notAdded=[]" in text and "state=Completed" in text, "the result names the added track, proven")
        check("RequiresReview" not in text, "no review: a metadata-only change by stock is not an unexplained state")
        journal = json.loads((lane.op_root() / "journal.json").read_text())
        note(f"TAGGING_JOURNAL {json.dumps(journal)[:300]}")
        tagged_addition_verified(lane, "tagging", before, editions, lyric, lyric_sha)
        note("ADDONLY_TAGGING_LANE_COMPLETE")
    finally:
        host.stop()


def lane_addonly_tagging_crash(lane: Lane) -> None:
    """M32: SIGKILL inside the stock import AFTER the move and stock's tag write, before the row insert (the post-move boundary).
    After the restart the placed file is a verified metadata-only change of the incoming bytes: recovery asks for the operator's
    register-placed (never a re-import, never a scan); approved, it registers exactly that file and the operation completes."""
    lyric = lane.lyric(3)
    lyric.write_text("[00:00.00] pre-existing lyric of the missing track\n", encoding="utf-8")
    lyric_sha = sha(lyric)
    host = lane.boot()
    try:
        plan = ready_plan(lane, host)
        addonly_settings(host)
        tag_writing(host, "newFiles", True)
        before, editions = files_state(lane.library), edition_rows(lane)
        tid = lane.track_id(3)
        (lane.faults / f"pause-post-move-{tid}").write_text("armed\n")
        start = len(host.text())
        host.push(addonly_body(plan))
        host.wait_log(rf"FAULT_PAUSED post-move-{tid}", deadline=240, start=start)
        added = lane.audio(3)
        at_kill = lane.view("tagging-at-kill")
        check(added.exists() and sha(added) != lane.incoming[added.name] and mp3_payload(added) == mp3_payload(lane.watch / GOOD / added.name),
              "at the boundary the file is already TAGGED by stock, with the incoming audio")
        check(at_kill[3]["trackFileId"] == 0, "no row and no link yet")
        host.kill()
    except BaseException:
        host.stop()
        raise
    host = lane.boot()
    try:
        state, text = recover(host)
        note("TAGGING_CRASH_RECOVERY " + " | ".join(re.findall(r"(?:JOURNAL gen|ADD_ONLY_RESULT|IMPORT_OUTCOME)[^\n]*", text))[:700])
        check("NATIVE_IMPORT" not in text, "recovery never re-imports the placed file")
        check("verdict=OperatorApprovalRequired" in text and "InsertFreshTrackFileForIncoming" in text,
              "recovery recognises the tagged placed file and asks for the operator's register-placed")
        op = lane.op_root().name
        allowed, token, line = propose(host, op, "register-placed")
        check(allowed and token, "register-placed is proposed for exactly the placed file")
        bytes_before = sha(lane.audio(3))
        applied, text = approve(host, op, "register-placed", token)
        note("TAGGING_CRASH_APPROVAL " + " | ".join(re.findall(r"(?:REGISTER_PLACED[^\n]*|ADD_ONLY_RESULT[^\n]*|IMPORT_OUTCOME[^\n]*)", text))[:700])
        check(applied == "applied" and "outcome=Completed" in text, "the approved registration completed the operation")
        check(sha(lane.audio(3)) == bytes_before, "registering changed nothing in the file (New Files mode does not retag existing files)")
        tagged_addition_verified(lane, "tagging-crash", before, editions, lyric, lyric_sha)
        note("ADDONLY_TAGGING_CRASH_LANE_COMPLETE")
    finally:
        host.stop()


def run(bin_dir: Path, plugin: Path, seeder: Path, name: str, base: Path) -> None:
    fixture = "twelve" if name.startswith("twelve") else "three-second-album" if name in ("three-addonly-partial", "three-addonly-recovery", "three-addonly-disable-midway") else "three"
    lane = prepare(bin_dir, plugin, seeder, base, fixture)
    {
        "three-postmove-upgrade": lambda: lane_postmove(lane, 1, [2]),
        "three-postmove-add": lambda: lane_postmove(lane, 3, [1, 2]),
        "three-postmove-noscan": lambda: lane_noscan(lane),
        "three-alias": lambda: lane_alias(lane),
        "three-lyric-negatives": lambda: lane_negatives(lane),
        "three-guards": lambda: lane_guards(lane),
        "twelve-postmove": lambda: lane_twelve_postmove(lane),
        "three-journal-removed": lambda: lane_journal_lost(lane, "removed"),
        "three-journal-replaced": lambda: lane_journal_lost(lane, "replaced"),
        "three-journal-admission": lambda: lane_journal_admission(lane),
        "three-addonly": lambda: lane_addonly(lane),
        "three-addonly-history-ambiguous": lambda: lane_addonly_history_ambiguous(lane),
        "three-addonly-config-change": lambda: lane_addonly_config_change(lane),
        "three-addonly-rescan-queued": lambda: lane_addonly_rescan_queued(lane),
        "three-addonly-partial": lambda: lane_addonly_partial(lane),
        "three-addonly-recovery": lambda: lane_addonly_recovery(lane),
        "three-addonly-never-upgrade": lambda: lane_addonly_never_upgrade(lane),
        "three-addonly-approval": lambda: lane_addonly_approval(lane),
        "three-addonly-stale-approval": lambda: lane_addonly_stale_approval(lane),
        "three-addonly-stranded-staging": lambda: lane_addonly_stranded_staging(lane),
        "three-addonly-foreign-journal": lambda: lane_addonly_foreign_journal(lane),
        "three-addonly-tamper": lambda: lane_addonly_tamper(lane),
        "three-addonly-ui": lambda: lane_addonly_ui(lane),
        "three-addonly-sibling-root": lambda: lane_addonly_sibling_root(lane),
        "three-addonly-identity-boundary": lambda: lane_addonly_identity_boundary(lane),
        "three-addonly-identity-duration": lambda: lane_addonly_identity_duration(lane),
        "three-addonly-any-edition": lambda: lane_addonly_any_edition(lane),
        "three-addonly-edition-change": lambda: lane_addonly_edition_change(lane),
        "three-addonly-revocation": lambda: lane_addonly_revocation(lane),
        "three-addonly-disable-midway": lambda: lane_addonly_disable_midway(lane),
        "three-addonly-refresh-race": lambda: lane_addonly_refresh_race(lane),
        "three-addonly-tagging": lambda: lane_addonly_tagging(lane),
        "three-addonly-tagging-crash": lambda: lane_addonly_tagging_crash(lane),
    }[name]()
    note(f"M18_LANE_COMPLETE {name}")


def main() -> int:
    if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("CI") != "true":
        raise RuntimeError("Disposable CI runner required.")
    runner = Path(os.environ["RUNNER_TEMP"]).resolve()
    if len(sys.argv) != 5 or sys.argv[4] not in LANES:
        raise ValueError(__doc__)
    bin_dir, plugin, seeder = (Path(a).resolve(strict=True) for a in sys.argv[1:4])
    base = Path(tempfile.mkdtemp(prefix=f"crescendarr-m18-{sys.argv[4]}-", dir=runner)).resolve()
    try:
        run(bin_dir, plugin, seeder, sys.argv[4], base)
        return 0
    except Failure as failure:
        print(f"M18_FAILED: {failure}", file=sys.stderr)
        note(f"M18_FAILED: {failure}")
        return 1
    finally:
        for log in sorted(base.glob("boot*.log"), key=lambda p: int(re.sub(r"\D", "", p.name) or 0)):
            print(f"=== {log.name} (Crescendarr, import, scan and error lines) ===")
            for line in log.read_text(encoding="utf-8", errors="replace").splitlines():
                if line.startswith("CRESCENDARR") or any(k in line for k in ("Exception", "[Error]", "[Fatal]", "ImportApprovedTracks", "UpgradeMediaFileService",
                                                                              "RecycleBin", "DiskScanService", "ExistingExtraFile", "LyricService")):
                    print(line[:2000])
        (runner / f"m18-{sys.argv[4]}-evidence.txt").write_text("\n".join(m17.EVIDENCE) + "\n", encoding="utf-8")
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a", encoding="utf-8") as handle:
                handle.write(f"### M18 {sys.argv[4]}\n\n```\n" + "\n".join(m17.EVIDENCE[-150:]) + "\n```\n")


if __name__ == "__main__":
    sys.exit(main())
