using System.Runtime.InteropServices;
using System.Text;

namespace SimpleUpdate;

internal static partial class PackageInstaller
{
    internal const string ManifestName = "simpleupdate.files.json";
    private const string TransactionName = ".simpleupdate-transaction-v1";
    private const int MaxEntries = 16_384;
    private const int MaxNodes = 32_768;
    private const int ManifestLimit = 2 * 1024 * 1024;
    internal const long FileLimit = 1024L * 1024 * 1024;
    private const long TotalLimit = 2L * FileLimit;

    private static InvalidDataException Invalid(string reason) => new(reason);
    private enum Kind { Missing, File, Directory }

    private static void CheckName(string path)
    {
        if (path.Length is 0 or > 2048 || !path.IsNormalized() || path.Contains('\uFFFD'))
            throw Invalid($"Invalid package path: '{path}'.");
        var parts = path.Split('/');
        if (parts.Length > 64 || parts[0].Equals(TransactionName, StringComparison.OrdinalIgnoreCase) ||
            parts[0].StartsWith(TransactionName + "-", StringComparison.OrdinalIgnoreCase))
            throw Invalid($"Reserved or overly deep path: '{path}'.");
        foreach (var part in parts)
        {
            if (part.Length is 0 or > 255 || Encoding.UTF8.GetByteCount(part) > 255 ||
                part[^1] is ' ' or '.' || part.Any(c => char.IsControl(c) || "<>:\"\\|?*".Contains(c)))
                throw Invalid($"Unsafe path: '{path}'.");
            string device = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (device is "AUX" or "CON" or "NUL" or "PRN" or "CONIN$" or "CONOUT$" or "CLOCK$" ||
                (device.Length == 4 && (device.StartsWith("LPT") || device.StartsWith("COM")) &&
                 "0123456789¹²³".Contains(device[3])))
                throw Invalid($"Device path: '{path}'.");
        }
    }

    private sealed class Names
    {
        private readonly Dictionary<string, (string Name, bool Directory)> _items = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _explicit = new(StringComparer.Ordinal);

        internal void Add(string path, bool directory = false)
        {
            CheckName(path);
            if (!_explicit.Add(path)) throw Invalid($"Duplicate package entry: '{path}'.");
            for (int end = -1; ; )
            {
                end = path.IndexOf('/', end + 1);
                string piece = end == -1 ? path : path[..end];
                bool dir = end != -1 || directory;
                if (_items.TryGetValue(piece, out var item))
                {
                    if (item.Name != piece || item.Directory != dir)
                        throw Invalid($"Ambiguous package path: '{piece}'.");
                }
                else if (_items.Count >= MaxNodes) throw Invalid("Too many package paths.");
                else _items.Add(piece, (piece, dir));
                if (end == -1) return;
            }
        }

        internal bool IsDirectory(string path) => _items.TryGetValue(path, out var n) && n == (path, true);
    }

    // GetAttributes cannot distinguish a regular Unix file from a FIFO or device.
    // Only the type field of the public Linux statx / Darwin stat64 ABI is needed.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatBuffer
    {
        [FieldOffset(28)] public ushort LinuxMode;
        [FieldOffset(16)] public uint LinuxLinks;
        [FieldOffset(0)] public uint LinuxMask;
        [FieldOffset(136)] public uint LinuxMajor;
        [FieldOffset(140)] public uint LinuxMinor;
        [FieldOffset(144)] public ulong LinuxMount;
        [FieldOffset(0)] public uint DarwinDevice;
        [FieldOffset(4)] public ushort DarwinMode;
        [FieldOffset(6)] public ushort DarwinLinks;
    }
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStat(int dir, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out StatBuffer stat);
    [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int DarwinStatIntel([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out StatBuffer stat);
    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int DarwinStatArm([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out StatBuffer stat);

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WindowsFileInfo
    {
        [FieldOffset(40)] public uint Links;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out WindowsFileInfo info);

    private static void RequireUnlinkedFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!GetFileInformationByHandle(handle, out var info)) throw new IOException($"Cannot inspect link count for '{path}'.");
            if (info.Links != 1) throw Invalid($"Hard-linked managed file: '{path}'.");
        }
        else if (Inspect(path, out _, out uint links) != Kind.File || links != 1)
            throw Invalid($"Expected a regular, non-linked file: '{path}'.");
    }

