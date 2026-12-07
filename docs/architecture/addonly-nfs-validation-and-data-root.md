# Guarded Add-only on NFSv3: validation results and data-root placement

Status: **decided, option B** (owner, 2026-12-07). No code change, no new release, no path-confinement refactor. Nothing here changes a safety requirement.

## 1. Deployment it mirrors

- LinuxServer.io Lidarr 3.1.6.5079-ls49 with AppData on persistent local ext4.
- The library is on one NAS mount (`/mnt/nas-hdd/media/music`). Completed SABnzbd downloads are on a second mount (`/mnt/nas-nvme/usenet-downloads`).
- Both mounts use NFSv3 with `hard,proto=tcp,timeo=600,retrans=2`, and the library is writable by UID/GID 1000.

## 2. What was tested

- **Workflow:** `.github/workflows/addonly-nfs.yml` with `tools/experiments/run_addonly_nfs.py` and `nfs_fixture.py`.
- **Storage:**
  - The runner's own kernel nfsd exports two separate folders. The kernel client mounts them with exactly those options.
  - AppData is local ext4.
  - The official SHA-256-pinned Lidarr 3.1.6.5079 runs the Add-only flavor under its release guard.
- **Faults (real kernel behaviour, not simulated):**
  - Freeze: every packet to and from the NFS server is dropped.
  - Thaw: the rules are removed.
  - Server restart: `systemctl restart nfs-kernel-server`.
- **Layouts:**
  - **nas-journal:** the data root is on the library share (`<share>/media`), so journal and staging are on NFS. This is the only persistent data root the current release guard allows for this deployment.
  - **local-journal:** the data root is on local storage and the library share is mounted *inside* it. Journal and staging are local, and library paths are unchanged (option B below).
- **Lanes, run in both layouts:**
  - The m18 Add-only baseline: refusals, the add, rescan stability and stale replay.
  - Interrupted-import recovery: SIGKILL after the first of two additions, restart, recovery.
  - An NFS server restart during stock's native import.
  - The NAS freeze matrix: four boundaries of a two-addition operation, each followed by either resume, or SIGKILL while frozen then restart, then recovery. The boundaries are after-gate-1, before-native-1, after-native-1 and before-native-2.
- **Every lane checks:**
  - nothing reports Completed while frozen;
  - at most one operation exists;
  - no existing library file changes, and existing lyrics are unchanged;
  - the final state is honest;
  - on Completed, exactly the two incoming files are added, byte-identical, with no stray file (no partial copy, no `.nfs` silly-rename).

## 3. Results

Run 47735938822 at commit f06bc26: **22 of 22 lanes passed.**

| | nas-journal | local-journal |
|---|---|---|
| Baseline Add-only | Completed (added 1, kept 2, nothing replaced or recycled, rescan stable) | same |
| Interrupted import, recovery after restart | Completed (2/2) | Completed (2/2) |
| NFS server restart during the native import | Completed (2/2) without recovery | same |
| Freeze, then resume (4 boundaries) | 4/4 Completed (2/2), existing files unchanged | 4/4 Completed (2/2), existing files unchanged |
| Freeze, then SIGKILL, restart (4 boundaries) | 4/4 Completed after recovery | 4/4 Completed after recovery |

**Observations:**

1. **The freeze overlaps stock's own import.**
   - At `before-native-*`, Lidarr threads were blocked in `openat` and `statfs` in `rpc_wait_bit_killable`, and stock's import had not returned.
   - Nothing reported Completed while frozen, and no second operation was published, even with a duplicate import queued.
