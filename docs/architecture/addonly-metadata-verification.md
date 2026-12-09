# Add-only: verifying an added file after Lidarr rewrites its tags (M32)

Status: implemented on branch `fix/addonly-metadata-verification`, not released. Production deployment is a separate decision.

## 1. The finding

The first controlled Add-only import with `0.27.0-addonly-beta.3` (album with "any release" on) added exactly the right missing
track, through the stock importer, into the album's monitored release. Every original file, lyric, row, link, release record
and the download stayed unchanged. Beta.3 nevertheless classified the operation `RequiresReview`:

```
JOURNAL gen=2 verdict=RequiresReview "addition <track>: interrupted add left an unexplained state (conflicting destination, partial transfer or changed rows)"
ADD_ONLY_RESULT outcome=RequiresReview added=[] notAdded=[<track>] replaced=0 state=NothingAdded
APPROVAL_OUTCOME outcome=OperationCreated reason="RequiresReview"
```

The imported MP3's whole-file SHA-256 differed from the staged copy's; with the ID3 tags removed, the remaining bytes were
identical (about 90 KB of metadata difference). The journal stayed at generation 3, with the addition `Planned` and `inFlight`.

## 2. Root cause (stock Lidarr 3.1.6.5079, pinned source)

`ImportApprovedTracks.Import`, per new-download track:

| Step | Stock code | Bytes at the destination |
|---|---|---|
| 1. Move | `UpgradeMediaFileService.UpgradeTrackFile` → `MoveTrackFile` | exactly the staged incoming bytes |
| 2. **Tag write** | `UpgradeMediaFileService.cs:86` `_audioTagService.WriteTags(trackFile, newDownload: true)` | **rewritten tags** when enabled |
| 3. Crescendarr post-move boundary | `IExtraService.ImportTrack` → `CreateAfterTrackImport` (`ImportBoundary.cs`), writes `boundary-<track>.json` with `placedSha` | the final, tagged bytes |
| 4. Row insert | `MediaFileService.AddMany` (publishes `TrackFileAddedEvent`) | unchanged |
| 5. Link | `TrackService.SetFileIds` | unchanged |

`AudioTagService.WriteTags` (`AudioTagService.cs:235`) runs when **Settings > Metadata > Write Audio Tags** is `NewFiles`,
`AllFiles` or `Sync`. Lidarr's default is `No` (`ConfigService.cs:296`). Inside it:
- **Embed Cover Art** embeds the album cover (the ~90 KB difference above matches an embedded cover);
- **Scrub Audio Tags** first removes every existing tag.

It also updates the row's `Size` and `Modified` before the insert. TagLib rewrites the ID3v2 tag in place, adds an ID3v1 tag
to MP3s, and rewrites FLAC `VORBIS_COMMENT`, `PICTURE` and `PADDING` blocks. It does not touch the audio frames (characterized
below).

The reconciler's addition rule compared the destination's **whole-file** hash with the bound incoming content
(`Reconciler.ClassifyAddition`). A correct, tagged add could therefore never be explained. Beta.3's final report also counted
only exact bytes, so a linked file whose integrity was simply unproven was reported as `NothingAdded`.

