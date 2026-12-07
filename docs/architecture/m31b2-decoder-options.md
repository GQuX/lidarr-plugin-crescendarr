# M31b-2 research: decoder and isolation options

**Status:** research only, 2026-12-05. **Decision in force: option C.** Operational fingerprinting stays blocked until an acceptable maintained, pinned decoder or a meaningful runtime sandbox is available. Nothing here adds an execution path, a dependency or a pin. A newer decoder **reduces known vulnerability exposure; it is not a sandbox.**

**Companion:** [`m31b2-decoder-isolation.md`](m31b2-decoder-isolation.md) characterised the current binary.

**How these facts were gathered:**
- Binaries were inspected **statically only** (hash, size, embedded version strings), never executed, each in its own fresh scratch directory.
- Upstream facts come from the Lidarr, acoustid and Openur repositories (GitHub API) and from NuGet.

## 1. Facts established

| # | Fact | Source |
|---|---|---|
| F1 | **Current:** Lidarr 3.1.6.5079 bundles fpcalc **1.5.1** with FFmpeg 4.4 (Lavc 58.134, Lavf 58.76). The binaries come from `src/Runtimes`, copied from the chromaprint v1.5.1 release (December 2021) and a Lidarr Azure build. | #82; Lidarr commit `c725b11db` (removed `src/Runtimes/README`) |
| F2 | **Upstream is maintained again:** chromaprint **1.6.0** (2025-08-28; FFmpeg 8 support), **1.6.1** (2026-07-28), **1.6.2** (2026-10-15). acoustid publishes static fpcalc binaries for linux x86_64 and arm64 and for macOS. Not listed: Linux arm (32-bit) and musl. | acoustid/chromaprint releases |
| F3 | Upstream fpcalc **1.6.2 linux-x86_64**: SHA-256 `4dc7e0bc…7a9d96`, 5,401,536 bytes, static. It embeds **Lavc 62.11.100 / Lavf 62.3.100** (FFmpeg 8.0). **No configure string is embedded**, so #82's static-configuration gate cannot verify it. | static inspection |
| F4 | **Lidarr `develop` already switched:** commit `c725b11db` "Bump fpcalc to 1.6.2" (2026-11-17), now `Openur.ChromaprintStatic` **1.6.2.14**. It came together with **.NET 10**. The latest release, **v3.2.1.5196** (2026-11-08), predates the switch, so **no released Lidarr ships it yet**. | Lidarr `Lidarr.Core.csproj` history, releases |
| F5 | **`Openur.ChromaprintStatic`:** a NuGet package of static fpcalc builds for linux (x64, arm64, arm), linux-musl (x64, arm64), Windows and macOS. Built by `github.com/Openur/chromaprint-static-build`: created 2026-08-16, no license file, no stars, renovate-driven. Its scripts at the packaged commit pin **chromaprint 1.6.2** and **FFmpeg 9.1** (the HEAD value) from the official tarballs. | NuGet registration, nuspec, repository |
| F6 | **Openur's FFmpeg configuration** mirrors the current one: `--disable-everything`, `--disable-network`, `--disable-protocols` plus `file` and `pipe` only, `--disable-demuxers` with an allow-list (including `image2`, `asf`, `ape`, `avi`, `flv`, `matroska`, `mov`…), and decoders, parsers, bitstream filters, encoders and hardware acceleration disabled. The configuration is visible **in the build script only**; the binaries do not embed it. | `packages/common.sh` |
| F7 | `Openur.ChromaprintStatic` 1.6.2.14 linux-x64 fpcalc: SHA-256 `545e5fb0…768736`, 5,629,512 bytes, **Lavc 63.24.100 / Lavf 63.16.100**. linux-musl-x64 is `5a84c0fb…99017b`; linux-arm64 is `2b02d64e…a8eb6`. Package SHA-256 `481539ac…79a9d`. | static inspection |
| F8 | **Docker's default seccomp profile allows Landlock** (`landlock_create_ruleset`, `landlock_add_rule`, `landlock_restrict_self`; moby PR #43991). Creating namespaces (`unshare` / `clone` with `CLONE_NEWUSER` and similar) is denied there without `CAP_SYS_ADMIN`. | moby default profile |
| F9 | **AcoustID.NET** (wo80) is a managed C# **reimplementation** of chromaprint, under LGPL-2.1 inherited from chromaprint. NuGet 1.3.2.1 targets netstandard2.0. Its maintenance status and output parity with fpcalc are **not verified** here. | GitHub and NuGet |

