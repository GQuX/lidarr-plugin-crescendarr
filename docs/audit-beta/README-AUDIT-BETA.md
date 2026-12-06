# Crescendarr audit-only beta: read-only preview for Lidarr

> **Current pre-release:** [v0.25.0-audit-beta.2](https://github.com/GQuX/lidarr-plugin-crescendarr/releases/tag/v0.25.0-audit-beta.2) (published December 6, 2026). The previous pre-release is [v0.25.0-audit-beta.1](https://github.com/GQuX/lidarr-plugin-crescendarr/releases/tag/v0.25.0-audit-beta.1) (November 24, 2026). Neither build can write to your music library.

## What it does

Crescendarr looks at completed downloads from the Lidarr download clients **you select**. For each one it shows, track by track, what a selective import would do:

- **Upgrade:** the incoming track is better according to the artist's Lidarr quality profile.
- **Keep:** your existing file is better or equal, so it would stay.
- **Add:** the track is missing from your library and present in the download.
- **Review:** something is ambiguous (a different edition, a shared file, a quality that can't be compared), so a write-enabled build would not act on its own.

It uses Lidarr's own matching and your quality profile.

**New in beta 2:**
- **Verified versus Tentative.** Each row has a *Verified action* (strict: complete embedded MusicBrainz IDs) and, separately, a *Tentative* hint. A tentative hint appears when Lidarr accepted the match and the file's own tags agree, but the IDs are missing. Tentative rows are never counted as changes.
- **Identification diagnosis:** *weak host match* versus *alternate edition*; incoming files that match no track.
- **MP3 refusal diagnosis:** where the frame chain broke, and whether the audio resumes later.
- **Lyrics3 v2:** an MP3 ending in a strictly valid Lyrics3 v2 tag (followed by ID3v1) is accepted.
- **Recording inventory (opt-in, Off by default):** a catalog-level duplicate report for your whole library.
- **Embedded-tag inspection (opt-in, Off by default):** checks the tags of duplicate candidates.

## What it cannot do

This build **cannot write to your library**. The code that imports, moves, deletes, recycles, relinks or registers audio or lyric files is not in this DLL at all, and the release pipeline checks that mechanically:
- a metadata/IL scan finds no library-mutation API;
- **no process-execution site** exists: no external program can be started;
- no writer, recovery, approval or fingerprinting type is present.

Specifically, it:
- never moves, deletes, renames, retags or recycles audio or lyric files;
- never changes TrackFile, Track, lyric or monitoring rows, or any Lidarr setting;
- never removes anything from a download client and never marks a queue item imported;
- **does not fingerprint audio** and never compares the audio itself. Acoustic fingerprinting is research only and is not in this build;
- **does not deduplicate** anything. The recording inventory is a report; every item is *NotEligible* for action.

Crescendarr writes only its own files to `<Lidarr AppData>/crescendarr-audit/`.

**Lidarr itself still does what you configured it to do.** If Completed Download Handling is on, Lidarr imports downloads its own way and can replace files that Crescendarr's preview would have kept. Scheduled rescans and metadata refreshes can also change your library. Crescendarr cannot prevent any of that.

## Requirements

| Requirement | Value |
|---|---|
| Lidarr | Official stable **v3.1.6.5079** (the only tested version; official binary or LinuxServer.io image). Pre-release Lidarr builds are not supported. |
| Platform | **Linux** only, including Docker images. On other operating systems the plugin stays inactive and reports an error. |
| Storage | Local disks and kernel-mounted SMB/CIFS libraries (tested read-only). |

## Install

**From Lidarr (recommended):**
1. Open System > Plugins > Install.
2. Enter `https://github.com/GQuX/lidarr-plugin-crescendarr`.
3. Restart Lidarr.
4. Check the log for `CRESCENDARR AUDIT_BUILD_READY version=0.25.0-audit-beta.2+… libraryWrites=impossible`.

**Manually (checksum-verified):**
1. Verify the download with `sha256sum -c Crescendarr-v0.25.0-audit-beta.2.net8.0.zip.sha256`.
2. Stop Lidarr.
3. Unzip **only** `Lidarr.Plugin.Crescendarr.dll` into `<AppData>/plugins/GQuX/lidarr-plugin-crescendarr/` (in Docker usually `/config/...`). This is the folder Lidarr's own installer and Uninstall button use.
4. Start Lidarr.

Installing changes nothing. Crescendarr does nothing until you configure it.

## Configure (Settings > Connect > + > Crescendarr)

| Field | Default | What to enter |
|---|---|---|
| Mode | **Disabled** | Disabled does nothing. **Audit only** turns the download preview on. |
| Download clients to observe | none | Pick the client(s) explicitly. Other clients' downloads are never read. |
| Allowed download folders | empty | The absolute folder(s) where those clients' completed downloads appear **as Lidarr sees them** (after remote path mappings), separated by `;`. Anything outside them is refused. |
| Audit interval (minutes) | 5 | Minimum time between automatic previews. A preview also runs at startup and when you run `CrescendarrAuditCycle`. |
| **Recording inventory** | **Off** | Off never runs it, even when the command is sent. **Daily** writes the catalog-level duplicate report about 10 minutes after Lidarr starts and then once a day. See *Resource usage*. |
| Audio inspection | Off | Used only when the inventory is Daily. **Embedded tags** reads the tags of duplicate candidates. |
| Audio inspection budget | 100 | Files whose tags may be read per inventory run (1–2000). |

## Read the results

- **System > Status:** a yellow warning when downloads *would* change your library (for example *"3 upgrade(s), 1 addition(s); 1 better existing file(s) would be kept"*), downloads needing review, and unreadable clients. A red error means the configuration is invalid.
- **`<AppData>/crescendarr-audit/report.md` and `report.json`** (schema 2): per album, each track's verified action, tentative hint, identity, current and incoming quality, reason, and whether its lyric would be kept.
- **`diagnostics-redacted.json`:** safe to share. Counts, states, reason codes and quality names only, with no paths, titles, artist names or download IDs.

### Recording inventory (opt-in)

With *Recording inventory: Daily*, three files appear in `<AppData>/crescendarr-audit/recordings/`:
- `inventory.md`: the readable summary. Start with its first tables;
- `inventory.json`: the full findings, including `availabilityCoverage`;
- `inventory-redacted.json`: safe to share.

The inventory groups files by MusicBrainz recording and lists:
- singles and EPs whose every recording appears on another release;
- releases that **must stay monitored** because they hold exclusive recordings;
- editions fully contained in another (standard versus deluxe);
- same-title recordings worth a catalog review.

Space is reported in separate figures: *theoretical*, *blocked while monitored*, *tag-verified potential* and *undecided*. The *action-eligible* figure is always **0**. These are **catalog-level findings, not verified audio**, and nothing is ever changed.

**Availability coverage and freshness:**
- To decide which copy of a recording is preferred, the inventory first checks that the copies exist at their recorded size. That is a file-status call only; no audio is read.
- It checks **at most 2,000 files per run** and **rotates** through your library across runs. In a large library a full pass therefore takes several days: for example about 24 daily runs for 250,000 tracks.
- A check from an **earlier run** may support a decision for up to **35 days**, as long as the file's path and size are unchanged. Such decisions say so, with the date (*"observed in an earlier run (oldest …); recheck before acting"*).
- Copies not checked yet, or whose check expired, keep their recording **undecided**, never *redundant*.
- Every run also checks each root folder. If a root folder does not answer, earlier checks of its files are **not** used in that run: those copies are unknown until the folder answers again. A copy found changed or missing by embedded-tag inspection replaces its earlier check immediately.
- Earlier checks are history, not proof that a file is available now; the report keeps their dates.
- `inventory.md` states how many copies were checked this run, how many rely on earlier runs and how many have no current check.

**Embedded-tag inspection (opt-in):**
- It reads the tags of duplicate candidates only, one file at a time, within the per-run budget, and caches them, so an unchanged file is not read again. Each cached file is still checked with one file-status call.
- A copy whose embedded IDs contradict the catalog, are ambiguous or can't be read sends its recording to review.
- **Tags verify metadata consistency, not that the audio is the same.**

## NAS behaviour

- An unreachable, frozen or unmounted share is reported as **unknown**, never *missing*, *new* or *redundant*.
- **The recording inventory's** availability checks and tag reads run on one bounded worker. A call that does not return in time stops further storage access for that run, and nothing else waits on it.
- **The download preview is not bounded that way.** While the server is frozen, an audit cycle can wait on the hung storage call (a stock-style wait). It resumes, and gives the same results, when the share answers again.

## Resource usage

- **The download preview** is light: it reads only the selected clients' completed downloads.
- **The recording inventory (opt-in)** reads Lidarr's whole catalog from its database and holds it in memory while it runs:
  - **measured inside a running Lidarr** (three runs back to back): peak memory about 0.4–0.5 GB at 10,000 tracks, 0.7–1.1 GB at 50,000, 1.0–1.6 GB at 100,000 and 2.2–3.3 GB at 250,000, against about 0.25–0.35 GB idle. Lidarr's .NET runtime does not always return this memory to the system right away, so consecutive runs showed higher peaks;
  - leave it **Off** on hosts with little memory;
  - it runs as one queued Lidarr command, once a day. During the measured runs other Lidarr commands ran at their usual speed, and the web API stayed responsive (95th percentile under 0.2 s while the inventory ran, a few milliseconds when idle).
- The release-gate document `docs/release-gates/beta2-release-candidate.md` records the measured database time, memory and responsiveness.

## Upgrade, roll back, uninstall

- **Upgrade from beta 1:** System > Plugins offers the update. Install it and restart.
  - Your Connect settings are kept.
  - The new settings read as *Recording inventory Off* and *Audio inspection Off*.
  - `crescendarr-audit/` is reused, and the report is rewritten in schema 2.
- **Roll back to beta 1:**
  1. Stop Lidarr.
  2. Replace the DLL in `plugins/GQuX/lidarr-plugin-crescendarr/` with the beta 1 DLL (verify its SHA-256).
  3. Start Lidarr.

  Beta 1 ignores the newer settings and the `recordings/` folder. Upgrading again restores them as they were.
- **Uninstall:**
  1. Delete the Crescendarr entry in Settings > Connect (or set Mode to Disabled).
  2. Click System > Plugins > Uninstall, or delete the plugin folder above while Lidarr is stopped.
  3. Restart Lidarr.
  4. Optionally delete `<AppData>/crescendarr-audit/`, which holds the reports, the inventory, the tag cache and the availability checks.

## Troubleshooting

| Symptom | Meaning and fix |
|---|---|
| Error: "not observing anything: invalid … settings" | Only Disabled and Audit only exist in this build. Re-save the Connect entry. |
| "selected download client N is missing or disabled" | Re-select the client, or enable it in Settings > Download Clients. |
| `RefusedUnsafePath`: outside the allowed download folders | Add the folder Lidarr actually sees to *Allowed download folders*, or fix the remote path mapping. |
| `SourceUnavailable` | The download folder is offline, moved or unreadable by Lidarr. |
| `LibraryUnavailable` | The artist folder or a tracked file can't be read: an unmounted share, a stale SMB mount or missing permissions. Crescendarr does **not** treat unreadable files as missing. |
| `AmbiguousSource` | Two clients or items report the same folder; nothing is inspected. Give each client its own folder. |
| The inventory never appears | *Recording inventory* is Off (the default). Set it to Daily. |
| Many recordings stay *undecided* | Availability checks are still rotating through a large library (see *Availability coverage*), or the copies were unreachable. |

## Privacy

- Nothing is sent anywhere.
- Local reports contain your artist, album and folder names and stay on your machine.
- Logs contain download IDs and short reasons.
- No download-client credentials are read or written by Crescendarr.

## Limitations (read before trusting a preview)

- A preview is what *this* plugin would decide, not a promise that a future write-enabled build will import.
- A *Tentative* row is a strong hint, not proof. A different recording with the same title, position and length (for example a remaster) can't be told apart without embedded IDs.
- Only incoming **MP3** files' frame integrity is verified. Other formats are trusted as complete when the client reports them complete.
- Lidarr's quality profile decides upgrades. Same-quality re-encodes are never upgrades.
- On an SMB/CIFS library, Lidarr's own rescans can re-import whole albums after an mtime drift. This is stock behaviour, and this build does not cause or prevent it.
- The recording inventory is catalog-level. It does not compare audio, and nothing in it is a recommendation to delete.