2. **NFS waits are killable.**
   - SIGKILL ended the frozen process immediately in all 8 kill lanes.
   - This differs from CIFS (#72), where a process blocked inside the share may not die until the server answers.
   - #72's residual risk therefore narrows for NFSv3: the frozen import cannot be killed into completion, but a stop or kill takes effect.
   - The import itself still waits for the NAS for as long as the NAS is frozen.
3. **Recovery after the NAS returns:**
   - Frozen operations resumed within 5–10 s after the NAS answered.
   - Every killed operation was completed by recovery.
   - No lane needed operator approval or ended in review.
4. **The layouts differ only while the NAS is frozen:**
   - With the journal local, the per-step storage probe detected the frozen NAS after the first addition. It recorded `StorageUnavailable` durably and released the command. The album stayed blocked, and recovery completed it afterwards.
   - With the journal on the NAS, the same step simply waited for the NAS (journal writes are on the frozen share), then finished by itself.
   - Both are safe. The local journal gives an explicit record and a free command thread during an outage.
5. **Cross-filesystem staging is fine.** With local staging, stock's move from staging to the NFS library is a copy plus delete. It left no partial or stray file in any lane.
6. **Lock grace period.**
   - After every NFS server start, NFSv3 lock requests are held for the lock manager's grace period (Linux default 90 s; NAS-specific).
   - .NET locks the files it opens, so Lidarr's file operations on the share stall that long after a NAS reboot.
   - This is stock NFS behaviour, not Crescendarr's. The test server uses 10 s.

**Limits of this evidence:** see section 6.

## 4. Data-root placement options

The data root holds `<data root>/crescendarr`: the journal and the staged copies of the tracks being added (deleted on Completed). The current release guard requires the data root to contain the library root.

For `/mnt/nas-hdd/media/music`, the only containing directories are:
- `/mnt/nas-hdd/media` and `/mnt/nas-hdd`, which are on the NAS;
- `/mnt` and `/`, which are the container's ephemeral overlay. These are not persistent: the journal would be lost on container re-creation, and the writer would then block until the store is explicitly re-initialized.

**A. Data root on the NAS (current design, no change).** For example `/mnt/nas-hdd/media`.
- Validated above (nas-journal).
- The journal shares the library's failure domain. During an outage the operation waits rather than recording the outage.

**B. Nested bind mount: data root local, no code change.**
- Bind a persistent local SSD folder at container `/mnt`, and keep the NAS at `/mnt/nas-hdd` (nested). For example:
  ```yaml
  volumes:
    - /srv/ssd/crescendarr-mnt:/mnt              # local, persistent (new)
    - /mnt/nas-hdd:/mnt/nas-hdd                  # NAS library, unchanged path
    - /mnt/nas-nvme:/mnt/nas-nvme                # completed downloads, unchanged path
  ```
- Data root `/mnt`, library root `/mnt/nas-hdd/media/music`. Journal and staging land in `/srv/ssd/crescendarr-mnt/crescendarr`.
- Lidarr's root folder and every track path stay identical.
- Validated above (local-journal).
- Caveats:
  - It is a change to the production container definition (owner's decision).
  - The host folder must be on persistent local storage.
  - Nothing else in the container should rely on `/mnt` beyond the two NAS mounts.

**C. Decouple the data root from the library root (code change).**
- Allow any absolute data root on an allow-listed persistent local filesystem, for example `/config/crescendarr-data`, independent of the library root.
- The data root is today the confinement anchor for library paths as well as for journal and staging: about 20 sites in `Executors.cs`, plus `PathSafety`, `RequireHostConfined` and the release guard. All of them would move to a separate library anchor recorded in each operation.
- That is a safety-relevant refactor of the confinement checks. It needs the full Add-only validation and a new release.
- Its only practical gain over B is not having to change the container mounts.

**Applies to all options:** the AppData marker binds the journal store to its data root. Changing the data root after first use blocks the writer until the store is explicitly re-initialized. Choose the layout before Add-only is first enabled.

## 5. Recommendation

- **Use option B if the container definition can change.** It moves the journal and staging to local SSD with no code change and is validated on real NFSv3.
- **Option A is also validated and safe**, if the mounts must stay as they are.
- **Do not start option C** unless B is operationally unacceptable. It changes confinement code for a convenience B already provides.

## 6. Limitations of the NFS validation

The results above hold for what was tested, not beyond it.

- **Server:**
  - The NFS server is the CI runner's own Linux kernel nfsd on loopback (`127.0.0.1`), not the production NAS appliance or its firmware.
  - The production NAS's export options (`sync` or `async`, squashing), lock manager and grace period were not observed.
  - The test server uses `sync` exports and a 10 s lock grace period. Linux defaults to 90 s, and a NAS may use longer.
- **Faults:**
  - The faults are a full freeze (all traffic dropped) for about 90 s, and a clean server restart.
  - Not covered:
    - longer outages (hours);
    - partial network loss or packet reordering;
    - a NAS power loss with lost unflushed writes;
    - stale file handles from an export being re-created;
    - the mount disappearing;
    - client reboots.
- **Host:**
  - One kernel and NFS client (Ubuntu 24.04 runner, kernel 7.0, nfs-utils 2.6.4) runs Lidarr directly.
  - The LinuxServer.io container (ls49) and its bind-mount propagation were not combined with NFS in these lanes. Nested bind mounts are a Docker mount detail, not tested here.
- **Data:**
  - The data is synthetic: one artist, one or two albums, and two additions per operation.
  - Large libraries, large files and concurrent stock activity (refreshes, other imports) during a freeze were not exercised.
- **Identity:** NFSv3 with AUTH_SYS and the runner's UID. The production UID/GID 1000 mapping was not reproduced.
- **#72:** the import still waits for as long as the NAS is frozen. NFS showed that stop and kill take effect, but #72's residual risk stays documented and the issue stays open.

