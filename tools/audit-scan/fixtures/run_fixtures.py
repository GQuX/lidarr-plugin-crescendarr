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
    "COMPLIANT": (0, "PROCESS_SITE NzbDrone.Core.Plugins.Crescendarr.FpcalcRunner::Launch (the only allowed process site"),
    "CALLER_ALLOWED": (0, "FPCALC_CALLERS 1: NzbDrone.Core.Plugins.Crescendarr.CrescendarrFingerprintScanExecutor::Run"),
    "OUTSIDE_SITE": (1, "outside the single allowed process site"),
    "STATIC_START": (1, "calls the static Process.Start"),
    "ARGUMENTS_STRING": (1, "sets ProcessStartInfo.Arguments"),
    "CTOR_STRING": (1, "uses a ProcessStartInfo(string...) constructor"),
    "SHELL_TRUE": (1, "sets UseShellExecute to something other than a constant false"),
    "SHELL_VARIABLE": (1, "sets UseShellExecute to something other than a constant false"),
    "MISSING_ENVIRONMENT": (1, "never calls System.Diagnostics.ProcessStartInfo::get_Environment"),
    "MISSING_KILL": (1, "never calls System.Diagnostics.Process::Kill"),
    "PINVOKE": (1, "declares P/Invoke NzbDrone.Core.Plugins.Crescendarr.Native::Fork"),
    "LIBRARY_IMPORT": (1, "declares P/Invoke"),
    "NATIVE_LIBRARY": (1, "System.Runtime.InteropServices.NativeLibrary::Load"),
    "FUNCTION_POINTER": (1, "uses calli"),
    "REFLECTION": (1, "System.Activator::CreateInstance"),
    "ASSEMBLY_LOAD": (1, "System.Reflection.Assembly::LoadFrom"),
    "SHELL_LITERAL": (1, "string literal names '/bin/sh'"),
    "CALLER_INVENTORY": (1, "only the manual fingerprint-scan handler may start fpcalc"),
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
            if line.startswith(("VIOLATION", "PROCESS_SITE", "FPCALC_CALLERS", "AUDIT_SCAN")):
                print("    " + line)
        if not ok:
            print(f"    missing: {expected_text}")
            failures += 1
    print("FIXTURES_PASSED" if failures == 0 else f"FIXTURES_FAILED {failures}")
    return 0 if failures == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
