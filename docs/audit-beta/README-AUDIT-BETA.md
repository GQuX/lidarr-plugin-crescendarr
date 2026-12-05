# Crescendarr audit-only beta: read-only preview for Lidarr

> **Published audit-only pre-release:** [v0.25.0-audit-beta.1](https://github.com/GQuX/lidarr-plugin-crescendarr/releases/tag/v0.25.0-audit-beta.1) (November 24, 2026). It cannot write to your music library. Test cautiously on your supported Lidarr host; stock Completed Download Handling still operates independently.
>
> **Release/version distinction:** this guide also documents M29/M30 changes merged into `main` but not yet published. Their tentative previews, schema 2 and Lyrics3 support are **not part of v0.25.0-audit-beta.1**.

## What it does

Crescendarr looks at completed downloads from the Lidarr download clients **you select**. For each one it shows, track by
track, what a selective import would do:

- **Upgrade**: the incoming track is better according to the artist's Lidarr quality profile.
- **Keep**: your existing file is better or equal, so it would stay.
- **Add**: the track is missing from your library and present in the download.
- **Review**: something is ambiguous, for example a different edition, a shared file or a quality that can't be compared. In this case a write-enabled build would not act on its own.

It works out the identification and the quality comparison with Lidarr's own matching and your quality profile.

## What it cannot do

This build **cannot write to your library**. The code that imports, moves, deletes, recycles, relinks or registers
audio or lyric files is not in this DLL at all, and the build pipeline checks that mechanically. Specifically:

- It never moves, deletes, renames, retags or recycles audio or lyric files.
- It never changes TrackFile, Track, lyric or monitoring rows, or any Lidarr setting.
- It never removes anything from a download client and never marks a queue item imported.

Even if someone edits its settings in the database or sends Crescendarr import commands through the API, nothing is
imported. Those commands do not exist in this build.

Crescendarr writes only its own diagnostic files to `<Lidarr AppData>/crescendarr-audit/`.

**Lidarr itself still does what you configured it to do.** If Completed Download Handling is on, Lidarr imports
downloads its own way. Scheduled rescans and metadata refreshes can also change your library. Crescendarr cannot
prevent any of that.

## Requirements

| Requirement | Value |
|---|---|
| Lidarr | Official stable **v3.1.6.5079**, the only tested version. Other versions may refuse to load the plugin. |
| Platform | **Linux** only (including Docker images). On other operating systems the plugin stays inactive and reports an error. |
| Storage | Local disks were tested. A kernel-mounted SMB/CIFS library was tested with the write-enabled build in M23. See *Limitations*. |

## Installation options

**GitHub URL installation (published audit-only beta):** On the tested Lidarr 3.1.6.5079 Linux host, open **System > Plugins > Install** and enter:

`https://github.com/GQuX/lidarr-plugin-crescendarr`

Lidarr downloads the published `net8.0.zip` release asset and requests a restart. After restarting, verify `CRESCENDARR AUDIT_BUILD_READY` and `libraryWrites=impossible` in the logs. Leave its Connect mode Disabled until you intend to preview. The published release is frozen; newer features on `main` are not installed by this URL until a newer release is explicitly published.

**Manual install (published, checksum-verified asset):**

1. Verify the download:

   ```sh
   sha256sum -c Crescendarr-v0.25.0-audit-beta.1.net8.0.zip.sha256
   ```

2. Stop Lidarr.
3. Unzip **only** `Lidarr.Plugin.Crescendarr.dll` into `<Lidarr AppData>/plugins/GQuX/lidarr-plugin-crescendarr/`. In Docker, AppData is usually `/config`. Use exactly this folder: it is the one Lidarr's own installer and **Uninstall** button use. If an earlier test left a copy in `plugins/GQuX/Crescendarr/`, delete that folder first, or Lidarr loads the plugin twice.
4. Check that the DLL matches the `SHA256SUMS` file inside the zip:

   ```sh
   sha256sum <that folder>/Lidarr.Plugin.Crescendarr.dll
   ```

5. Start Lidarr. The log shows:

   ```
   CRESCENDARR AUDIT_BUILD_READY version=... libraryWrites=impossible
   ```

Installing changes nothing. Crescendarr does nothing until you configure it.

## Configure (Settings > Connect > + > Crescendarr)

| Field | What to enter |
|---|---|
| Mode | **Disabled** is the default and does nothing. **Audit only** turns the preview on. |
| Download clients to observe | Pick the client(s) explicitly. Downloads from other clients are never read. |
| Allowed download folders | The absolute folder(s) where those clients' completed downloads appear **as Lidarr sees them**, after remote path mappings. Separate several folders with `;`. Anything outside them is refused and listed as refused. |
| Audit interval | Minutes between automatic previews. A preview also runs at startup and when you run the `CrescendarrAuditCycle` command. |

## Read the results

- **System > Status**: a yellow warning when downloads *would* change your library, for example *"3 upgrade(s), 1 addition(s); 1 better existing file(s) would be kept"*. It also reports downloads needing review and clients that could not be read. A red error means the configuration is invalid.
- **`<AppData>/crescendarr-audit/report.md`**: a readable table per album with each track's action, current and incoming quality, the reason, and whether its lyric would be kept.
- **`report.json`**: the same data, machine-readable.

### Unreleased M31a: Recording inventory (catalog level, not in the published beta)

This section describes M31a on the development branch, not the frozen v0.25.0-audit-beta.1 release.

Once a day, starting about 10 minutes after Lidarr starts, the audit build also writes three files to `<AppData>/crescendarr-audit/recordings/`:
- `inventory.md`: the readable summary;
- `inventory.json`: the full findings;
- `inventory-redacted.json`: a version safe to share.

The inventory groups your files by MusicBrainz recording. It lists:
- **singles and EPs** whose every recording appears on another release;
- releases that **must stay monitored** because they hold exclusive recordings;
- **editions fully contained in another,** such as standard vs deluxe;
- **same-title recordings** worth a catalog review.

**Optional audio evidence (M31b, off by default):** set *Audio inspection* to *Embedded tags* and the inventory reads the tags of duplicate candidates only. It reads one file at a time, within a per-run budget, and caches the results, so an unchanged file is never opened again. Each copy is then marked as agreeing with the catalog, incomplete (no MusicBrainz ID, not assumed wrong), contradicting, ambiguous, or not inspectable. Contradictions and doubts send that recording to review. Nothing is ever changed. **Tag agreement verifies metadata consistency, not the audio waveform:** two files can carry the same recording ID and still contain different audio.

These are **catalog-level findings, not verified audio.** With *Audio inspection* off (the default) no audio file is opened; with *Embedded tags* only the tags of duplicate candidates are read. Nothing is ever changed, and every item is marked *NotEligible*. Space figures are kept apart: *theoretical*, *blocked while monitored*, *tag-verified potential savings* (both copies' tags agree; **not** permission to delete anything), *undecided*, and *action-eligible*, which is always **0** in this build. If your NAS is unreachable or frozen, the affected recordings are *undecided*, never "missing" or "redundant".

### Unreleased M29: Verified vs Tentative (report schema 2, not in the published beta)

Each track row now has separate columns:

| Column | Meaning |
|---|---|
| **Verified action** | What the strict planner decides. Only this column could ever drive a write-enabled build. Files without complete embedded MusicBrainz IDs are always `Review` (`UNVERIFIED_IDENTITY`) here. |
| **Tentative (unverified)** | A preview-only *Add*, *Keep* or *Upgrade* for files whose identity is **Provisional**. Never imported, never approved, never counted as a would-be change. |
| **Identity** | `Verified` (all four embedded MusicBrainz IDs match), `Provisional` (Lidarr accepted the match **and** the file's own title, track/disc number, length, album and artist tags agree, but the IDs are missing or incomplete), or `Unverified` (the *Why* column lists every doubt). |

Every album also gets an **Identification** line:
- **Identified**: Lidarr accepted the match to the edition you monitor.
- **Weak host match**: Lidarr's own confidence check failed (for example *album match 33% (needs 80%)*). Its guess, even when it names another edition, is not treated as an identification.
- **Alternate edition**: Lidarr confidently matched a *different* edition of the album. Editions are never merged.

Tentative rows never appear for: rejected Lidarr matches, a different edition, joint artist credits that differ from the library artist (e.g. *Dave & Central Cee* vs *Dave*), titles that differ (remixes, edits), tracks shorter than 10 s, repeated or symbol-only titles, extra files, duplicate recordings, any conflicting embedded ID, or a current file whose quality Lidarr reports as *Unknown*.
- **`diagnostics-redacted.json`**: safe to share in a bug report. It contains only counts, states, reason codes and quality names, with no paths, titles, artist names or download IDs.

## Upgrade, roll back, uninstall

- **Upgrade**: stop Lidarr, replace the DLL with the newer one (verify it first), start Lidarr. Your settings and `crescendarr-audit/` are kept.
- **Roll back**: the same steps with the previous DLL. The state files are compatible.
- **Uninstall**:
  1. Delete the Crescendarr entry in Settings > Connect.
  2. Stop Lidarr.
  3. Delete `<AppData>/plugins/GQuX/lidarr-plugin-crescendarr/`, or use System > Plugins > Uninstall, which deletes the same folder.
  4. Start Lidarr.
  5. Optionally delete `<AppData>/crescendarr-audit/` to remove all audit data.

## Troubleshooting

| Symptom | Meaning and fix |
|---|---|
| Error: "not observing anything: invalid … settings" | Only Disabled and Audit only exist in this build. Re-save the Connect entry. |
| "selected download client N is missing or disabled" | Re-select the client, or enable it in Settings > Download Clients. |
| `RefusedUnsafePath`: outside the allowed download folders | Add the folder Lidarr actually sees to *Allowed download folders*, or fix the remote path mapping. |
| `SourceUnavailable` | The download folder is offline, moved or unreadable by Lidarr. |
| `LibraryUnavailable` | The artist folder or a tracked file can't be read: an unmounted share, a stale SMB mount or missing permissions. Crescendarr will **not** treat unreadable files as missing. |
| `AmbiguousSource` | Two clients or items report the same folder. Nothing is inspected. Give each client its own folder. |

## Privacy

- Nothing is sent anywhere.
- The local report contains your artist and album names and folder names, and stays on your machine.
- Logs contain download IDs and short reasons.
- No download-client credentials are read or written by Crescendarr. Lidarr's own client implementation talks to the client.

## Limitations (read before trusting a preview)

- The preview is what *this* plugin would decide. It is not a promise that a future write-enabled build will import.
- A *Tentative* row is a strong hint, not proof: a different recording with the same title, position and length (e.g. a remaster) cannot be told apart without embedded IDs or fingerprints.
- Only the incoming **MP3** files' frame integrity is verified. For FLAC and other formats Crescendarr relies on what the client reports as complete.
- Lidarr's quality profile decides upgrades. Same-quality re-encodes are never treated as upgrades.
- On an SMB/CIFS library, Lidarr's own rescans can re-import whole albums after a mtime drift (a stock Lidarr behaviour documented in M23). This build does not cause or prevent that.
- A remote path mapping problem shows up as `RefusedUnsafePath`. It is never silently ignored.
