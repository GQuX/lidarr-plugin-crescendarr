#!/usr/bin/env python3
"""Native execution characterization for the Add-only design (disposable CI only; Crescendarr is NOT installed).

Stock NEW-DOWNLOAD decisions on a STAGED folder holding only the eligible (missing) files, identification forced onto
the album's MONITORED release (stock's release override), with and without the album's existing library files
(IncludeExisting). Then stock ImportApprovedTracks on exactly the approved, non-existing decisions, and verification of:
  1. the final physical destination (inside the artist folder, stock naming, bytes of the staged copy);
  2. the database path (the TrackFile row's path is that file; the target track is linked to it);
  3. the monitored release is unchanged;
  4. the source (the completed download) is preserved (only the staging copy is moved);
  5. every existing audio file, lyric and TrackFile row is unchanged; nothing is recycled.
Usage: run_execution_probe.py <lidarr-bin> <seeder-dll>
"""
from __future__ import annotations

import json
import os
import shutil
import sqlite3
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import run_disposable_m17 as m17  # noqa: E402
from run_disposable_m17 import Failure, Host, check, configure_and_seed, environment, files_state, install, note, sha, status  # noqa: E402

IDENTITY = "Crescendarr Identity Album"
DUP = "Crescendarr Duplicate Recording Album"


def db(data: Path, query: str, params: tuple = ()) -> list:
    connection = sqlite3.connect(f"file:{data / 'lidarr.db'}?mode=ro", uri=True, timeout=30)
    try:
        return connection.execute(query, params).fetchall()
    finally:
        connection.close()


def stage(base: Path, name: str, download: str, prefixes: tuple[str, ...]) -> Path:
    folder = base / "staging" / name
    folder.mkdir(parents=True)
    for p in sorted((base / "prepared" / download).iterdir()):
        if p.name.startswith(prefixes):
            shutil.copy2(p, folder / p.name)
    return folder


def probe(host: Host, base: Path, folder: Path, album_id: int, include_existing: bool, execute: bool, label: str) -> dict:
    report = base / f"probe-{label}.json"
    result = host.command({"name": "CrescendarrExecutionProbe", "folder": str(folder), "albumId": album_id, "includeExisting": include_existing,
                           "execute": execute, "report": str(report)}, deadline=300)
    check(status(result) == "completed", f"{label}: the probe ran")
    data = json.loads(report.read_text())
    staged = [d for d in data["decisions"] if d["staged"]]
    note(f"PROBE {label} includeExisting={include_existing} staged={len(staged)} approvedNew={len(data['selected'])} existingDecisions={sum(1 for d in data['decisions'] if d['existingFile'])} "
         f"releases={sorted({d['release'] for d in staged if d['release']})} rejections={sorted({r for d in staged for r in d['rejections']})[:6]}")
    return data


