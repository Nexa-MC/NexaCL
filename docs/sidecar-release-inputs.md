# Independent Sidecar release inputs

A launcher source build requires neither the plugin SDK nor a PluginSidecar
checkout. In release CI, NexaCL builds Market from a pinned source checkout and consumes
the reviewed PluginSidecar image when its lock is present. Packaging adds the
publisher's detached signatures and verifies the results in the portable archives. All plugin-specific managed code, native libraries
and UI assets remain inside the PluginSidecar image.

## Build Market in launcher CI

`eng/release/market-sidecar-source.lock.json` pins the private Market repository,
full source revision, its Host ABI reference and its independent runtime version.
Configure `MARKET_SIDECAR_READ_TOKEN` on the NexaCL repository with Contents read
access to the private Market repository. Checkout credentials are discarded before
building, and only the executable and its provenance leave the build step. A
missing credential or source mismatch stops the job before packaging.

Each target runner verifies the pinned project, publishes NativeAOT, and records
its image hash, size, CI run and launcher commit. The packaging step signs those
exact bytes. Distribution verifies every portable archive against all six
provenance records before exporting the signed Sidecar catalog and per-platform
images. `NexaCL-Update` mirrors those assets from the verified public launcher
release. Compatible launchers can install the Market component independently.

## Produce reviewed inputs

In `Nexa-MC/PluginSidecar`, run `distribution-build.yml` with `expected_sha` set to
the full reviewed commit. The workflow builds all six RIDs on matching runners.
It tests a lone image with no adjacent native/UI dependencies, concurrent native
extraction cleanup, and a real authenticated Host session importing and invoking
a Wasm guest. macOS ad-hoc signing occurs before the artifact hash is recorded.

Only after that run succeeds, run `publish-distribution-inputs.yml` with its run
ID and the same commit. The publication workflow verifies the successful run's
repository, workflow and commit, requires exactly six images, and publishes an
immutable `plugin-inputs-<commit-prefix>` prerelease with `provenance.json`.
These are unsigned inputs, not end-user installable releases.

## Enable a component in the launcher release

Review and commit `eng/release/plugin-sidecar.lock.json` with:

- `repository` and `inputRepository`: `Nexa-MC/PluginSidecar`.
- `commit` and `buildRun`: the complete source commit and successful distribution run.
- `inputRelease`: the immutable input prerelease tag.
- `runtimeVersion`: the actual Worker version, not the launcher version.
- `hostReference`: the full Host commit pinned by the Worker's reference lock.
- `minimumHostVersion`: the first launcher product release providing those generic APIs.
- `artifacts`: all six RIDs, each with the exact `size` and lowercase `sha256` from the verified provenance.

Never use zero hashes, an unverified cross-compilation, a branch name or an old
Host minimum version to fill this file. Until this reviewed lock exists,
PluginSidecar is explicitly omitted; the pipeline reports that omission. This is
not evidence that the plugin-enabled release is complete.

`independent_sidecars.py` fetches each pinned image, signs it, verifies it through
the NativeAOT Host, checks every portable archive and exports a combined update
catalog. Catalogs require the same component set on all RIDs and reject duplicate
identities. Re-exporting one component preserves the others. macOS outer-bundle
sealing temporarily holds all `.nsc` files so their signed bytes cannot change.

## Market refresh without a launcher release

The launcher updater offers Sidecar updates only from the signed catalogs of the
newest launcher release in its channel, and a release without launcher packages
breaks launcher update discovery. A Market-only update therefore rewrites the
Market part of that existing release instead of creating a new tag.

1. Merge the Market change and update `market-sidecar-source.lock.json` (commit,
   `runtimeVersion`) through a reviewed pull request.
2. Run **Refresh Market Sidecar in a published release** from `main` with the
   release `tag` and the exact `expected_sha` of that reviewed commit.

`refresh_sidecars.py` builds Market from the lock on all six RIDs, verifies the
published `SHA256SUMS` and catalogs with the pinned key, refuses anything but a
higher Market runtime version, then rewrites only the six Market images, the six
catalogs and `SHA256SUMS` (signed again). Installers, portable packages,
`Nexa-Release.json` and differential packages keep every published byte, so the
launcher's own update verification is unaffected; portable packages keep the
Market they bundled and the updater replaces it after install. Images upload
before checksums and catalogs, so a catalog never names unpublished bytes.

The update repository mirrors the result on its next scheduled run: it verifies
the complete source distribution and replaces only that Market update set
(`publish_updates.refresh_sidecars`). Any other differing byte is still refused.

## Verification boundary

The local release tests exercise real GPG signatures, archive export, altered
hashes, mismatched runtime sets, duplicate identities and macOS sealing failure
recovery. The native Worker test establishes Linux behavior when run on Linux;
it does not substitute for successful Windows or macOS distribution jobs.
A CI billing or runner failure must be resolved before recording those artifacts
or publishing a plugin-enabled launcher release.
