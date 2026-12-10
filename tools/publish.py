"""Build SimpleUpdate release assets. See README.md for the wrapper interface."""

import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import zipfile


COMMON = ("win-x64", "win-x86", "osx-x64", "osx-arm64", "linux-x64", "linux-arm64")
TARGETS = {"SimpleChat": COMMON, "SimpleShare": COMMON + ("win-arm64",), "SimpleSync": COMMON}
MANIFEST = "simpleupdate.files.json"


def fail(message):
    raise ValueError(message)


def run(cwd, *args, capture=False, env=None, quiet_errors=False):
    try:
        result = subprocess.run([str(a) for a in args], cwd=str(cwd), check=True,
                                stdout=subprocess.PIPE if capture else None, env=env,
                                stderr=subprocess.DEVNULL if quiet_errors else None)
    except FileNotFoundError as e:
        fail(f"Could not start '{args[0]}' in '{cwd}': {e}")
    if capture:
        return result.stdout.decode("utf-8")


def options(app, args):
    usage = "Usage: publish_to_github VERSION [--package-only [RID] | --upload-only]"
    if not (1 <= len(args) <= 3) or (len(args) > 1 and args[1] not in ("--package-only", "--upload-only")):
        fail(usage)
    if len(args) == 3 and args[1] != "--package-only":
        fail(usage)
    version = args[0]
    if not re.fullmatch(r"(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2}", version
                        ) or max(map(int, version.split("."))) > 65534:
        fail("VERSION must be MAJOR.MINOR.PATCH (decimal assembly version components 0..65534).")
    if len(args) == 3 and args[2] not in TARGETS[app]:
        fail("Supported RIDs: " + ", ".join(TARGETS[app]))
    return version, args[1] if len(args) > 1 else "publish", (args[2],) if len(args) == 3 else TARGETS[app]


def replace_field(text, pattern, value, field):
    # Keep comments, declarations, indentation, BOMs and checkout-specific line endings.
    text, count = re.subn(pattern, lambda m: m[1] + value + m[2], text)
    if count != 1:
        fail("Expected one " + field)
    return text


def check_config(app, text, version=None):
    data = json.loads(text.lstrip("\ufeff"))
    match = re.fullmatch(r"https://github\.com/([A-Za-z0-9-]+/([A-Za-z0-9_.-]+))/?",
                         str(data.get("repository", "")))
    if (data.get("app") != app or not match or match[2] in (".", "..")
            or not isinstance(data.get("version"), str)
            or (version is not None and data["version"] != version)):
        fail("Incorrect app, repository or version in simpleupdate.json for " + app)
    return match[1]


def versioned(app, name, text, version):
    if name.endswith(".csproj"):
        return replace_field(text, r"(<Version>)[^<]*(</Version>)", version, "project Version")
    if name.endswith(".json"):
        check_config(app, text)
        text = replace_field(text, r'("version"\s*:\s*")[^"]*(")', version, "config version")
        check_config(app, text, version)
        return text
    if name.endswith(".manifest"):
        return replace_field(text, r'(<assemblyIdentity\b[^>]*?\bversion=")[^"]*(")',
                             version + ".0", "assemblyIdentity version")
    for key in ("CFBundleShortVersionString", "CFBundleVersion"):
        text = replace_field(text, r"(<key>" + key + r"</key>\s*<string>)[^<]*(</string>)", version, key)
    return text


def metadata(root, app, version):
    names = [f"{app}/{app}.csproj", f"{app}/simpleupdate.json", f"{app}/app.manifest"]
    if app == "SimpleSync":
        names.append("build/Info.plist")
    # Validate all inputs before changing any of them. The operation is idempotent on retry.
    for_write = {}
    for name in names:
        original = (root / name).read_bytes().decode("utf-8")
        updated = versioned(app, name, original, version)
        if original != updated:
            for_write[root / name] = updated.encode("utf-8")
    for path, content in for_write.items():
        # A failed write must never truncate the project's only copy of a versioned file.
        with tempfile.TemporaryDirectory(dir=path.parent, prefix=".release-") as tmp:
            staged = Path(tmp) / path.name
            staged.write_bytes(content)
            if os.name != "nt":
                shutil.copymode(path, staged)
            staged.replace(path)


