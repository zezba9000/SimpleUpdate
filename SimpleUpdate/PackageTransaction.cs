using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SimpleUpdate;

internal static partial class PackageInstaller
{
    private sealed record Plan(string[] Files, string[] Directories, string[] Backups, string[] TreeBackups);

    internal static void Apply(string stageRoot, string installRoot) => Apply(stageRoot, installRoot, null);

    // The optional identity/version check runs after recovery and under the same lock
    // as the writes. A second helper cannot race that check with an intervening install.
    internal static void Apply(string stageRoot, string installRoot, Action? checkInstalledVersion, Action? beforeSwap = null)
    {
        installRoot = Root(installRoot);
        stageRoot = Root(stageRoot);
        if (Under(stageRoot, installRoot) || Under(installRoot, stageRoot))
            throw Invalid("Staging and installation directories must be disjoint.");
        using var mutex = Lock(installRoot);
        try
        {
            RecoverLocked(installRoot);
            ValidateStage(stageRoot);
            checkInstalledVersion?.Invoke();
            var oldFiles = ReadManifest(installRoot);
            var files = ReadManifest(stageRoot);
            var plan = MakePlan(installRoot, oldFiles, files);
            ApplyLocked(stageRoot, installRoot, plan, beforeSwap);
        }
        finally { mutex.ReleaseMutex(); }
    }

    internal static void Recover(string installRoot)
    {
        installRoot = Root(installRoot);
        using var mutex = Lock(installRoot);
        try { RecoverLocked(installRoot); }
        finally { mutex.ReleaseMutex(); }
    }

