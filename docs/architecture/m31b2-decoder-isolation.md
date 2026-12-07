# M31b-2 research: fpcalc decoder isolation

**Status:** research complete for the pinned binaries. Operational fingerprinting stays **blocked**: see "Residual risk" and the decision requested at the end. Nothing here adds a runtime dependency or claims a sandbox.

**Harness:**
- `tools/experiments/fpcalc_decoder_isolation.py` traces the binary dynamically under `strace`, on x64.
- `tools/experiments/fpcalc_static_config.py` reads the embedded FFmpeg configuration without executing the binary, for all architectures.
- `.github/workflows/m31b2-decoder-isolation.yml` runs both in CI, with failing assertions.
- Local runs used a disposable container with **`--network none`**.

## Binary under test

| | |
|---|---|
| Binary | Lidarr 3.1.6.5079 bundled `fpcalc version 1.5.1 (FFmpeg Lavc58.134.100 Lavf58.76.100 SwR3.9.100)` |
| x64 SHA-256 | `085a1adf67b4a71a2e57b7b05bc425c1ea21b371b2b43049fc8ba37b53cb472b`, the pinned, calibrated build. The same file ships in the official glibc and musl tarballs and in the LSIO image |
| arm64 and arm | Different binaries (`bfcdd59a…`, `480b716d…`). They are covered by the **static** check only, because they couldn't be executed on the x64 test host |

## Scope of these findings (qualification, 2026-12-05)
The configuration and the traces establish how the decoder behaves **on ordinary and on the specific malformed inputs tested**.
- They show what this FFmpeg build **does by design**: no network protocols, only the input file opened, external references not followed, forced formats enforced.
- They are **not** guarantees against **arbitrary code execution**, or against every possible malformed input.
- A memory-corruption exploit in a demuxer or decoder runs **outside** those design properties: compiled-out protocols do not stop injected code from making system calls. Nothing here is a sandbox.

## Findings

### 1. What FFmpeg is compiled in (embedded configure string, all three pinned binaries checked in CI)
- **Networking:** `--disable-network`.
- **Protocols:** `--disable-protocols`, then only `--enable-protocol=file --enable-protocol=pipe`. There is no `http(s)`, `tcp`, `udp`, `rtmp`, `hls`, `concat`, `subfile`, `tee`, `data` or `crypto`.
- **Demuxers:** `--disable-demuxers`, then an allow-list of 45. It includes `mov`, `matroska`, `ogg`, `flac`, `mp3`, `wav`, `aiff`, `asf`, `rm`, `avi`, `flv`, `ape`, `tak`, `tta`, `wv`, `dsf`, `image2` and raw PCM variants. There is **no** `hls`, `concat`, `ffmetadata` or `tee` demuxer.
- **Other components:** filters, parsers, bitstream filters, encoders, devices and hardware acceleration are disabled; decoders are audio-only.

**Conclusion:** this build of FFmpeg has no code path that can open a network connection or a non-file URL, whatever the input says. That is **specific to these binaries**: an unpinned or differently built fpcalc may differ, which is one more reason only pinned hashes run.

### 2. Dynamic trace of the x64 binary (`strace -f`, `open*`/`socket`/`connect`/`execve`)

| Case | Result |
|---|---|
| Plain FLAC, MP3, WAV and M4A | Only the input file is opened. No socket, no `execve` |
| Content mislabelled (MP3 as `.flac`, MOV as `.mp3`) | Decoded by **content probing**; the extension is irrelevant. Only the input is opened |
| MOV/M4A with a QuickTime `alis` **external data reference**: sibling file, parent directory, `..` | The reference is parsed (verified with ffprobe 6.1 debug logging: volume, filename, `nlvl`, path), but FFmpeg **skips external tracks unless `enable_drefs` is set**, and fpcalc never sets it. **No attempt to open** the referenced file (strace). fpcalc reports "Not enough audio data" (exit 2) |
| Input name containing a printf pattern (`img%03d.wav`) | Opened literally as one file (probed as WAV). No sequence expansion |
| A text file of URLs (`http://127.0.0.1:9/…`, `file:///etc/passwd`, `concat:/etc/passwd`) named `.mp3` | Rejected: "Could not open the input file". No socket, no other file |
| **Forced demuxer** (`-format flac\|mp3\|wav\|mov\|ogg`) | A matching format decodes **identically** to probing (same item count). A mismatching format is **refused** (exit 2, no items) |