def files_below(root):
    files = []
    for path in root.rglob("*"):
        mode = path.lstat()
        if stat.S_ISLNK(mode.st_mode) or getattr(mode, "st_file_attributes", 0) & 0x400:
            fail(f"Cannot package a link: {path}")
        if stat.S_ISREG(mode.st_mode):
            files.append(path.relative_to(root).as_posix())
        elif not stat.S_ISDIR(mode.st_mode):
            fail(f"Cannot package a special file: {path}")
    return sorted(files)


def unix_mode(path, executable):
    # A Windows checkout cannot tell us the target's execute bits. Include .NET's native
    # helpers (e.g. createdump), not just the apphost. Native libraries may also be 0755.
    with path.open("rb") as stream:
        magic = stream.read(4)
    native = (b"\x7fELF", b"\xfe\xed\xfa\xce", b"\xce\xfa\xed\xfe", b"\xfe\xed\xfa\xcf",
              b"\xcf\xfa\xed\xfe", b"\xca\xfe\xba\xbe", b"\xbe\xba\xfe\xca",
              b"\xca\xfe\xba\xbf", b"\xbf\xba\xfe\xca")
    if (path == executable or magic in native or magic.startswith(b"#!")
            or (os.name != "nt" and path.stat().st_mode & 0o111)):
        return 0o755
    return 0o644


def package(root, app, version, rid, work, destination):
    bundle = app == "SimpleSync" and rid.startswith("osx-")
    install = work / (app + ".app" if bundle else "install")
    program = install / "Contents" / "MacOS" if bundle else install
    program.mkdir(parents=True)
    run(root, "dotnet", "publish", root / app / (app + ".csproj"), "-c", "Release", "-r", rid,
        "--self-contained", "true", "--artifacts-path", work / "sdk", "-p:PublishTrimmed=true", "-o", program)
    if bundle:
        resources = install / "Contents" / "Resources"
        resources.mkdir(exist_ok=True)
        shutil.copyfile(root / "build" / "Info.plist", install / "Contents" / "Info.plist")
        shutil.copyfile(root / app / "Assets" / (app + ".icns"), resources / (app + ".icns"))
    elif app == "SimpleSync" and rid.startswith("linux-"):
        shutil.copyfile(root / app / "Assets" / (app + ".png"), install / (app + ".png"))

    executable = program / (app + (".exe" if rid.startswith("win-") else ""))
    if not executable.is_file():
        fail("Missing apphost: " + str(executable))
    check_config(app, (program / "simpleupdate.json").read_text(encoding="utf-8-sig"), version)
    files = files_below(install)
    if any(name.casefold() == MANIFEST for name in files):
        fail("Publish output already contains the reserved " + MANIFEST)
    (install / MANIFEST).write_bytes((json.dumps(files, indent=2) + "\n").encode("utf-8"))
    entries = sorted(files + [MANIFEST])
    sizes = [(install / name).stat().st_size for name in entries]
    gib = 1024 ** 3
    if (len(entries) > 16384 or max(sizes) > gib or sum(sizes) > 2 * gib
            or (install / MANIFEST).stat().st_size > 2 * 1024 ** 2):
        fail("Publish output exceeds the updater's package limits.")
    archive = destination / (app + "-" + rid + ".zip")
    with zipfile.ZipFile(archive, "w", allowZip64=False) as out:
        for name in entries:
            path = install / name
            entry = zipfile.ZipInfo((app + ".app/" if bundle else "") + name)
            entry.create_system = 3  # Unix creator, even on Windows, so unzip honors the mode.
            entry.external_attr = (stat.S_IFREG | unix_mode(path, executable)) << 16
            entry.compress_type = zipfile.ZIP_DEFLATED
            with path.open("rb") as src, out.open(entry, "w") as dst:
                shutil.copyfileobj(src, dst, 1024 * 1024)
    if archive.stat().st_size > gib:
        fail("The release ZIP exceeds the updater's 1 GiB download limit.")
    print(f"Packaged {archive.name} ({len(files)} owned files + manifest)", flush=True)


def build_assets(root, app, version, rids):
    parent = root / "artifacts" / "publish" / "releases" / ("v" + version)
    parent.mkdir(parents=True, exist_ok=True)
    final = parent / (rids[0] if len(rids) == 1 else "all")
    with tempfile.TemporaryDirectory(dir=parent, prefix=".build-") as tmp:
        scratch = Path(tmp)
        zips = scratch / "assets"
        zips.mkdir()
        for rid in rids:
            with tempfile.TemporaryDirectory(dir=scratch) as work:
                package(root, app, version, rid, Path(work), zips)
        # Replace the entire set only when complete; never glob stale publish trees for upload.
        old = scratch / "previous"
        if final.exists():
            final.rename(old)
        try:
            zips.rename(final)
        except OSError:
            if old.exists():
                old.rename(final)
            raise
    print("Release assets: " + str(final), flush=True)
    return [final / f"{app}-{rid}.zip" for rid in rids]