def run(bin_dir: Path, seeder: Path, base: Path) -> None:
    data, home = base / "config", base / "home"
    for d in (data, home, base / "library", base / "downloads" / "nzb", base / "downloads" / "watch", base / "recycle", base / "faults"):
        d.mkdir(parents=True)
    (base / ".crescendarr-disposable-host").write_text("CRESCENDARR_DISPOSABLE_HOST_V1\n", encoding="utf-8")
    install(seeder, data, "CrescendarrFixtureSeeder")
    host = Host(bin_dir, data, environment(base, home, crescendarr=False, seeder=True), base / "boot0.log")
    host.start("")
    try:
        seed = configure_and_seed(host, base, "identity")
        identity = seed["identity"]
        album_id = identity["albumId"]
        monitored_before = db(data, 'SELECT "Id", "ForeignReleaseId" FROM "AlbumReleases" WHERE "AlbumId" = ? AND "Monitored" = 1', (album_id,))
        check(len(monitored_before) == 1, "the identity album has exactly one monitored release")
        rid = monitored_before[0][0]
        tracks = {n: (tid, fid) for tid, n, fid in db(data, 'SELECT "Id", "AbsoluteTrackNumber", "TrackFileId" FROM "Tracks" WHERE "AlbumReleaseId" = ?', (rid,))}
        check(all(tracks[n][1] > 0 for n in range(1, 6)) and all(tracks[n][1] == 0 for n in range(6, 11)), "owned 1-5, missing 6-10")

        # Characterization (decisions only).
        untagged = f"{IDENTITY} [untagged flac]"
        partial = stage(base, "untagged-6-10", untagged, ("06", "07", "08", "09", "10"))
        without = probe(host, base, partial, album_id, False, False, "without-existing")
        with_existing = probe(host, base, partial, album_id, True, False, "with-existing")
        deluxe = probe(host, base, stage(base, "deluxe-6-10", f"{IDENTITY} [deluxe tagged]", ("06", "07", "08", "09", "10")), album_id, True, False, "deluxe-with-existing")
        dup = probe(host, base, stage(base, "dup-3-5", f"{DUP} [duplicate recording]", ("03", "05")), identity["dupAlbumId"], True, False, "duplicate-recording")
        check(len(without["selected"]) == 0 and any("Has missing tracks" in r for d in without["decisions"] for r in d["rejections"]),
              "TODAY'S configuration (IncludeExisting=false): a staged partial set is rejected by stock as 'Has missing tracks': nothing is importable")
        check(len(with_existing["selected"]) == 5 and all(d["release"] == monitored_before[0][1] for d in with_existing["decisions"] if d["staged"]),
              "with the album's existing files included, stock POSITIVELY approves all five staged missing tracks on the monitored release")
        check(all(d["existingFile"] for d in with_existing["decisions"] if not d["staged"]), "the existing library files take part only as existing decisions (never selected)")
        note(f"PROBE_DELUXE selected={len(deluxe['selected'])} PROBE_DUPLICATE selected={len(dup['selected'])}")

        # Native execution of the approved staged decisions; verification of the five properties.
        source_before = {p.name: sha(p) for p in (base / "prepared" / untagged).iterdir()}
        staged_sha = {p.name: sha(p) for p in partial.iterdir()}
        library = base / "library"
        library_before = files_state(library)
        rows_before = {r[0]: r[1:] for r in db(data, 'SELECT "Id", "Path", "Size" FROM "TrackFiles"')}
        lyrics_before = db(data, 'SELECT "Id", "RelativePath", "TrackFileId" FROM "LyricFiles" ORDER BY "Id"')
        executed = probe(host, base, partial, album_id, True, True, "execute")
        note("PROBE_RESULTS " + json.dumps(executed["results"])[:600])
        check(executed["results"] and all(r["result"] == "Imported" for r in executed["results"]) and len(executed["results"]) == 5, "stock imported exactly the five approved staged files")

        after = {n: (tid, fid) for tid, n, fid in db(data, 'SELECT "Id", "AbsoluteTrackNumber", "TrackFileId" FROM "Tracks" WHERE "AlbumReleaseId" = ?', (rid,))}
        new_rows = {r[0]: r[1:] for r in db(data, 'SELECT "Id", "Path", "Size" FROM "TrackFiles"') if r[0] not in rows_before}
        artist_folder = Path(identity["owned"][0]["path"]).parent
        for n in range(6, 11):
            fid = after[n][1]
            check(fid in new_rows, f"track {n}: linked to a NEW TrackFile row")
            path = Path(new_rows[fid][0])
            check(path.parent == artist_folder and path.exists(), f"track {n}: (1) the file is inside the album's artist folder ({path.name})")
            check(sha(path) in staged_sha.values(), f"track {n}: (1) its bytes are the staged copy's bytes")
            check(new_rows[fid][1] == path.stat().st_size, f"track {n}: (2) the database row's path and size are that file")
        check(len(new_rows) == 5, "(2) exactly five new rows, no other row created")
        monitored_after = db(data, 'SELECT "Id", "ForeignReleaseId" FROM "AlbumReleases" WHERE "AlbumId" = ? AND "Monitored" = 1', (album_id,))
        check(monitored_after == monitored_before and executed["monitoredReleaseAfter"] == executed["monitoredReleaseBefore"], "(3) the monitored release is unchanged")
        check({p.name: sha(p) for p in (base / "prepared" / untagged).iterdir()} == source_before, "(4) the source download is unchanged (only the staging copy moved)")
        check(not any(partial.iterdir()), "(4) the staging copies were moved (nothing left in staging)")
        check(all(after[n] == tracks[n] for n in range(1, 6)), "(5) tracks 1-5 keep their TrackFile rows")
        check(all(rows_before[k] == v for k, v in rows_before.items() if k in {r[0] for r in db(data, 'SELECT "Id" FROM "TrackFiles"')}) and
              {r[0] for r in db(data, 'SELECT "Id" FROM "TrackFiles"')} >= set(rows_before), "(5) every pre-existing TrackFile row is unchanged")
        library_after = files_state(library)
        check(all(library_after.get(k) == v for k, v in library_before.items()), "(5) every existing library file keeps its bytes")
        check(db(data, 'SELECT "Id", "RelativePath", "TrackFileId" FROM "LyricFiles" ORDER BY "Id"') == lyrics_before, "(5) every lyric row is unchanged")
        check(not any((base / "recycle").rglob("*")), "(5) nothing was recycled")
        note("EXECUTION_PROBE_COMPLETE staged new-download decisions on the monitored release, IncludeExisting: imported in place of the missing tracks only")
        partial_sets(host, base, data, identity)
    finally:
        host.stop()


