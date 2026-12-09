"""Offline publisher contract tests: no SDK restore, repositories, credentials or network."""

import json
from pathlib import Path
import plistlib
import shutil
import tempfile
import unittest
from unittest.mock import patch
import zipfile

import publish


VERSION = "2.10.3"


class Packages(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name) / "app checkout"
        self.root.mkdir()

    def fixture(self, app):
        src = self.root / app
        assets = src / "Assets"
        assets.mkdir(parents=True)
        (src / (app + ".csproj")).write_text("<Project><Version>1.0.0</Version></Project>")
        (src / "simpleupdate.json").write_text(json.dumps({
            "app": app, "repository": "https://github.com/zezba9000/" + app, "version": "1.0.0"
        }))
        (src / "app.manifest").write_text('<assemblyIdentity version="1.0.0.0" name="test"/>')
        if app == "SimpleSync":
            (self.root / "build").mkdir()
            (self.root / "build" / "Info.plist").write_bytes(plistlib.dumps({
                "CFBundleShortVersionString": "1.0.0", "CFBundleVersion": "1", "CFBundleExecutable": app
            }))
            for ext in (".png", ".icns"):
                (assets / (app + ext)).write_bytes(b"icon")

    def fake_dotnet(self, root, command, *args):
        self.assertEqual(root, self.root)
        self.assertEqual(command, "dotnet")  # In particular, --package-only never calls gh OR git.
        self.assertEqual(args[0], "publish")
        self.assertEqual(args[args.index("--self-contained") + 1], "true")
        self.assertIn("-p:PublishTrimmed=true", args)
        src = args[1].parent
        self.assertIn("<Version>" + VERSION + "</Version>", args[1].read_text())
        self.assertIn('version="' + VERSION + '.0"', (src / "app.manifest").read_text())
        rid, out = args[args.index("-r") + 1], args[-1]
        self.assertFalse(any(out.iterdir()))
        exe = src.name + (".exe" if rid.startswith("win-") else "")
        (out / exe).write_bytes(b"fixture")
        (out / "createdump").write_bytes(b"\x7fELF...")
        (out / "nested").mkdir()
        (out / "nested" / "file.dat").write_bytes(b"data")
        shutil.copyfile(src / "simpleupdate.json", out / "simpleupdate.json")

    def test_matrix(self):
        common = set("win-x64 win-x86 linux-x64 linux-arm64 osx-x64 osx-arm64".split())
        for app in ("SimpleChat", "SimpleShare", "SimpleSync"):
            self.fixture(app)
            targets = common | ({"win-arm64"} if app == "SimpleShare" else set())
            self.assertEqual(set(publish.TARGETS[app]), targets)
            with patch.object(publish, "run", self.fake_dotnet):
                publish.main(app, self.root, [VERSION, "--package-only"])
            folder = self.root / "artifacts" / "publish" / "releases" / ("v" + VERSION) / "all"
            self.assertEqual({p.name for p in folder.iterdir()}, {f"{app}-{rid}.zip" for rid in targets})
            for rid in targets:
                bundle = app == "SimpleSync" and rid.startswith("osx-")
                prefix = "SimpleSync.app/" if bundle else ""
                bindir = "Contents/MacOS/" if bundle else ""
                with zipfile.ZipFile(folder / (app + "-" + rid + ".zip")) as z:
                    self.assertIsNone(z.testzip())
                    names = json.loads(z.read(prefix + publish.MANIFEST))
                    self.assertEqual(set(z.namelist()), {prefix + n for n in names + [publish.MANIFEST]})
                    self.assertEqual(len(names), len(set(names)))
                    self.assertNotIn(publish.MANIFEST, names)
                    self.assertIn(bindir + "nested/file.dat", names)
                    cfg = prefix + bindir + "simpleupdate.json"
                    self.assertEqual(json.loads(z.read(cfg))["version"], VERSION)
                    for exe in (app + (".exe" if rid.startswith("win-") else ""), "createdump"):
                        entry = z.getinfo(prefix + bindir + exe)
                        self.assertEqual(entry.create_system, 3)
                        self.assertEqual(entry.external_attr >> 16, 0o100755)
                    self.assertEqual(z.getinfo(cfg).external_attr >> 16, 0o100644)
                    if bundle:
                        plist = plistlib.loads(z.read(prefix + "Contents/Info.plist"))
                        self.assertEqual(plist["CFBundleExecutable"], app)
                        self.assertEqual(plist["CFBundleVersion"], VERSION)
                        self.assertEqual(plist["CFBundleShortVersionString"], VERSION)
                        self.assertEqual(z.read(prefix + "Contents/Resources/SimpleSync.icns"), b"icon")
                    if app == "SimpleSync" and rid.startswith("linux-"):
                        self.assertEqual(z.read("SimpleSync.png"), b"icon")

    def test_preserves_previous_set_on_failure_and_replaces_it_on_success(self):
        self.fixture("SimpleChat")
        dest = self.root / "artifacts" / "publish" / "releases" / ("v" + VERSION) / "linux-x64"
        dest.mkdir(parents=True)
        (dest / "stale.zip").write_bytes(b"old")
        with patch.object(publish, "run", side_effect=ValueError("build failed")):
            with self.assertRaisesRegex(ValueError, "build failed"):
                publish.main("SimpleChat", self.root, [VERSION, "--package-only", "linux-x64"])
        self.assertEqual((dest / "stale.zip").read_bytes(), b"old")
        with patch.object(publish, "run", self.fake_dotnet):
            publish.main("SimpleChat", self.root, [VERSION, "--package-only", "linux-x64"])
        self.assertEqual([p.name for p in dest.iterdir()], ["SimpleChat-linux-x64.zip"])

    def test_invalid_args_before_any_side_effect(self):
        for args in ([], ["v1.2.3"], ["1.0"], ["1.0.1-alpha"], ["01.1.0"], ["65535.0.1"],
                     [VERSION, "win-x64"], [VERSION, "--package-only", "win-arm64"]):
            with self.subTest(args=args), self.assertRaises(ValueError):
                publish.main("SimpleChat", self.root, args)
        self.assertEqual(list(self.root.iterdir()), [])

    def test_config_selects_release_repo_and_preserves_other_project_edits(self):
        app = "SimpleSync"
        self.fixture(app)
        project = self.root / app / (app + ".csproj")
        project.write_text(project.read_text().replace("</Project>", "<Other>1</Other></Project>"))
        cfg = self.root / app / "simpleupdate.json"
        cfg.write_text(cfg.read_text().replace("zezba9000/SimpleSync", "another-owner/fork"))
        publish.metadata(self.root, app, VERSION)
        self.assertIn("<Other>1</Other>", project.read_text())
        self.assertEqual(publish.check_config(app, cfg.read_text(), VERSION), "another-owner/fork")


