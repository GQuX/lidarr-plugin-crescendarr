# M31: recording-first library deduplication and cross-release matching (design for review)

**Status:** research and design only. Nothing has been implemented. No production, monitoring or library change is made, and the published `v0.25.0-audit-beta.1` is unchanged. Write-enabled Crescendarr stays **NO-GO**, and issue #72 (stalled recovery on a frozen SMB share) remains part of any future write assessment.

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

| Setting | Values | Default (this operator) | Default (others) |
|---|---|---|---|
| `RecordingPolicy` | `OneCopyPerRecording` / `KeepPerRelease` (stock behaviour) | `OneCopyPerRecording` | `KeepPerRelease` (report-only) |
| `PreferredOwnerOrder` | ordered release types | Album > EP > Single > Compilation > other | same |
| `LosslessPreference` | `ProfileOnly` / `PreferLosslessWhenAllowed` | `ProfileOnly` (the stock quality profile decides) | same |
| `Fingerprinting` | `Off` / `LocalOnly` / `AcoustIdLookup` | `Off` (opt-in `LocalOnly` for review cases) | `Off` |
| `CatalogReview` | include title-only / title-plus-duration suspects in the report | On | On |

Bit depth and sample rate never count as proof of better mastering. They matter only where the configured Lidarr profile already ranks qualities (for example FLAC 24-bit above FLAC), and the report says that ranking is a profile preference, not a judgement about the audio.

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

## 5. Recording-first identity model (M31a, read-only)

### 5.1 Entities

- **RecordingKey:** the union-find over each track's `ForeignRecordingId` and its `OldForeignRecordingIds`, Guid-normalised. Two keys merge only through those catalog redirects.
- **Appearance:** one `Track` on an `AlbumRelease` of an `Album`, with:
  - artist; album type and secondary types; release (monitored or not);
  - album monitored; medium and position; catalog duration;
  - `TrackFileId`.
- **PhysicalCopy:** one `TrackFile`, with:
  - path, size, modified, stock quality and profile;
  - availability: a stat-only probe of existence, size and symlink;
  - every track linked to it, which is the global sharer set (M15);
  - lyric rows and the `.lrc` file;
  - its link evidence tier (below).
- **RecordingGroup:** a RecordingKey with all its appearances and copies.

### 5.2 Link evidence tier (how sure we are that a file is that recording)

This reuses M29's tiers for **library** files:

| Tier | Meaning |
|---|---|
| **Verified** | Lidarr linked the file to a track **and** its embedded recording ID equals that track's recording (or a merged ID of it). |
| **Provisional** | Lidarr linked it but the file has no embedded recording ID, and its own title, position and length agree with the M29 rules. |
| **Unverified** | Anything else: conflicting or malformed embedded ID, length mismatch over min(3 s, 10%), or a shared multi-track file. |

Reading embedded tags needs the file's header. That happens **only** in M31b, on demand, for files in groups with two or more copies, and the result is cached. M31a reports catalog-level findings and marks the link tier as `NotRead`.

### 5.3 Outputs per RecordingGroup

1. **All physical copies,** with availability and link tier.
2. **All appearances** (album, EP, single, compilation, other releases of the same album), each marked as covered by which copy.
3. **Preferred copy** (§6), or `Undecided` with the reason.
4. **Incoming upgrade candidates:** from M25/M29 audit downloads whose verified or provisional identity is this recording.
5. **Redundant copies,** each with "would be reclaimable if …" conditions (§7).
6. **Distinct-version neighbours:** same artist, normalised title equal, different RecordingKey. Shown as *separate by policy* plus a *catalog-review* hint when the durations are within ±3 s.
7. **Uncertain identities:** link tier Unverified or NotRead in a multi-copy group, AcoustID ambiguity, or a fingerprint or length mismatch within one recording.

### 5.4 Release-level verdicts (singles, EPs, other releases)

- **FullyRedundant:** every catalog track of the release's monitored edition maps to a RecordingGroup whose preferred copy belongs to a **different** release, and that copy is Verified and available. Being downloaded is not required.
- **ContainsExclusive:** any track's recording has no other appearance with an available preferred copy, as with B-sides or exclusive mixes. The **whole release must stay monitored.**
- **PartiallyCovered or Undecided:** any Unverified or NotRead link, a missing file, or an unavailable storage path.

---

## 6. Canonical (preferred) copy selection

The rules below are deterministic and ordered. A tie at any rule falls to the next.

1. **Usable first:** the file exists with its database size, is not reached through a symlink, its storage is reachable, and its link tier is Verified (in M31a, the best available tier). Missing or unreadable files are never preferred.
2. **Quality by the artist's stock quality profile,** through `StockQualityPolicy`: Unknown is never comparable (M29). If the appearances belong to artists with **different** profiles (compilations, Various Artists), the group is `Undecided` unless every profile agrees.
3. **`LosslessPreference`** applies only when the profile ranks both as equal.
4. **Keep the incumbent:** among equal-quality copies, prefer the one whose release is monitored and highest in `PreferredOwnerOrder`. An equal-quality copy is never recommended as a replacement without a stated benefit.
5. **Lyrics:** prefer a copy that has its own lyric sidecar or row. If the **only** lyric belongs to a non-preferred copy, the group is flagged `LyricOnRedundantCopy` and nothing about that copy is reclaimable.
6. **Stable final tie-break:** earliest `DateAdded`, then lowest `TrackFileId`, so the output is reproducible.

