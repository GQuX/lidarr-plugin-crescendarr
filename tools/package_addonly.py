#!/usr/bin/env python3
"""Package ONLY the guarded manual Add-only DLL for stock Lidarr's GitHub URL installer (docs/release-gates/addonly-beta.md).

The caller MUST first run `tools/audit-scan <DLL> --profile=addonly` on the SAME DLL and pass its report: the packager
refuses unless the report says ADDONLY_SCAN_OK for exactly this file (SHA-256). Defense in depth: the audit build and the
full experimental writer are refused by marker. Deterministic: fixed timestamps and attributes; two runs are
byte-identical. Nothing is tagged or published here.

Usage: package_addonly.py <ADDONLY-DLL> <scan-report.txt> <version e.g. 0.26.0-addonly-beta.1> <output-dir>
"""
from __future__ import annotations

import hashlib
import re
import sys
import zipfile
from pathlib import Path

ZIP_EPOCH = (1980, 1, 1, 0, 0, 0)
DLL = "Lidarr.Plugin.Crescendarr.dll"


def make_package(dll: Path, report: Path, version: str, dest: Path) -> Path:
    if not re.fullmatch(r"\d+\.\d+\.\d+-addonly-beta\.\d+", version):
        raise ValueError("refusing a version label that is not an Add-only beta")
    if dll.name != DLL or not dll.is_file():
        raise ValueError(f"expected the exact pre-scanned Add-only DLL named {DLL}")
    data = dll.read_bytes()
    if not data.startswith(b"MZ"):
        raise ValueError("expected a compiled .NET assembly")
    digest = hashlib.sha256(data).hexdigest()
    text = report.read_text(encoding="utf-8", errors="replace")
    if f"ADDONLY_SCANNED sha256={digest}" not in text or "ADDONLY_SCAN_OK" not in text or "VIOLATION" in text:
        raise ValueError("the scan report is not an ADDONLY_SCAN_OK report for exactly this DLL; refusing to package")
    utf16 = lambda s: s.encode("utf-16-le")  # noqa: E731 - user strings are UTF-16 in the #US heap
    if utf16("guarded manual Add-only") not in data:
        raise ValueError("Add-only build marker missing; refusing to package")
    if b"CrescendarrAuditCycleCommand" in data or b"AuditBarrier" in data:
        raise ValueError("audit-only build detected; refusing to package it as Add-only")
    if b"GuardedAuto" in data or b"RunSalvage" in data and b"salvage-lyrics" in data:
        raise ValueError("full experimental writer detected; refusing to package")
    dest.mkdir(parents=True, exist_ok=True)
    path = dest / f"Crescendarr-v{version}.net8.0.zip"
    with zipfile.ZipFile(path, "w") as archive:
        info = zipfile.ZipInfo(DLL, ZIP_EPOCH)
        info.compress_type = zipfile.ZIP_DEFLATED
        info.create_system = 3
        info.external_attr = 0o644 << 16
        archive.writestr(info, data, compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
    zip_digest = hashlib.sha256(path.read_bytes()).hexdigest()
    (dest / (path.name + ".sha256")).write_text(f"{zip_digest}  {path.name}\n", encoding="ascii")
    print(f"ADDONLY_INSTALLER_ZIP {path.name} sha256={zip_digest} dll_sha256={digest}")
    return path


def main() -> int:
    if len(sys.argv) != 5:
        print(__doc__, file=sys.stderr)
        return 2
    make_package(Path(sys.argv[1]).resolve(strict=True), Path(sys.argv[2]).resolve(strict=True), sys.argv[3], Path(sys.argv[4]).resolve())
    return 0


if __name__ == "__main__":
    sys.exit(main())