class GitHubDraft(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.asset = Path(temp.name) / "SimpleChat-linux-x64.zip"
        self.asset.write_bytes(b"test zip")
        self.names = [self.asset]
        self.created = False
        self.public = False
        self.tag_sha = None
        self.calls = []
        self.wrong_digest = False
        self.private = False
        self.remote = []

    def gh(self, *args):
        self.calls.append(args[:2])
        if args[:2] == ("repo", "view"):
            return "PRIVATE" if self.private else "PUBLIC"
        if args[0] == "api":
            if args[1] == "--paginate":
                return "42" if self.created else ""
            if "matching-refs/" in args[1]:
                return json.dumps([{"ref": "refs/tags/v" + VERSION, "object": {"type": "tag", "sha": "annotated"}}]
                                  if self.tag_sha else [])
            if "/git/tags/" in args[1]:
                return json.dumps({"object": {"type": "commit", "sha": self.tag_sha}})
            if "/commits/" in args[1]:
                return args[1].split("/")[-1]
            self.assertTrue(args[1].endswith("/releases/42"))
            return json.dumps({"draft": not self.public, "prerelease": False, "tag_name": "v" + VERSION,
                               "target_commitish": "appsha", "body": self.notes, "assets": self.remote})
        if args[:2] == ("release", "create"):
            self.assertIn("--draft", args)
            self.assertEqual(args[args.index("--target") + 1], "appsha")
            self.created = True
            self.notes = args[args.index("--notes") + 1]
        elif args[:2] == ("release", "upload"):
            self.assertFalse(self.public)
            self.assertEqual(args[-1], self.asset)
            self.remote = [{"name": self.asset.name, "size": self.asset.stat().st_size, "state": "uploaded",
                            "digest": "bad" if self.wrong_digest else publish.digest(self.asset)}]
        else:
            self.assertEqual(args[:2], ("release", "edit"))
            self.assertIn("--draft=false", args)
            self.assertIn("--prerelease=false", args)
            self.public = True

    def release(self):
        publish.publish_release("SimpleChat", VERSION, "example/SimpleChat", "appsha", self.names, self.gh)

    def test_retry_incomplete_draft_never_overwrites_public_release(self):
        self.wrong_digest = True
        with self.assertRaisesRegex(ValueError, "incorrect draft asset"):
            self.release()
        self.assertFalse(self.public)
        self.wrong_digest = False
        self.release()
        self.assertTrue(self.public)
        self.assertEqual(self.calls.count(("release", "create")), 1)
        with self.assertRaisesRegex(ValueError, "published"):
            self.release()
        self.assertEqual(self.calls.count(("release", "upload")), 2)

    def test_reject_conflicting_tag_and_private_repo(self):
        self.private = True
        with self.assertRaisesRegex(ValueError, "public repository"):
            self.release()
        self.private = False
        self.tag_sha = "different"
        with self.assertRaisesRegex(ValueError, "Existing tag"):
            self.release()
        self.assertFalse(self.created)

    def test_foreign_draft_and_extra_assets_are_not_modified(self):
        self.created = True
        self.notes = "draft from a different source"
        with self.assertRaisesRegex(ValueError, "matching publisher draft"):
            self.release()
        self.notes = f"<!-- SimpleUpdate SimpleChat v{VERSION} appsha -->"
        self.remote = [{"name": "unrelated.txt"}]
        with self.assertRaisesRegex(ValueError, "unexpected assets"):
            self.release()
        self.assertNotIn(("release", "upload"), self.calls)
        self.assertFalse(self.public)


if __name__ == "__main__":
    unittest.main(buffer=True)
