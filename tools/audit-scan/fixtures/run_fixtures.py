#!/usr/bin/env python3
"""M31b-2a: build each fixture case and assert the audit scanner's verdict (reject violations, accept compliant cases).

Usage: run_fixtures.py <scanner.dll> <workdir>
"""
from __future__ import annotations

import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
# case -> (expected exit code, text that must appear in the scanner output)
CASES = {
    "COMPLIANT": (0, "FPCALC_REACHABLE_FROM 0"),
    "CALLER_ALLOWED": (0, "FPCALC_CALLERS 2: NzbDrone.Core.Plugins.Crescendarr.CrescendarrFingerprintScanExecutor::Execute, NzbDrone.Core.Plugins.Crescendarr.CrescendarrFingerprintScanExecutor::Run"),
    "OUTSIDE_SITE": (1, "outside the single allowed process site"),
    "STATIC_START": (1, "calls the static Process.Start"),
    "ARGUMENTS_STRING": (1, "sets ProcessStartInfo.Arguments"),
    "CTOR_STRING": (1, "uses a ProcessStartInfo(string...) constructor"),
    "SHELL_TRUE": (1, "sets UseShellExecute to something other than a constant false"),
    "SHELL_VARIABLE": (1, "sets UseShellExecute to something other than a constant false"),
    "MISSING_ENVIRONMENT": (1, "never clears the child environment"),
    "ENV_NOT_CLEARED": (1, "never clears the child environment"),
    "MISSING_KILL": (1, "never kills the whole process tree"),
    "KILL_NO_TREE": (1, "calls Kill without entireProcessTree: true"),
    "KILL_FALSE": (1, "calls Kill without entireProcessTree: true"),
    "MISSING_WAIT": (1, "never waits for termination with a bound"),
    "UNBOUNDED_WAIT": (1, "calls the unbounded WaitForExit()"),
    "MISSING_PRIORITY": (1, "never calls System.Diagnostics.Process::set_PriorityClass"),
    "CALLER_INDIRECT": (1, "CrescendarrRecordingInventoryExecutor::Execute can reach FpcalcRunner or other manual-only scan machinery indirectly"),
    "HANDLER_INTERFACE": (1, "the manual fingerprint-scan handler implements NzbDrone.Core.Plugins.Crescendarr.IScanEntry"),
    "LOCATOR_CTOR": (1, "SneakyLocator::Anywhere constructs NzbDrone.Core.Plugins.Crescendarr.FpcalcLocator outside its factory"),
    "VALIDATED_CTOR": (1, "SneakyValidated::Forge constructs NzbDrone.Core.Plugins.Crescendarr.ValidatedExecutable outside its factory"),
    "PINVOKE": (1, "declares P/Invoke NzbDrone.Core.Plugins.Crescendarr.Native::Fork"),
    "LIBRARY_IMPORT": (1, "declares P/Invoke"),
    "NATIVE_LIBRARY": (1, "System.Runtime.InteropServices.NativeLibrary::Load"),
    "FUNCTION_POINTER": (1, "uses calli"),
    "REFLECTION": (1, "System.Activator::CreateInstance"),
    "ASSEMBLY_LOAD": (1, "System.Reflection.Assembly::LoadFrom"),
    "SHELL_LITERAL": (1, "string literal names '/bin/sh'"),
    "CALLER_INVENTORY": (1, "only the manual fingerprint-scan handler may start fpcalc"),
    "SCHEDULED_REACHES_STAGER": (1, "CrescendarrRecordingInventoryExecutor::Execute can reach FpcalcRunner or other manual-only scan machinery"),
    "STORE_BARRIER_MISSING": (1, "FileSlotStore::WriteRecord mutates the filesystem without calling AuditBarrier.RequireStatePath"),
    "STORE_MUTATOR_OUTSIDE": (1, "FileSlotStore::Read calls filesystem mutator System.IO.File::Delete outside the barrier-protected sites"),
}


def main() -> int:
    scanner, work = sys.argv[1], Path(sys.argv[2])
    failures = 0
    for case, (expected_exit, expected_text) in CASES.items():
        out = work / case
        build = subprocess.run(["dotnet", "build", str(HERE / "Crescendarr.AuditScan.Fixtures.csproj"), "-c", "Release", "--nologo", "-v", "q",
                                f"-p:FixtureCase={case}", "-o", str(out)], capture_output=True, text=True)
        if build.returncode != 0:
            print(f"FIXTURE_BUILD_FAILED {case}\n{build.stdout[-2000:]}{build.stderr[-2000:]}")
            failures += 1
            continue
        scan = subprocess.run(["dotnet", scanner, str(out / "Crescendarr.AuditScan.Fixtures.dll")], capture_output=True, text=True)
        ok = scan.returncode == expected_exit and expected_text in scan.stdout
        print(f"{'FIXTURE_OK' if ok else 'FIXTURE_WRONG'} {case}: exit {scan.returncode} (expected {expected_exit})")
        for line in scan.stdout.splitlines():
            if line.startswith(("VIOLATION", "PROCESS_SITE", "FPCALC_", "AUDIT_SCAN")):
                print("    " + line)
        if not ok:
            print(f"    missing: {expected_text}")
            failures += 1
    print("FIXTURES_PASSED" if failures == 0 else f"FIXTURES_FAILED {failures}")
    return 0 if failures == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
