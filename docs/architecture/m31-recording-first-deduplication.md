# M31: recording-first library deduplication and cross-release matching (design for review)

**Status:** design reviewed by the operator, with §13 decisions applied (revision 2). M31a is implemented separately in its own draft PR; this document stays the contract. No production, monitoring or library change is made, and the published `v0.25.0-audit-beta.1` is unchanged. Write-enabled Crescendarr stays **NO-GO**, and issue #72 (stalled recovery on a frozen SMB share) remains part of any future write assessment.

**Operator policy (target behaviour, configurable for others):** keep **one preferred physical copy per MusicBrainz Recording ID**, including remasters filed under that recording. Album, single, EP, compilation, deluxe, vinyl and digital *appearances* do not justify extra copies. **Different recordings stay separate:** live performances, remixes, demos, alternate takes and materially different edits.

---

## 1. Summary and recommendation

1. **Recording IDs work well as the unit for this policy, and title/duration does not.** MusicBrainz reuses one recording ID across remasters and reissues:
   - The Cars' studio "Just What I Needed" (`377add36…`) is on **215** releases.
   - All 10 recordings on disc 1 of *KID A MNESIA* (2021) are the **same IDs** as the 2000 *Kid A*.

   The same catalogue also shows why titles cannot be trusted:
   - **Duran Duran:** 109 recordings are titled "Hungry Like the Wolf", most without disambiguation, from 3:03 to 7:27.
   - **The Cars:** four or more undisambiguated "Just What I Needed" recordings sit within ±2 s of each other, each on 1–3 releases.

   These are catalogue duplicates *or* genuinely different edits, and nothing short of evidence can tell which.
2. **Stock Lidarr 3.1.6.5079 cannot safely keep one physical file shared by several releases' tracks.** It can *store* that state: `Tracks.TrackFileId` may repeat across albums, as characterised in M15. But its own operations break it:
   - an upgrade on **either** release deletes the shared file;
   - `DetachTrackFile` then unlinks **every** track that pointed at it;
   - shared files are never retagged.

   The full matrix is in §4.
3. **Recommended path.** Do approach 1 now: a read-only **recording-level inventory and recommendations** (M31a), plus optional **local** fingerprint evidence (M31b). Approach 3 (unmonitor redundant releases through stock-supported operations, then optional deletion) comes later and is separately gated. It is the same direction as the 2026 upstream proposal on Lidarr #1025: recording IDs, unmonitor only. Approach 2 (a canonical file with multiple stock links, or hardlinks) is **not recommended** on stock Lidarr.
4. **Matching rules:**
   - **Automatic grouping** uses only identical recording IDs, after resolving merged and redirected IDs.
   - **Title, duration and fingerprint similarity across different recording IDs never consolidates.** It raises a *catalog-review* finding.
   - **Within one recording ID,** a file whose length or fingerprint disagrees is flagged as a possible mislink and never silently counted as redundant.

---

## 2. Research

### 2.1 Unique Singles (`jtstothard/lidarr-plugin-uniquesingles`, MIT, v1.0.2.194, 2026-11-24)

**What it is:** an additive Lidarr plugin (nightly-only per its README). It finds singles whose tracks already exist on monitored albums or EPs, unmonitors them and **deletes their files**.