def digest(path):
    sha = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            sha.update(block)
    return "sha256:" + sha.hexdigest()


def git_https_token(root, slug):
    # Ask the configured helper for this repository only. Never open a login prompt,
    # put a token in argv, print the credential record, or store a second copy.
    env = dict(os.environ, GIT_TERMINAL_PROMPT="0", GCM_INTERACTIVE="never")
    for key in ("GIT_ASKPASS", "SSH_ASKPASS"):
        env.pop(key, None)
    try:
        result = subprocess.run(
            ["git", "-c", "core.askPass=", "-c", "credential.interactive=false", "credential", "fill"],
            cwd=str(root), env=env, input=f"protocol=https\nhost=github.com\npath={slug}.git\n\n".encode("ascii"),
            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=30)
    except (OSError, subprocess.TimeoutExpired):
        return None
    if result.returncode == 0:
        for line in result.stdout.splitlines():
            if line.startswith(b"password="):
                return line[len(b"password="):].decode("utf-8")
    return None


def github_client(root, slug):
    executable = shutil.which("gh")
    if not executable and os.name == "nt" and os.environ.get("ProgramFiles"):
        # A shell that predates the MSI install may still have the old PATH.
        installed = Path(os.environ["ProgramFiles"]) / "GitHub CLI" / "gh.exe"
        if installed.is_file():
            executable = str(installed)
    if not executable:
        fail("GitHub CLI (gh) was not found. Install it from https://cli.github.com/ "
             "(Windows: winget install --id GitHub.cli --exact), then run 'gh auth login'. "
             "Use --package-only to build without GitHub.")
    env = dict(os.environ, GH_HOST="github.com", GH_PROMPT_DISABLED="1")

    def gh(*args):
        return run(root, executable, *args, capture=True, env=env)

    def authenticated():
        try:
            run(root, executable, "auth", "status", "--hostname", "github.com", "--active",
                capture=True, env=env, quiet_errors=True)
            return True
        except subprocess.CalledProcessError:
            return False

    if not authenticated():
        explicit = next((name for name in ("GH_TOKEN", "GITHUB_TOKEN") if env.get(name)), None)
        if explicit:
            fail(f"GitHub CLI could not authenticate using {explicit}. Replace or unset {explicit} "
                 "and retry; an explicit token takes precedence over saved credentials.")
        token = git_https_token(root, slug)
        if token:
            env["GH_TOKEN"] = token  # Scoped to this publisher's gh invocations, not the shell.
        if not token or not authenticated():
            fail("Neither GitHub CLI nor Git's saved HTTPS credential could authenticate for github.com. "
                 "Run 'gh auth login --hostname github.com' or supply GH_TOKEN, then retry.")
    if gh("repo", "view", slug, "--json", "visibility", "--jq", ".visibility").strip() != "PUBLIC":
        fail("The updater requires a public repository: " + slug)
    return gh


def existing_assets(root, app, version, slug):
    folder = root / "artifacts" / "publish" / "releases" / ("v" + version) / "all"
    assets = []
    for rid in TARGETS[app]:
        path = folder / f"{app}-{rid}.zip"
        if not path.is_file():
            fail(f"Missing release archive: {path}. Build the complete set with --package-only first.")
        bundle = app + ".app/" if app == "SimpleSync" and rid.startswith("osx-") else ""
        prefix = bundle + "Contents/MacOS/" if bundle else ""
        try:
            with zipfile.ZipFile(path) as archive:
                packaged_slug = check_config(app, archive.read(prefix + "simpleupdate.json").decode("utf-8-sig"), version)
                if packaged_slug != slug:
                    fail(f"Repository in {path.name} does not match the app checkout.")
                archive.getinfo(bundle + MANIFEST)
                archive.getinfo(prefix + app + (".exe" if rid.startswith("win-") else ""))
                bad_entry = archive.testzip()
                if bad_entry is not None:
                    fail(f"Corrupt entry in {path.name}: {bad_entry}")
        except (KeyError, zipfile.BadZipFile) as e:
            fail(f"Invalid release archive {path}: {e}")
        assets.append(path)
    return assets


