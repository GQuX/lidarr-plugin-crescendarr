#!/usr/bin/env python3
"""M31b-2 RESEARCH: read the FFmpeg build configuration embedded in an fpcalc binary WITHOUT executing it (works for
arm64/arm binaries on an x64 host). Reports network support, enabled protocols and demuxers.

Usage: fpcalc_static_config.py <fpcalc> [<label>]   -> one JSON line
"""
import hashlib
import json
import re
import sys

data = open(sys.argv[1], "rb").read()
match = re.search(rb"--disable-shared[\x20-\x7e]{40,8000}", data) or re.search(rb"--prefix[\x20-\x7e]{40,8000}", data)
config = match.group().decode() if match else ""
flags = config.split()
protocols = sorted(f.split("=", 1)[1] for f in flags if f.startswith("--enable-protocol="))
demuxers = sorted(f.split("=", 1)[1] for f in flags if f.startswith("--enable-demuxer="))
print(json.dumps({
    "label": sys.argv[2] if len(sys.argv) > 2 else sys.argv[1],
    "sha256": hashlib.sha256(data).hexdigest(),
    "configFound": bool(config),
    "networkDisabled": "--disable-network" in flags,
    "allProtocolsDisabledThenAllowlisted": "--disable-protocols" in flags,
    "protocols": protocols,
    "allDemuxersDisabledThenAllowlisted": "--disable-demuxers" in flags,
    "demuxers": demuxers,
    "lavfVersion": (re.search(rb"Lavf[0-9.]+", data).group().decode() if re.search(rb"Lavf[0-9.]+", data) else None),
}))
