using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SimpleUpdate;

internal static class Program
{
    private const string App = "UpdateFixture";
    private const string Repo = "https://github.com/example/UpdateFixture";
    private const string TestRoot = "SIMPLEUPDATE_FIXTURE_ROOT";
    private static readonly string Exe = App + (OperatingSystem.IsWindows() ? ".exe" : "");

    private static async Task Main(string[] args)
    {
        var cleanup = Environment.GetEnvironmentVariable("SIMPLEUPDATE_COMPLETED_WORK");
        if (AppUpdater.RunHelper(args)) return;
        if (args is ["--verify-zip", .. var paths] && paths.Length != 0)
        {
            foreach (var archive in paths) VerifyArchive(archive);
            return;
        }
        if (Environment.GetEnvironmentVariable(TestRoot) is { } fixture)
        {
            if (args is ["--child"]) { await Task.Delay(TimeSpan.FromMinutes(2)); return; }
            if (args is ["--start-update"]) { await UpdateFromFixture(fixture); return; }
            Check(UpdateConfig.Read(AppContext.BaseDirectory).Version.ToString() == "1.1.0", "Restarted old app");
            if (cleanup != null)
                await Until(() => !Directory.Exists(Path.Combine(Path.GetTempPath(), cleanup)), "TEMP cleanup");
            File.WriteAllText(Path.Combine(fixture, "restarted"), "ok");
            return;
        }
        await CheckReleases();
        await CheckInstallation(bundled: false);
        if (OperatingSystem.IsMacOS()) await CheckInstallation(bundled: true);
        Console.WriteLine("Passed release checks, digest/length rejection, process-tree shutdown, update, restart and TEMP cleanup.");
    }

    // Exercise the runtime's actual reader against real cross-published assets without
    // executing foreign binaries or installing them over an existing app.
    private static void VerifyArchive(string archive)
    {
        using var zip = ZipFile.OpenRead(archive);
        var configEntry = zip.Entries.Single(e => e.FullName == UpdateConfig.FileName ||
            e.FullName.EndsWith(".app/Contents/MacOS/" + UpdateConfig.FileName, StringComparison.Ordinal));
        var bundle = configEntry.FullName == UpdateConfig.FileName ? "" : configEntry.FullName.Split('/')[0];
        var stage = Directory.CreateTempSubdirectory("SimpleUpdateVerification-");
        try
        {
            PackageInstaller.Extract(archive, stage.FullName, bundle);
            PackageInstaller.ValidateStage(stage.FullName);
            var bin = bundle == "" ? stage.FullName : Path.Combine(stage.FullName, "Contents", "MacOS");
            var config = UpdateConfig.Read(bin);
            var file = Path.GetFileName(archive);
            Check(file.StartsWith(config.App + "-", StringComparison.Ordinal) &&
                file.EndsWith(".zip", StringComparison.Ordinal), "Invalid asset name");
            var rid = file[(config.App.Length + 1)..^4];
            var windows = rid.StartsWith("win-", StringComparison.Ordinal);
            var entry = zip.GetEntry((bundle == "" ? "" : bundle + "/Contents/MacOS/") +
                config.App + (windows ? ".exe" : ""));
            Check(entry != null && (windows || (entry.ExternalAttributes >> 16 & 0x40) != 0), "Invalid apphost");
            var assembly = System.Reflection.AssemblyName.GetAssemblyName(Path.Combine(bin, config.App + ".dll"));
            Check(assembly.Version?.ToString(3) == config.Version.ToString(), "Assembly and config versions differ");
            Console.WriteLine($"Verified {file}: {config.Version}, {zip.Entries.Count} entries.");
        }
        finally { stage.Delete(true); }
    }

