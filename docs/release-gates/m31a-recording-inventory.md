# M31a: read-only recording-first inventory (draft)

**Contract:** [M31 design, revision 2](../architecture/m31-recording-first-deduplication.md) (PR #73). This milestone is audit-only and recommendation-only. Nothing is unmonitored, deleted, moved, linked, retagged or imported. Write-enabled stays **NO-GO**, and #72 is still open.

## What it does

`CrescendarrRecordingInventory` is an audit-build command, separate from the download-audit cycle. It runs about 10 minutes after Lidarr starts, then every 24 h, or on demand through the stock command API. It works in two phases:
1. **Database phase:** read-only stock calls (`GetAllArtists`, `GetAllAlbums`, `GetAllReleases`, `GetTracksByReleases`, `GetFilesByArtist`, lyric `GetFilesByArtist`, `GetTracksByFileId`). It groups recordings by MusicBrainz recording ID, joining merged IDs.
2. **Bounded storage phase:** a stat-only probe, run only for copies of recordings with two or more files.
   - It uses **one** dedicated worker thread.
   - Each probe gets 2 s, the whole phase 60 s, and the budget is 2,000 stats.
   - The library root folder is probed first.
   - A frozen call latches the worker as stuck: later probes answer "unknown" at once, and no second thread is ever started.
   - Unknown storage is never read as missing or empty.
   - On kernel CIFS a `stat` can be served from the client's attribute cache (`actimeo`, 1 s by default). `Available` is therefore what the kernel reported, not proof that the server just answered. A run started right after the server was frozen was answered from that cache in CI. Anything that later acts must re-verify.

## Outputs

All three files are under `<AppData>/crescendarr-audit/recordings/`:

| File | Contents |
|---|---|
| `inventory.json` | Full findings |
| `inventory.md` | Readable summary |
| `inventory-redacted.json` | Counts and reason codes only: no names, paths or IDs |

Every finding carries three separate axes:

| Axis | Values in M31a |
|---|---|
| **Catalog redundancy** | `CatalogRedundantWithCopies`, `CatalogRedundantCatalogOnly`, `ContainsExclusive`, `HoldsPreferredCopy`, `CatalogUnknown` |
| **Audio identity** | `NotRead` (always, in M31a) |
| **Action eligibility** | `NotEligible` (always), with the blocking reasons |

The output also includes:
- edition overlaps, such as a standard edition fully contained in a deluxe edition;
- version neighbours, flagged for catalog review when their lengths are within 3 s;
- four space figures, kept apart: theoretical, blocked while monitored, verified actionable (**0** in M31a, with the reason) and undecided.

## Tests

| Layer | Evidence |
|---|---|
| **Core specs** | Q01–Q22: the Cars, Police, Nirvana, Duran Duran and Radiohead (KID A MNESIA) shapes, B-sides, EPs, preferred-owner order, storage states, profiles, Unknown quality, shared and multi-recording files, merged IDs, lyrics, catalog-only, determinism, masterings, neighbours, never-eligible and separated space. Scale: 50,000 tracks in under 1 s. |
| **Disk specs** | The bounded probe: an unreachable root, a frozen call (returns within its deadline, latches stuck, one thread, recovers), the stat budget and the total deadline, and real file states |
| **Native Lidarr** (pinned source) | One stock `DetachTrackFile` on a file shared by an album track and a single track unlinks **both**, which pins design §4. The real `ProfileRanking` is checked against stock's comparer (Unknown and out-of-profile qualities are never ranked), and the inventory engine runs inside Lidarr's test project. |
| **M25 lane `recording-inventory`** | Real stock daemon, seeder scenario `three-recordings`. It asserts every verdict, the preferred copies (the compilation FLAC owns R1), the space figures, NotRead/NotEligible, the edition overlap, and a redacted file with no names. An unreadable artist folder gives undecided, never redundant. The library, database and settings are identical before and after. |
| **M25 lane `recording-inventory-cifs`** | The same assertions on a **kernel CIFS** share. With every `smbd` SIGSTOPped, the command completes within its bounds and nothing is redundant or reclaimable. After SIGCONT the inventory recovers. |
| **Boundary** | `core.yml` fails if the writer, planner, journal, registry, domain, inventory or policy code references the recording inventory or the probe. `audit-scan` passes on the audit DLL. |

## Not done here (later milestones)

- **M31b:** file-content evidence (tag headers, local fingerprints), opt-in.
- **M31c:** action lists in Markdown, JSON and CSV.
- **Not yet linked:** incoming-download upgrade candidates are not yet tied to recording groups.
