# Publishing SimpleChat, SimpleShare and SimpleSync

Run the app's `publish_to_github.bat` (Windows) or `publish_to_github.sh` (POSIX shell). Both use the same publisher from a **sibling checkout named `SimpleUpdate`**. For example, `dev/SimpleShare` and `dev/SimpleUpdate` must share a parent. No published SimpleUpdate package or Python dependencies are required.

## Commands

```text
publish_to_github.bat VERSION [--package-only [RID] | --upload-only]
sh publish_to_github.sh VERSION [--package-only [RID] | --upload-only]
```

`VERSION` is a stable `MAJOR.MINOR.PATCH`, e.g. `1.2.3`, without `v`, leading zeroes, or a prerelease suffix. Components must fit the .NET assembly version range (0–65534).

```sh
# Local test of one target (no GitHub access or changes)
sh publish_to_github.sh 1.2.3 --package-only linux-x64
# Build the entire release set locally
sh publish_to_github.sh 1.2.3 --package-only
# Build the entire set and publish it
sh publish_to_github.sh 1.2.3
# Retry the upload from the completed all/ directory without rebuilding
sh publish_to_github.sh 1.2.3 --upload-only
```

All three apps support `win-x64`, `win-x86`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64` and `osx-arm64`. A single RID is accepted **only** after `--package-only`. For example, `publish_to_github.bat 1.2.3 --package-only win-arm64` builds only the Windows ARM64 release ZIP without uploading it.

Install Python 3.7 or later (standard library only; use a maintained Python version) and a .NET SDK that builds `net10.0` with `dotnet publish`. The Windows wrapper looks for `py -3`, then `python3`; the shell wrapper uses `python3`. Set `SIMPLEUPDATE_PYTHON` to an interpreter executable path to override either. NuGet must have the app dependencies and self-contained runtime packs for the selected RIDs cached or available from a feed. Package-only does not invoke Git or `gh`; once the dependencies are cached it also works with a local-only NuGet source.

## What gets built

Modes that build archives update the version in the app `.csproj`, `simpleupdate.json` beside the executable, Windows `app.manifest` (`VERSION.0`), and both SimpleSync `build/Info.plist` version fields. The edits stay in the app checkout for review, including after a build failure. No commit, push or branch change is performed.

Each RID gets a fresh self-contained Release publish, including fresh SDK intermediates. Both the ZIP publisher and the apps' local publish scripts use `TrimmedPublish.props`: partial .NET trimming removes unused runtime code while preserving reflection-based app models, and debug symbol files are excluded. ZIPs are under the app's `artifacts/publish/releases/vVERSION/all/`, or `.../vVERSION/RID/` for a single-RID test. A failed build does not replace the previous successful set. Outputs from a single-RID test never become release inputs.

Each asset is exactly `App-RID.zip`. Flat ZIPs have the apphost, config and `simpleupdate.files.json` at the root. SimpleSync on macOS contains `SimpleSync.app/`: the executable and config are in `Contents/MacOS`, the plist and icon remain in their normal bundle locations, and `simpleupdate.files.json` is at the **bundle root**. The manifest is a JSON array containing all owned **files**, with slash-separated paths relative to that install root; the manifest itself is implicitly owned and is not listed. Native executables carry Unix execute bits in the ZIP even when the publisher runs on Windows. The publisher does not sign or notarize macOS bundles.

## GitHub publication and retries

For publication, install Git and the [GitHub CLI](https://cli.github.com/) (Windows: `winget install --id GitHub.cli --exact`). The publishing account needs write access to releases and tags in the public repository named by `simpleupdate.json`.

The publisher uses `gh`’s existing login. If it is missing or stale, the publisher asks Git’s configured HTTPS credential helper for the target GitHub repository without prompting (for example, Git Credential Manager on Windows). A working Git credential is used only for this run; it does not change `gh auth status` in your shell. If neither login works, run `gh auth login --hostname github.com`. An explicit `GH_TOKEN` or `GITHUB_TOKEN` takes precedence: if it is rejected, replace or unset it before retrying.

The publisher checks CLI availability, authentication and repository visibility before changing version files or starting a build. The binaries are built from the current local files. The script targets the app's `HEAD` for the release tag; GitHub must already have that commit. It does **not** commit or push source changes. If you want the source tag itself to include the stamped version, run package-only first and commit and push that version bump before publishing.

Publication builds all ZIPs, checks any existing tag, then creates a draft `vVERSION` against the app commit. The script uploads the expected assets, verifies GitHub's full asset set, sizes and SHA-256 digests, then publishes the draft as a stable, latest release.

If upload or verification fails, the release stays a draft. From the same app commit, retry with `VERSION --upload-only` to use the ZIPs in `artifacts/publish/releases/vVERSION/all/`. This checks that every expected archive is present and readable and contains the requested app, repository and version, without stamping or rebuilding anything. A published release, conflicting tag, foreign draft, or unexpected draft asset is not overwritten or deleted. If the final response was lost, check whether the release is already public before retrying. Do not run simultaneous publishers for the same app/version.

## Offline publisher tests

From `SimpleUpdate`, run `python3 -B tools/test_publish.py` (`py -3 -B tools\test_publish.py` on Windows). These tests use disposable fixtures for all 21 assets and an in-memory GitHub CLI stand-in. They exercise version changes, manifest ownership, ZIP layout, execute modes, failed builds, digest mismatch, draft retries, and refusal to overwrite a public release. No real release is contacted or created.
