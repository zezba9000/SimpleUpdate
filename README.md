# SimpleUpdate

SimpleUpdate is a .NET 10 library for desktop apps distributed as portable ZIP files through public GitHub Releases. SimpleSync, SimpleShare and SimpleChat use it for a quiet startup check and a **Check for updates** button. Checking never installs anything. **Install and restart** replaces the running copy, so finish active calls, transfers or syncs first.

## Install an updatable app

Download the release ZIP that matches your OS **and architecture**. Extract the entire archive into a writable, dedicated directory and launch the app executable there. For SimpleSync on macOS, move the entire extracted `SimpleSync.app` bundle to a writable location. On Unix use an extractor that preserves executable bits, such as `unzip`.

The initial installation must come from an updater-ready ZIP. An older installation without `simpleupdate.files.json`, a development build, or the output of a plain `dotnet publish` can’t be safely pruned in place. Start with a freshly extracted release; the updater does not guess which pre-existing files belong to the app. User settings, chat history and sync folders are not part of the package.

## Release contract

`simpleupdate.json` sits beside the executable and travels with **every** release:

```json
{
  "app": "SimpleSync",
  "repository": "https://github.com/zezba9000/SimpleSync",
  "version": "1.2.3"
}
```

- `app` is the executable's basename (without `.exe`), starting with a letter or digit and containing only ASCII letters, digits, `-` and `_`.
- Publish a stable GitHub Release tagged `v1.2.3`. SimpleUpdate queries `/repos/{owner}/{repo}/releases/latest`, not branches, source archives or GitHub issue labels. Versions are compared numerically: `1.10.0` is newer than `1.9.0`. Equal versions, older versions and prereleases do not trigger installation.
- The uploaded **asset filename** is `<app>-<rid>.zip`, e.g. `SimpleSync-win-x64.zip`, `SimpleChat-linux-arm64.zip` or `SimpleShare-osx-x64.zip`. The RID uses the running process architecture. No fuzzy matching or architecture fallback. GitHub must report the size and `sha256:` digest for the asset.
- Flat ZIPs contain the executable, config, dependencies and `simpleupdate.files.json` directly at the ZIP root. A bundle ZIP instead contains `<app>.app/`, with its manifest at the bundle root and its config and executable under `Contents/MacOS/`. Keep the same layout between versions. Do not wrap a flat release in a versioned directory.
- `simpleupdate.files.json` is a JSON array of **all package file paths except itself**, relative to the install root, e.g. `["SimpleSync.exe", "SimpleSync.dll", "simpleupdate.json"]` for an illustrative three-file payload. Use `/` separators, regular files, unambiguous portable names, and Unix executable modes for Unix binaries. Use the publisher to generate this list.
- Use a single-disk ZIP (stored or deflated, not encrypted or ZIP64). The ZIP and each individual file may be at most 1 GiB; the expanded package may be at most 2 GiB and contain up to 16,384 entries.

## What happens during an update

1. The library reads the local config, checks the latest public release over HTTPS and selects the exact ZIP for this app. A missing asset, unavailable repository, or network error is distinct from “up to date”.
2. After confirmation it downloads the ZIP into a private work directory under the system TEMP folder, checks its size and SHA-256 against GitHub, extracts it there, and validates paths, ownership manifest, executable, repository, app name and new version. A bad download leaves the running app alone. GitHub's digest checks the uploaded bytes; it is not an independent publisher signature.
3. A temporary copy of the **current** app runs in helper mode, without starting the UI or services. A short-lived launcher exits first so the helper survives shutdown. The helper confirms the requesting process identity over a current-user pipe, checks the destination, then terminates that app's process tree. It does not kill other instances by name or request administrator privileges.
4. The helper installs the staged files, removes files owned by the old manifest but missing from the new one, and leaves unrelated files alone. An unrelated file that blocks an incoming package path is a conflict, not permission to overwrite it. Ordinary install errors trigger rollback.
5. The helper starts the app from its original installation path. The restarted app removes the temporary download/staging/helper directory once the helper has exited.

Allow space in TEMP for the ZIP, extracted release and current helper copy, and space in the install directory for the file transaction. Close other copies running from that directory if files are locked. Post-shutdown errors are logged to `simpleupdate.log` in the app's local application-data directory (`%LOCALAPPDATA%\<app>` on Windows). If a power loss or disk error leaves the app unable to start, extract a known-good release into a new directory and launch that copy. Do not delete user settings or mesh folders to repair a binary installation.

## Integrating another app

Reference `SimpleUpdate/SimpleUpdate.csproj` and copy `simpleupdate.json` to both build and publish output (`CopyToOutputDirectory` and `CopyToPublishDirectory`). Call `RunHelper` **before** initializing UI, databases, single-instance locks or network listeners:

```csharp
if (SimpleUpdate.AppUpdater.RunHelper(args)) return;
// Start the normal app.
```

In the UI, `await AppUpdater.CheckAsync(token)` yields `null` or an `AvailableUpdate` with a `Version` string. After the user confirms, `await update.InstallAsync(token)`. Leave the process running: the helper controls shutdown and relaunch. Handle exceptions so offline checks or failed preparation do not prevent normal app startup. On relaunch, `AppUpdater.TakeInstallError()` returns any post-shutdown installation error once. The optional linked source `integrations/Avalonia/UpdateButton.cs` supplies this flow without coupling the core library to an Avalonia version.

## Publishing and testing

Check out `SimpleUpdate` beside the application repository. From the **app** repo, run `publish_to_github.bat 1.2.3` on Windows or `sh publish_to_github.sh 1.2.3` on Unix. To create a local ZIP without publishing, use e.g. `publish_to_github.bat 1.2.3 --package-only win-x64`. The scripts align app/config versions and produce self-contained archives with their ownership manifests. See the [publisher instructions](tools/README.md) for prerequisites, output and release behavior.

From the **SimpleUpdate** repo, run `dotnet test SimpleUpdate.slnx`. Tests use local fixtures rather than GitHub, including an isolated app with a real child process to exercise shutdown, replacement, stale-file cleanup and restart.
