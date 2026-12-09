# SimpleUpdate

SimpleUpdate is a .NET 10 library for updating portable desktop apps from public GitHub Releases. Keep the core independent of any UI framework. SimpleChat, SimpleShare and SimpleSync are its first consumers.

- Read `simpleupdate.json` beside the application executable. It identifies the app, its GitHub repository URL and the installed release version. A check must not modify the installation or stop the app.
- Check GitHub's latest stable release; compare numeric `major.minor.patch` versions, not strings. Select the ZIP by exact application name, OS and process architecture (`App-win-x64.zip`, for example). Never fall back to another architecture or silently downgrade.
- Stage downloads under the system TEMP directory. Verify the release asset and its contents, including app identity and version, before closing any process. Confine archive paths and updates to their intended roots; do not follow links out of the installation.
- Apply from outside the live installation. Stop only the requesting app's process tree, replace the installed files, remove obsolete files from the previous package, and restart the updated app. Keep unrelated user data outside the update's ownership. Handle failures without reporting a partial update as successful.
- Keep publisher and installer conventions in sync, including Unix executable permissions and macOS bundles. Release scripts must put matching versions into the app, config and GitHub tag.
- Document integration, installation layout, release naming, publishing and recovery in `README.md`. Test update decisions and installation against disposable directories and fixtures, without relying on a live release.
