# Crescendarr change log (operator-facing)

## 0.25.0-audit-beta.2 (release candidate, not published)

Still **audit-only**: it previews and reports, and cannot write to the library.

**New**
- **Verified versus Tentative** (report schema 2).
  - Files without embedded MusicBrainz IDs can get a separately labelled *Tentative* Add/Keep/Upgrade, when Lidarr accepted the match to your monitored edition and the file's own tags agree.
  - Tentative rows are never counted as changes. The verified action and every safety rule are unchanged.
- **Identification diagnosis per album:** *weak host match* (Lidarr's confidence check failed) versus *alternate edition*; incoming files that match no track are listed.
- **MP3 refusal diagnosis:** where the frame chain broke, whether audio resumes later, and the bytes at the break. Files are still refused exactly as before.
- **Lyrics3 v2:** an MP3 ending in an exactly self-consistent Lyrics3 v2 tag followed by ID3v1 is no longer refused. The audio before it is still checked frame by frame.
- **Recording inventory** (catalog level, read-only, **opt-in: Settings > Connect > Recording inventory = Daily**, default Off). It groups your library by MusicBrainz recording and finds:
  - singles and EPs covered elsewhere;
  - exclusive B-sides that keep a release monitored;
  - editions contained in a deluxe edition;
  - same-title recordings to review.

  Space is reported as theoretical, blocked while monitored, tag-verified potential and undecided. *Action-eligible* is always 0.
- **Rotating availability coverage.** The inventory checks at most 2,000 files per run and rotates through the library across runs instead of re-checking the same files. Checks from earlier runs (path and size unchanged, at most 35 days old) may support a decision, which then says so with the date. Unchecked copies stay undecided, never redundant.
- **Embedded-tag inspection** (opt-in, with the inventory): reads the tags of duplicate candidates only, within a per-run budget, cached. A contradicting, ambiguous or unreadable copy sends its recording to review. Tags verify metadata consistency, not the audio.

**Safety**
- An *Unknown* current or incoming quality is never compared: no Upgrade or Keep is inferred from it.
- Unknown storage (an unreachable share, a filesystem error) is never treated as Missing. A file that changes size or modification time while being inspected keeps no evidence.
- The release DLL contains **no process-execution site** and no fingerprinting code. The dormant fingerprint research foundation is compiled out of the release build and checked by the release scan.

**Performance**
- The inventory's catalog analysis is about 30× faster on large libraries: one build takes 5 s instead of 159 s at 250,000 tracks. The report is written without an extra in-memory copy.

**Compatibility**
- Upgrading from beta 1 keeps your Connect settings; the new settings start Off.
- Rolling back to beta 1 is supported: beta 1 ignores the new settings and files.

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
