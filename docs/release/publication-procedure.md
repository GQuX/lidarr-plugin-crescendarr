# Publication procedure (audit-only pre-releases)

Publishing needs the owner's explicit approval for the exact commit, CI run, artifact and checksums. Nothing is built locally: the asset is always taken from the validated CI artifact.

## Why the order matters

Lidarr 3.1.6.5079's plugin installer and update check (`PluginService.GetRemotePlugin`) only consider releases whose `target_commitish` is a **default tree name, `main` or `master`**, when the plugin is installed from the plain repository URL (no `/tree/...`).

`gh release create --target <commit-sha>` records the raw SHA as `target_commitish`. That release is **invisible to Lidarr**: beta 1 users are not offered it, and a fresh install gets an older release, even though the tag and assets are correct.

`v0.25.0-audit-beta.2` was first published this way. The fix (owner-approved, 2026-12-06) changed only its `target_commitish` to `main`. The tag, assets and every other field stayed as they were.

## CI tiers (2026-12-07)

- **Pull requests:** only the tiers their changes affect. Plugin source changes run the release-flavor gate (`addonly-build.yml`), `identity-eval.yml` (identity and selective lanes, execution probe), M18 and M19 (shared journal and recovery), and M25 (audit build, shared adapter files). The heavy full-writer and historical suites (M17, M20–M24, M23 CIFS, M27, NFS, command queue, observer) run on their own changes. Superseded pull-request runs are cancelled automatically.
- **Before publication (mandatory):** dispatch `release-validation.yml` on `main` at the exact commit to be published. Every suite must be green, alongside the `addonly-build.yml` run that produced the candidate artifact. A release is never published on pull-request checks alone.
- **Artifact retention:** pull-request artifacts 7 days; dispatched safety runs, `release-validation` (called workflows inherit its event) and the release candidate 90 days. Evidence cited by a release is attached to or summarized in the release, not left only in Actions artifacts.
- **Workflow changes:** `workflow-lint.yml` (actionlint) runs on any `.github/` change and first in `release-validation`.

## Steps

0. **Full gate.** `release-validation.yml` is green on the exact commit to be published.

1. **Verify the artifact.** Download the exact validated CI artifact by its ID (`gh api repos/<repo>/actions/artifacts/<id>/zip`), and check that:
   - its digest matches the recorded one;
   - the native ZIP's SHA-256 matches the approved value;
   - `sha256sum -c` passes on its `.sha256` file;
   - the ZIP contains exactly `Lidarr.Plugin.Crescendarr.dll`, with the approved SHA-256;
   - the DLL's embedded version carries the validated commit (`<version>+<12-char commit>`).
2. **Create the tag at the exact validated commit,** then push it:
   ```sh
   git tag -a v<version> <validated-commit-sha> -m "v<version>"
   git push origin v<version>
   ```
   Then confirm the tag resolves to the validated commit: `gh api repos/<repo>/commits/v<version> --jq .sha`.
3. **Create the release from that existing tag, with `target_commitish=main`:**
   ```sh
   gh release create v<version> --verify-tag --target main --prerelease \
     --title "Crescendarr v<version> (audit-only)" --notes-file <final-notes.md> \
     <native>.net8.0.zip <native>.net8.0.zip.sha256
   ```
   - `--verify-tag` refuses to create a new tag, so the release can only use the tag from step 2.
   - Because the tag already exists, `--target main` sets only the release metadata; it cannot move the tag.
   - The notes must contain the line `Minimum Lidarr Version: 3.1.6.5079`.
4. **Verify identity and checksums:**
   - the tag still resolves to the validated commit;
   - `target_commitish` is `main`;
   - it is a pre-release, not a draft;
   - there are exactly two assets;
   - re-downloading both assets gives the approved checksums.
5. **Verify installer discovery** with `.github/workflows/postpublish-addonly.yml` (adapt the version constants; the previous published Add-only release is the update source). It runs the digest-pinned LinuxServer.io Lidarr against the **real** GitHub API (no mock) and checks:
   - the release is discoverable (`target_commitish` is a default tree);
   - the previous release is offered the update;
   - the installer downloads exactly the validated DLL;
   - restart succeeds and configuration is preserved;
   - opt-in features are Off;
   - the build reports itself as audit-only;
   - a fresh install gets the new release.

Never move a published tag, and never rebuild, retag, delete or republish a published release. Fix a metadata defect only with the owner's approval, and change only the field in error.

M27's mock GitHub (`tools/experiments/mock_github.py`) models `target_commitish`. M27 asserts that a SHA-targeted release is **not** discovered (a regression guard for this procedure).