Other stock paths that rewrite tags, and how they behave now:
- an `ExistingFile` import (Crescendarr's operator `register-placed`) calls `WriteTags(newDownload: false)`, which rewrites tags
  only in `AllFiles` or `Sync` mode;
- `Sync` mode re-tags files on a track refresh (`RefreshTrackService.cs:71`);
- the manual `RetagFiles` and `RetagArtist` commands rewrite tags on demand.

Any of these touching an **existing** library file still fails that file's exact whole-file check, so the operation stops for
review, as before.

## 3. Why earlier tests did not see it

- **Every daemon lane** ran Lidarr's default `Write Audio Tags = No`; no lane or harness ever changed it.
- **Every native fixture** resolved `IAudioTagService` as an AutoMoq mock, and `IConfigService.WriteAudioTags` as its default
  `No`. Stock's tag writer never ran between the move and the row insert.
- **The post-move boundary** recorded the final bytes (`placedSha`) from M18 onwards, but nothing compared them with anything.
- **The journal specs** modelled the native import as moving the incoming bytes unchanged.

## 4. Options considered

| Option | Verdict |
|---|---|
| Boundary evidence alone (trust `placedSha`) | **Rejected as sole proof.** It records whatever was placed, including a truncated or wrong file. It proves "unchanged since the native import", not "is the incoming audio" |
| Audio fingerprint or decoded-audio similarity | **Rejected.** It is permissive by design, which is exactly the loophole to avoid |
| Require users to disable tag writing, or disable it temporarily | **Rejected** (owner requirement; and changing a global setting is never done) |
| Format-specific exact audio payload alone | Proves the audio, but leaves the final bytes unpinned |
| **Exact audio payload + boundary evidence (chosen)** | The payload proves the audio is the incoming audio; the boundary record pins the exact final bytes the native import left |

## 5. Verification contract

### What is unchanged

These keep their **exact whole-file** checks:
- existing library audio (kept tracks), including a retag of an existing file, which goes to review;
- existing **registered** lyrics (backed up and bound in the journal);
- original downloads and verified staging copies (`CopyVerified`, the staged decision hash, recovery refill);
- album-lyric backups.

These are also unchanged:
- identity verification of the new recording (the planner and the edition gate);
- edition and database association checks;
- the journal's crash and replay rules.

### Newly added files only (`Reconciler.AdditionContent`)

The destination holds the addition when either of these holds:
1. its bytes **are** the bound incoming content (tag writing off, or a crash before the tag write); or
2. stock changed **only metadata**. All of the following must hold:
   - the destination has a measured audio payload identity (`AudioPayload`) **equal** to the incoming payload identity, of the
     same container;
   - and, when the post-move boundary recorded what the native import left, the file is **exactly** those bytes (nothing changed
     it after the native import).

Everything else is `Unverified` and reviewed, with no partial credit:
- a truncated or partial transfer;
- any changed audio byte;
- an unrelated file;
- an unsupported container;
- missing or contradictory evidence.

### Evidence

| Evidence | Where | When |
|---|---|---|
| **Incoming payload identity** | `addition-evidence.json` in the operation folder, bound to the staged copy's whole-file hash and the destination's container | Written **before the journal is published**, so it is write-ahead evidence |
| **Native result** | `boundary-<track>.json` (`placedSha`), written on the importing thread after stock's tag write and before the row insert | Present since M18, including beta.3. Read with three states (`NativeCheckpoint`), see below |
| **Legacy incoming payload** (operations recorded before the evidence file existed) | Derived from a file whose **whole-file hash and length equal the bound incoming content right now**: the staged copy, else the untouched completed download named in `operation.json` | Hashed again after measuring. If no such copy exists, there is no evidence and the operation stays reviewed |

### Payload identity per container (`src/Crescendarr.Core/Domain/AudioPayload.cs`)

Each container is characterized separately, and nothing is assumed to generalize.

**MP3**
- The payload is the region `AudioIntegrity.Mp3AudioBounds` places between:
  - one leading ID3v2 tag (its declared size, plus a footer if flagged); and
  - the trailing APEv2 tag, a strictly self-consistent Lyrics3 v2.00 block, and the ID3v1 tag.
- It counts **only** when `AudioIntegrity.Mp3Problem` accepts the whole region as an unbroken chain of valid MPEG frames (the
  M22 check every incoming MP3 already passes).
- A truncated, shifted or damaged chain has **no** identity.
- A tag size that swallows audio leaves no frame sync where the audio should start, so it also has no identity.

**FLAC**
- The file must start with `fLaC` at offset 0.
- The metadata blocks are walked strictly. The first and only `STREAMINFO` block must be 34 bytes, and type 127 is invalid.
- A frame sync must follow immediately after the last block.
- The payload is `STREAMINFO` (sample rate, channels, depth, total samples, the MD5 of the decoded audio) followed by every byte
  from the first frame to the end of the file.
- `VORBIS_COMMENT`, `PICTURE`, `PADDING`, `SEEKTABLE`, `APPLICATION` and `CUESHEET` are metadata.
- A leading ID3v2 tag, or any malformation, means no identity.

**Every other container** (m4a, ogg, opus, wav, wma, ape, mp2) has no identity: whole-file comparison only. With tag writing
on, such an addition could never be proven afterwards:
- it is **not offered** a code (`TAGS_UNVERIFIABLE`, listed under "Not importable now"); and
- a direct import is **refused before any change** (`RefusedBeforeChange`).

### Characterization on stock's real tag writer

Native fixture `CrescendarrAddOnlyTagWritingFixture`. The source files are Lidarr's own test media, run through
`ImportApprovedTracks` with the real `AudioTagService`.

| Source | Write Audio Tags | Cover | Size (incoming → imported) | Whole file | Payload |
|---|---|---|---|---|---|
| MP3 | NewFiles | yes | 669,517 → 714,593 | changed | **identical** |
| MP3 | AllFiles | no | 669,517 → 671,330 | changed | **identical** |
| MP3 | Sync | yes | 669,517 → 714,593 | changed | **identical** |
| FLAC | NewFiles | yes | 3,737,697 → 3,777,599 | changed | **identical** |
| FLAC | AllFiles | no | 3,737,697 → 3,737,697 (padding consumed) | changed | **identical** |
| MP3 / FLAC | No | n/a | unchanged | identical | identical |

The boundaries Crescendarr observes:
- **after the move:** the exact incoming bytes;
- **at the post-move boundary:** already the final bytes;
- **at the row boundary:** the same bytes, with the row inserted and not linked.

Faulty transfers followed by stock's tag write (truncated, corrupted, or a valid but different stream) **never** carry the
incoming payload, for both MP3 and FLAC. Stock reported the truncated MP3 import as `Imported`; only the payload check refuses it.

### Native checkpoint states

`NativeCheckpoint.Read` distinguishes three cases:

| State | When | Effect on a tagged (metadata-only) addition |
|---|---|---|
| **Absent** | No file at `boundary-<track>.json` | The supported crash window (after stock's tag write, before the record): payload-only verification is allowed |
| **Valid** | A regular, readable, well-formed record of **this** addition: `kind` add, its track ID, its destination path, `placed` true, a 64-hex SHA-256 | The destination's whole-file hash must equal it; a different file is reviewed |
| **Invalid** | Present but not usable: not a regular file, unreadable or over the size bound, malformed or truncated JSON, or contradicting the addition (another kind, track or destination; no placed file; no valid hash) | **Never** treated as absent. The addition is not verified by payload: reconciliation, `register-placed`, `link-placed-row` and `reverify` all stop for review |

A destination that is exactly the incoming bytes needs no checkpoint (no tag write happened), so it is verified whatever the
checkpoint says.

### Physical lyric files that are not registered in Lidarr

A lyric file can exist in the album folder without being registered in Lidarr. Production had one for the missing track.

- **How it is preserved:** by avoiding mutations, not by journal evidence. Add-only stages only audio files, so stock's
  extra-file import finds no sidecar to move. Crescendarr never writes, moves, registers or deletes such a file, and neither do
  recovery and `reverify`.
- **What it is not:** it is **not** part of the journal's lyric evidence, which binds only lyrics **registered** in Lidarr
  (backed up and checked byte for byte). Nothing in an operation proves its bytes unchanged.
- **Where it is checked:** the native fixture, the daemon lanes and the `beta3-review` reproduction each assert it explicitly.
- **In production:** a recovery should verify such files independently against the owner's own baseline.

This change does not redesign the lyric inventory.

### Fail-closed edges (documented, not bugs)

These go to review:
- an ID3v2.4 tag **appended** at the end of an MP3;
- a FLAC file with a leading ID3v2 tag;
- a Lyrics3 v1 block;
- a kept file retagged by `Sync` mode.

Removing exactly the trailing ID3v1 tag leaves every audio frame intact, so it counts as metadata only.

## 6. Reporting

`ADD_ONLY_RESULT` now separates three cases:
- `added=[...]`: proven additions;
- `addedUnverified=[...]`: a file was placed or linked, but its final integrity is **not** proven;
- `notAdded=[...]`: no file was added.

`state=AddedIntegrityUnproven` replaces the misleading `NothingAdded` whenever anything was placed. `review.json` gives each
addition's content state (`IncomingBytes`, `MetadataOnlyChange`, `Absent`, `Unverified`) and its evidence.

## 7. Recovering the existing beta.3 operation (supported operator mechanism)

The beta.3 operation is a sticky `RequiresReview`. The fixed build adds one operator action, `reverify`, using the existing
token-bound `CrescendarrPropose` / `CrescendarrApprove` commands.

**When it is allowed.** Every one of these must hold on a fresh snapshot:
- the operation is a reviewed Add-only operation with no replacements;
- every review reason (journal and outcome) is an added file's byte comparison. Any other cause stays reviewed: a concurrent
  refresh, a disabled setting, an identity, edition or lyric change, or exhausted retries;
- every addition was started. Re-verification never imports;
- a fresh reconciliation of the journal, as if it were active, finds no blocker and observes every addition complete under the
  contract above (file verified, its row at the destination, the track linked to it, the staged copy gone). It would do nothing
  except record those observations and complete;
- `AlbumConsistency` holds: every kept file is exact, every album lyric is exact and registered once to its track's current
  file, and the edition is exactly the bound edition;
- the owner's album preference recorded at publication is unchanged.

**What it does.**
- It completes the journal in one generation (`JournalEngine.CompleteReverified`), recording each addition at its observed row
  and keeping the review reasons as history.
- It writes `reverified.json`, which supersedes the kept `outcome.json`; the outcome file is never rewritten.
- It records the approval's outcome as `Completed`.

**What it never does.** It writes nothing else: no file, row, lyric, edition, setting or download. There is no import and no
rescan.

**Interruption during the approval is retryable.** The approval writes, in this order:
1. the completed journal;
2. the approval outcome (appended only while that code's latest outcome is still `OperationCreated`, so it is never duplicated);
3. `reverified.json`.

If Lidarr stops after (1) or (2):
- the operation is still `RequiresReview`, because `outcome.json` still says so and no `reverified.json` exists;
- `Reconciler.Reverify` accepts the **completed** journal unchanged, after the same fresh checks;
- proposing and approving `reverify` again writes the missing record(s) and nothing else.

Journal spec `N05` covers re-verification of the already-completed journal. Every state on the way is one that review and status
already handle.

**Steps.** No JSON, journal, ledger or operation folder is edited by hand.
1. Install the fixed build (a separate, owner-approved deployment).
2. Keep **"Approve Add-only (code)" empty**. Enable Crescendarr and Add-only: the operator commands need the release
   configuration. The unresolved operation keeps its album blocked, so no code is offered for it.
3. Queue `CrescendarrOperatorStatus`. Its `status.json` should show the operation `RequiresReview` with `albumConsistent: true`.
4. Queue `CrescendarrPropose {"operationId": "<id>", "action": "reverify"}`. The log line `PROPOSAL ... allowed=True token=...`
   and `proposal.json` list what will be recorded, the content state (`MetadataOnlyChange`) and the evidence used.
5. Queue `CrescendarrApprove {"operationId": "<id>", "action": "reverify", "token": "<token>"}`. It re-proposes from a fresh
   snapshot and applies only if the token still matches. The token binds:
   - the operation and the action;
   - the journal generation and status;
   - Lidarr's release (monitored), track-link, track-file and lyric rows;
   - the whole-file hash of every bound path;
   - the measured payload of the added file;
   - the payload evidence: the incoming identity, its source and the recorded native result. Look for
   `APPROVAL_APPLIED ... action=reverify ... mutations=journal-only`.
6. System > Status no longer lists the operation. The next cycle records the download as `Imported`.

**If it is refused**, the proposal names each reason. The completed download must still be intact for a beta.3 operation (it
was in production): it is the only whole-file-verified copy of the incoming bytes. `resolve` remains available: it releases the
album block without claiming import completion.

## 8. Tests

| # | Requirement | Where |
|---|---|---|
| 1 | MP3 with native tag writing | Native `stock_tag_writing_changes_only_the_metadata_of_the_added_file` (NewFiles, AllFiles, Sync); daemon `three-addonly-tagging` (completes); LSIO `beta3-review` |
| 2 | MP3 without metadata changes | Native `without_tag_writing_the_added_file_is_byte_identical`; every existing Add-only lane (default No) |
| 3 | FLAC metadata writing | Native (NewFiles with cover, AllFiles without); Core `AP04`–`AP06` |
| 4 | Existing physical LRC of the missing track | Native (unchanged, never registered); daemon `three-addonly-tagging(-crash)`; LSIO |
| 5 | Modified or corrupted audio payload | Native `CorruptedTransfer`; Core `AP02`, `AP05`; journal `N03`; daemon `three-addonly-tamper` |
| 6 | Truncated transfers | Native `TruncatedTransfer` (stock still reports `Imported`); Core `AP03`, `AP05`; journal `N03` |
| 7 | Incorrect destination content | Native `WrongFile`; journal `N03` (unrelated container, occupied destination) |
| 8 | Interruption before and after the tag write | Native boundary snapshots; journal `N04` (`moved`, `tagged`, `boundary`); daemon `three-addonly-tagging-crash` (SIGKILL after the tag write; `register-placed`) |
| 9 | Between placement, row creation and linking | Journal `N04` (`row` → `link-placed-row`); native row-boundary snapshot; existing M19 lanes |
| 10 | Recovery of the production-shaped review | Journal `N02`, `N05`–`N07`; record specs; LSIO `beta3-review` (published beta.3 → candidate → `reverify`) |
| 11 | Preservation of files, rows, editions and downloads | Asserted in every test above |
| 12 | Native checkpoint absent / valid / contradictory / malformed / unreadable | Journal `N08` (reconciliation, register/link proposals and `reverify`); disk spec "M32 native checkpoint" (real files: each state on disk) |

## 9. Out of scope

- No replacement, no automatic importing, no change to identity rules or the storage gate.
- The full writer's **replacements** still compare whole files (writer NO-GO beyond Add-only).
- No new settings: tag writing stays the owner's choice.