def check_tag(slug, tag, app_sha, gh):
    repo = "repos/" + slug
    refs = json.loads(gh("api", repo + "/git/matching-refs/tags/" + tag))
    for ref in refs:
        if ref["ref"] != "refs/tags/" + tag:
            continue
        target = ref["object"]
        while target["type"] == "tag":  # An annotated tag names a tag object, not its commit.
            target = json.loads(gh("api", repo + "/git/tags/" + target["sha"]))["object"]
        if target["type"] != "commit" or target["sha"] != app_sha:
            fail(f"Existing tag {tag} in {slug} points to {target['sha']}, not {app_sha}. "
                 "Choose a new version to publish different source.")


def publish_release(app, version, slug, app_sha, assets, gh):
    repo = "repos/" + slug
    tag = "v" + version
    marker = f"<!-- SimpleUpdate {app} {tag} {app_sha} -->"
    notes = (f"{app} {tag}\n\nPackaged from the local checkouts with version `{version}`. "
             f"App tag base: [{app_sha[:12]}](https://github.com/{slug}/commit/{app_sha}).\n\n{marker}")
    names = {path.name for path in assets}

    def draft(release_id, require_complete=False):
        data = json.loads(gh("api", repo + "/releases/" + release_id))
        if (not data["draft"] or data["prerelease"] or data["tag_name"] != tag
                or data["target_commitish"] != app_sha or marker not in (data["body"] or "")):
            fail(f"{tag} is published or is not a matching publisher draft. It was not changed.")
        remote = {asset["name"]: asset for asset in data["assets"]}
        if remote.keys() - names:
            fail(f"Draft {tag} contains unexpected assets. It was not published.")
        if require_complete:
            for path in assets:
                item = remote.get(path.name, {})
                if (item.get("state", "").lower() != "uploaded" or item.get("size") != path.stat().st_size
                        or item.get("digest") != digest(path)):
                    fail("Missing or incorrect draft asset: " + path.name)

    check_tag(slug, tag, app_sha, gh)
    # Unlike treating a failed `release view` as "not found", a failed lookup never triggers creation.
    def release_id():
        return gh("api", "--paginate", repo + "/releases?per_page=100", "--jq",
                  f'.[] | select(.tag_name == "{tag}") | .id').strip()

    existing = release_id()
    if not existing:
        # GitHub's list index may not show a just-created draft yet. The creation
        # response contains the authoritative ID; don't query that list a second time.
        existing = gh("api", "--method", "POST", repo + "/releases", "-f", "tag_name=" + tag,
                      "-f", "target_commitish=" + app_sha, "-f", "name=" + tag,
                      "-f", "body=" + notes, "-F", "draft=true", "--jq", ".id").strip()
    if not existing.isdecimal():
        fail(f"Could not identify a unique draft release for {tag}.")
    draft(existing)
    gh("release", "upload", tag, "--repo", slug, "--clobber", *assets)
    draft(existing, require_complete=True)
    check_tag(slug, tag, app_sha, gh)
    gh("release", "edit", tag, "--repo", slug, "--draft=false", "--prerelease=false", "--latest")
    print(f"Published https://github.com/{slug}/releases/tag/{tag}")


def main(app, root, args):
    version, mode, rids = options(app, args)
    if mode != "--package-only":
        slug = check_config(app, (root / app / "simpleupdate.json").read_text(encoding="utf-8-sig"))
        gh = github_client(root, slug)
        app_sha = run(root, "git", "rev-parse", "HEAD", capture=True).strip()
        if mode == "publish":
            check_tag(slug, "v" + version, app_sha, gh)
    if mode == "--upload-only":
        assets = existing_assets(root, app, version, slug)
    else:
        metadata(root, app, version)
        assets = build_assets(root, app, version, rids)
    if mode != "--package-only":
        publish_release(app, version, slug, app_sha, assets, gh)


if __name__ == "__main__":
    try:
        if len(sys.argv) < 3 or sys.argv[1] not in TARGETS:
            fail("Run the app's publish_to_github wrapper; see tools/README.md.")
        main(sys.argv[1], Path(sys.argv[2]).resolve(), sys.argv[3:])
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        sys.exit(f"Publish failed: {error}")