    private readonly record struct Mount(uint Major, uint Minor, ulong Id);
    private static Kind Inspect(string path) => Inspect(path, out _);
    private static Kind Inspect(string path, out Mount mount) => Inspect(path, out mount, out _);
    private static Kind Inspect(string path, out Mount mount, out uint links)
    {
        mount = default;
        links = 0;
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            bool linux = OperatingSystem.IsLinux();
            int rc = linux ? LinuxStat(-100, path, 0x100, 0x1005, out var stat) :
                RuntimeInformation.ProcessArchitecture == Architecture.X64 ? DarwinStatIntel(path, out stat) : DarwinStatArm(path, out stat);
            if (rc != 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                if (errno is 2 or 20) return Kind.Missing; // ENOENT, ENOTDIR
                throw new IOException($"Cannot inspect '{path}' (errno {errno}).");
            }
            mount = linux ? new(stat.LinuxMajor, stat.LinuxMinor, (stat.LinuxMask & 0x1000) != 0 ? stat.LinuxMount : 0)
                : new(stat.DarwinDevice, 0, 0);
            links = linux ? stat.LinuxLinks : stat.DarwinLinks;
            return ((linux ? stat.LinuxMode : stat.DarwinMode) & 0xF000) switch
            {
                0x4000 => Kind.Directory,
                0x8000 => Kind.File,
                _ => throw Invalid($"Link or special file: '{path}'.")
            };
        }
        FileAttributes attr;
        try { attr = File.GetAttributes(path); }
        catch (FileNotFoundException) { return Kind.Missing; }
        catch (DirectoryNotFoundException) { return Kind.Missing; }
        if ((attr & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw Invalid($"Link or device: '{path}'.");
        return attr.HasFlag(FileAttributes.Directory) ? Kind.Directory : Kind.File;
    }

    private static Mount RootMount(string dir)
    {
        if (Inspect(dir, out var mount) != Kind.Directory) throw Invalid($"Expected a real directory: '{dir}'.");
        return mount;
    }

    private static Kind InspectOn(string path, Mount mount)
    {
        var kind = Inspect(path, out var actual);
        if (kind != Kind.Missing && actual != mount) throw Invalid($"Mount boundary within managed tree: '{path}'.");
        return kind;
    }

    private static string Root(string supplied, bool mayBeMissing = false)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(supplied));
        // Darwin's standard /tmp and /var aliases are used by Path.GetTempPath.
        // Operate on their canonical directories, not through a mutable link.
        if (OperatingSystem.IsMacOS() && (full.StartsWith("/tmp/") || full.StartsWith("/var/")) &&
            new DirectoryInfo(full[..4]).LinkTarget is { } target &&
            Path.GetFullPath(target, "/") == "/private" + full[..4])
            full = "/private" + full;
        if (Path.GetPathRoot(full) == full) throw Invalid("A filesystem root is not an installation directory.");
        var parents = new Stack<string>();
        for (string? p = full; p != null; p = Path.GetDirectoryName(p)) parents.Push(p);
        while (parents.TryPop(out string? p))
        {
            var kind = Inspect(p);
            if (kind != Kind.Directory && !(mayBeMissing && p == full && kind == Kind.Missing))
                throw Invalid($"Expected a real directory at '{p}'.");
        }
        return full;
    }

    // Inspect only the requested branch. An unrelated user directory/link elsewhere
    // in the installation does not belong to the updater and is never traversed.
    private sealed class Disk(string root)
    {
        private readonly Dictionary<string, Dictionary<string, string?>> _names = new(StringComparer.Ordinal);
        private readonly Mount _mount = RootMount(root);
        private int _scanned;

        internal Kind At(string relative)
        {
            var parts = relative.Split('/');
            string path = root;
            for (int i = 0; i < parts.Length; ++i)
            {
                if (InspectOn(path, _mount) != Kind.Directory) return Kind.Missing;
                if (!_names.TryGetValue(path, out var names))
                {
                    names = new(StringComparer.OrdinalIgnoreCase);
                    foreach (string p in Directory.EnumerateFileSystemEntries(path))
                    {
                        if (++_scanned > 500_000) throw Invalid("Installation directory listing exceeds size limit.");
                        string name = Path.GetFileName(p);
                        string key = name.IsNormalized() ? name : name.Normalize();
                        if (!names.TryAdd(key, name)) names[key] = null;
                    }
                    _names.Add(path, names);
                }
                string part = parts[i];
                path = Path.Combine(path, part);
                if (names.TryGetValue(part, out var actual))
                {
                    if (actual != part) throw Invalid($"Ambiguous spelling for '{path}'.");
                }
                else if (InspectOn(path, _mount) != Kind.Missing)
                    throw Invalid($"Filesystem alias for '{path}'.");
                else return Kind.Missing;
            }
            return InspectOn(path, _mount);
        }
    }

    // Re-check all parents immediately before each mutation, including on recovery.
    private static string Leaf(string root, string relative)
    {
        var mount = RootMount(root);
        string path = root;
        var parts = relative.Split('/');
        foreach (string part in parts[..^1])
        {
            path = Path.Combine(path, part);
            if (InspectOn(path, mount) != Kind.Directory) throw Invalid($"Missing or unsafe parent: '{path}'.");
        }
        path = Path.Combine(path, parts[^1]);
        InspectOn(path, mount);
        return path;
    }

    private static void Require(string path, Kind kind)
    {
        if (Inspect(path) != kind) throw Invalid($"Expected {kind} at '{path}'.");
    }

    private static void CopyBounded(Stream source, FileStream dest, long length, uint? crc = null)
    {
        if (length < 0 || length > FileLimit) throw Invalid("Invalid package file length.");
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
        uint sum = uint.MaxValue;
        try
        {
            long remaining = length;
            while (remaining > 0)
            {
                int n = source.Read(buffer.AsSpan(0, (int)Math.Min(buffer.Length, remaining)));
                if (n == 0) throw Invalid("Truncated package file.");
                if (crc.HasValue)
                    foreach (byte b in buffer.AsSpan(0, n)) sum = CrcTable[(byte)(sum ^ b)] ^ (sum >> 8);
                dest.Write(buffer, 0, n);
                remaining -= n;
            }
            if (source.ReadByte() != -1 || (crc.HasValue && ~sum != crc.Value))
                throw Invalid("Package file checksum or length mismatch.");
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
    {
        uint n = (uint)i;
        for (int j = 0; j < 8; j++) n = (n >> 1) ^ ((n & 1) == 0 ? 0u : 0xEDB88320u);
        return n;
    }).ToArray();
}
