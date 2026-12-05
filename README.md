# Crescendarr

**Selective, quality-aware track previews for [Lidarr](https://github.com/Lidarr/Lidarr).**

Crescendarr is a single additive Lidarr plugin designed to evaluate individual tracks from completed album downloads without needlessly replacing better existing audio or losing `.lrc` lyrics. The published plugin is **audit-only**: it reports decisions but cannot perform imports or modify the music library.

## Current status

| Build or milestone | Status | What it does |
| --- | --- | --- |
| **[v0.25.0-audit-beta.1](https://github.com/GQuX/lidarr-plugin-crescendarr/releases/tag/v0.25.0-audit-beta.1)** | **Published pre-release** (November 24, 2026) | Read-only previews with strict MusicBrainz identity and edition checks. This is the only published plugin version. |
| **M29 / M30** | Merged into `main`, **not released** | Unverified-but-tentative track previews, clearer identification diagnostics, and narrowly validated Lyrics3 v2 MP3 trailer handling. **Not present in the published beta.** |
| **M31 design / M31a** | **Merged into `main`, not released or deployed** ([#73](https://github.com/GQuX/lidarr-plugin-crescendarr/pull/73), [#74](https://github.com/GQuX/lidarr-plugin-crescendarr/pull/74)) | Recording-first deduplication research and the read-only catalog inventory. Neither is part of the published beta. |
| **Write-enabled importer** | **Production NO-GO** | Experimental code is exercised only in disposable CI. Stock Lidarr import, lyric and SMB recovery behavior remain blockers. |

**Do not install a writer build on a real library.** The published audit-only pre-release is the only supported release artifact. A newer `main` commit does not imply a newer published plugin.

## Install the published audit-only beta

Tested host: **Lidarr 3.1.6.5079 on Linux/.NET 8**, including the LinuxServer.io image `3.1.6.5079-ls49`. Other versions and operating systems have not been validated.

1. In Lidarr, open **System > Plugins > Install**.
2. Enter `https://github.com/GQuX/lidarr-plugin-crescendarr`.
3. Restart Lidarr and check the log for `CRESCENDARR AUDIT_BUILD_READY` with `libraryWrites=impossible`.
4. To preview downloads, configure **Settings > Connect > Crescendarr**. The default mode is **Disabled**. Select **Audit only**, the download clients to observe, and allowed completed-download folders.

The exact downloadable ZIP, checksum and pinned source commit are in the [published release](https://github.com/GQuX/lidarr-plugin-crescendarr/releases/tag/v0.25.0-audit-beta.1). The release is immutable; later work in this repository does not change its contents.

## What the beta previews

| Preview | Meaning |
| --- | --- |
| **Upgrade** | A candidate meets the artist's Lidarr quality profile and strict identity rules. |
| **Keep** | The existing file is better or equal under the planner's policy. |
| **Add** | A verified track is missing and present in the download. |
| **Review** | Edition, identity, quality or file ownership is ambiguous; nothing is authorized. |

The published beta writes only its own diagnostics beneath `<Lidarr AppData>/crescendarr-audit/`, including `report.md`, `report.json` and `diagnostics-redacted.json`. It cannot import, move, delete, retag, relink, recycle, approve, or settle library or download files.

**Important:** stock Lidarr's **Completed Download Handling** and rescans operate independently. Crescendarr's `Keep` preview does **not** prevent stock Lidarr from importing a download and replacing files or removing registered lyrics. Review any critical downloads with that distinction in mind.

## Design and safety boundaries

- **One plugin:** no Lidarr fork or companion daemon. It observes download clients through Lidarr's configured integrations, without a direct SABnzbd API dependency.
- **Strict identity:** the published beta requires matching embedded MusicBrainz identities and the monitored edition before claiming a verified change. M29's tentative identity layer is currently unreleased.
- **Quality:** stock profile preferences determine comparisons; a larger file or higher sample rate alone is not proof of better mastering.
- **Storage:** an offline, missing or blocked SMB/CIFS library is never permission to assume files are absent. A stalled CIFS recovery remains under investigation in [issue #72](https://github.com/GQuX/lidarr-plugin-crescendarr/issues/72).
- **Lyrics:** preserving existing registered and sidecar lyrics is a release-blocking requirement for any future writer.

## Documentation

- [Audit beta guide](docs/audit-beta/README-AUDIT-BETA.md) and [published beta release notes](docs/release/v0.25.0-audit-beta.1.md).
- [M25 read-only acceptance evidence](docs/release-gates/m25-audit-beta.md) and [M27 release-readiness tests](docs/release-gates/m27-release-readiness.md).
- [M29 provisional-identity design](docs/release-gates/m29-provisional-identity.md) and [M30 Lyrics3 fix](docs/release-gates/m30-lyrics3v2.md), **merged but not yet released**.
- [Documentation map](docs/README.md), [engineering history](FEASIBILITY.md) and [issue #72](https://github.com/GQuX/lidarr-plugin-crescendarr/issues/72).

Historical milestone documents may say a release or feature was "not yet published". Those statements describe the state **when that milestone was written**; refer to the release page and this status table for current publication state.

## Development and contributions

The shared planner is in `src/Crescendarr.Core/`; the read-only plugin is in `src/Crescendarr.Lidarr.AuditPlugin/`; and the experimental, CI-gated writer prototype is in `src/Crescendarr.Lidarr.Plugin/`. Regression and disposable-host safety suites are in `tests/` and `tools/experiments/`.

Crescendarr is licensed under [0BSD](LICENSE). Please redact download IDs, filesystem paths and private library details before posting reports to GitHub issues.
