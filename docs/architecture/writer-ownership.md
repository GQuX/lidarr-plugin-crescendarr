# Writer ownership: one writer, durable operations, conservative recovery (W1 + #72 integration)

**Status:** writer prototype design and draft implementation (integration draft PR #97). **Write-enabled Crescendarr stays NO-GO.** It builds on W1 (#92: an instance-bound journal identity, strict records and the operation index) and #72 (#93: the single-owner storage gate). It applies the #81 lessons: explicit initialize versus reopen, durable identity, unreadable is not empty, and no automatic clearance.

## Supported deployment (first writer beta)

- **One Lidarr host manages a library.** Multiple independent Lidarr hosts (or containers with separate AppData) managing the same library are **unsupported**.
- Lidarr's AppData must be **persistent local storage**. A network filesystem for AppData is refused.
- What protects against an unsupported second host is stated precisely in §3; it is not claimed as general cross-host exclusion.

## 1. What Lidarr itself guarantees (source-verified, Lidarr 3.1.6.5079 `CommandQueue.TryGet`)

- **In one process:** a queued command with `RequiresDiskAccess` never starts while another started command has `RequiresDiskAccess`; the check runs under the queue's lock. Every Crescendarr writer command sets it, so in-process writer commands are **serialized**.
- **Not guaranteed:**
  - exclusion across processes, containers or hosts (the queue is in memory);
  - exclusion across restarts (an interrupted command becomes `Orphaned`);
  - a command stuck in a kernel wait stays `Started` **indefinitely**, which also blocks every other disk-access command, including stock Lidarr's own.
- **Conclusion:** `RequiresDiskAccess` is one layer, not the writer contract.

## 2. The writer reservation (liveness on the supported host)

An exclusive OS lock on **`<AppData>/crescendarr-writer/writer.lock`**, held for the whole duration of every mutation-capable command: import, cycle, recovery, propose, approve (with `register-placed`, `link-placed-row`, `salvage-lyrics` and `resolve`), and journal re-initialization. Every journal step re-verifies it.

| Review item | Conclusion and mechanism |
|---|---|
| SMB/CIFS flock semantics | **Avoided.** The first draft put the lock on the library share (`<root>/crescendarr/writer.lock`); flock on Linux CIFS depends on mount options and server support, and acquiring or releasing it could block on a frozen NAS. The lock now lives on **local AppData** |
| Disabled .NET file locking | .NET implements `FileShare.None` on Unix with advisory `flock`. If `DOTNET_SYSTEM_IO_DISABLEFILELOCKING` or the `System.IO.DisableFileLocking` switch is set, the reservation is **refused** (spec: child process with the variable set) |
| Lock-file removal or replacement while held | Detected through the held descriptor: `/proc/self/fd/N` resolves to `… (deleted)` (or another path) once the file is unlinked or replaced. The reservation becomes **invalid** and every journal step stops without writing (specs: removal; replacement by a new file at the same path) |
| Mount disappearance or substitution | AppData is local; the library and journal are covered by W1 (Lost or Unreadable blocks) and the #72 gate |
| Simultaneous first initialization from different instances | **Closed by W1, not by the lock** (separate AppData means separate locks). Each AppData holds an `instance.json`; the journal identity records the instance that created it and is created with an atomic no-overwrite move; only that instance may complete initialization or reopen it. Spec: 25 thread rounds and 5 two-process rounds, exactly one owner every time. Without the rule, round 0 already produced two owners |
| Journal and AppData loss | A journal loss is Lost or Unreadable (blocks). An AppData loss gives a new instance identity, so the journal "belongs to another Lidarr instance": blocked, and adoptable only by the explicit, attested, state-bound re-initialization |
| Lock acquisition or release blocking | Local AppData only; acquisition is non-blocking (`FileShare.None` fails immediately when held) |
| Path validation before reservation writes | Before anything is created: AppData must be a fully qualified plain directory; the `crescendarr-writer` folder must not be reached through a link; the filesystem type (from `/proc/self/mountinfo`) must not be network or unknown; the lock path must be a regular file or absent |

The lock is released by the OS when its process ends. **It is never the durable record.**

## 3. The contract

| Requirement | Mechanism |
|---|---|
| Ownership reserved **before** mutation | The reservation is taken first by every mutation-capable command, and re-verified before every journal step |
| At most **one** active writer | In-process: Lidarr's disk-access queue plus the reservation's in-process owner. Between processes on the host: the AppData lock (two-process spec). A second instance or host with its own AppData: W1's instance-bound identity refuses it (it cannot reopen, adopt or initialize the journal). This is **not** a claim of general cross-host locking: two hosts sharing one AppData is unsupported |
| Durable operation identity and recovery state | W1: the journal identity, strict operation records, and the operation index (recorded before any destructive step, re-ensured at the start of every journal run) |
| No second writer while an earlier operation is blocked or unresolved | A new import is refused while **any** operation (any album) is unresolved: Active, OperatorApprovalRequired, StorageUnavailable, or RequiresReview without a **valid** resolution. This is **durable**: it holds regardless of who holds the lock, after restarts and after a crash |
| No clearance because a deadline expired | The #72 gate turns an unanswered probe into a **latch**; the operation records StorageUnavailable. Nothing is retried or abandoned on a timer |
| No clearance because another Lidarr instance started | The lock dies with its process, but the journal still shows the unresolved operation. Only recovery (hash-proven) or an attested operator resolution clears it |
| Journal loss blocks new operations | W1, re-checked before every journal step |
| Recovery and operator actions obey the same contract | Same reservation, same latch, same journal admission |

## 4. The native importer stays synchronous

- Stock `ImportApprovedTracks.Import` runs on the command thread under the reservation. It is never aborted, cancelled or retried in the background.
- If it blocks in the kernel (#72), the command does not return and ownership is retained: an acceptable **safety** outcome.
- **Responsiveness** (the pre-step storage gate) and **mutation safety** (the reservation and journal) are separate properties. A probe that answered promises nothing about the next call.

## 5. Open

- The #72 matrix results (#97 CI): completed for the four boundaries and four stop actions; the different-album and LinuxServer.io container stop/restart cases follow in this PR.
- A stuck command holds Lidarr's disk-access slot, so stock Lidarr's own disk work waits too. This belongs in operator documentation.
