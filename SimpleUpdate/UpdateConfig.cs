using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SimpleUpdate;

internal sealed record UpdateConfig(string App, string Repository, Version Version)
{
    internal const string FileName = "simpleupdate.json";

    internal static UpdateConfig Read(string directory)
    {
        using var stream = File.OpenRead(Path.Combine(directory, FileName));
        using var json = JsonDocument.Parse(stream);
        var root = json.RootElement;
        var app = root.GetProperty("app").GetString();
        if (app is null || !Regex.IsMatch(app, @"\A[A-Za-z0-9][A-Za-z0-9_-]*\z"))
            throw new InvalidDataException("Invalid application name in simpleupdate.json.");
        var url = root.GetProperty("repository").GetString();
        if (url is null || !Regex.IsMatch(url,
                @"\Ahttps://github\.com/[A-Za-z0-9-]+/[A-Za-z0-9_.-]+/?\z") ||
            url.TrimEnd('/').Split('/')[^1] is "." or "..")
            throw new InvalidDataException("Expected a public https://github.com/owner/repo URL in simpleupdate.json.");
        return new(app, url.TrimEnd('/'), ParseVersion(root.GetProperty("version").GetString()));
    }

    internal static Version ParseVersion(string? value) =>
        Version.TryParse(value, out var version) && version.Build >= 0 && version.Revision == -1 &&
        version.ToString(3) == value ? version :
            throw new InvalidDataException($"Expected a stable major.minor.patch version, got '{value}'.");

    internal static string RuntimeId()
    {
        var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" :
            OperatingSystem.IsLinux() ? "linux" : throw new PlatformNotSupportedException();
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X86 => "x86",
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => throw new PlatformNotSupportedException("No release target for this process architecture.")
        };
        return $"{os}-{arch}";
    }
}

internal sealed record InstallLayout(string Root, string RelativeExecutable, string BundlePrefix)
{
    internal static InstallLayout FromExecutable(string exe, UpdateConfig config)
    {
        var name = config.App + (OperatingSystem.IsWindows() ? ".exe" : "");
        if (!SamePath(Path.GetFileName(exe), name))
            throw new InvalidOperationException($"Run {name} from an extracted release to install updates.");
        var bin = new DirectoryInfo(Path.GetDirectoryName(exe)!);
        if (OperatingSystem.IsMacOS() && bin.Name == "MacOS" && bin.Parent?.Name == "Contents" &&
            bin.Parent.Parent is { } bundle && bundle.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            return new(bundle.FullName, $"Contents/MacOS/{name}", config.App + ".app");
        return new(bin.FullName, name, "");
    }

    internal static bool SamePath(string a, string b) =>
        string.Equals(SystemPath(a), SystemPath(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // macOS reports the resolved executable path even when TMPDIR used the standard /var alias.
    internal static string SystemPath(string path)
    {
        if (OperatingSystem.IsMacOS() &&
            (path.StartsWith("/var/", StringComparison.Ordinal) || path.StartsWith("/tmp/", StringComparison.Ordinal)) &&
            new DirectoryInfo(path[..4]).ResolveLinkTarget(true)?.FullName == "/private" + path[..4])
            return "/private" + path;
        return path;
    }

    internal string ExecutableIn(string root) => Path.GetFullPath(Path.Combine(root, RelativeExecutable));
    internal UpdateConfig ConfigIn(string root) => UpdateConfig.Read(Path.GetDirectoryName(ExecutableIn(root))!);
}
