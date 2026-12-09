using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace SimpleUpdate;

internal sealed record ReleaseAsset(Version Version, Uri Url, long Size, byte[] Digest);

internal static class GitHubReleases
{
    internal static readonly HttpClient Client = new() { MaxResponseContentBufferSize = 4 * 1024 * 1024 };

    internal static async Task<ReleaseAsset?> LatestAsync(HttpClient client, UpdateConfig config, string rid,
        CancellationToken token)
    {
        var repoPath = new Uri(config.Repository).AbsolutePath;
        using var request = Request(new Uri($"https://api.github.com/repos{repoPath}/releases/latest"));
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new InvalidOperationException($"No public release was found at {config.Repository}/releases.");
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        var release = json.RootElement;
        if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean())
            return null;
        var tag = release.GetProperty("tag_name").GetString();
        var version = UpdateConfig.ParseVersion(tag?.StartsWith('v') == true ? tag[1..] : tag);
        if (version <= config.Version) return null;

        var name = $"{config.App}-{rid}.zip";
        var assets = release.GetProperty("assets").EnumerateArray()
            .Where(a => a.GetProperty("name").GetString() == name).ToArray();
        if (assets.Length != 1)
            throw new InvalidDataException($"Release {tag} must contain exactly one asset named {name}.");
        var asset = assets[0];
        var url = $"{config.Repository}/releases/download/{tag}/{name}";
        if (!string.Equals(asset.GetProperty("browser_download_url").GetString(), url, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unexpected download URL for {name}.");
        var size = asset.GetProperty("size").GetInt64();
        var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() : null;
        if (size is <= 0 or > PackageInstaller.FileLimit || digest?.Length != 71 ||
            !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) || !digest[7..].All(Uri.IsHexDigit))
            throw new InvalidDataException($"GitHub did not provide a valid size and SHA-256 digest for {name}.");
        return new(version, new Uri(url), size, Convert.FromHexString(digest[7..]));
    }

    internal static async Task DownloadAsync(HttpClient client, ReleaseAsset asset, string destination,
        CancellationToken token)
    {
        using var request = Request(asset.Url);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        long length = 0;
        try
        {
            int count;
            while ((count = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) != 0)
            {
                length += count;
                if (length > asset.Size) throw new InvalidDataException("Update download exceeded its advertised size.");
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
            }
            if (length != asset.Size || !hash.GetHashAndReset().AsSpan().SequenceEqual(asset.Digest))
                throw new InvalidDataException("Update download did not match GitHub's size and SHA-256 digest.");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static HttpRequestMessage Request(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("SimpleUpdate/1.0");
        return request;
    }
}