    private static async Task CheckReleases()
    {
        var config = new UpdateConfig(App, Repo, new Version(1, 9, 0));
        const string name = App + "-win-x64.zip";
        const string tag = "v1.10.0";
        var payload = "example"u8.ToArray();
        var expected = new Uri($"{Repo}/releases/download/{tag}/{name}");
        object Asset(string filename) => new
        {
            name = filename, size = payload.Length, digest = "sha256:" + Convert.ToHexString(SHA256.HashData(payload)),
            browser_download_url = expected.ToString()
        };
        HttpClient Metadata(string versionTag = tag, string assetName = name, bool preview = false) => new(new Handler(r =>
        {
            Check(r.RequestUri!.ToString() == "https://api.github.com/repos/example/UpdateFixture/releases/latest" &&
                r.Headers.UserAgent.Count > 0, "Incorrect latest-release request");
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    tag_name = versionTag, draft = false, prerelease = preview,
                    assets = new[] { Asset(App + "-win-arm64.zip"), Asset(assetName) }
                }), Encoding.UTF8, "application/json")
            };
        }));
        using var metadata = Metadata();
        var asset = await GitHubReleases.LatestAsync(metadata, config, "win-x64", default);
        Check(asset?.Version == new Version(1, 10, 0) && asset.Url == expected, "Numeric version or RID mismatch");
        foreach (var tagName in new[] { "v1.9.0", "v1.2.0" })
        {
            using var old = Metadata(tagName);
            Check(await GitHubReleases.LatestAsync(old, config, "win-x64", default) == null, "Tried to downgrade");
        }
        using var preview = Metadata(preview: true);
        Check(await GitHubReleases.LatestAsync(preview, config, "win-x64", default) == null, "Accepted preview");
        using var missing = Metadata(assetName: "unrelated.zip");
        await Reject(() => GitHubReleases.LatestAsync(missing, config, "win-x64", default));
        using var malformed = Metadata("v1.10.0-rc");
        await Reject(() => GitHubReleases.LatestAsync(malformed, config, "win-x64", default));

        var scratch = Directory.CreateTempSubdirectory("SimpleUpdateTest-");
        try
        {
            foreach (var bytes in new[] { "EXAMPLE"u8.ToArray(), "ex"u8.ToArray(), "example!"u8.ToArray() })
            {
                using var bad = Bytes(bytes);
                await Reject(() => GitHubReleases.DownloadAsync(bad, asset!, Path.Combine(scratch.FullName,
                    Guid.NewGuid().ToString()), default));
            }
        }
        finally { scratch.Delete(true); }
    }

    private static async Task CheckInstallation(bool bundled)
    {
        var root = Directory.CreateTempSubdirectory("SimpleUpdateFixture-");
        var install = root.CreateSubdirectory(bundled ? "Renamed App.app" : "installed app").FullName;
        var archiveRoot = root.CreateSubdirectory("new package").FullName;
        var package = bundled ? Directory.CreateDirectory(Path.Combine(archiveRoot, App + ".app")).FullName : archiveRoot;
        var relativeBin = bundled ? "Contents/MacOS" : "";
        try
        {
            foreach (var (dir, version, marker) in new[] { (install, "1.0.0", "obsolete"), (package, "1.1.0", "new") })
            {
                var bin = Directory.CreateDirectory(Path.Combine(dir, relativeBin)).FullName;
                foreach (var filename in new[] { Exe, App + ".dll", App + ".runtimeconfig.json", App + ".deps.json", "SimpleUpdate.dll" })
                    File.Copy(Path.Combine(AppContext.BaseDirectory, filename), Path.Combine(bin, filename));
                File.WriteAllText(Path.Combine(bin, UpdateConfig.FileName),
                    JsonSerializer.Serialize(new { app = App, repository = Repo, version }));
                File.WriteAllText(Path.Combine(bin, marker), marker);
                File.WriteAllText(Path.Combine(dir, "simpleupdate.files.json"),
                    JsonSerializer.Serialize(Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                        .Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/'))));
            }
            File.WriteAllText(Path.Combine(install, "user.txt"), "preserve");
            ZipFile.CreateFromDirectory(archiveRoot, Path.Combine(root.FullName, "release.zip"));
            var start = new ProcessStartInfo(Path.Combine(install, relativeBin, Exe)) { UseShellExecute = false };
            start.ArgumentList.Add("--start-update");
            start.Environment[TestRoot] = root.FullName;
            using var target = Process.Start(start)!;
            try
            {
                await target.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
                Check(!File.Exists(Path.Combine(root.FullName, "failure")), "Handoff failed: " +
                    (File.Exists(Path.Combine(root.FullName, "failure")) ? File.ReadAllText(Path.Combine(root.FullName, "failure")) : ""));
                await Until(() => File.Exists(Path.Combine(root.FullName, "restarted")), "updated executable to restart");
                var childId = int.Parse(File.ReadAllText(Path.Combine(root.FullName, "child.pid")));
                try { using var child = Process.GetProcessById(childId); Check(child.HasExited, "Child survived update"); }
                catch (ArgumentException) { /* Already reaped. */ }
                Check(File.Exists(Path.Combine(install, relativeBin, "new")) && !File.Exists(Path.Combine(install, relativeBin, "obsolete")) &&
                    File.ReadAllText(Path.Combine(install, "user.txt")) == "preserve", "Installed tree mismatch");
            }
            finally { if (!target.HasExited) { target.Kill(true); target.WaitForExit(); } }
        }
        finally { await Until(() => UpdateHandoff.TryDelete(root.FullName), "fixture cleanup"); }
    }

    private static async Task UpdateFromFixture(string fixture)
    {
        try
        {
            using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--child") { UseShellExecute = false })!;
            File.WriteAllText(Path.Combine(fixture, "child.pid"), child.Id.ToString());
            var body = File.ReadAllBytes(Path.Combine(fixture, "release.zip"));
            using var client = Bytes(body);
            var release = new ReleaseAsset(new Version(1, 1, 0), new Uri(Repo), body.Length, SHA256.HashData(body));
            var update = new AvailableUpdate(UpdateConfig.Read(AppContext.BaseDirectory), release, client);
            var collision = Path.Combine(AppContext.BaseDirectory, "new");
            File.WriteAllText(collision, "user-owned");
            try { await update.InstallAsync(); throw new Exception("Expected pre-shutdown conflict."); }
            catch (IOException ex) when (ex.Message.Contains("unmanaged", StringComparison.OrdinalIgnoreCase)) { }
            Check(!child.HasExited && File.ReadAllText(collision) == "user-owned", "Conflict stopped app or overwrote data");
            File.Delete(collision);
            await update.InstallAsync();
            await Task.Delay(TimeSpan.FromMinutes(1));
            throw new Exception("Helper did not terminate the old app.");
        }
        catch (Exception ex) { File.WriteAllText(Path.Combine(fixture, "failure"), ex.ToString()); }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond(request));
    }
    private static HttpClient Bytes(byte[] data) =>
        new(new Handler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) }));
    private static async Task Reject(Func<Task> action)
    {
        try { await action(); } catch (InvalidDataException) { return; }
        throw new Exception("Invalid release was accepted.");
    }
    private static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }
    private static async Task Until(Func<bool> ready, string condition)
    {
        var start = Stopwatch.StartNew();
        while (!ready())
        {
            if (start.Elapsed.TotalSeconds > 30) throw new TimeoutException($"Timed out waiting for {condition}.");
            await Task.Delay(100);
        }
    }
}
