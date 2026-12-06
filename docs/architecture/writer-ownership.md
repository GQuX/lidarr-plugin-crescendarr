# Writer ownership: one writer, durable operations, conservative recovery (W1 + #72 integration)

**Status:** writer prototype design and draft implementation (integration draft PR). **Write-enabled Crescendarr stays NO-GO.** It builds on W1 (#92: the journal store's identity, strict records and the operation index) and #72 (#93: the storage gate). It applies the #81 lessons: explicit initialize versus reopen, durable identity, unreadable is not empty, and no automatic clearance.

## 1. What Lidarr itself guarantees (source-verified, Lidarr 3.1.6.5079 `CommandQueue.TryGet`)

- **In one process:** a queued command with `RequiresDiskAccess` never starts while another started command has `RequiresDiskAccess`; the check runs under the queue's lock. Every Crescendarr writer command sets it (plan, import, cycle, recover, status, propose, approve, reinitialize), so in-process writer commands are **serialized**.
- **Not guaranteed:**
  - exclusion across processes, containers or hosts (the queue is in memory);
  - exclusion across restarts (an interrupted command is marked `Orphaned` and never resumed);
  - a command stuck in a kernel wait stays `Started` **indefinitely**, which also blocks every other disk-access command, including stock Lidarr's own.
- **Conclusion:** `RequiresDiskAccess` alone is not the writer contract. It is one layer.

## 2. The contract

| Requirement | Mechanism |
|---|---|
| Ownership reserved **before** mutation | Every mutation-capable command takes the **writer reservation** first (`WriterReservation`, an exclusive OS lock on `<root>/crescendarr/writer.lock`, held for the whole command): import, cycle, recovery, propose, approve (with `register-placed`, `link-placed-row`, `salvage-lyrics` and `resolve`), and journal re-initialization |
| At most **one** active writer globally | In-process: Lidarr's disk-access queue, plus the reservation's in-process owner. Across processes on one host: the OS lock (proven by a two-process spec). A second host on the same library with its own AppData: W1 blocks it (operations present but no matching marker → Unreadable) |
| Durable operation identity and recovery state | W1: the journal store identity, strict operation records, and the operation index (recorded before any destructive step, re-ensured at the start of every journal run, including recovery and approvals) |
| No second writer while an earlier operation is blocked or unresolved | A new import is refused while **any** operation (any album) is unresolved: Active, OperatorApprovalRequired, StorageUnavailable or RequiresReview without a **valid** resolution. Recovery and operator actions act only on existing operations |
| No clearance because a deadline expired | The #72 storage gate turns an unanswered probe into a **latch**, which refuses every writer action until that probe returns. The operation's journal records StorageUnavailable (durable). Nothing is retried or abandoned on a timer |
| No clearance because another Lidarr instance started | The OS lock dies with its process, but it is never the record: the journal still shows the unresolved operation, which blocks every new operation for whoever holds the lock next. Only recovery (hash-proven) or an attested operator resolution clears it |
| Journal loss blocks new operations | W1: Lost or Unreadable blocks every command, and is re-checked before every journal step; a run stops without writing |
| Recovery and operator actions obey the same contract | Same reservation, same latch, same journal admission (`Reserve` → `Admit`) |

## 3. The native importer stays synchronous

- Stock `ImportApprovedTracks.Import` runs on the command thread under the reservation. It is never aborted, cancelled or retried in the background.
- If it blocks in the kernel (#72), the command does not return. The reservation stays held, and Lidarr's queue keeps every other disk-access command waiting. That is an acceptable **safety** outcome: no second writer can run.
- After the process is killed or restarted, the journal makes recovery conservative.
- **Responsiveness** (the pre-step storage gate returning StorageUnavailable while frozen) and **mutation safety** (the reservation and journal) are separate properties. A probe that answered promises nothing about the next call.

## 4. Known limits and open work

- **Cross-host locking on SMB/CIFS** is not relied upon; flock semantics depend on the mount. A second host is stopped by W1's marker check instead. Two Lidarr processes sharing one AppData on different hosts is unsupported.
- **A stuck command holds Lidarr's disk-access slot,** so stock Lidarr's own imports and rescans wait as well. Operator guidance: a frozen NAS can stall Lidarr's disk work until it returns.
- The #72 matrix extensions (freeze after a successful probe, inside native I/O, during lyric relink, during completion, container stop, journal loss during a stall, a different album while unresolved, concurrent manual and automatic commands) are listed in the #93 plan and are not all covered yet.
