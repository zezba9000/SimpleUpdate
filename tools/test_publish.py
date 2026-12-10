"""Offline publisher contract tests: no SDK restore, repositories, credentials or network."""

import json
from pathlib import Path
import plistlib
import shutil
import subprocess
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
        targets = set("win-x64 win-x86 win-arm64 linux-x64 linux-arm64 osx-x64 osx-arm64".split())
        for app in ("SimpleChat", "SimpleShare", "SimpleSync"):
            self.fixture(app)
            self.assertEqual(set(publish.TARGETS[app]), targets)
            self.assertEqual(publish.options(app, [VERSION, "--package-only", "win-arm64"])[2], ("win-arm64",))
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
                     [VERSION, "win-x64"], [VERSION, "--package-only", "win-arm"],
                     [VERSION, "--upload-only", "win-x64"]):
            with self.subTest(args=args), self.assertRaises(ValueError):
                publish.main("SimpleChat", self.root, args)
        self.assertEqual(list(self.root.iterdir()), [])

    def test_missing_gh_stops_before_stamping_or_building(self):
        self.fixture("SimpleChat")
        with patch.object(shutil, "which", return_value=None), patch.dict(publish.os.environ, {"ProgramFiles": str(self.root)}), \
                patch.object(publish, "build_assets") as build, patch.object(publish, "metadata") as stamp:
            with self.assertRaisesRegex(ValueError, r"GitHub CLI \(gh\) was not found"):
                publish.main("SimpleChat", self.root, [VERSION])
            build.assert_not_called()
            stamp.assert_not_called()

    def test_existing_tag_at_other_commit_stops_before_build(self):
        self.fixture("SimpleChat")
        refs = [{"ref": "refs/tags/v" + VERSION, "object": {"type": "commit", "sha": "old"}}]
        with patch.object(publish, "github_client", return_value=lambda *args: json.dumps(refs)), \
                patch.object(publish, "run", return_value="new"), patch.object(publish, "metadata") as stamp, \
                patch.object(publish, "build_assets") as build:
            with self.assertRaisesRegex(ValueError, "points to old, not new"):
                publish.main("SimpleChat", self.root, [VERSION])
            build.assert_not_called()
            stamp.assert_not_called()

    def test_github_preflight_reports_login_or_repository_problem(self):
        with patch.dict(publish.os.environ, {}, clear=True), patch.object(shutil, "which", return_value="gh"), \
                patch.object(publish, "git_https_token", return_value=None) as saved, patch.object(publish, "run") as run:
            run.side_effect = subprocess.CalledProcessError(1, ["gh", "auth", "status"])
            with self.assertRaisesRegex(ValueError, "gh auth login"):
                publish.github_client(self.root, "example/SimpleChat")
            saved.assert_called_once_with(self.root, "example/SimpleChat")
            saved.reset_mock()
            run.side_effect = ["ok", "PRIVATE"]
            with self.assertRaisesRegex(ValueError, "public repository"):
                publish.github_client(self.root, "example/SimpleChat")
            saved.assert_not_called()

    def test_saved_git_credential_only_reaches_gh_child_processes(self):
        error = subprocess.CalledProcessError(1, ["gh", "auth", "status"])

        def fake_gh(root, exe, *args, **kwargs):
            self.assertEqual(exe, "gh")
            self.assertNotIn("GH_TOKEN", publish.os.environ)
            self.assertNotIn("fixture-token", args)
            if kwargs["env"].get("GH_TOKEN") != "fixture-token":
                raise error
            return "PUBLIC" if args[0] == "repo" else "ok"

        with patch.dict(publish.os.environ, {}, clear=True), patch.object(shutil, "which", return_value="gh"), \
                patch.object(publish, "git_https_token", return_value="fixture-token"), \
                patch.object(publish, "run", side_effect=fake_gh):
            gh = publish.github_client(self.root, "example/SimpleChat")
            self.assertEqual(gh("api", "user"), "ok")
        with patch.dict(publish.os.environ, {}, clear=True), patch.object(shutil, "which", return_value="gh"), \
                patch.object(publish, "git_https_token", return_value="invalid"), \
                patch.object(publish, "run", side_effect=error):
            with self.assertRaisesRegex(ValueError, "gh auth login"):
                publish.github_client(self.root, "example/SimpleChat")

    def test_invalid_explicit_token_never_switches_identity(self):
        for key in ("GH_TOKEN", "GITHUB_TOKEN"):
            with self.subTest(key=key), patch.dict(publish.os.environ, {key: "invalid"}, clear=True), \
                    patch.object(shutil, "which", return_value="gh"), patch.object(publish, "git_https_token") as saved, \
                    patch.object(publish, "run", side_effect=subprocess.CalledProcessError(1, ["gh"])):
                with self.assertRaisesRegex(ValueError, "Replace or unset " + key):
                    publish.github_client(self.root, "example/SimpleChat")
                saved.assert_not_called()

    def test_credential_lookup_requests_only_target_repo_without_prompting(self):
        with patch.object(subprocess, "run") as invoke:
            invoke.return_value = subprocess.CompletedProcess([], 0, stdout=b"username=test\r\npassword=a=b\r\n\r\n")
            self.assertEqual(publish.git_https_token(self.root, "example/SimpleChat"), "a=b")
            args, kwargs = invoke.call_args
            self.assertEqual(args[0][-2:], ["credential", "fill"])
            self.assertEqual(kwargs["input"], b"protocol=https\nhost=github.com\npath=example/SimpleChat.git\n\n")
            self.assertEqual(kwargs["env"]["GIT_TERMINAL_PROMPT"], "0")
            self.assertEqual(kwargs["env"]["GCM_INTERACTIVE"], "never")
            invoke.return_value = subprocess.CompletedProcess([], 1, stdout=b"password=ignore\n")
            self.assertIsNone(publish.git_https_token(self.root, "example/SimpleChat"))

    def test_upload_existing_validates_complete_set_without_build_or_version_edits(self):
        app = "SimpleSync"
        self.fixture(app)
        with patch.object(publish, "run", self.fake_dotnet):
            publish.main(app, self.root, [VERSION, "--package-only"])
        with patch.object(publish, "github_client"), patch.object(publish, "run", return_value="sha"), \
                patch.object(publish, "build_assets") as build, patch.object(publish, "metadata") as stamp, \
                patch.object(publish, "publish_release") as release:
            publish.main(app, self.root, [VERSION, "--upload-only"])
            assets = release.call_args[0][4]
            self.assertEqual([p.name for p in assets], [f"{app}-{rid}.zip" for rid in publish.TARGETS[app]])
            release.reset_mock()
            assets[-1].unlink()
            with self.assertRaisesRegex(ValueError, "Missing release archive"):
                publish.main(app, self.root, [VERSION, "--upload-only"])
            with zipfile.ZipFile(assets[-1], "w") as archive:
                archive.writestr("simpleupdate.json", json.dumps({
                    "app": app, "repository": "https://github.com/example/wrong", "version": VERSION}))
            with self.assertRaisesRegex(ValueError, "does not match"):
                publish.main(app, self.root, [VERSION, "--upload-only"])
            with zipfile.ZipFile(assets[-1], "w") as archive:
                archive.write(self.root / app / "simpleupdate.json", "simpleupdate.json")
            with self.assertRaisesRegex(ValueError, publish.MANIFEST):
                publish.main(app, self.root, [VERSION, "--upload-only"])
            build.assert_not_called()
            stamp.assert_not_called()
            release.assert_not_called()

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
        self.remote = []

    def gh(self, *args):
        self.calls.append(args[:2])
        if args[0] == "api":
            if args[1] == "--paginate":
                return "42" if self.created else ""
            if args[1] == "--method":
                self.assertEqual(args[2:4], ("POST", "repos/example/SimpleChat/releases"))
                self.assertIn("draft=true", args)
                self.assertIn("target_commitish=appsha", args)
                self.notes = next(arg[5:] for arg in args if arg.startswith("body="))
                self.created = True
                return "42"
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
        if args[:2] == ("release", "upload"):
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
        self.assertEqual(self.calls.count(("api", "--method")), 1)
        self.assertEqual(self.calls.count(("api", "--paginate")), 2)  # One lookup per run, none after creation.
        with self.assertRaisesRegex(ValueError, "published"):
            self.release()
        self.assertEqual(self.calls.count(("release", "upload")), 2)

    def test_reject_conflicting_tag(self):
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
