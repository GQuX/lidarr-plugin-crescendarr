"""CI-ONLY test infrastructure: the runner's own kernel NFS server (nfsd) exporting fresh folders to 127.0.0.1, mounted
by the REAL Linux kernel NFS client as NFSv3 with the production mount options (hard, TCP, timeo=600, retrans=2).

Never part of the plugin. Exports only fresh folders under the runner temp folder, only to 127.0.0.1, and is torn down
(unfrozen, unmounted, unexported) even on failure. Requires passwordless sudo (GitHub-hosted runners).

Fault controls are deterministic and reversible:
  freeze()   every NFS packet on loopback port 2049 is DROPPED (both directions): the server stops answering, exactly
             like a hung NAS; a hard mount retries forever and callers block in the kernel
  thaw()     the rules are removed; the client's next retransmission succeeds
  restart()  the NFS server is restarted (a NAS service restart / reboot) while the mounts stay in place
"""
from __future__ import annotations

import os
import subprocess
import time
from pathlib import Path

OPTIONS = "vers=3,proto=tcp,hard,timeo=600,retrans=2"   # the production deployment's NFS options
EXPORTS = Path("/etc/exports.d/crescendarr-ci.exports")
RULES = (["INPUT", "-i", "lo", "-p", "tcp", "--dport", "2049", "-j", "DROP"],
         ["INPUT", "-i", "lo", "-p", "tcp", "--sport", "2049", "-j", "DROP"])


def sudo(*args: str, check: bool = True, timeout: float = 120) -> subprocess.CompletedProcess:
    return subprocess.run(["sudo", "-n", *args], check=check, capture_output=True, text=True, timeout=timeout)


def fstype(path: Path) -> str:
    return subprocess.run(["findmnt", "-n", "-o", "FSTYPE", "--target", str(path)], capture_output=True, text=True).stdout.strip()


class NfsServer:
    def __init__(self, exports: dict[str, Path]):
        self.exports = exports
        self.mounts: dict[str, Path] = {}
        self.frozen = False

    def start(self) -> None:
        lines = []
        for index, (name, path) in enumerate(sorted(self.exports.items())):
            path.mkdir(parents=True, exist_ok=True)
            os.chmod(path, 0o775)
            lines.append(f"{path} 127.0.0.1(rw,sync,no_subtree_check,no_root_squash,fsid={101 + index})")
        sudo("mkdir", "-p", str(EXPORTS.parent))
        subprocess.run(["sudo", "-n", "tee", str(EXPORTS)], input="\n".join(lines) + "\n", text=True, check=True, capture_output=True)
        sudo("systemctl", "restart", "nfs-kernel-server")
        sudo("exportfs", "-ra")
        limit = time.monotonic() + 60
        while time.monotonic() < limit:
            listed = subprocess.run(["showmount", "-e", "127.0.0.1"], capture_output=True, text=True).stdout
            if all(str(p) in listed for p in self.exports.values()):
                return
            time.sleep(1)
        raise RuntimeError("the NFS exports did not appear: " + sudo("exportfs", "-v", check=False).stdout)

    def mount(self, name: str, mountpoint: Path) -> None:
        mountpoint.mkdir(parents=True, exist_ok=True)
        sudo("mount", "-t", "nfs", "-o", OPTIONS, f"127.0.0.1:{self.exports[name]}", str(mountpoint))
        if fstype(mountpoint) != "nfs":
            raise RuntimeError(f"{mountpoint} is not an nfs mount after mount(8)")
        self.mounts[name] = mountpoint

    def freeze(self) -> None:
        for rule in RULES:
            sudo("iptables", "-I", *rule)
        self.frozen = True

    def thaw(self) -> None:
        for rule in RULES:
            while sudo("iptables", "-D", *rule, check=False).returncode == 0:
                pass
        self.frozen = False

    def restart(self) -> float:
        started = time.monotonic()
        sudo("systemctl", "restart", "nfs-kernel-server", timeout=300)
        return time.monotonic() - started

    def evidence(self) -> dict:
        mounts = [l for l in Path("/proc/mounts").read_text().splitlines() if any(str(m) in l for m in self.mounts.values())]
        return {
            "kernel": os.uname().release,
            "nfs_kernel_server": subprocess.run(["dpkg-query", "-W", "-f", "${Version}", "nfs-kernel-server"], capture_output=True, text=True).stdout,
            "nfs_common": subprocess.run(["dpkg-query", "-W", "-f", "${Version}", "nfs-common"], capture_output=True, text=True).stdout,
            "proc_mounts": mounts,
            "fstypes": {name: fstype(m) for name, m in self.mounts.items()},
        }

    def mount_options(self, name: str) -> set[str]:
        target = str(self.mounts[name])
        for line in Path("/proc/mounts").read_text().splitlines():
            fields = line.split()
            if len(fields) > 3 and fields[1] == target:
                return set(fields[3].split(","))
        return set()

    def teardown(self) -> None:
        self.thaw()
        for mountpoint in sorted(self.mounts.values(), key=lambda p: -len(str(p))):
            sudo("umount", "-l", str(mountpoint), check=False)
        sudo("rm", "-f", str(EXPORTS), check=False)
        sudo("exportfs", "-ra", check=False)
