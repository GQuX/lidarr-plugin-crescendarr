#!/usr/bin/env python3
"""READ-ONLY identity evaluation on the real daemon (disposable CI only).

Seeds the production-like "identity" fixtures (m17-seeder/IdentitySeeder.cs), puts all 13 downloads into the stock
blackhole watch folder, and runs ONLY CrescendarrPlan (no import, no approval, no recovery) under the Add-only release
configuration. Then:
  - nothing in the library changed and no operation exists (planning is read-only);
  - each download's identity FACTS report exists; the facts show exactly why the strict rule fails;
  - the current planner never makes an untagged/partially tagged/cross-edition download Ready (unchanged behaviour);
  - tools/identity-eval's SHADOW verdicts for the proposed policy match the expected per-case outcome, with the safety
    cases (wrong IDs, remix, duplicate, bonus tracks, absolute multi-disc numbering) never eligible.
Usage: run_identity_eval.py <lidarr-bin> <addonly-dll> <seeder-dll> <identity-eval-dll>
"""
from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import run_disposable_m17 as m17  # noqa: E402
from run_disposable_m17 import Failure, check, files_state, note  # noqa: E402
from run_disposable_m18 import prepare, release_configure  # noqa: E402

# Expected SHADOW outcome per download: targets ("medium-position") the proposed policy may add, and targets it must not.
EXPECT = {
    "untagged flac":      {"add": {"1-6", "1-7", "1-8", "1-9", "1-10"}},
    "recording ids only": {"add": {"1-6", "1-7", "1-8", "1-9", "1-10"}},
    "full tags":          {"add": {"1-6", "1-7", "1-8", "1-9", "1-10"}, "verified": True},
    "wrong ids":          {"add": {"1-8", "1-9", "1-10"}, "never": {"1-6", "1-7"}},
    "merged id":          {"add": {"1-6", "1-7", "1-8", "1-9", "1-10"}},
    "deluxe tagged":      {"add": {"1-6", "1-7", "1-8", "1-9", "1-10"}, "bonus": True},
    "deluxe untagged":    {"add": {"1-6", "1-7", "1-8", "1-9", "1-10"}, "bonus": True},
    "incomplete":         {"add": {"1-6", "1-7", "1-8"}},
    "filename only":      {"add": set(), "never": {"1-6", "1-7", "1-8", "1-9", "1-10"}},
    "deluxe wrong track ids": {"add": {"1-8", "1-9", "1-10"}, "never": {"1-6", "1-7"}, "bonus": True},
    "remix":              {"add": set(), "never": {"1-6", "1-7", "1-8", "1-9", "1-10"}},
    "duplicate":          {"add": {"1-6", "1-8", "1-9", "1-10"}, "never": {"1-7"}},
    "multidisc per-disc": {"add": {"2-1", "2-2", "2-3", "2-4"}},
    "multidisc absolute": {"add": set(), "never": {"2-1", "2-2", "2-3", "2-4"}},
    # Duplicated recording on the monitored release (2 = 6), near-identical interludes (3/4), a live version (5). Never: the
    # ambiguous recording's slot (6) and both interludes (4 has no track number, so 3 is contested). 5 is recorded only.
    "duplicate recording": {"add": None, "never": {"1-3", "1-4", "1-6"}},
}


def case_of(folder: str) -> str:
    match = re.search(r"\[(.+)\]$", folder)
    return match.group(1) if match else folder