def typed(host: Host, base: Path, folder: Path, album_id: int, execute: bool, label: str) -> dict:
    report = base / f"typed-{label}.json"
    check(status(host.command({"name": "CrescendarrTypedPartialProbe", "folder": str(folder), "albumId": album_id, "execute": execute, "report": str(report)}, deadline=300)) == "completed",
          f"{label}: the typed probe ran")
    data = json.loads(report.read_text())
    note(f"TYPED {label} missingCatalog={data['missingCatalogTracks']} unmatched={data['unmatchedFiles']} albumDistance={data['albumDistance']} "
         f"excludingMissing={data['albumDistanceExcludingMissing']} worstTrack={data['worstStagedTrack']} "
         f"albumRejects={[s['spec'] for s in data['albumSpecs'] if not s['accepted']]} trackRejects={sorted({s['spec'] for t in data['trackSpecs'] for s in t['specs'] if not s['accepted']})} "
         f"policyAccepted={data['policyAccepted']} problems={data['problems'][:3]}")
    return data


def partial_sets(host: Host, base: Path, data: Path, identity: dict) -> None:
    """PARTIAL-SET research: 2 of 4 missing disc-2 tracks (2-3, 2-4 stay missing)."""
    disc_album = identity["multidiscAlbumId"]
    download = "Crescendarr Multidisc Album [multidisc per-disc]"
    partial = stage(base, "disc2-partial", download, ("2-01", "2-02"))
    selective = probe(host, base, partial, disc_album, True, False, "partial-selective")
    check(len(selective["selected"]) == 0 and any("Has missing tracks" in r for d in selective["decisions"] for r in d["rejections"]),
          "partial set: the completeness-preserving path refuses it (stock 'Has missing tracks')")
    accepted = typed(host, base, partial, disc_album, False, "partial")
    album_rejects = sorted(s["spec"] for s in accepted["albumSpecs"] if not s["accepted"])
    check(accepted["missingCatalogTracks"] == 2 and accepted["unmatchedFiles"] == 0 and "NoMissingOrUnmatchedTracksSpecification" in album_rejects,
          "typed evidence in the NEW-DOWNLOAD context: stock's completeness specification REJECTS (2 missing catalog tracks, no unmatched file)")
    check(accepted["policyAccepted"] and all(s["accepted"] for t in accepted["trackSpecs"] for s in t["specs"]),
          "every stock per-track specification accepts; the typed policy accepts ONLY the missing-catalog-track case")
    extra = stage(base, "disc2-extra", download, ("2-01",))
    shutil.copy2(base / "prepared" / f"{IDENTITY} [deluxe untagged]" / "11 - Hidden Frequency.flac", extra / "11 - Hidden Frequency.flac")
    refused = typed(host, base, extra, disc_album, False, "partial-with-unmatched-file")
    # Stock's one-to-one assignment may map an unrelated file onto a missing slot (unmatched = 0); its own per-track
    # specification must then reject it. Either typed signal refuses the set: never "merely incomplete".
    check(not refused["policyAccepted"] and (refused["unmatchedFiles"] >= 1 or any(not s["accepted"] for t in refused["trackSpecs"] for s in t["specs"])),
          "typed evidence: an UNRELATED file in the set is refused (unmatched, or rejected by a stock per-track specification)")

    rid = db(data, 'SELECT "Id" FROM "AlbumReleases" WHERE "AlbumId"=? AND "Monitored"=1', (disc_album,))[0][0]
    tracks_before = {(m, n): (tid, fid) for tid, m, n, fid in db(data, 'SELECT "Id","MediumNumber","AbsoluteTrackNumber","TrackFileId" FROM "Tracks" WHERE "AlbumReleaseId"=?', (rid,))}
    rows_before = {r[0]: r[1:] for r in db(data, 'SELECT "Id","Path","Size" FROM "TrackFiles"')}
    lyrics_before = db(data, 'SELECT "Id","RelativePath","TrackFileId" FROM "LyricFiles" ORDER BY "Id"')
    library_before = files_state(base / "library")
    source_before = {p.name: sha(p) for p in (base / "prepared" / download).iterdir()}
    monitored_before = db(data, 'SELECT "Id","ForeignReleaseId" FROM "AlbumReleases" WHERE "AlbumId"=? AND "Monitored"=1', (disc_album,))
    executed = typed(host, base, partial, disc_album, True, "partial-execute")
    check(executed["executed"] and all(r["result"] == "Imported" for r in executed["results"]) and len(executed["results"]) == 2, "the two staged disc-2 tracks were imported")
    after = {(m, n): (tid, fid) for tid, m, n, fid in db(data, 'SELECT "Id","MediumNumber","AbsoluteTrackNumber","TrackFileId" FROM "Tracks" WHERE "AlbumReleaseId"=?', (rid,))}
    rows_after = {r[0]: r[1:] for r in db(data, 'SELECT "Id","Path","Size" FROM "TrackFiles"')}
    new_rows = set(rows_after) - set(rows_before)
    check(after[(2, 1)][1] in new_rows and after[(2, 2)][1] in new_rows and len(new_rows) == 2, "(1)(2) exactly two new rows, linked to disc-2 tracks 1 and 2")
    for key in ((2, 1), (2, 2)):
        path = Path(rows_after[after[key][1]][0])
        check(path.exists() and path.stat().st_size == rows_after[after[key][1]][1], f"(1)(2) {path.name}: the row's path and size are the placed file")
    check(after[(2, 3)][1] == 0 and after[(2, 4)][1] == 0, "the other missing tracks stay missing (no completeness is faked)")
    check(all(after[k] == v for k, v in tracks_before.items() if k[0] == 1), "(5) disc-1 tracks keep their rows")
    check(all(rows_after.get(k) == v for k, v in rows_before.items()), "(5) every pre-existing row is unchanged")
    check(db(data, 'SELECT "Id","RelativePath","TrackFileId" FROM "LyricFiles" ORDER BY "Id"') == lyrics_before, "(5) every lyric row is unchanged")
    check(all(files_state(base / "library").get(k) == v for k, v in library_before.items()), "(5) every existing library file keeps its bytes")
    check(db(data, 'SELECT "Id","ForeignReleaseId" FROM "AlbumReleases" WHERE "AlbumId"=? AND "Monitored"=1', (disc_album,)) == monitored_before, "(3) the monitored release is unchanged")
    check({p.name: sha(p) for p in (base / "prepared" / download).iterdir()} == source_before, "(4) the source download is unchanged")
    check(not any((base / "recycle").rglob("*")), "(5) nothing was recycled")
    note("PARTIAL_SET_PROBE_COMPLETE typed specification evidence; manual-import-style execution of an approved partial set")


def main() -> int:
    if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("CI") != "true":
        raise RuntimeError("Disposable CI runner required.")
    bin_dir, seeder = (Path(a).resolve(strict=True) for a in sys.argv[1:3])
    runner = Path(os.environ["RUNNER_TEMP"]).resolve()
    base = Path(tempfile.mkdtemp(prefix="crescendarr-execprobe-", dir=runner)).resolve()
    try:
        run(bin_dir, seeder, base)
        return 0
    except Failure as failure:
        note(f"EXECUTION_PROBE_FAILED: {failure}")
        print(f"EXECUTION_PROBE_FAILED: {failure}", file=sys.stderr)
        return 1
    finally:
        (runner / "execution-probe-evidence.txt").write_text("\n".join(m17.EVIDENCE) + "\n", encoding="utf-8")
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a", encoding="utf-8") as handle:
                handle.write("### Native execution characterization\n\n```\n" + "\n".join(m17.EVIDENCE[-60:]) + "\n```\n")


if __name__ == "__main__":
    sys.exit(main())
