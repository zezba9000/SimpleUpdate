using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SimpleUpdate;

internal static class Program
{
    private const string Manifest = "simpleupdate.files.json";
    private const string Txn = ".simpleupdate-transaction-v1";
    private static int _passed;

    private static void Main()
    {
        Test("flat ZIP and exact managed manifest", root =>
        {
            string zip = Zip(root, (Manifest, "[\"bin/app\",\"data\"]", 0), ("bin/app", "app", 0x81ED), ("data", "data", 0));
            string stage = Path.Combine(root, "s");
            PackageInstaller.Extract(zip, stage, "");
            PackageInstaller.ValidateStage(stage);
            Assert(PackageInstaller.ReadManifest(stage).ToHashSet().SetEquals([Manifest, "bin/app", "data"]));
            if (!OperatingSystem.IsWindows()) Assert(((int)File.GetUnixFileMode(Path.Combine(stage, "bin/app")) & 511) == 493);
            File.WriteAllText(Path.Combine(stage, "extra"), "unmanaged");
            Reject(() => PackageInstaller.ValidateStage(stage));
            Reject(() => PackageInstaller.Extract(zip, stage, ""));
            Assert(File.ReadAllText(Path.Combine(stage, "extra")) == "unmanaged");
        });
        Test("strip only exact macOS bundle prefix", root =>
        {
            var zip = Zip(root, ("SimpleSync.app/", "", 0x41ED),
                ("SimpleSync.app/" + Manifest, "[\"Contents/MacOS/SimpleSync\"]", 0),
                ("SimpleSync.app/Contents/MacOS/SimpleSync", "ok", 0x81ED),
                ("SimpleSync.app.bak/outside", "x", 0), ("other", "x", 0));
            string stage = Path.Combine(root, "stage");
            Directory.CreateDirectory(stage);
            PackageInstaller.Extract(zip, stage, "SimpleSync.app");
            PackageInstaller.ValidateStage(stage);
            Assert(File.ReadAllText(Path.Combine(stage, "Contents/MacOS/SimpleSync")) == "ok");
            Reject(() => PackageInstaller.Extract(zip, Path.Combine(root, "wrong"), "simplesync.app"));
        });
        Test("malformed ZIPs never write outside staging", root =>
        {
            foreach (string bad in new[] { "../escape", "/abs", "C:/file", "a\\b", "x/../y", "x//y", "./y",
                "plain.", "space ", "foo:bar", "com1.ini", "aux", "bad\u0002", Txn + "/a" })
            {
                string zip = Zip(root, (Manifest, "[]", 0), (bad, "!", 0));
                Reject(() => PackageInstaller.Extract(zip, Path.Combine(root, "s"), ""));
            }
            foreach (var names in new[] { new[] { "ab", "AB" }, ["a/b", "A/c"], ["a", "a/b"], ["d", "d"] })
                Reject(() => PackageInstaller.Extract(Zip(root, (Manifest, "[]", 0), (names[0], "", 0), (names[1], "", 0)),
                    Path.Combine(root, "s"), ""));
            foreach (int kind in new[] { 0xA1FF, 0x11FF, 0x61FF })
                Reject(() => PackageInstaller.Extract(Zip(root, (Manifest, "[]", 0), ("link", "target", kind)), Path.Combine(root, "s"), ""));
            string reparse = Zip(root, (Manifest, "[]", 0), ("r", "", 0));
            using (var z = ZipFile.Open(reparse, ZipArchiveMode.Update)) z.GetEntry("r")!.ExternalAttributes = 0x400;
            Reject(() => PackageInstaller.Extract(reparse, Path.Combine(root, "s"), ""));
            Assert(!File.Exists(Path.Combine(root, "escape")) && !Directory.Exists(Path.Combine(root, "s")));
        });
        Test("truncated, corrupt, and oversized archives", root =>
        {
            string stage = Path.Combine(root, "stage");
            string zip = Zip(root, (Manifest, "[\"app\"]", 0), ("app", "known payload", 0));
            byte[] pristine = File.ReadAllBytes(zip);
            foreach (var damage in new Action<byte[]>[]
            {
                b => b[b.AsSpan().IndexOf("known payload"u8)] ^= 7,
                b => b[b.AsSpan().IndexOf("simpleupdate.files.json"u8)] ^= 1,
                b => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(b.AsSpan().IndexOf("PK\u0001\u0002"u8) + 24), 0x50000000),
                b => b[^12] ^= 1,
                b => b[^6] ^= 1
            })
            {
                byte[] damaged = (byte[])pristine.Clone();
                damage(damaged);
                File.WriteAllBytes(zip, damaged);
                Reject(() => PackageInstaller.Extract(zip, stage, ""));
                Assert(!Directory.Exists(stage));
            }
            File.WriteAllBytes(zip, pristine[..^10]);
            Reject(() => PackageInstaller.Extract(zip, stage, ""));
        });
        Test("missing, conflicting, special, or unlisted ownership refused", root =>
        {
            string s = Tree(root, "s", ("a", "1"));
            foreach (string value in new[] { "{}", "[null]", "[3]", "[\"missing\"]", "[\"simpleupdate.files.json\"]",
                "[\"a\",\"a\"]", "[\"a\",\"A\"]", "[\"a\",\"a/b\"]", "[\"../escape\"]", "[\"file:stream\"]" })
            {
                File.WriteAllText(Path.Combine(s, Manifest), value);
                Reject(() => PackageInstaller.ReadManifest(s));
            }
            File.WriteAllText(Path.Combine(s, Manifest), "[]");
            Reject(() => PackageInstaller.ValidateStage(s));
            File.Delete(Path.Combine(s, Manifest));
            Reject(() => PackageInstaller.ReadManifest(s));
            Reject(() => PackageInstaller.Extract(Zip(root, ("a", "1", 0)), Path.Combine(root, "absent"), ""));
        });
        Test("transactional overwrite, remove and both shape transitions", root =>
        {
            string install = Tree(root, "live", ("same", "old"), ("gone", "obsolete"), ("x", "file"),
                ("d/one", "one"), ("d/two/three", "three"), ("share/old", "gone"), ("obsolete/nested/last", "gone"));
            Write(install, "share/user.txt", "keep");
            string stage = Tree(root, "stage", ("same", "new"), ("x/y/z", "nested"), ("d", "flat"), ("share/new", "hi"));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(stage, "same"), (UnixFileMode)493);
            PackageInstaller.Apply(stage, install);
            Assert(File.ReadAllText(Path.Combine(install, "same")) == "new");
            Assert(!File.Exists(Path.Combine(install, "gone")) && !File.Exists(Path.Combine(install, "share/old")));
            Assert(!Directory.Exists(Path.Combine(install, "obsolete")));
            Assert(File.ReadAllText(Path.Combine(install, "share/user.txt")) == "keep");
            Assert(File.ReadAllText(Path.Combine(install, "d")) == "flat" && File.Exists(Path.Combine(install, "x/y/z")));
            Assert(!Directory.Exists(Path.Combine(install, Txn)));
            if (!OperatingSystem.IsWindows()) Assert(File.GetUnixFileMode(Path.Combine(install, "same")) == (UnixFileMode)493);
            PackageInstaller.Apply(stage, install);
            Assert(PackageInstaller.ReadManifest(stage).SequenceEqual(PackageInstaller.ReadManifest(install)));
        });
        Test("unmanaged collisions leave the installation untouched", root =>
        {
            string install = Tree(root, "live", ("old", "original"), ("dir/managed", "old"));
            Write(install, "dir/user", "keep");
            Write(install, "unowned", "keep");
            foreach (string target in new[] { "dir", "unowned", "unowned/child", "DIR/new", "OLD" })
            {
                string stage = Tree(root, Guid.NewGuid().ToString(), ("new", "new"), (target, "new"));
                Reject(() => PackageInstaller.Apply(stage, install));
                Assert(File.ReadAllText(Path.Combine(install, "old")) == "original" &&
                    !File.Exists(Path.Combine(install, "new")) && File.ReadAllText(Path.Combine(install, "dir/user")) == "keep");
            }
            string next = Tree(root, "next", ("another", "x"));
            File.Delete(Path.Combine(install, Manifest));
            Reject(() => PackageInstaller.Apply(next, install));
            Assert(!File.Exists(Path.Combine(install, "another")));
        });
        Test("version guard and concurrent Apply", root =>
        {
            string install = Tree(root, "live", ("v", "1")), stage = Tree(root, "s", ("v", "2"));
            Reject(() => PackageInstaller.Apply(stage, install, () => throw new InvalidDataException("Stale release")));
            Assert(File.ReadAllText(Path.Combine(install, "v")) == "1");
            PackageInstaller.Apply(stage, install, () =>
                Task.Run(() => Reject(() => PackageInstaller.Apply(stage, install))).GetAwaiter().GetResult());
            Assert(File.ReadAllText(Path.Combine(install, "v")) == "2");
        });
        Test("late user files survive failed directory replacement", root =>
        {
            string live = Tree(root, "live", ("x/nested/file", "old"), ("x/other", "old"));
            string stage = Tree(root, "s", ("x", "new"));
            Reject(() => PackageInstaller.Apply(stage, live, null, () => Write(live, "x/user", "late")));
            Assert(File.ReadAllText(Path.Combine(live, "x/user")) == "late");
            Assert(File.ReadAllText(Path.Combine(live, "x/nested/file")) == "old");
            Assert(File.ReadAllText(Path.Combine(live, "x/other")) == "old" && !Directory.Exists(Path.Combine(live, Txn)));
        });
        Test("recover interrupted rename transactions and retry", root =>
        {
            string install = Tree(root, "live", ("old", "original"), ("dir/prev", "original-dir"));
            string stage = Tree(root, "s", ("old/new", "new"), ("dir", "new-file"));
            string txn = Path.Combine(install, Txn);
            Directory.CreateDirectory(txn);
            Write(txn, "active.json", JsonSerializer.Serialize(new
            {
                format = "SimpleUpdate/transaction/1", files = new[] { "old/new", "dir", Manifest },
                dirs = new[] { "old" }, backups = new[] { "old", Manifest, "dir/prev" }, trees = new[] { "dir" }
            }));
            File.Move(Path.Combine(install, "old"), Path.Combine(txn, "b0"));
            File.Move(Path.Combine(install, Manifest), Path.Combine(txn, "b1"));
            File.Move(Path.Combine(install, "dir/prev"), Path.Combine(txn, "b2"));
            Directory.Move(Path.Combine(install, "dir"), Path.Combine(txn, "t0"));
            Write(install, "old/new", "new"); // new directory and first file installed
            Write(txn, "f1", "new-file"); Write(txn, "f2", "[]"); // not yet installed
            PackageInstaller.Recover(install);
            PackageInstaller.Recover(install);
            Assert(File.ReadAllText(Path.Combine(install, "old")) == "original");
            Assert(File.ReadAllText(Path.Combine(install, "dir/prev")) == "original-dir");
            PackageInstaller.Apply(stage, install);
            Assert(File.ReadAllText(Path.Combine(install, "dir")) == "new-file");
        });
        Test("recover prepared and committed journals without changing live files", root =>
        {
            string live = Tree(root, "live", ("a", "intact"));
            foreach (string marker in new[] { "building.json", "committed.json" })
            {
                string txn = Path.Combine(live, Txn);
                Write(txn, marker, JsonSerializer.Serialize(new
                {
                    format = "SimpleUpdate/transaction/1", files = new[] { "a", Manifest }, dirs = Array.Empty<string>(),
                    backups = new[] { "a", Manifest }, trees = Array.Empty<string>()
                }));
                Write(txn, marker == "building.json" ? "f0" : "b0", "retired");
                PackageInstaller.Recover(live);
                Assert(File.ReadAllText(Path.Combine(live, "a")) == "intact" && !Directory.Exists(txn));
            }
        });
        Test("unrecognized transaction state is preserved", root =>
        {
            string live = Tree(root, "live", ("a", "old")), stage = Tree(root, "s", ("a", "new"));
            Write(live, Txn + "/user", "keep");
            Reject(() => PackageInstaller.Apply(stage, live));
            Assert(File.ReadAllText(Path.Combine(live, Txn, "user")) == "keep");
            Write(live, Txn + "/active.json", """{"format":"SimpleUpdate/transaction/1","files":["../x"],"dirs":[],"backups":[],"trees":[]}""");
            Reject(() => PackageInstaller.Recover(live));
            Assert(File.ReadAllText(Path.Combine(live, "a")) == "old");
        });
        Test("linked roots, parents and leaves cannot escape", root =>
        {
            string live = Tree(root, "live", ("a", "old")), stage = Tree(root, "stage", ("a", "new"));
            string outside = Tree(root, "outside", ("keep", "outside"));
            string junction = Path.Combine(live, "linked");
            LinkDirectory(junction, outside);
            try
            {
                // An *unrelated* link is preserved, not traversed or treated as an error.
                PackageInstaller.Apply(stage, live);
                Reject(() => PackageInstaller.ReadManifest(junction));
                Write(live, Manifest, "[\"linked/keep\"]");
                Reject(() => PackageInstaller.ReadManifest(live));
                Write(live, Manifest, "[\"a\"]");
                string collision = Tree(root, "collision", ("linked/keep", "overwrite"));
                Reject(() => PackageInstaller.Apply(collision, live));
                Reject(() => PackageInstaller.Extract(Zip(root, (Manifest, "[]", 0)), Path.Combine(junction, "s"), ""));
                Assert(File.ReadAllText(Path.Combine(outside, "keep")) == "outside");
                Directory.CreateDirectory(Path.Combine(stage, "empty"));
                Reject(() => PackageInstaller.ValidateStage(stage));
            }
            finally { Directory.Delete(junction); }
            string hardLink = Path.Combine(live, "hard");
            string target = Path.Combine(outside, "keep");
            if (OperatingSystem.IsWindows()) Assert(CreateHardLink(hardLink, target, 0));
            else Assert(Link(target, hardLink) == 0);
            Write(live, Manifest, "[\"hard\"]");
            Reject(() => PackageInstaller.ReadManifest(live));
            Assert(File.ReadAllText(target) == "outside");
            if (!OperatingSystem.IsWindows())
            {
                string link = Path.Combine(stage, "a");
                File.Delete(link);
                File.CreateSymbolicLink(link, Path.Combine(outside, "keep"));
                Reject(() => PackageInstaller.ReadManifest(stage));
                File.Delete(link);
                Assert(MakeFifo(link, 0x180) == 0);
                Reject(() => PackageInstaller.ReadManifest(stage));
            }
        });
        if (OperatingSystem.IsWindows())
            Test("rollback after live renames hit a locked file", root =>
            {
                string live = Tree(root, "live", ("first", "old"), ("locked", "old"));
                string stage = Tree(root, "stage", ("first", "new"), ("locked", "new"));
                using (File.Open(Path.Combine(live, "locked"), FileMode.Open, FileAccess.Read, FileShare.Read))
                    Reject(() => PackageInstaller.Apply(stage, live));
                Assert(!Directory.Exists(Path.Combine(live, Txn)) && File.ReadAllText(Path.Combine(live, "first")) == "old");
                PackageInstaller.Apply(stage, live);
                Assert(File.ReadAllText(Path.Combine(live, "locked")) == "new");
            });
        Console.WriteLine($"{_passed} offline installer scenarios passed.");
    }

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakeFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("libc", EntryPoint = "link")]
    private static extern int Link([MarshalAs(UnmanagedType.LPUTF8Str)] string target, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string path, string target, nint security);

    private static void LinkDirectory(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        // Junctions need no developer mode or administrator privileges.
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
            { UseShellExecute = false, RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert(p.ExitCode == 0);
    }

    private static void Test(string name, Action<string> body)
    {
        string root = Directory.CreateTempSubdirectory("SimpleUpdate-installtest-").FullName;
        try { body(root); ++_passed; Console.WriteLine($"PASS {name}"); }
        finally { Directory.Delete(root, true); }
    }

    private static void Assert(bool value)
    {
        if (!value) throw new Exception("Test assertion failed.");
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException) { return; }
        throw new Exception("Expected rejection.");
    }

    private static void Write(string root, string relative, string data)
    {
        string path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, data);
    }

    private static string Tree(string root, string name, params (string Path, string Data)[] files)
    {
        string dir = Path.Combine(root, name);
        foreach (var file in files) Write(dir, file.Path, file.Data);
        Write(dir, Manifest, JsonSerializer.Serialize(files.Select(f => f.Path)));
        return dir;
    }

    private static string Zip(string root, params (string Path, string Data, int Unix)[] files)
    {
        var path = Path.Combine(root, Guid.NewGuid() + ".zip");
        using var stream = File.Create(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var f in files)
        {
            var entry = zip.CreateEntry(f.Path, CompressionLevel.NoCompression);
            entry.ExternalAttributes = f.Unix << 16;
            using var contents = entry.Open();
            contents.Write(Encoding.UTF8.GetBytes(f.Data));
        }
        return path;
    }
}