**Consequence of F4:** the next Lidarr release will very likely replace the pinned binary and move to .NET 10. Our locator then refuses every launch (fail closed, as designed), and the plugin itself must be rebuilt for .NET 10. Re-pinning and **re-calibration** are both required, because a different FFmpeg resampler and decoder can shift fingerprints.

## 2. Options compared

| | A. Current bundled fpcalc 1.5.1 | B. Maintained newer fpcalc (Lidarr's next bundle, or upstream 1.6.2) | C. Minimal self-built decoder | D. Managed decoders + managed chromaprint | E. Dedicated least-privilege worker | F. Deployment-level isolation (LSIO) |
|---|---|---|---|---|---|---|
| **What runs** | FFmpeg 4.4 parsing library files, with Lidarr's privileges | FFmpeg 8.0 (upstream) or 9.x (Openur), with Lidarr's privileges | FFmpeg built with only the demuxers and decoders we need (flac, mp3, wav/pcm, ogg+vorbis/opus, mov+aac) | No native code: C# decoders plus a C# fingerprinter inside Lidarr's process | fpcalc (A–C) inside a restricted child | fpcalc in a separate container with `--network none`, read-only root, only staging mounted |
| **Known-vulnerability exposure** | **High:** 2021 codebase, unpatched | **Lower:** current releases, but the exposure returns over time without a re-pin cadence | Lowest native attack surface (5 demuxers instead of 45). Still C | **No native memory-safety class.** Managed bugs become exceptions or DoS (bounded by our time and memory limits) | As A–C, but an exploit is confined | As A–C, but an exploit is confined to an empty, network-less container |
| **Is it a sandbox?** | No | **No** | No | Not needed against memory corruption; parsing still runs in Lidarr's process (DoS risk) | **Yes, if achievable** (see below) | **Yes**, outside the plugin |
| **Compatibility** | Calibrated today (x64) | Needs re-pin and re-calibration; Openur adds musl and arm | Our own calibration and our own builds for every architecture | **Fingerprint parity with fpcalc unproven.** Comparisons are internal (our own pairs, never AcoustID), so parity matters only for consistency across our own runs | Same as the binary it wraps | Same as the binary it wraps |
| **Maintenance** | None, but a growing risk | Follows Lidarr; a re-pin and re-calibration per bump | **High:** we would own an FFmpeg build pipeline and its CVE watch | Medium: vendored source to maintain. AAC/M4A has no well-established pure-managed decoder (open gap) | High: policy code, plus a helper binary or P/Invoke | Operator-owned; documentation only from us |
| **Distribution** | Already on disk | Already on disk once Lidarr ships it (no second dependency) | **A second native dependency** we would ship per architecture | Compiled into the plugin DLL (no separate runtime dependency) | A helper binary to ship and pin, or P/Invoke | Compose snippet or docs; no plugin change |
| **Reproducibility** | Fixed hashes | Upstream: official, not reproducible-build-attested. Openur: a 3-month-old third-party repository with no license and signed by NuGet only | Ours: can be made reproducible, at a cost | Source-level, fully reproducible | Depends on the helper | n/a |
| **Licensing** | FFmpeg LGPL/GPL (Lidarr's distribution) | Same; Openur's build repository has **no license file** | We would distribute FFmpeg ourselves (LGPL obligations) | AcoustID.NET LGPL-2.1; NLayer and NVorbis MIT; Concentus BSD. **Our repository is 0BSD**, so LGPL source would need separate handling | Same as the wrapped binary | n/a |
| **Integration complexity** | Done (inactive) | Low: a new pin plus calibration | High | Medium–high: a new provider, decoding pipeline and calibration | High: our rules forbid P/Invoke and extra exec sites. Landlock needs syscalls managed code cannot make, so a helper binary would be required. Docker's default seccomp blocks namespaces | Low for us, real effort for operators |

## 3. Findings per option

- **A (current):** unacceptable for operational use under option C. It stays pinned only for the disposable tests and the experiment branch.
- **B (newer fpcalc):** this is the **most likely path to unblocking**, because Lidarr itself is about to ship it (F4). That means no second runtime dependency, and the binary is already on users' disks.
  - **Open questions before accepting a B pin:**
    - (1) Which build will the **release** ship? Openur 1.6.2.x (FFmpeg 9.x), or something else.
    - (2) Openur's provenance: third-party, no license, young. Is the build reproducible from the stated commit and tarballs? A CI job could rebuild and compare.
    - (3) The static-configuration gate must change. The configuration is not embedded, so it must be verified from the build script at the packaged commit, plus #82's **dynamic** trace (no sockets, no other files, forced formats).
    - (4) Re-calibration of the comparison bands (#85).
  - **It is still not a sandbox.**
- **C (minimal self-built decoder):** the best native attack-surface reduction, but it makes us an FFmpeg distributor with a CVE-watch obligation. That is not proportionate for an inactive, recommendation-only feature. Not recommended now.
- **D (managed):** the only option that **removes** the native memory-safety class without a sandbox, and it adds no separate runtime dependency (source compiled into the plugin).
  - **Blockers to investigate:**
    - AAC/M4A decoding: no well-established managed decoder found, so M4A would be `NotInspected`;
    - AcoustID.NET's maintenance and its LGPL-2.1 licence versus our 0BSD repository;
    - CPU and memory cost inside Lidarr's process. The bounded worker latches rather than kills, and a managed decoder cannot be killed, only abandoned.
  - **It also removes the process, the D-state and the reservation machinery** for these formats, which simplifies the safety case considerably.
  - Worth a **disposable spike**: FLAC + MP3 + Ogg/Vorbis + WAV, then compare bit-error rates with fpcalc on the existing synthetic corpus.
- **E (in-plugin sandbox):** not achievable within the current rules.
  - Landlock and seccomp need syscalls (`prctl`, `landlock_*`, `seccomp`) that .NET cannot make without P/Invoke, which is forbidden.
  - A wrapper binary (bubblewrap, `setpriv`, a small C helper) adds an execution site and an executable to pin.
  - Namespaces are blocked by Docker's default seccomp (F8).
  - The only rule-compatible piece is what we already do: cleared environment, `/` as working directory, bounded resources, no shell.
- **F (deployment-level isolation):** real containment that is compatible with LSIO:
  - a sidecar container running a pinned fpcalc with `--network none`, `--read-only`, `--cap-drop ALL`, `no-new-privileges`, a non-root UID, and only the staging folder mounted (read-only for it);
  - the plugin and the sidecar exchange work through a file queue in staging.
  - **It changes the architecture** (no local process, a new IPC and trust boundary) and depends on operators. It is a candidate for "meaningful runtime sandbox" under decision C, but not a near-term step.

## 4. Recommendation (for review; nothing implemented)

1. **Keep C in force.** Do not re-pin to any 1.6.x until a Lidarr **release** ships one and the questions in §3 B are answered.
2. **Track Lidarr's release:**
   - when a release ships the new fpcalc, run #82's static and dynamic harness against it;
   - extend the configuration gate to verify the build script at the packaged commit;
   - re-run calibration.
   - **That is the earliest point at which the user could reconsider option C with a maintained decoder.** It still would not be a sandbox.
3. **Run a disposable spike of D** (managed FLAC/MP3/Vorbis/WAV plus a managed fingerprinter) to measure fingerprint consistency and cost. It is the only path that removes the native memory-safety class without operator involvement.
4. **Document F** as the recommended hardening for operators who want fingerprinting with any native decoder, independent of 1–3.
5. **Prepare for .NET 10**, because Lidarr `develop` has moved. The plugin build and the audit scan will need a compatibility check before any future Lidarr release. This is independent of fingerprinting.

## 5. Not verified (explicitly)
- Execution behaviour (traces) of either 1.6.2 binary: only static inspection was done here.
- Whether Lidarr's next **release** keeps `Openur.ChromaprintStatic`.
- Openur build reproducibility.
- AcoustID.NET maintenance and parity.
- Managed AAC availability.
- Current CVE lists per FFmpeg version (not enumerated here).