**Invariants:**
- never recommend removing the **last usable copy** of a recording;
- never recommend anything for a copy whose `TrackFile` is shared by several tracks (that is §4 territory);
- never compare across RecordingKeys.

---

## 7. Reclaimable-space estimate (without overstating)

Each estimate is a range with categories, never a single "you can free X GB":
- **Reclaimable under the current stock model:** copies on releases with a **FullyRedundant** verdict, if that release were unmonitored first. These are counted once, Verified only, and exclude lyric-on-redundant and shared-file cases.
- **Not reclaimable while the release stays monitored:** the redundant title track of a **ContainsExclusive** single. Removing it would make Lidarr search for it again, because monitoring works per album, not per track.
- **Uncertain:** any group with Undecided, NotRead or Unverified links. Shown separately and never summed into the headline figure.

---

## 8. Fingerprinting design (M31b, opt-in)

- **Off by default.** `LocalOnly` mode runs an operator-provided `fpcalc` (Lidarr's own if present). It runs **only** for files in groups flagged uncertain, or for M29 provisional downloads, within a per-cycle budget (for example 50 files per cycle and 30 s per file).
- **Minimal SMB reads:** fpcalc decodes roughly the first 120 s, so it reads only part of each file. Results are cached in `crescendarr-audit/fingerprints/` keyed by (path, size, mtime, inode where available) and are never recomputed while the key holds. Nothing ever does a full-library sweep.
- **Local comparison:** raw fingerprints are compared at the best alignment, with the bit-error rate recorded. **Same RecordingKey** plus a high BER, or a length difference over min(3 s, 10%), gives `PossibleMislink` (Review). **Different RecordingKeys** plus a low BER gives `CatalogReview: likely same audio` (Review, never consolidated).
- **`AcoustIdLookup`** is an explicit opt-in with a privacy notice. It sends the fingerprint and duration only, at ≤ 3 requests/s, with its own cache. A result with more than one linked recording counts as **ambiguous**, never as a choice.
- **Fingerprints never authorise** a consolidation or a removal.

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
| **M31a: read-only recording inventory** (audit build only) | Inventory from Lidarr's database through stock services; stat-only availability probe; RecordingGroups; release verdicts; preferred copy; reclaimable ranges; report schema 3 (`recordings.json`, `recordings.md`, a redacted summary). It never touches media content. | §11 criteria; audit-scan OK; library, DB and settings byte-identical before and after on M25/M27-style lanes |
| **M31b: on-demand evidence** | Embedded-tag reads for multi-copy groups (header-only, cached); optional local fpcalc; optional AcoustID lookup | Bounded reads proven on the CIFS lane; cache hit rate; ambiguous results never chosen |
| **M31c: operator action lists** | Exports "singles you could unmonitor" and "copies reclaimable after unmonitor" with reasons. The operator acts in Lidarr; Crescendarr changes nothing. | Recommendations reproducible on fixtures; zero false "redundant" on the negative corpus |
| **M32 (future, write gate):** native unmonitor with approval | Unique Singles-style history-first unmonitor, recording-ID only, for FullyRedundant releases | Requires a separate decision; #72 resolved or explicitly bounded |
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
| Standard album track repeated on a single | FullyRedundant single |
| Single with an exclusive B-side | ContainsExclusive; title track not reclaimable |
| Tagless audio with ambiguous AcoustID (two recordings) | Uncertain; nothing chosen |
| Same recording ID, two masterings (FLAC 16/44 vs FLAC 24/96) | One group; the profile decides; the report says it is no mastering verdict |
| Different recording IDs, near-identical audio (low BER) | Catalog review, never merged |
| Missing file, unreadable or unmounted SMB file | Never preferred; group Undecided; nothing reclaimable |
| Several tracks referencing one TrackFile (M15 cross-album sharing) | Reported; no recommendation for that copy |
| Merged recording IDs (`OldForeignRecordingIds`) | Grouped through the redirect |
| Existing `.lrc` only on the redundant copy | `LyricOnRedundantCopy`; not reclaimable |

**Measurable criteria:**
- Zero false **FullyRedundant** verdicts on the negative corpus (live, remix, demo, edit, exclusive B-side, ambiguous, unavailable).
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

## 13. Limitations and open questions

- **Catalogue errors:** if MusicBrainz gives two different masters one recording ID, or the same audio two IDs, Crescendarr follows the catalogue. M31b evidence only *flags* such cases.
- **Unmonitoring is best effort** against stock's post-refresh search race (documented by Unique Singles). M31a only recommends.
- **Various Artists and compilations:** cross-artist groups whose quality profiles differ are `Undecided`.
- **Open decisions for you:**
  1. Should a FullyRedundant **EP** be treated like a single, or only singles at first?
  2. Should *Compilation* or *Soundtrack* releases ever be preferred owners, or always the last choice?
  3. Is `LocalOnly` fingerprinting acceptable to enable for your library in M31b, given it reads about 120 s of each flagged file over SMB?
  4. Do you want the M31c action list as a Lidarr-importable format (for example artist and album IDs), or a readable report only?
