namespace SimpleUpdate;

/// <summary>Checks public GitHub releases for the app configured beside the executable.</summary>
public static class AppUpdater
{
    /// <summary>Call before desktop/framework initialization. Return from Main when true.</summary>
    public static bool RunHelper(string[] args) => UpdateHandoff.RunHelper(args);

    /// <summary>On relaunch, returns a post-shutdown installation error once, for display by the host.</summary>
    public static string? TakeInstallError() => UpdateHandoff.TakeInstallError();

    /// <summary>Returns null when the local version is current or newer. Never installs an update.</summary>
    public static async Task<AvailableUpdate?> CheckAsync(CancellationToken cancellationToken = default)
    {
        var config = UpdateConfig.Read(AppContext.BaseDirectory);
        var asset = await GitHubReleases.LatestAsync(GitHubReleases.Client, config, UpdateConfig.RuntimeId(),
            cancellationToken).ConfigureAwait(false);
        return asset is null ? null : new AvailableUpdate(config, asset, GitHubReleases.Client);
    }
}

public sealed class AvailableUpdate
{
    private readonly UpdateConfig _config;
    private readonly ReleaseAsset _asset;
    private readonly HttpClient _client;
    private static int s_installing;

    internal AvailableUpdate(UpdateConfig config, ReleaseAsset asset, HttpClient client) =>
        (_config, _asset, _client) = (config, asset, client);

    public string Version => _asset.Version.ToString();

    /// <summary>After user consent, stage the update and hand off shutdown, replacement and relaunch.
    /// Cancellation is honored up to the handoff; the caller must not exit the app on its own.</summary>
    public async Task InstallAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref s_installing, 1, 0) != 0)
            throw new InvalidOperationException("An update is already in progress.");
        DirectoryInfo? work = null;
        try
        {
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("No running app executable.");
            var layout = InstallLayout.FromExecutable(exe, _config);
            var files = await Task.Run(() =>
            {
                PackageInstaller.Recover(layout.Root);
                if (!File.Exists(Path.Combine(layout.Root, PackageInstaller.ManifestName)))
                    throw new InvalidOperationException("To install updates, first extract a release ZIP. This copy has no package manifest.");
                if (_config != layout.ConfigIn(layout.Root))
                    throw new InvalidOperationException("The installed app changed. Check for updates again.");
                return PackageInstaller.ReadManifest(layout.Root);
            }, cancellationToken).ConfigureAwait(false);
            RequireAppFiles(layout, files);
            work = Directory.CreateTempSubdirectory(UpdateHandoff.WorkPrefix);
            var zip = Path.Combine(work.FullName, "release.zip");
            var stage = Path.Combine(work.FullName, "stage");
            var runner = Path.Combine(work.FullName, "runner");
            await GitHubReleases.DownloadAsync(_client, _asset, zip, cancellationToken).ConfigureAwait(false);
            await Task.Run(() =>
            {
                PackageInstaller.Extract(zip, stage, layout.BundlePrefix);
                File.Delete(zip);
                PackageInstaller.ValidateStage(stage);
                RequireAppFiles(layout, PackageInstaller.ReadManifest(stage));
                if (layout.ConfigIn(stage) != _config with { Version = _asset.Version })
                    throw new InvalidDataException("The staged app, repository or version does not match the selected release.");
                if (!OperatingSystem.IsWindows() &&
                    (File.GetUnixFileMode(layout.ExecutableIn(stage)) & UnixFileMode.UserExecute) == 0)
                    throw new InvalidDataException("The ZIP did not preserve the app's executable permission.");

                // Run the *current* updater, not a helper with a possibly different protocol from the new ZIP.
                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var dest = Path.Combine(runner, file);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(Path.Combine(layout.Root, file), dest);
                }
            }, cancellationToken).ConfigureAwait(false);
            await UpdateHandoff.StopForInstallAsync(work, layout, Version, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Only reached on a preparation/shutdown failure. After successful shutdown the
            // helper owns this directory until the restarted app can remove its last files.
            if (work != null) await UpdateHandoff.CleanupAsync(work.FullName).ConfigureAwait(false);
            Interlocked.Exchange(ref s_installing, 0);
        }
    }

    private static void RequireAppFiles(InstallLayout layout, IReadOnlyList<string> paths)
    {
        var bin = layout.RelativeExecutable[..(layout.RelativeExecutable.LastIndexOf('/') + 1)];
        if (!paths.Contains(layout.RelativeExecutable, StringComparer.Ordinal) ||
            !paths.Contains(bin + UpdateConfig.FileName, StringComparer.Ordinal))
            throw new InvalidDataException("The package manifest must include the app executable and simpleupdate.json.");
    }
}
