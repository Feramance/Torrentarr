# Release Process

Torrentarr releases are driven by **Create a Release**. Every release is tied
to an immutable master commit and must pass the full **CI gate** and
classification checks before publishing.

## Starting a release

Run **Actions → Create a Release → Run workflow** on master and select
`patch`, `minor`, `major` or `build`. The optional source SHA must match the
dispatch revision. A push to master with a commit message beginning with
`[patch]`, `[minor]`, `[major]` or `[build]` also requests a release.
Pushing a tag does not initiate a release.

The release workflow controls all version fields and generated configuration schema
artifacts. Torrentarr's major version is one ahead of qBitrr's. Versions use
`MAJOR.MINOR.PATCH-BUILD`; patch, minor and major increments reset the build
segment to 1. Build releases increment that segment only.

## Credentials and protected branches

Configure the repository-scoped fine-grained `PAT` secret with read and write
access to Actions, Contents and Pull requests. Metadata read access is automatic.
Release and weekly automation use this token to push branches, create and merge
PRs, and dispatch normal CI. Check and classification verification uses the
built-in GitHub token with read permissions. Fine-grained PATs do not expose
Checks permissions. The built-in token also handles dependency submission,
release publication, package publishing and Pages deployment.

Keep `DOCKERHUB_USERNAME` and `DOCKERHUB_TOKEN` configured for the production
Docker Hub repository. A rehearsal repository requires its own separate PAT,
Docker Hub credentials and `DOCKERHUB_IMAGE` repository variable (namespace/repository).
Place production automation secrets in the `release-automation` environment and
registry credentials in `release-publish`, restricting both to master. Never point a
rehearsal at the production image.

Require both `CI gate` and `automation/classification` through branch protection
and keep the branch up to date. The merge policy requires the same checks.
In **Settings → Actions → Policies**, allow `pull_request_target` and
`workflow_dispatch` for `.github/workflows/classify-prs.yml`. The classifier
uses the trusted master revision supplied by GitHub.
Enable administrator enforcement, conversation resolution, read-only default
workflow permissions, full-SHA action references and secret push protection
after verifying the new workflows in an isolated rehearsal.

## Validation

Every PR runs the five native Linux x64/ARM64, Windows x64, macOS x64/ARM64
builds, non-live tests, standalone runtime and packaged backup/restore checks.
Frontend lint/tests/build, Docker permissions on both native architectures,
workflow and classifier tests, config schema generation, pinned OpenAPI parity,
documentation build and internal links, and CodeQL analysis of C#,
JavaScript/TypeScript, Python and workflows are required. External documentation
link checking is advisory. Documentation-only pull requests run the same
required validation matrix. Intel macOS uses complementary test filters on
parallel native runners, covering the entire non-live suite.

PR and nightly images are promoted only after applicable validation. Candidate
images are assembled from the individual tested native images and are pulled
and smoke-tested using their registry digests.

## Release stages

1. Confirm that the exact master source SHA passed the CI gate. If validation
   is missing, dispatch it and wait. A moved master or failed gate stops the
   release request.
2. Generate the version bump, synchronize the config schema, create the
   request's version PR and wait for its full CI and classification. Capture
   the merged commit as the immutable distribution revision.
3. Create or recover a GitHub release draft targeting that commit.
4. Build and test standalone packages for all five target platforms. Upload
   the ten Host/Worker binaries, `SHA256SUMS`, a `RELEASE.json` source-revision
   manifest and build attestations; download
   the uploaded assets and verify their checksums.
5. Build native Docker candidates, test their digests on both architectures
   and verify image revision and version metadata.
6. Generate and merge the complete changelog PR through the same required CI
   and classification checks.
7. Promote verified version-specific Docker tags in both registries, publish
   the GitHub release with its committed notes, then promote channel tags.
8. Deploy documentation when the successful release workflow completes.

The release stays in draft status until the assets, changelog and versioned
images are verified. Version and changelog PRs use the release run ID rather
than the attempt number. If a release fails, rerun the original workflow
(or its failed jobs) to resume that request and inspect its existing draft,
PRs and candidates. Starting another release before an unpublished version
bump has been recovered is rejected. An older rerun cannot move current
channel tags backwards.

## Distribution

| Tag | Updated by |
| --- | --- |
| `latest` | Every published release |
| `stable` | Patch, minor and major releases |
| `vX.Y.Z-N` and `X.Y.Z-N` | The verified immutable release image |
| `nightly` | A validated master revision |
| `pr-N` | Validated same-repository PR preview |

Images are published to Docker Hub and GHCR for `linux/amd64` and
`linux/arm64`. Standalone releases contain matching Host and Worker binaries
for Linux x64/ARM64, Windows x64 and macOS x64/ARM64. Install the matching pair.
Use `sha256sum -c SHA256SUMS` on downloaded release assets, or verify the
GitHub build attestation.

## Weekly build releases

The weekly workflow runs Monday at 06:00 UTC. It automatically merges eligible,
non-major dependency PRs only after the full required CI and a fresh
classification contract pass. It refuses to merge unrelated or truncated
change sets and verifies the unchanged PR head.

Build-release requests require that the newest published release be more than
seven days old and the unreleased range contain eligible dependency or
automation changes. The workflow waits for CI on the exact refreshed master
commit, dispatches validation if missing, and passes the verified SHA into the
release workflow. A manual run must opt in with `dispatch_build_release=true`.

## Release checklist

- Confirm the full CI gate and classification are successful.
- Confirm the exact source revision and release type.
- Confirm the repository-scoped PAT and Docker Hub credentials are current.
- Verify the draft's binary checksums and both Docker version tags.
- Confirm GitHub release notes, channel tags and documentation are published.
- For a failed release, rerun the same request and verify its recorded state.

## Regenerating the OpenAPI spec

The documentation embeds Swagger UI using `docs/assets/openapi.json`.

1. Regenerate it with `python3 scripts/generate-openapi-from-qbitrr.py`.
2. Run `bash scripts/check-openapi-drift.sh` to verify qBitrr parity.
3. Commit any changed specification with the route changes.

The regular parity gate compares a pinned upstream release. The upstream
master drift workflow reports upstream differences separately from download
or comparison failures.