| Aspect | Unique Singles behaviour | Crescendarr takeaway |
|---|---|---|
| **Tier 1** | Catalog `Track.ForeignRecordingId` equality (exact string), against downloaded tracks on monitored comparison releases. | **Adopt the basis,** with two fixes: Guid-normalised comparison, and merged IDs (`OldForeignRecordingIds`). |
| **Tier 2** | Normalised title (lower-case, `(feat. …)` stripped, trailing punctuation removed) plus duration within ±3 s, which **auto-unmonitors and deletes**. | **Do not adopt for any action.** MusicBrainz data above shows several distinct recordings within ±3 s with identical titles. In Crescendarr this is review evidence only. |
| **Tier 3** | Title only, flagged for review by default. | Review evidence only. |
| **Whole-release protection** | A single with any catalog track (downloaded or not) lacking a Tier 1/2 match is "exclusive" and kept (#17). | **Adopt:** exclusive B-sides protect the whole release. |
| **Version safety** | Live, Remix, DJ-mix and Demo releases are never comparison sources, and a single with those secondary types is never touched. Compilation and Soundtrack releases are Tier-1-only sources. Unreadable types count as "never". | **Adopt the spirit,** but Crescendarr's unit is the recording, so a live recording is simply a different ID. Secondary types become *report context*, not matching rules. |
| **Eager unmonitor** | Hooks `AlbumInfoRefreshedEvent`, `AlbumAddedEvent`, `AlbumUpdatedEvent` and `AlbumEditedEvent`. A History row is written **before** unmonitoring, and an `UnmonitorReverted` row if it fails. It documents that stock can still grab a just-unmonitored single (a post-refresh search holds stale album instances). | **Valuable for the later write phase:** history-first auditing, honest "best effort" wording, and the stale-instance race as a known limit. |
| **Deletion safeguards** | Deletes through stock's deletion service (recycle bin, `TrackFileDeleted` history). Exact-FLAC mode compares the **SHA-256 of fully decoded PCM** via an operator-supplied FFmpeg. It revalidates source and candidate immediately before deleting, re-verifies the retained source afterwards and restores if it vanished (#77). Folder cleanup uses an allow-list of sidecars, `.lrc` included. | **Adopt the patterns:** pre/post revalidation, keeping the retained copy anchored, an allow-list. Note that `.lrc` goes to the recycle bin with the single. Crescendarr must first check whether the canonical copy has its own lyric (§5). |
| **Failure handling (changelog)** | Fixed bugs include: a single matched against itself and deleted; live-release sources deleting studio singles; overdue destructive scans after a failed scheduler read; a decoder failure aborting the host. | **Concrete reasons to stay read-only first** and to gate destructive scans behind explicit, reviewed state. |
| **Known limits** | Requires nightly (Crescendarr targets stable 3.1.6.5079). It does **not** consolidate albums against each other (deluxe vs standard, remaster vs original, compilation vs album); singles only. | Crescendarr's scope is **every** release type, grouped by recording. |

### 2.2 Lidarr issue #1025 ("Unmonitor Singles that are included with Albums", open since 2019)

The most recent proposal (2026-10-01) suggests:
- a Metadata Profile option, *Unmonitor Redundant Singles*, default off;
- a single is unmonitored only if **every recording on its selected release** appears on the selected release of a **monitored, already-released Album or EP**;
- matching **by recording ID, not titles**;
- **no deletion**;
- it runs after artist refresh, before the missing-album search.

**Takeaway:** the safest native lever is monitoring by recording ID, not file deletion. Crescendarr should produce output compatible with this direction, and should not compete with stock if it lands upstream.

### 2.3 Stock Lidarr 3.1.6.5079: ownership, import, monitoring (source at `da7b4df`)

| Fact | Source |
|---|---|
| `TrackFile` has a **single** `AlbumId`. Its `Tracks` are lazy-loaded by `Track.TrackFileId == file.Id`, which is global and can span albums. | `MediaFiles/TrackFile.cs`, `Datastore/TableMapping.cs` |
| `TrackFileDeletedEvent` → `TrackRepository.DetachTrackFile(id)` sets `TrackFileId = 0` on **every** track linked to the file. | `Music/Services/TrackService.cs`, `TrackRepository.cs` |
| `UpgradeMediaFileService.UpgradeTrackFile` deletes, through the recycle bin, the existing file of **each track being imported**, then raises a delete. | `MediaFiles/UpgradeMediaFileService.cs` |
| An album-level replace calls `RemoveExistingTrackFiles`, which uses `GetFilesByAlbum(album)` (that `AlbumId` only). | `MediaFiles/TrackImport/ImportApprovedTracks.cs` |
| `AudioTagService.WriteTags` **skips** any file linked to more than one track. | `MediaFiles/AudioTagService.cs` |
| `MediaFileTableCleanupService.Clean(folder, filesOnDisk)` deletes DB files missing on disk for that folder and unlinks their tracks. `CleanupOrphanedTrackFiles` resets `AlbumId` for files with no tracks. | Housekeeping |
| Fingerprinting runs `fpcalc -json [-ignore-errors]` at the default 120 s length. The AcoustID lookup sends **Lidarr's client key, duration and fingerprint** with `meta=recordingids` in a batch, and accepts the **union** of recording IDs over a threshold. Controlled by `AllowFingerprinting` (Never / NewFiles / AllFiles). | `Parser/FingerprintingService.cs`, `IdentificationService.cs` |
| Track distance without embedded IDs uses length (10 s free), title and position. The album needs 80% and the worst track 60% (M29). | `DistanceCalculator.cs`, `Close*MatchSpecification.cs` |
| Monitoring is per **album**, with one monitored **release** per album. Tracks have no monitored flag of their own. "Wanted/missing" is driven by monitored albums whose monitored-release tracks lack files. | Music services |

### 2.4 MusicBrainz model (as used here)

- **Recording:** one specific audio rendering (a performance in a particular mix or edit). MusicBrainz style keeps remasters on the same recording unless the audio differs materially. Merges leave redirects, which Lidarr stores as `OldForeignRecordingIds`.
- **Track:** a recording's appearance at a position on a medium of a **release**. A **release** is a concrete edition (CD, vinyl, digital, country, deluxe). A **release group** is the album, single or EP concept; in Lidarr, one `Album` row is a release group and `AlbumRelease` rows are its releases.
- **Catalogue reality, from the sample above:** popular songs have dozens of recordings; many lack disambiguation; duplicates of the same audio are sometimes not merged; edits can sit within ±3 s of the album version.

### 2.5 Chromaprint / fpcalc and AcoustID

General properties, to be confirmed by M31b experiments before any reliance:
- The fingerprint is computed from roughly the first 120 s of decoded audio (the fpcalc default). It is robust to codec and bitrate, so FLAC and MP3 of the same master normally match closely.
- **Remasters** of one master usually still match strongly, so fingerprints cannot prove or disprove a "different mastering".
- **Radio edits** often share the first 120 s with the album version, so the fingerprint **matches although the recordings differ**. Duration must be compared alongside it.
- **Live, remix and re-recorded** versions usually do not match.
- **AcoustID** links fingerprints to recordings by user submission. One AcoustID may link to **several** recording IDs (unmerged duplicates or mistakes), and one recording may have several AcoustIDs.
- **Privacy:** a lookup sends the fingerprint, duration and API key, plus your IP, to `api.acoustid.org`, and reveals the content of your library. Rate limit about 3 requests/s.
- **Offline:** two local fingerprints can be compared directly, by aligned bit error over the raw `fpcalc -raw` output, with no network. That answers "same audio prefix?" for two of your own files. It cannot answer which recording a file is.
- **Conclusion:** fingerprints are **supplementary evidence only.** They never consolidate different recording IDs, never authorise removal on their own, and may only *raise* doubts within one recording ID (a mislink check).

---

## 3. Policy model (configurable)

| Setting | Values | Operator decision | Default for others |
|---|---|---|---|
| `RecordingPolicy` | `OneCopyPerRecording` / `KeepPerRelease` (stock behaviour) | `OneCopyPerRecording` | report-only either way in M31 |
| Releases analysed for redundancy | Singles, **EPs**, Compilations/Soundtracks and albums (edition overlaps) | **EPs exactly like singles** | same |
| `PreferredOwnerOrder` (applies **only** after availability, identity, quality-profile compatibility and lyric preservation) | ordered release categories | **Album > EP > Compilation/Soundtrack > Single > Other** | same |
| `LosslessPreference` | `ProfileOnly` / `PreferLosslessWhenAllowed` | `ProfileOnly` (the stock quality profile decides) | same |
| `Fingerprinting` (M31b) | `Off` / `LocalOnly` / `LocalOnly + AcoustIdLookup` | **`LocalOnly`, opt-in**; AcoustID needs separate consent | `Off` |
| Action lists (M31c) | Markdown + JSON + CSV with Lidarr artist, album and release IDs and recording IDs | **both**; never executable | same |

Compilations and soundtracks may hold the preferred copy. They are never automatically ranked below an inferior or unavailable album copy. **The goal is one preferred file per recording, not preserving a particular folder.** Bit depth and sample rate never count as proof of better mastering; the profile's ranking is reported as a preference, not a judgement about the audio.

---

## 4. Stock compatibility: can one physical file serve several releases?

| Operation | Effect on a TrackFile shared by album A's track and single B's track (stock 3.1.6.5079) | Verdict |
|---|---|---|
| Wanted / missing | B's track has a file, so it is not missing and not searched. | ✓ Works while stable |
| Retag | Skipped for multi-track files: the tags never follow either release. | ~ Static tags |
| Upgrade on **A** | A's incoming file replaces the shared file. Delete, then `DetachTrackFile` leaves **B** at `TrackFileId = 0`, so B is Missing and gets searched again. | ✗ Churn and re-download |
| Upgrade on **B** (for example a single grabbed by stock CDH) | The **shared file is deleted**; A is detached and its new file belongs only to B. **A is now Missing.** | ✗ **Album copy lost** |
| Album-level replace on B | `GetFilesByAlbum(B)` does not include the shared file (its `AlbumId` is A), so it is untouched. | ✓ |
| File deleted or moved externally, then rescan | Both tracks detached; both Missing. | ✓ consistent, but loses both |
| Rename / organise | Files are organised by their single `AlbumId`; B's track points into A's folder. | ~ Confusing |
| Rescan with drifted timestamps (seen on SMB in M16/M23) | Re-identification of the file re-links it to **one** album's tracks. Whether B is kept is **not characterised.** | ? Needs native test |
| Metadata refresh that rewrites tracks | Not characterised for cross-album links. | ? Needs native test |
| Lyric sidecars | A `LyricFile` row binds to one `TrackFileId`. Every deletion or upgrade above also moves or recycles lyrics (M18 and #41 findings). | ✗ Fragile |

**Hardlinks** (two directory entries, one inode) avoid the database sharing problem, but they are **not** recommended:
- SMB/CIFS hardlink support depends on server Unix extensions and mount options.
- Stock and Crescendarr cannot tell that two paths are one file. Any in-place retag of the album copy silently changes the single's "copy", with the wrong album tags.
- Space accounting and backups become misleading.
- Deletion semantics differ per path.

**Conclusion:** approach 2 is not safe on stock Lidarr without a permanent guardian process re-establishing links after every stock operation. That guardian would be write-enabled code exposed to #72-class storage stalls. Approach 3 can be done with native, reversible operations (monitoring) and stays recommendation-only until the write gates are met.

---

## 5. Three separate axes (revision 2 correction)

An earlier draft made M31a's verdicts depend on *verified* file audio, which M31a never reads. Every result would then have been Undecided. Every finding now reports three **independent** axes:

| Axis | Question | Values | Source |
|---|---|---|---|
| **A. Catalog redundancy** | Do several release appearances share one MusicBrainz recording (after resolving merged IDs)? | `CatalogRedundantWithCopies` / `CatalogRedundantCatalogOnly` / `ContainsExclusive` / `HoldsPreferredCopy` / `CatalogUnknown` | Lidarr's database only (M31a) |
| **B. Audio identity evidence** | Do the actual file's tags, length or fingerprint corroborate that recording? | `NotRead` (M31a, always) / `Verified` / `Provisional` / `Unverified` (M31b) | File headers or fingerprints, on demand |
| **C. Action eligibility** | Would it be safe to unmonitor, or one day remove, a copy or release? | `NotEligible` with blocking reasons. In M31 this is **always** `NotEligible`. | Combines A, B, availability, lyrics, sharing, and the write gates (#72, #41, #7) |

M31a gives **useful, explicitly provisional catalog findings** (axis A). It never says "verified", "safe to delete" or "guaranteed reclaimable".

### 5.1 Entities

- **RecordingKey:** the union-find over each track's `ForeignRecordingId` and its `OldForeignRecordingIds`, Guid-normalised.
- **Appearance:** a track on an album's **monitored release** (or a track linked to a file), with:
  - album category (Album, EP, Compilation/Soundtrack, Single, Other) and secondary types;
  - album monitored or not; medium, position and catalog duration;
  - `TrackFileId`.
- **Copy:** a `TrackFile`, with:
  - quality and profile;
  - `DateAdded` and size;
  - the global sharer set (M15);
  - lyric row presence;
  - availability, from the bounded probe in §8.
- **RecordingGroup:** a key with its appearances and copies.

### 5.2 Availability (from the bounded probe, never assumed)

| Value | Meaning |
|---|---|
| `Available` | Exists, is a regular file, its size matches the database, and it is not reached through a symlink |
| `Missing` | The root folder answered but the file is absent |
| `SizeMismatch` / `ReachedThroughLink` | The file is not trustworthy |
| `Unavailable` | The root folder or the probe failed, timed out or the worker is stuck; **unknown, not absent** |
| `NotProbed` | Outside the budget |

`Unavailable` and `NotProbed` are never treated as missing, empty or "safe to deduplicate". They make the group `Undecided`.

### 5.3 Release verdicts (axis A, per album row)

The verdicts cover Singles, EPs, Compilations/Soundtracks and Albums. For each track of the album's monitored release:

| Track state | Meaning |
|---|---|
| **exclusive** | No other release group in the library has this recording |
| **covered (copy)** | The group's preferred copy belongs to another album and is `Available` |
| **covered (catalog only)** | Other release groups have the recording, but no available copy exists anywhere yet |
| **holds preferred** | This album's own copy is the preferred one |
| **unknown** | Recording ID missing, group `Undecided`, or a multi-recording file |

The album's verdict is the **first** that applies, in this order:
1. `ContainsExclusive`, if any track is exclusive. **The whole release must stay monitored.** This protects unique B-sides, remixes, live tracks and alternate takes.
2. `CatalogUnknown`, if any track is unknown.
3. `HoldsPreferredCopy`, if any track holds the preferred copy.
4. `CatalogRedundantWithCopies`, if every track is covered by an available preferred copy elsewhere.
5. `CatalogRedundantCatalogOnly` otherwise: every recording appears elsewhere, but at least one has no available copy yet. This is useful for **preventing a download**.

**Edition overlaps:** pairs of the same artist's albums whose monitored releases share recordings. Each pair reports the shared count, both totals, and whether one is fully contained in the other (standard vs deluxe, *Kid A* vs *KID A MNESIA*).

**Version neighbours:** the same artist and the same base title (parenthetical and bracketed suffixes removed, normalised), but **different** keys. They stay separate by policy. Durations within ±3 s give a `catalog-review` hint. They are never consolidated.

---

## 6. Preferred copy (per group, deterministic)

Applied in this order:
1. **Availability.** Only `Available` copies qualify. If any copy is `Unavailable` or `NotProbed`, the group is `Undecided`, because an unknown copy might be the better one. `Missing` copies are excluded.
2. **Audio identity (axis B).** `Verified` > `Provisional` > `NotRead`. `Unverified` copies are excluded. In M31a everything is `NotRead`, so this rule does not discriminate yet.
3. **Quality-profile compatibility.** All candidate copies must belong to artists with the **same** profile; otherwise `Undecided` ("quality profiles differ"). Copies are compared with `StockQualityPolicy` (Unknown quality is never comparable). Any incomparable pair makes the group `Undecided`.
4. **Lyric preservation.** Among the best-quality copies, prefer one with a lyric. If a lyric exists only on a lower-ranked copy, that copy is flagged `LyricOnlyOnThisCopy` and excluded from every reclaimable figure.
5. **Release category:** Album > EP > Compilation/Soundtrack > Single > Other, then a monitored album over an unmonitored one.
6. **Stable final tie-break:** earliest `DateAdded`, then lowest file ID.

**Invariants:**
- never recommend anything that removes the last usable copy;
- a file linked to tracks of **different** recordings (a multi-recording or gapless file) puts every group involved in `Undecided`;
- groups are never compared with each other.

---

## 7. Space estimates (kept apart, never overstated)

| Figure | Definition | Shown as |
|---|---|---|
| **Theoretical (catalog-level)** | Sizes of non-preferred `Available` copies in groups with a decided preferred copy, excluding shared files and `LyricOnlyOnThisCopy` | "if every catalog match is confirmed" |
| …of which **blocked while monitored** | Copies on albums whose verdict is `ContainsExclusive`, `HoldsPreferredCopy` or `CatalogUnknown`. Removing them would make Lidarr search again, because monitoring is per album. | its own line |
| **Verified actionable** | Copies whose audio identity is Verified (M31b) **and** whose album is `CatalogRedundantWithCopies` **and** that pass every C-axis gate | M31a: **0**, with the reason "audio identity not read" |
| **Undecided** | Copies in `Undecided` groups (storage unknown, profiles differ, incomparable quality) | its own line, never summed into the others |

---

## 8. Bounded filesystem access (revision 2; issue #72)

The frozen-SMB run in #72 showed a kernel CIFS call blocking a Lidarr command for more than 7 minutes, and a timeout wrapped around such a call does not end it. M31a therefore uses this design:
1. **Database phase first:** artists, albums, releases, tracks, files, lyric rows and profiles, from stock read APIs only. No filesystem access happens in this phase.
2. **Separate command.** The inventory runs as its own `CrescendarrRecordingInventory` command, never inside the download-audit cycle.
3. **One isolated probe worker.** A single dedicated background thread, created once, does every `stat`. The command thread only waits on it with a deadline. If a probe overruns its timeout, the worker is marked **stuck**:
   - the thread is **abandoned, never killed or duplicated** (a thread blocked in the kernel cannot be killed safely);
   - every later probe returns `Unavailable` at once, until the stuck call finally returns;
   - so a frozen share costs at most **one** blocked thread, and the command always finishes.
4. **Root folder first.** Each library root folder is probed before any file in it. An unreachable root makes every file under it `Unavailable`, with no per-file calls.
5. **Only files that matter.** Only copies in groups with two or more copies are probed (single-copy groups need no decision), within a per-run budget (default 2,000 stats, 2 s per probe, 60 s in total).
6. **Stat only.** Existence, type, size and the symlink chain. **No content reads** in M31a.
7. **Never "empty".** `Unavailable`, `NotProbed` and an unreachable root mean unknown, so the groups are `Undecided` and nothing counts as redundant, missing or reclaimable.
8. **Kernel caches.** On kernel CIFS, `stat` may be answered from the client's attribute cache for up to `actimeo` (1 s by default), so `Available` means "the kernel reported the file present", not "the server answered just now". The M31a real-daemon lane saw this right after freezing the server. That is acceptable for recommendations only; M31b content checks and any future action must re-verify at the time they act.

**M31b fingerprinting (opt-in)** follows the same worker model:
- one fingerprint at a time;
- only files flagged by M31a (uncertain groups, catalog-review neighbours) or M29 provisional downloads;
- small configurable budgets (files per run, bytes per file);
- cached by (path, size, mtime, inode) across scans;
- it stops and reports uncertainty when storage is unavailable;
- local-only unless AcoustID gets separate consent.

Fingerprints may **challenge or corroborate** identity. They never authorise a consolidation or a removal.

---

## 9. Approaches compared

| | 1. Recording inventory + recommendations | 2. Canonical file + several stock links (or hardlinks) | 3. Conservative native: unmonitor redundant releases (then optional deletion) |
|---|---|---|---|
| Writes | None | DB links (and links on disk) | Album monitored flag; later, files through stock deletion |
| Stock stability | n/a | ✗ broken by upgrade, CDH, rescans (§4) | ✓ monitoring is native and reversible |
| Re-download prevention | Advice only | While links hold | ✓ (best effort: the post-refresh race noted by Unique Singles) |
| Release membership kept | ✓ (catalog untouched) | ✓ | ✓ (albums stay in Lidarr, unmonitored) |
| Duplicate audio removed | No | Yes | Yes, after deletion (a later gate) |
| Risk | Lowest | High (album copy can be deleted) | Medium (monitoring); higher for deletion (#72, #41, #7) |
| **Recommendation** | **M31a/M31b now** | **No** on stock | **Later, separately gated (M32+)** |

---

## 10. Milestones

| Milestone | Scope | Exit criteria |
|---|---|---|
| **M31a: read-only recording inventory** (audit build only) | A separate inventory command: database phase, then the bounded isolated stat probe (§8). Produces RecordingGroups, the three axes (§5), the preferred copy, release verdicts, edition overlaps, version neighbours and separated space figures (§7). Outputs `recordings/inventory.json`, `inventory.md` and `inventory-redacted.json`. It never reads media content. | §11 criteria; audit-scan OK; library, DB and settings byte-identical before and after on M25/M27-style lanes |
| **M31b: on-demand evidence** | Embedded-tag reads for multi-copy groups (header-only, cached); optional local fpcalc; optional AcoustID lookup | Bounded reads proven on the CIFS lane; cache hit rate; ambiguous results never chosen |
| **M31c: operator action lists** | Markdown + JSON + CSV with Lidarr artist, album and release IDs, recording IDs, the recommended action, evidence and blocking reasons. **No executable scripts.** The operator acts in Lidarr. | Recommendations reproducible on fixtures; zero false "redundant" on the negative corpus |
| **M32 (future, write gate):** native unmonitor with approval | Unique Singles-style history-first unmonitor, recording-ID only, for `CatalogRedundantWithCopies` releases whose audio identity is Verified (M31b) | Requires a separate decision; #72 resolved or explicitly bounded |
| **M33 (future, optional):** deletion | Stock deletion service; revalidate before and after; lyric migration first | Requires #41, #7 and #72; probably never automatic |

---

## 11. Tests and validation (M31a/M31b)

**Fixtures** (synthetic, built from captured CC0 MusicBrainz data where named; real audio is never claimed):

| Case | What it proves |
|---|---|
| **The Cars**, "Just What I Needed": studio `377add36` on an album, a single and a 2-CD deluxe; plus live, demo and 4.0-mix recordings, and the undisambiguated ±2 s recordings | One group per recording; live, demo and mix stay separate; near-duplicates appear only as catalog review |
| **The Police**, a song repeated across deluxe discs (same recording on two media of one release, plus remix discs) | One group; distinct remixes stay separate |
| **Nirvana**, live, demo and alternate versions | Never consolidated |
| **Duran Duran**, *Rio* mixes ("Hungry Like the Wolf": album, single edit, Night Version) | Different recordings at different lengths are never merged; title-only neighbours are reported |
| **Radiohead**, *KID A MNESIA* vs *Kid A* / *Amnesiac* | Disc 1 maps exactly onto Kid A's groups; disc 3 is exclusive; the compilation secondary type is shown |
| Standard album track repeated on a single, and an EP fully covered by an album | `CatalogRedundantWithCopies` (or `CatalogRedundantCatalogOnly` before the album has files); audio `NotRead`; action `NotEligible` |
| Single with an exclusive B-side | ContainsExclusive; title track not reclaimable |
| Tagless audio with ambiguous AcoustID (two recordings) | Uncertain; nothing chosen |
| Same recording ID, two masterings (FLAC 16/44 vs FLAC 24/96) | One group; the profile decides; the report says it is no mastering verdict |
| Different recording IDs, near-identical audio (low BER) | Catalog review, never merged |
| Missing file, unreadable or unmounted SMB file | Never preferred; group Undecided; nothing reclaimable |
| Several tracks referencing one TrackFile (M15 cross-album sharing) | Reported; no recommendation for that copy |
| Merged recording IDs (`OldForeignRecordingIds`) | Grouped through the redirect |
| Existing `.lrc` only on the redundant copy | `LyricOnRedundantCopy`; not reclaimable |

**Measurable criteria:**
- Zero false **CatalogRedundant** verdicts on the negative corpus (live, remix, demo, edit, exclusive B-side, ambiguous, unavailable).
- 100% detection of planted same-recording duplicates.
- Deterministic output: the same database snapshot gives the same report hash.
- **Read-only proof:**
  - audit-scan `AUDIT_SCAN_OK`;
  - library bytes, the database (tracks, files, lyrics, albums, releases, monitored flags) and settings identical before and after;
  - no file content read in M31a (stat only, checked by a file-access audit on the CIFS lane).
- Bounded I/O: M31b fingerprints ≤ budget per cycle; second cycle has zero recomputation (a cache hit).
- Performance: inventory of a synthetic 50,000-track, 5,000-album catalogue completes in under 60 s with no media reads.

## 12. CI strategy

| Layer | What runs |
|---|---|
| **Core specs** | Pure `RecordingInventory` / `CanonicalSelector` / `ReleaseVerdict` over JSON fixtures, including the captured MusicBrainz tracklists |
| **Native Lidarr** (pinned source) | Characterise the unknowns in §4: rescan with drifted timestamps, and metadata refresh on cross-album shared files. This is evidence only; Crescendarr makes no writes. |
| **M25-style real daemon lane** | The seeder creates multi-release fixtures. The audit plugin produces the inventory. Before/after snapshots must be identical. |
| **M23 CIFS lane** | Stat-only probe; an unmounted or frozen share gives `Undecided`, never "missing → reclaimable"; access audit |
| **M31b lane** | fpcalc pinned by SHA-256; cache behaviour; budget; AcoustID only against a local mock (no real API in CI) |
| **Boundary** | The `core.yml` grep extends to `Crescendarr.Core.Recordings`; audit-scan on every build |

## 13. Limitations and decisions

**Decisions taken (revision 2):**
1. EPs are treated like singles. Any unique, remix, live, alternate or uncertain recording protects the whole EP. Recommendation only.
2. Compilations and soundtracks may own the preferred copy. The category order applies only after availability, identity, profile compatibility and lyrics.
3. Local fingerprinting is approved as opt-in M31b: local only, flagged files only, cached, one at a time, small budgets, and it stops when storage is unavailable.
4. M31c outputs Markdown, JSON and CSV with Lidarr and MusicBrainz IDs. Nothing executable.

**Limitations:**
- **Catalogue errors** are followed, not corrected; M31b only flags them.
- **Unmonitoring stays best effort** against stock's post-refresh search race. M31 only recommends.
- **Cross-artist groups** (Various Artists) with different quality profiles stay `Undecided`.
- **A frozen share** can still leave one probe thread blocked in the kernel until the call returns. It is bounded to one thread and never blocks Lidarr's command.