The CI assertions fail the workflow if any case opens a file besides its input, makes a socket or connect syscall, starts a process, decodes through an external reference, or if forced formats stop behaving as above.

### 3. Answers to the research questions

| Question | Answer (pinned binaries) |
|---|---|
| Which demuxers and protocols are compiled in? | §1: 45 audio-oriented demuxers; protocols `file` and `pipe` only; networking disabled |
| Does probing accept misleading extensions? | **Yes**: content decides, so the extension proves nothing |
| Can a staged input make the decoder follow references to other files? | QuickTime drefs exist in the format but are **not followed** (`enable_drefs` defaults off). None of the other compiled demuxers follow external references |
| Can a local input trigger network access? | **No**: networking and network protocols are not compiled in. No socket syscalls were observed |
| Can it access resources outside the staging directory? | Only the input path was opened in every case |
| Are there formats that need external resources to decode? | Only externally referenced QuickTime media, which is skipped |
| Does forced format selection reduce exposure? | **Yes**: it limits parsing to one chosen demuxer, and a mismatch is refused |
| Can safe container identification be done without another executable? | **Yes**: magic-byte identification in managed code (`fLaC`; ID3/MPEG frame sync; `RIFF…WAVE`; `OggS`; ISO-BMFF `ftyp`) selects the `-format`, and anything unidentified is refused |

## Residual risk (why fingerprinting stays blocked pending a decision)
- **Memory safety:** FFmpeg 4.4 (Lavf 58.76) is an old release with known memory-safety vulnerabilities in various demuxers and decoders. A maliciously crafted audio file could exploit them. fpcalc runs with **Lidarr's own privileges and filesystem view**: there is **no sandbox**, and none is claimed. Network *protocols* are absent, but code execution after an exploit would not be bound by FFmpeg's configuration.
- **Exposure is partially limited by:**
  - only library files Lidarr already holds are fingerprinted, and only after the tag and size checks;
  - forced demuxer selection keeps the most obscure demuxers (`asf`, `rm`, `ape`, `tak`, `mpc`, `dsf`, …) out of reach.
- **Deployment-level isolation** would add real containment: a container or service account with no network, a read-only root, and only the staging folder visible. That is outside the plugin's control.

## Recommended mitigations (for M31b-2b.2 and the orchestration increment)
1. **Identify, then force.** Classify each staged file by magic bytes into exactly one of FLAC, MP3, WAV, Ogg (Vorbis/Opus) or MP4/M4A, pass the corresponding `-format` (`flac`, `mp3`, `wav`, `ogg`, `mov`), and **refuse everything else** (`NotInspected: unsupported container`).
2. **Reject external QuickTime references** in our own box walker (any `dref` entry without the self-contained flag), as defence in depth should a future build enable drefs.
3. **Keep the static-config gate** for every pinned binary: a new pin is allowed only when its embedded configuration still shows `--disable-network` and only the `file`/`pipe` protocols.
4. **Uncalibrated binaries** (arm64, arm) stay unavailable for comparisons, as already decided.

## Decision (2026-12-05): option C
Operational fingerprinting stays **blocked** until an acceptable maintained, pinned decoder or a meaningful runtime sandbox is available. A newer decoder reduces known-vulnerability exposure but is not automatically a sandbox. Inactive development continues. The comparison of newer fpcalc builds, a minimal decoder, managed alternatives, a least-privilege worker and LSIO deployment isolation is in [`m31b2-decoder-options.md`](m31b2-decoder-options.md).

## Decision requested (original text, now decided above)
Whether operational fingerprinting may proceed, after the orchestration and D-state prerequisites, given the **unsandboxed FFmpeg 4.4 memory-safety residual risk**. The options are:
- **(a)** accept it with mitigations 1–3;
- **(b)** also require deployment-level isolation guidance;
- **(c)** keep fingerprinting blocked until a newer pinned fpcalc or a sandbox is available.

**Provisional choice:** (c), blocked, so nothing operational is enabled. Implementation of mitigations 1 and 2 continues, because it is useful in every option.