def run(bin_dir: Path, plugin: Path, seeder: Path, evaluator: Path, base: Path) -> None:
    lane = prepare(bin_dir, plugin, seeder, base, "identity")
    identity = lane.seed["identity"]
    host = lane.boot()
    try:
        release_configure(lane, host)
        library_before = files_state(lane.library)
        for download in identity["downloads"]:
            shutil.move(str(base / "prepared" / download["folder"]), str(lane.watch / download["folder"]))
        plans = lane.root / "crescendarr" / "plans"
        wanted = {d["folder"] for d in identity["downloads"]}
        limit = time.monotonic() + 300
        seen: set[str] = set()
        while time.monotonic() < limit and seen != wanted:
            host.command({"name": "CrescendarrPlan"})
            seen = {json.loads(p.read_text())["folder"] for p in plans.glob("*.facts.json")} & wanted if plans.exists() else set()
            if seen != wanted:
                time.sleep(10)
        check(seen == wanted, f"an identity FACTS report exists for every download ({len(seen)}/{len(wanted)})")
        check("IDENTITY_FACTS_FAILED" not in host.text(), "no facts report failed")

        # Read-only: planning changed nothing and started nothing.
        check(files_state(lane.library) == library_before, "planning changed no library file")
        check(not (lane.root / "crescendarr" / "ops").exists() or not any((lane.root / "crescendarr" / "ops").iterdir()), "no operation was started")

        facts_dir = base / "facts"
        facts_dir.mkdir()
        by_case = {}
        for p in plans.glob("*.facts.json"):
            data = json.loads(p.read_text())
            name = case_of(data["folder"])
            by_case[name] = data
            shutil.copyfile(p, facts_dir / f"{name.replace(' ', '_')}.facts.json")

        # Facts: why the strict rule fails, and that the current planner never made these downloads Ready.
        for name, data in sorted(by_case.items()):
            checks = sorted({f"{k}:{v}" for c in data["candidates"] for k, v in c["idChecks"].items()})
            planner = sorted({(c.get("planner") or {}).get("reason", "-") for c in data["candidates"]})
            note(f"FACTS case=\"{name}\" disposition={data['disposition']} edition={'monitored' if data['editionMatches'] else 'other'} "
                 f"stockApproved={sum(1 for c in data['candidates'] if c['stockApproved'])}/{len(data['candidates'])} idChecks={checks} planner={planner} "
                 f"albumRejections={[r['text'][:90] for r in data['stockRejections'] if r['scope'] == 'album']}")
            if name == "wrong ids":
                # Swapped-ID safety fix: IDs that agree with stock's match no longer verify a file whose EMBEDDED title and number
                # contradict that track; the download is no longer Ready, and the facts name the corroboration failure.
                swapped = [c for c in data["candidates"] if c["matchedTrack"] and c["embedded"]["trackNumber"] != c["matchedTrack"]["position"]]
                note(f"SWAPPED_IDS disposition={data['disposition']} swapped={[(c['key'], c['embedded']['trackNumber'], c['matchedTrack']['position'], c.get('corroboration'), (c.get('planner') or {}).get('reason')) for c in swapped]}")
                check(len(swapped) == 2 and all("TITLE_MISMATCH" in (c.get("corroboration") or []) and (c.get("planner") or {}).get("reason") == "UNVERIFIED_IDENTITY" for c in swapped),
                      "swapped IDs: both files fail the embedded title/number corroboration and are UNVERIFIED (no longer verified by their own IDs)")
                check(data["disposition"] != "Ready", "swapped IDs: the download is no longer Ready")
            elif name == "full tags":
                check(data["disposition"] == "Ready" and all(not c.get("corroboration") for c in data["candidates"]),
                      "correctly tagged files stay verified and Ready (the fix does not over-tighten)")
            else:
                check(data["disposition"] != "Ready", f"{name}: the CURRENT planner does not make this download Ready (unchanged behaviour)")
        check(all(v == "absent" for c in by_case["untagged flac"]["candidates"] for v in c["idChecks"].values()),
              "untagged FLAC: the facts show all four embedded IDs ABSENT (the Toxicity failure)")
        check(by_case["merged id"]["candidates"][8]["idChecks"]["recording"] == "old-id", "merged ID: the facts show the recording tag is a merged (old) MusicBrainz ID")
        fname = by_case["filename only"]["candidates"]
        check(all(not c["embedded"]["title"] for c in fname) and all(c["tags"]["title"] for c in fname),
              "filename-only titles: the facts separate the EMBEDDED title (absent) from stock's file-name fallback (present)")
        check(all(c.get("uniquenessWithoutIds") for c in by_case["full tags"]["candidates"]), "uniqueness is also reported without embedded IDs")
        # Schema 4: the writer's own selective proposal (read-only): identity-qualified vs executable vs completeness-blocked.
        def sel(name):
            s = by_case[name].get("selective") or {}
            q = sorted(f["key"][:2] for f in s.get("files", []) if f["outcome"] == "Qualified")
            note(f"SELECTIVE case=\"{name}\" executable={s.get('executable')} completenessBlocked={s.get('completenessBlocked')} qualified={q} contested={s.get('contested')} blocked={str(s.get('blocked'))[:140]}")
            return s, q
        s, q = sel("untagged flac")
        check(s.get("executable") is True and q == ["06", "07", "08", "09", "10"], "untagged: tracks 6-10 identity-qualified AND executable (library + staged complete the release)")
        s, q = sel("incomplete")
        check(s.get("executable") is True and s.get("partialSet") is True and q == ["06", "07", "08"], "incomplete: 6-8 identity-qualified and executable ONLY under the typed partial-set exception (9-10 stay missing)")
        s, q = sel("wrong ids")
        check("06" not in q and "07" not in q and q == ["08", "09", "10"], "swapped IDs: 6 and 7 never qualify (contested); only 8-10 are candidates")
        sel("deluxe tagged")
        sel("duplicate recording")
        dup = by_case["duplicate recording"]
        check(dup["schema"] >= 3 and all("plausible" in c and "plausibleWithoutIds" in c for c in dup["candidates"]), "schema 3: every file lists the tracks it plausibly is (with and without IDs)")
        numberless = [c for c in dup["candidates"] if c["key"].startswith("04 ")][0]
        positions = {p["position"] for p in numberless["plausible"]}
        note(f"DUP_PLAUSIBLE file4={sorted(positions)} without_ids={sorted(p['position'] for p in numberless['plausibleWithoutIds'])}")
        check({"1-3", "1-4"} <= positions, "the numberless interlude plausibly is BOTH interludes (the evidence that contests track 3)")
        recordings = [t["recordingId"] for t in dup["monitoredTracks"]]
        check(len(recordings) != len(set(recordings)), "the monitored release really carries a duplicated recording (production condition)")
        check(not by_case["deluxe tagged"]["editionMatches"] and by_case["deluxe tagged"].get("crossEdition") and "candidates" in by_case["deluxe tagged"]["crossEdition"],
              "deluxe: an edition mismatch carries stock's re-identification forced onto the monitored release")

        # Shadow policy verdicts.
        out = subprocess.run(["dotnet", str(evaluator), str(facts_dir), "--lines"], capture_output=True, text=True, timeout=300)
        (base / "identity-eval.txt").write_text(out.stdout + out.stderr)
        check(out.returncode == 0, f"identity-eval ran ({out.stderr[-400:]})")
        check("verdict=NOT_EVALUATED" not in out.stdout, "every download was evaluated (a duplicated recording no longer breaks the evaluator)")
        for line in out.stdout.splitlines():
            if line.startswith(("DOWNLOAD", "IDENTITY_EVAL_SUMMARY")):
                note("EVAL " + line[:400])
        rows = [dict(re.findall(r'(\w+)=("[^"]*"|\[[^\]]*\]|\S+)', l)) for l in out.stdout.splitlines() if l.startswith("CANDIDATE")]
        failures = []
        for name, expect in EXPECT.items():
            mine = [r for r in rows if case_of(r["folder"].strip('"')) == name]
            adds = {r["target"] for r in mine if r["verdict"].startswith("ADD_")}
            note(f"POLICY case=\"{name}\" adds={sorted(adds)} " + " ".join(f"{r['key'].strip(chr(34))[:28]}->{r['verdict']}{r['reasons'] if r['verdict'] != 'NOT_MISSING' and not r['verdict'].startswith('ADD_') else ''}" for r in mine)[:1500])
            unsafe = adds & expect.get("never", set())
            if unsafe:
                failures.append(f"{name}: UNSAFE adds {sorted(unsafe)}")
            if expect["add"] is not None and adds != expect["add"]:
                failures.append(f"{name}: adds {sorted(adds)} != expected {sorted(expect['add'])}")
            if expect.get("verified") and not all(r["verdict"] in ("ADD_VERIFIED", "NOT_MISSING") for r in mine):
                failures.append(f"{name}: expected strict Verified files")
            if expect.get("bonus") and any(r["verdict"].startswith("ADD_") for r in mine if any(b in r["key"] for b in ("Hidden Frequency", "Afterglow"))):
                failures.append(f"{name}: a bonus track would be added")
        note("POLICY_EXPECTATION_FAILURES " + json.dumps(failures))
        check(not any("UNSAFE" in f for f in failures), "the proposed policy never adds a track in the unsafe cases (wrong IDs, remix, duplicate, bonus, absolute multi-disc)")
        check(not failures, "the proposed policy's shadow verdicts match every expected case")
        note("IDENTITY_EVAL_COMPLETE")
    finally:
        host.stop()


def main() -> int:
    if os.environ.get("GITHUB_ACTIONS") != "true" or os.environ.get("CI") != "true":
        raise RuntimeError("Disposable CI runner required.")
    bin_dir, plugin, seeder, evaluator = (Path(a).resolve(strict=True) for a in sys.argv[1:5])
    runner = Path(os.environ["RUNNER_TEMP"]).resolve()
    base = Path(tempfile.mkdtemp(prefix="crescendarr-identity-", dir=runner)).resolve()
    try:
        run(bin_dir, plugin, seeder, evaluator, base)
        return 0
    except Failure as failure:
        note(f"IDENTITY_EVAL_FAILED: {failure}")
        print(f"IDENTITY_EVAL_FAILED: {failure}", file=sys.stderr)
        return 1
    finally:
        (runner / "identity-eval-evidence.txt").write_text("\n".join(m17.EVIDENCE) + "\n", encoding="utf-8")
        summary = os.environ.get("GITHUB_STEP_SUMMARY")
        if summary:
            with open(summary, "a", encoding="utf-8") as handle:
                handle.write("### Identity evaluation (read-only)\n\n```\n" + "\n".join(m17.EVIDENCE[-80:]) + "\n```\n")


if __name__ == "__main__":
    sys.exit(main())
