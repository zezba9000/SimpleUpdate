using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace SimpleUpdate;

internal static partial class PackageInstaller
{
    internal static void Extract(string zipPath, string stageRoot, string bundlePrefix)
    {
        stageRoot = Root(stageRoot, mayBeMissing: true);
        bool created = Inspect(stageRoot) == Kind.Missing;
        if (!created && Directory.EnumerateFileSystemEntries(stageRoot).Any())
            throw Invalid("Extraction requires an empty staging directory.");
        if (bundlePrefix.Length != 0)
        {
            CheckName(bundlePrefix);
            if (bundlePrefix.Contains('/')) throw Invalid("Expected one bundle directory name.");
        }

        Require(zipPath, Kind.File);
        using var stream = File.OpenRead(zipPath);
        CheckZipDirectory(stream);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, false, new UTF8Encoding(false, true));
        var archiveNames = new Names();
        var selected = new List<(ZipArchiveEntry Entry, string Path, int Mode)>();
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            string path = entry.FullName;
            int unix = (int)((uint)entry.ExternalAttributes >> 16);
            int type = unix & 0xF000;
            bool slash = path.EndsWith('/');
            bool directory = slash || type == 0x4000 || (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0;
            if (type is not (0 or 0x4000 or 0x8000) ||
                (entry.ExternalAttributes & (int)(FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                (directory && (type == 0x8000 || entry.Length != 0)))
                throw Invalid($"Link, special or conflicting ZIP entry: '{path}'.");
            if (slash) path = path[..^1];
            archiveNames.Add(path, directory);
            if (entry.Length < 0 || entry.Length > FileLimit || (total += entry.Length) > TotalLimit)
                throw Invalid("Uncompressed package exceeds size limits.");
            if (bundlePrefix.Length != 0)
            {
                if (!path.StartsWith(bundlePrefix + "/", StringComparison.Ordinal)) continue;
                path = path[(bundlePrefix.Length + 1)..];
                CheckName(path);
            }
            if (path.Equals(ManifestName, StringComparison.OrdinalIgnoreCase) && entry.Length > ManifestLimit)
                throw Invalid("Ownership manifest exceeds size limit.");
            if (!directory) selected.Add((entry, path, unix));
        }
        if (!selected.Any(e => e.Path == ManifestName))
            throw Invalid($"Missing {ManifestName} at the package root.");

        Directory.CreateDirectory(stageRoot);
        try
        {
            foreach (var (entry, path, unix) in selected)
            {
                var dest = stageRoot;
                foreach (string part in path.Split('/')[..^1])
                {
                    dest = Path.Combine(dest, part);
                    if (Inspect(dest) == Kind.Missing) Directory.CreateDirectory(dest);
                    Require(dest, Kind.Directory);
                }
                dest = Leaf(stageRoot, path);
                using var input = entry.Open();
                using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    CopyBounded(input, output, entry.Length, entry.Crc32);
                if (!OperatingSystem.IsWindows() && unix != 0)
                    File.SetUnixFileMode(dest, (UnixFileMode)(unix & 0x1FF)); // no setuid/setgid
            }
            // Some filesystems expose extra aliases (e.g. generated DOS 8.3 names)
            // which cannot be derived solely from the archive's strings.
            var extracted = new Disk(stageRoot);
            foreach (var item in selected)
                if (extracted.At(item.Path) != Kind.File) throw Invalid($"Missing extracted file '{item.Path}'.");
        }
        catch
        {
            DeleteContents(stageRoot);
            if (created) Directory.Delete(stageRoot);
            throw;
        }
    }

    // Bound the central directory *before* ZipArchive materializes its entry objects.
    // Release packages use classic, single-disk store/deflate ZIP (no ZIP64 needed).
    private static void CheckZipDirectory(FileStream stream)
    {
        if (stream.Length is < 22 or > FileLimit) throw Invalid("ZIP size outside release package limits.");
        byte[] end = new byte[(int)Math.Min(65557, stream.Length)];
        stream.Position = stream.Length - end.Length;
        stream.ReadExactly(end);
        int i = end.AsSpan().LastIndexOf("PK\u0005\u0006"u8);
        if (i < 0 || end.Length - i < 22) throw Invalid("Missing ZIP directory.");
        var eocd = end.AsSpan(i);
        long offset = U32(eocd[16..]);
        uint size = U32(eocd[12..]);
        int count = U16(eocd[10..]);
        if (U32(eocd[4..]) != 0 || count == 0 || count > MaxEntries || U16(eocd[8..]) != count ||
            U16(eocd[20..]) != eocd.Length - 22 || size > 16 * 1024 * 1024 ||
            offset + size != stream.Length - eocd.Length)
            throw Invalid("Unsupported or oversized ZIP directory.");
        stream.Position = offset;
        Span<byte> header = stackalloc byte[46];
        Span<byte> local = stackalloc byte[30];
        byte[] zipName = new byte[8192], localName = new byte[8192];
        var ranges = new List<(long Start, long End)>(count);
        long finish = offset + size;
        for (int n = 0; n < count; ++n)
        {
            if (stream.Position + header.Length > finish) throw Invalid("Truncated ZIP directory.");
            stream.ReadExactly(header);
            if (U32(header) != 0x02014b50 || (U16(header[8..]) & 0x2041) != 0 ||
                U16(header[10..]) is not (0 or 8) || U16(header[34..]) != 0 || U32(header[42..]) >= offset)
                throw Invalid("Unsupported ZIP entry.");
            int name = U16(header[28..]);
            if (name is 0 or > 8192) throw Invalid("Invalid ZIP entry name length.");
            stream.ReadExactly(zipName.AsSpan(0, name));
            long next = stream.Position + U16(header[30..]) + U16(header[32..]);
            long start = U32(header[42..]);
            stream.Position = start;
            stream.ReadExactly(local);
            if (U32(local) != 0x04034b50 || U16(local[26..]) != name ||
                !local[6..10].SequenceEqual(header[8..12]) ||
                ((U16(local[6..]) & 8) == 0 && !local[14..26].SequenceEqual(header[16..28])))
                throw Invalid("Conflicting local and central ZIP headers.");
            stream.ReadExactly(localName.AsSpan(0, name));
            long endOfData = stream.Position + U16(local[28..]) + U32(header[20..]);
            if (!zipName.AsSpan(0, name).SequenceEqual(localName.AsSpan(0, name)) || endOfData > offset)
                throw Invalid("Inconsistent ZIP name or payload extent.");
            ranges.Add((start, endOfData));
            stream.Position = next;
        }
        if (stream.Position != finish) throw Invalid("Inconsistent ZIP directory.");
        long previous = 0;
        foreach (var range in ranges.OrderBy(r => r.Start))
        {
            if (range.Start < previous) throw Invalid("Overlapping ZIP entries.");
            previous = range.End;
        }
        stream.Position = 0;
    }

    private static ushort U16(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt16LittleEndian(b);
    private static uint U32(ReadOnlySpan<byte> b) => BinaryPrimitives.ReadUInt32LittleEndian(b);

    internal static IReadOnlyList<string> ReadManifest(string root)
    {
        root = Root(root);
        return ReadManifest(root, new Disk(root));
    }

    private static List<string> ReadManifest(string root, Disk disk)
    {
        if (disk.At(ManifestName) != Kind.File) throw Invalid($"Missing {ManifestName}.");
        RequireUnlinkedFile(Path.Combine(root, ManifestName));
        using var document = ReadJson(Path.Combine(root, ManifestName), ManifestLimit);
        if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() >= MaxEntries)
            throw Invalid($"Expected a bounded array of paths in {ManifestName}.");
        var paths = new List<string>();
        var names = new Names();
        names.Add(ManifestName);
        long total = 0;
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) throw Invalid("Manifest entries must be strings.");
            var path = item.GetString()!;
            names.Add(path);
            paths.Add(path);
        }
        paths.Add(ManifestName);
        foreach (var path in paths)
        {
            if (disk.At(path) != Kind.File) throw Invalid($"Missing managed file '{path}'.");
            string full = Path.Combine(root, path);
            if (path != ManifestName) RequireUnlinkedFile(full);
            long length = new FileInfo(full).Length;
            if (length > FileLimit || (total += length) > TotalLimit) throw Invalid("Managed files exceed size limits.");
        }
        return paths;
    }

    private static JsonDocument ReadJson(string path, int limit)
    {
        Require(path, Kind.File);
        using var stream = File.OpenRead(path);
        if (stream.Length > limit) throw Invalid($"Oversized JSON file: '{path}'.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw Invalid($"File changed while reading '{path}'.");
        int bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
        return JsonDocument.Parse(bytes.AsMemory(bom));
    }

    internal static void ValidateStage(string stageRoot)
    {
        stageRoot = Root(stageRoot);
        var names = new Names();
        var expected = ReadManifest(stageRoot).ToHashSet(StringComparer.Ordinal);
        foreach (string file in expected) names.Add(file);
        Walk(stageRoot, "", (path, kind) =>
        {
            if (kind == Kind.File ? !expected.Remove(path) : !names.IsDirectory(path))
                throw Invalid($"Unlisted staging entry: '{path}'.");
        });
        if (expected.Count != 0) throw Invalid("Staged files disappeared during validation.");
    }

    private static void Walk(string root, string parent, Action<string, Kind> visit)
    {
        var dir = parent == "" ? root : Leaf(root, parent);
        Require(dir, Kind.Directory);
        foreach (var child in Directory.EnumerateFileSystemEntries(dir))
        {
            var relative = (parent == "" ? "" : parent + "/") + Path.GetFileName(child);
            var kind = Inspect(child);
            visit(relative, kind);
            if (kind == Kind.Directory) Walk(root, relative, visit);
        }
    }

    private static void DeleteContents(string dir)
    {
        DeleteContents(dir, RootMount(dir));
    }

    private static void DeleteContents(string dir, Mount mount)
    {
        if (InspectOn(dir, mount) != Kind.Directory) throw Invalid($"Expected a real directory: '{dir}'.");
        foreach (string child in Directory.EnumerateFileSystemEntries(dir))
        {
            if (InspectOn(child, mount) == Kind.Directory)
            {
                DeleteContents(child, mount);
                Directory.Delete(child);
            }
            else File.Delete(child);
        }
    }
}
