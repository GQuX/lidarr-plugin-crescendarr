# Crescendarr full-release roadmap (2026-12-06)

**Product goal:** selective per-track importing from completed album downloads that **preserves better existing tracks and their lyrics**, on unmodified stock Lidarr, as a single plugin. Recording deduplication is an optional extension.

**Standing rules:**
- Write-enabled stays NO-GO until stage 3's gate passes and you approve it.
- **Acoustic fingerprinting is a separate, non-blocking research track.** Option C stays in force for decoder security; no stage below depends on fingerprinting.
- Every stage ends with your explicit approval. Nothing is published, deployed or merged without it.

**Notation:** **M** = mandatory release requirement; *O* = optional enhancement.

## Stage 1: updated audit beta (`v0.25.0-audit-beta.2`)

**Scope:** the features merged since beta 1 (M29, M30, M31a, M31b-1, M31b-1.1). The plan is in `v0.25.0-audit-beta.2-plan.md`.

| | Acceptance criterion (measurable) |
|---|---|
| **M** | M25, M24 and the M23 audit lanes, M27 (LSIO with real SABnzbd and CIFS) and native characterization all green on the RC commit. Re-runs only for documented infrastructure failures |
| **M** | Byte-reproducible DLL and package (two builds identical); `AUDIT_SCAN_OK`; writer build rejected; per D2, no process site in the DLL |
| **M** | Upgrade beta1→beta2 **and rollback beta2→beta1** through Lidarr's installer, with the new settings present; library, lyrics, DB rows and settings snapshots unchanged |
| **M** | Inventory scale: one build ≤ 10 s at 250k synthetic tracks (**met by PR #88: 5.2 s**); harness numbers recorded in `beta2-scale-benchmarks.md` |
| **M** | Release notes state what it can and cannot do (plan §6); README and CHANGELOG match the DLL |
| *O* | *Recording inventory Off/Daily* setting (D3); a Lidarr 3.2.x develop smoke test (D6); a capped `inventory.md` for very large libraries |

## Stage 2: real-library read-only validation

**Scope:** **you** run beta 2 on your own Lidarr in audit-only mode. I never access production.

| | Acceptance criterion |
|---|---|
| **M** | Daily audit cycles (and, if enabled, inventories) over an observation period, **provisionally two weeks**: the period is a provisional gate, adjusted to the evidence actually collected. **Zero Crescendarr-attributed** changes to library audio, lyrics or stock settings, and **zero unauthorized** database mutations. The evidence is your before/after snapshot script, which I will provide. The review is split three ways: **(a) stock Lidarr's own changes** (imports, rescans, renames: attributed through stock History and kept separate); **(b) expected plugin-owned changes** (its Connect settings row and files under `crescendarr-audit/`: listed and reviewed); **(c) anything else**, which is a failure |
| **M** | The redacted diagnostics (`diagnostics-redacted.json`, `inventory-redacted.json`) shared back show: 0 errors, the inventory duration, probe coverage and undecided counts |
| **M** | Each preview checked by hand for ≥ 20 real downloads. Every disagreement is triaged (plan error, identity gap or stock behaviour) and either fixed or documented |
| **M** | NAS behaviour is proven in **disposable** environments (M23, M27, the D-state experiment): previews show *unknown*, never *missing*, and resume afterwards. **No production NAS disruption is required**; a deliberate outage on your own system happens only if you separately authorize it. On your library, record any *naturally occurring* unavailability seen in the reports |
| *O* | Embedded-tag inspection enabled and its coverage measured over several days |

## Stage 3: guarded manual selective-import beta

**Scope (approved, D5):** **Add-only** first: missing tracks from a completed download, one download at a time, after an explicit typed approval. *Upgrade* comes in 3b.

**Add-only is not automatically safe.** Crescendarr itself replaces nothing, but stock Lidarr participates: the native import runs stock code, and stock rescans and extra-file handling can touch the album (#41). The Add-only beta must **prove** that existing audio and lyrics stay untouched **even when stock Lidarr participates in the import or a rescan**.

| | Acceptance criterion |
|---|---|
| **M** | **W1 fixed:** a lost, empty or unreadable journal root blocks every album with possible unfinished work (the #81 lifecycle pattern). Specs cover a vanished mount, an empty replacement and an independent new process |
| **M** | **#72 resolved:** deterministic freeze after `NATIVE_IMPORT` with the kernel stack captured. The defined outcome (the command waits, then journal recovery after restart, never a Completed claim) is proven under resume **and** under SIGKILL |
| **M** | **#7:** host-visible honest states for Add-only, at least *NoImprovement*, *PartialApplied*, *RequiresReview* and *RecoveryRequired*, with tests for empty, partial and interrupted runs |
| **M** | CDH coexistence documented and tested for the chosen mode. The approval flow must refuse when stock has already imported the download |
| **M** | An operator approval surface usable without the API (a Connect-page action or report links), with the typed token kept |
| **M** | A disposable matrix green: local, CIFS `soft`, CIFS `hard` (stall policy), SIGKILL at every journal boundary, SABnzbd and Blackhole |
| **M** | The IL scan for the writer build: mutation sites exactly the journaled executor's, and nothing reachable from scheduled code (manual only) |
| **M** | **Existing audio and lyrics untouched while stock participates:** disposable lanes cover an Add-only import followed by a stock rescan; Completed Download Handling acting on the same download; and a rescan interleaved with the import. Each asserts byte-identical existing audio and lyrics and unchanged rows for every untouched track |
| **M** | Real-library trial (yours): Add-only on ≥ 10 albums with a backup taken first. Post-checks show only the approved additions, with stock changes attributed separately |
| **3b M** | **#41 proven guard:** album-wide lyric preservation across stock rescans interleaved with an Upgrade (the source-pinned case from #41 plus daemon lanes), before *Upgrade* is enabled |
| *O* | Per-track selection inside a download, and approval batching |

## Stage 4: automatic selective importing

| | Acceptance criterion |
|---|---|
| **M** | Stage 3 (including 3b) in real use without an unexplained outcome over an observation period, **provisionally 4 weeks** (a provisional gate, adjusted to the evidence actually collected) |
| **M** | Unattended cycle re-validated (the M20 design, revised by stage 3's lessons): one operation in flight globally; review instead of acting on any doubt; health surfacing |
| **M** | Settlement and retention: the plugin registry and the stock queue are consistent; tested across a restart, a client retry and a failed job |
| **M** | Writer paths at scale: 50k-track library lanes with no command-thread starvation (measured responsiveness of stock commands during a cycle) |
| *O* | Policy knobs (lossless only, minimum quality gain) |

## Stage 5: optional recording deduplication

| | Acceptance criterion |
|---|---|
| **M** | The inventory's catalog findings validated on your real library (stage 2). The false "redundant" rate is 0 on the reviewed sample |
| **M** | Actions limited to **monitoring changes or recycle-bin moves**, never permanent deletion, each under typed approval with a single-recording-file check, lyric-only-copy protection and an availability check at action time |
| **M** | Audio evidence: embedded tags verified on both copies, the current rule. Fingerprint evidence stays optional and review-only until stage F |
| *O* | Space reports and scheduling |

## Stage 6: stable full release

| | Acceptance criterion |
|---|---|
| **M** | Stages 1–4 complete (5 optional); no open P0 or P1 issue; every gate document green on the release commit |
| **M** | Supported-version policy: tested on the current Lidarr stable (and on .NET 10 if Lidarr's release has moved, see below); an ABI probe in CI |
| **M** | Install, upgrade, rollback and uninstall proven for each supported install type (official binary, LSIO) |
| **M** | Docs: operator guide, troubleshooting, data locations, recovery procedure (including the offline tool) |
| *O* | Upstream alignment: if Lidarr PR #6166 (selective import) lands, adapt the writer to it rather than duplicating it |

## Independent tracks (non-blocking)

- **F. Acoustic fingerprinting research (option C):** the managed-decoder spike; re-tracing Lidarr's next bundled fpcalc once a release ships one; real-audio calibration on consented, disposable copies. **#87** remains the dispatchable D-state experiment.
- **P. Platform:** Lidarr `develop` moved to **.NET 10** together with fpcalc 1.6.2 (2026-11-17). Before the next Lidarr *stable* release, the plugin needs a .NET 10 build and ABI check. That will gate stage 1 or 6, depending on timing.

## Prioritized remaining release blockers

| Priority | Blocker | Stage |
|---|---|---|
| 1 | D1–D4 decisions; release-prep PR; RC gates (plan §7) | 1 |
| 2 | Rollback beta2→beta1 with the new settings (not yet proven) | 1 |
| 3 | Merge the perf PR #88 (quadratic inventory build) **before** the beta; decide D7 (probe-window rotation) | 1 |
| 4 | .NET 10 readiness, before Lidarr's next stable | 1 or 6 |
| 5 | W1: journal-root loss looks like "nothing to recover" | 3 |
| 6 | #72: post-import SMB stall (recurred 2026-12-05) | 3 |
| 7 | #7: honest completion states | 3 |
| 8 | CDH coexistence; approval UX | 3 |
| 9 | #41: lyric guard across rescans | 3b |
| 10 | #58: durability beyond process events (document the power-loss limits) | 6 |