    private static bool Under(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static Mutex Lock(string root)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.Normalize().ToUpperInvariant())));
        var mutex = new Mutex(false, "Global\\SimpleUpdate-" + key);
        try
        {
            if (!mutex.WaitOne(0)) throw new IOException("Another update is using this installation.");
        }
        catch (AbandonedMutexException) { /* recovery owns the abandoned installation */ }
        catch { mutex.Dispose(); throw; }
        return mutex;
    }

    private static Plan MakePlan(string root, IReadOnlyList<string> oldFiles, IReadOnlyList<string> files)
    {
        var disk = new Disk(root);
        var old = oldFiles.ToHashSet(StringComparer.Ordinal);
        var oldNames = new Names();
        foreach (var path in old)
        {
            oldNames.Add(path);
            if (OperatingSystem.IsWindows() && File.GetAttributes(Path.Combine(root, path)).HasFlag(FileAttributes.ReadOnly))
                throw new UnauthorizedAccessException($"Managed file is read-only: '{path}'.");
        }
        var create = new HashSet<string>(StringComparer.Ordinal);
        var trees = new HashSet<string>(StringComparer.Ordinal);
        var seenDirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (string file in files)
        {
            foreach (string dir in Ancestors(file))
            {
                if (!seenDirs.Add(dir)) continue;
                var existing = disk.At(dir);
                if (existing == Kind.File && !old.Contains(dir)) throw Collision(dir);
                if (existing != Kind.Directory) create.Add(dir);
            }
            switch (disk.At(file))
            {
                case Kind.File when !old.Contains(file): throw Collision(file);
                case Kind.Directory:
                    if (!oldNames.IsDirectory(file)) throw Collision(file);
                    // This entire directory must give way to a file. Even an unowned
                    // empty directory or a link inside it makes this a collision.
                    Walk(root, file, (path, kind) =>
                    {
                        if (!(kind == Kind.File ? old.Contains(path) : oldNames.IsDirectory(path)))
                            throw Collision(path);
                    });
                    trees.Add(file);
                    break;
            }
        }
        // Prune obsolete inferred directories only if all their children are old
        // managed files or likewise removable directories. Do not descend into
        // unrelated subtrees. Otherwise an orphan empty directory from v1 can
        // prevent a later v3 from installing a file of that name.
        var prune = new HashSet<string>(StringComparer.Ordinal);
        string[] oldDirs = old.SelectMany(Ancestors).Distinct().OrderByDescending(p => p.Length).ToArray();
        foreach (string dir in oldDirs)
        {
            if (seenDirs.Contains(dir) || trees.Contains(dir) || Ancestors(dir).Any(trees.Contains)) continue;
            if (Directory.EnumerateFileSystemEntries(Leaf(root, dir)).All(child =>
            {
                string path = dir + "/" + Path.GetFileName(child);
                return old.Contains(path) || prune.Contains(path);
            })) prune.Add(dir);
        }
        var removeDirs = oldDirs.Where(d => prune.Contains(d) || trees.Contains(d) || Ancestors(d).Any(trees.Contains));
        return new(files.ToArray(), create.OrderBy(p => p.Length).ToArray(), oldFiles.ToArray(), removeDirs.ToArray());
    }

    private static IOException Collision(string path) => new($"Update conflicts with unmanaged path '{path}'.");
    private static IEnumerable<string> Ancestors(string path)
    {
        for (int i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1)) yield return path[..i];
    }

    // All tokens are on the installation filesystem. Each atomic no-replace rename
    // moves one token. Its location is the receipt, so rollback needs no vulnerable
    // "did the move happen before the journal was flushed?" bookkeeping.
    private static void ApplyLocked(string stage, string root, Plan plan, Action? beforeSwap)
    {
        string txn = Path.Combine(root, TransactionName);
        Require(txn, Kind.Missing);
        // Publish a complete, flushed journal in one rename. A crash while writing
        // it cannot leave a malformed active transaction that blocks the next run.
        string scratch = TransactionName + "-" + Guid.NewGuid().ToString("N");
        string scratchPath = Leaf(root, scratch);
        Require(scratchPath, Kind.Missing);
        Directory.CreateDirectory(scratchPath);
        try
        {
            WritePlan(Leaf(scratchPath, "building.json"), plan);
            Move(root, scratch, root, TransactionName, Kind.Directory);
        }
        catch
        {
            File.Delete(Leaf(scratchPath, "building.json"));
            Directory.Delete(scratchPath);
            throw;
        }
        try
        {
            long total = 0;
            for (int i = 0; i < plan.Files.Length; ++i)
            {
                string src = Leaf(stage, plan.Files[i]);
                Require(src, Kind.File);
                using var input = File.OpenRead(src);
                long length = input.Length;
                if (length > FileLimit || (total += length) > TotalLimit) throw Invalid("Staged files exceed size limits.");
                string dest = Leaf(txn, $"f{i}");
                using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                CopyBounded(input, output, length);
                output.Flush(true);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(dest, File.GetUnixFileMode(src) & (UnixFileMode)0x1FF);
            }
            for (int i = 0; i < plan.Directories.Length; ++i) Directory.CreateDirectory(Leaf(txn, $"d{i}"));
            // All replacements now fit on the destination filesystem. Only now close the app;
            // a download, collision, permission or preparation failure can leave it running.
            beforeSwap?.Invoke();
            Move(txn, "building.json", txn, "active.json", Kind.File);
            for (int i = 0; i < plan.Backups.Length; ++i) Move(root, plan.Backups[i], txn, $"b{i}", Kind.File);
            for (int i = 0; i < plan.TreeBackups.Length; ++i)
            {
                string dir = plan.TreeBackups[i];
                // Never sweep up an unowned file that appeared after planning (e.g.
                // the app wrote settings during shutdown). Only rename empty dirs.
                if (Directory.EnumerateFileSystemEntries(Leaf(root, dir)).Any()) throw Collision(dir);
                Move(root, dir, txn, $"t{i}", Kind.Directory);
                if (Directory.EnumerateFileSystemEntries(Leaf(txn, $"t{i}")).Any()) throw Collision(dir);
            }
            for (int i = 0; i < plan.Directories.Length; ++i) Move(txn, $"d{i}", root, plan.Directories[i], Kind.Directory);
            for (int i = 0; i < plan.Files.Length; ++i) Move(txn, $"f{i}", root, plan.Files[i], Kind.File);
            if (!ReadManifest(root).SequenceEqual(plan.Files, StringComparer.Ordinal))
                throw Invalid("Installed ownership manifest does not match the transaction.");
            Move(txn, "active.json", txn, "committed.json", Kind.File);
        }
        catch (Exception applyError)
        {
            try { RecoverLocked(root); }
            catch (Exception recoveryError)
            {
                throw new AggregateException($"Update failed; preserve '{txn}' for recovery.", applyError, recoveryError);
            }
            throw;
        }
        Cleanup(txn, "committed.json", plan);
    }

    // File.Move on Unix can implement no-overwrite as link+unlink or copy+unlink
    // across filesystems. Neither is an atomic transaction step. Fail closed instead.
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int LinuxRename(int fromDir, [MarshalAs(UnmanagedType.LPUTF8Str)] string from,
        int toDir, [MarshalAs(UnmanagedType.LPUTF8Str)] string to, uint flags);
    [DllImport("libc", EntryPoint = "renamex_np", SetLastError = true)]
    private static extern int DarwinRename([MarshalAs(UnmanagedType.LPUTF8Str)] string from,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string to, uint flags);

    private static void Move(string fromRoot, string from, string toRoot, string to, Kind kind)
    {
        string source = Leaf(fromRoot, from), dest = Leaf(toRoot, to);
        Require(source, kind);
        Require(dest, Kind.Missing);
        if (OperatingSystem.IsWindows())
        {
            if (kind == Kind.Directory) Directory.Move(source, dest);
            else File.Move(source, dest);
        }
        else
        {
            int rc = OperatingSystem.IsMacOS() ? DarwinRename(source, dest, 4) : LinuxRename(-100, source, -100, dest, 1);
            if (rc != 0) throw new IOException($"Could not rename '{source}' to '{dest}' (errno {Marshal.GetLastPInvokeError()}).");
        }
    }

    private static void RecoverLocked(string root)
    {
        string txn = Path.Combine(root, TransactionName);
        var kind = new Disk(root).At(TransactionName);
        if (kind == Kind.Missing) return;
        if (kind != Kind.Directory) throw Collision(TransactionName);
        string[] markers = ["active.json", "building.json", "committed.json"];
        var present = markers.Where(p => Inspect(Leaf(txn, p)) == Kind.File).ToArray();
        if (present.Length != 1) throw Invalid($"Unrecognized transaction at '{txn}'; preserving it.");
        string marker = present[0];
        var plan = LoadPlan(Leaf(txn, marker));
        CheckTokens(txn, marker, plan);
        if (marker == "active.json")
        {
            for (int i = plan.Files.Length - 1; i >= 0; --i)
                if (Inspect(Leaf(txn, $"f{i}")) == Kind.Missing) Move(root, plan.Files[i], txn, $"f{i}", Kind.File);
            for (int i = plan.Directories.Length - 1; i >= 0; --i)
                if (Inspect(Leaf(txn, $"d{i}")) == Kind.Missing)
                {
                    if (Directory.EnumerateFileSystemEntries(Leaf(root, plan.Directories[i])).Any())
                        throw Collision(plan.Directories[i]);
                    Move(root, plan.Directories[i], txn, $"d{i}", Kind.Directory);
                }
            for (int i = plan.TreeBackups.Length - 1; i >= 0; --i)
                if (Inspect(Leaf(txn, $"t{i}")) == Kind.Directory) Move(txn, $"t{i}", root, plan.TreeBackups[i], Kind.Directory);
            for (int i = 0; i < plan.Backups.Length; ++i)
                if (Inspect(Leaf(txn, $"b{i}")) == Kind.File) Move(txn, $"b{i}", root, plan.Backups[i], Kind.File);
            Move(txn, marker, txn, "building.json", Kind.File);
            marker = "building.json";
        }
        Cleanup(txn, marker, plan);
    }

    private static void CheckTokens(string txn, string marker, Plan plan)
    {
        var mount = RootMount(txn);
        var allowed = new Dictionary<string, Kind>(StringComparer.Ordinal) { [marker] = Kind.File };
        void Tokens(string prefix, int count, Kind kind)
        {
            for (int i = 0; i < count; ++i) allowed.Add(prefix + i, kind);
        }
        Tokens("f", plan.Files.Length, Kind.File);
        Tokens("d", plan.Directories.Length, Kind.Directory);
        Tokens("b", plan.Backups.Length, Kind.File);
        Tokens("t", plan.TreeBackups.Length, Kind.Directory);
        foreach (string entry in Directory.EnumerateFileSystemEntries(txn))
            if (!allowed.TryGetValue(Path.GetFileName(entry), out var expected) || InspectOn(entry, mount) != expected)
                throw Invalid($"Unexpected transaction entry: '{entry}'.");
    }

    private static void Cleanup(string txn, string marker, Plan plan)
    {
        CheckTokens(txn, marker, plan);
        var mount = RootMount(txn);
        foreach (string entry in Directory.EnumerateFileSystemEntries(txn))
        {
            if (Path.GetFileName(entry) == marker) continue;
            if (InspectOn(entry, mount) == Kind.Directory)
            {
                // Directory tokens represent empty directories, never owned trees.
                // Refuse to delete any late user files even in a committed backup.
                Directory.Delete(entry);
            }
            else File.Delete(entry);
        }
        // Detach state before removing its last marker. An interruption can leave
        // an inert scratch directory but never ambiguous state at the recovery path.
        string root = Path.GetDirectoryName(txn)!;
        string retired = TransactionName + "-" + Guid.NewGuid().ToString("N");
        Move(root, TransactionName, root, retired, Kind.Directory);
        string retiredPath = Leaf(root, retired);
        File.Delete(Leaf(retiredPath, marker));
        Directory.Delete(retiredPath);
    }

    private static void WritePlan(string path, Plan plan)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new Utf8JsonWriter(file, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        writer.WriteStartObject();
        writer.WriteString("format", "SimpleUpdate/transaction/1");
        foreach (var (name, paths) in new[] { ("files", plan.Files), ("dirs", plan.Directories), ("backups", plan.Backups), ("trees", plan.TreeBackups) })
        {
            writer.WriteStartArray(name);
            foreach (string p in paths) writer.WriteStringValue(p);
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
        writer.Flush();
        if (file.Length > 64 * 1024 * 1024) throw Invalid("Transaction journal exceeds size limit.");
        file.Flush(true);
    }

    private static Plan LoadPlan(string path)
    {
        using var doc = ReadJson(path, 64 * 1024 * 1024);
        var root = doc.RootElement;
        if (root.GetProperty("format").GetString() != "SimpleUpdate/transaction/1") throw Invalid("Unknown transaction journal.");
        string[] Paths(string key, bool dir)
        {
            var node = root.GetProperty(key);
            if (node.GetArrayLength() > MaxNodes) throw Invalid("Oversized journal.");
            var names = new Names();
            return node.EnumerateArray().Select(e =>
            {
                var s = e.GetString() ?? throw Invalid("Invalid journal path.");
                names.Add(s, dir);
                return s;
            }).ToArray();
        }
        var plan = new Plan(Paths("files", false), Paths("dirs", true), Paths("backups", false), Paths("trees", true));
        if (!plan.Files.Contains(ManifestName) || !plan.Backups.Contains(ManifestName))
            throw Invalid("Incomplete transaction journal.");
        return plan;
    }
}
