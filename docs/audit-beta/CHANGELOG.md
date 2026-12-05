# Crescendarr change log (operator-facing)

## Unreleased (M31b, not published)

- **M31b-2b.2 (inactive):** bounded, budgeted staging of audio prefixes from the library into a private local folder, identified by content (FLAC, MP3, WAV, Ogg, MP4), with every staged file recorded before it exists and removed only when nothing holds it. Nothing calls it yet.

- **M31b-2b.1 (inactive):** a persistent, crash-safe, cross-process fingerprint reservation store in Crescendarr's local AppData folder (refused on network, temporary, container-layer or unknown storage; first-time setup and reopening are separate, so a lost store is never silently recreated), and an offline two-phase recovery tool bound to the exact reservation, with genuinely read-only inspection and operator attestations wherever ownership cannot be verified. Process absence is now trusted only on a procfs without `hidepid`. Nothing calls it yet.

- **M31b-2a (foundation, inactive):** a strictly isolated runner for Lidarr's own bundled fpcalc (pinned hashes, no shell, cleared environment, bounded output and time, process-tree kill, never a second process while one is unresolved). Nothing calls it yet; no fingerprinting happens in this build.

- **M31b-1.1:** a file whose size no longer matches Lidarr's record, or that changes, grows or disappears while its tags are being read, keeps no tag evidence or cache entry, loses its "available" status and sends its recording to review.

- **Opt-in audio evidence for the recording inventory (embedded tags):** reads tags only for duplicate candidates, one file at a time, within a per-run budget, cached and bounded on a frozen NAS. A contradicting, ambiguous or uninspectable copy sends its recording to review. "Tag-verified potential savings" (renamed from "verified actionable") need both copies tag-verified, and a separate *action-eligible* figure is always 0. Tag agreement verifies metadata consistency, not the audio. Reports describe what was actually read in each mode. Each tag read is bounded by what is left of the run's time budget. Still recommendation-only.

## Unreleased (M31a, not published)

- **Recording inventory (catalog level, read-only):** groups your library by MusicBrainz recording; finds singles and EPs covered elsewhere, exclusive B-sides, editions contained in a deluxe edition, and same-title recordings to review. It reports theoretical, blocked, verified-actionable (0) and undecided space separately. Storage checks are stat-only, bounded, and isolated on one worker thread; a frozen NAS gives *undecided*, never *redundant*.

## Unreleased (M29, not published)

**New**
- **Provisional identity** for files without embedded MusicBrainz IDs: when Lidarr accepted the match to your monitored edition and the files' own tags agree, the report shows a separate, clearly labelled *Tentative* Add/Keep/Upgrade. The verified action and every safety rule are unchanged; tentative rows are never imported or counted as changes.
- **Identification diagnosis** per album: *weak host match* (Lidarr's confidence check failed) is reported separately from a genuine *alternate edition*.
- Incoming files that match no track of the monitored edition are listed.
- **MP3 refusal diagnosis**: where the frame chain broke, whether audio resumes later (damage inside the audio) or not (trailing data), and the bytes at the break. Files are still refused exactly as before.
- Report schema 2 (`schema` field in `report.json` and the redacted diagnostics).

**Safety**
- An *Unknown* current or incoming quality is never compared: no Upgrade or Keep is inferred from it.
- M30: an MP3 ending in an exactly self-consistent Lyrics3 v2 tag followed by ID3v1 is no longer refused (the real Rocks Off case). The audio before it is still checked frame by frame; any other trailing data is still refused.

## 0.25.0-audit-beta.1 (published November 24, 2026)

First **audit-only** build: it previews selective imports and cannot write to the library.

**New**
- Previews, per track, whether a completed download would **Upgrade**, **Keep** (your better file stays), **Add** a missing track, or needs **Review**. Each row shows the current and incoming quality and whether the existing lyric is kept.
- Observes only the Lidarr download clients you select, with ordinary names, through Lidarr's own client integrations. No downloader credentials or APIs are used directly.
- Refuses download folders outside your allowed folders, reached through symbolic links, or claimed by two clients.
- Never mistakes an unreadable library (unmounted share, no permission) for missing tracks.
- Reports through System > Status, `crescendarr-audit/report.md` and `report.json`, plus a redacted diagnostics file you can share.
- Re-evaluates each download when your library, quality profile or monitored edition changes (M24), without repeating unchanged log lines.

**Safety**
- No importer, recovery, salvage or approval code is compiled into this build. A metadata/IL scan in CI rejects any build that could mutate the library.
- Settings default to **Disabled**. Only *Disabled* and *Audit only* exist. A mode injected through the database is rejected.
- Files are written only under `<AppData>/crescendarr-audit/`.

**Known limitations:** see `README-AUDIT-BETA.md`.
