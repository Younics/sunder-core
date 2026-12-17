"""Stage the native App 1.2.3 release for the desktop profile upgrade test."""
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import sys
import uuid
import zipfile


# Public assets from app/v1.2.3, producer 3f384c0bc762bf8247d79a85ec30e73955e54e0a.
RELEASE = "https://github.com/Younics/sunder-core/releases/download/app/v1.2.3"
RELEASE_ASSETS = "https://api.github.com/repos/Younics/sunder-core/releases/assets"
IMAGES = {
    "osx-arm64": (825406389, "e42237f75d8d722f67488cea143b5d798a9396af4c9aaa6bad4fdc676dff344d"),
    "osx-x64": (825402998, "263b81d4b552140286a700b4bbd05e6482dd3a117f0d0f098550b52439a44f71"),
    "linux-arm64": (825401843, "7f9b754c9ba10509f8d4c6e39761219d21779c0e78324deb3f7a2dbc0d6a0bb2"),
    "linux-x64": (825404142, "fb9f3c5ee93c8e1148a6aeddb3fcbb26eb22882de85621164389d6ffa308963e"),
    "win-arm64": (825407135, "18213af7956a325959ff245efb89c88a396e2089d6411cf74758661839aec1ef"),
    "win-x64": (825408433, "d3814235a3c6a02e20f116e887e25aeec4c683a8ddeb7b7f0bb31e1138c8eebc"),
}


def download_image(image, asset_id):
    partial = image.with_name(image.name + ".partial")
    command = ["curl", "--disable", "--fail", "--location", "--silent", "--show-error",
               "--proto", "=https", "--proto-redir", "=https", "--connect-timeout", "10",
               "--retry", "2", "--retry-all-errors", "--retry-max-time", "45", "--max-time", "145",
               "--max-filesize", str(240 * 1024**2), "--output", str(partial)]
    try:
        try:
            subprocess.run([*command, f"{RELEASE}/{image.name}?download={uuid.uuid4().hex}"],
                           check=True, timeout=165)
        except (subprocess.CalledProcessError, subprocess.TimeoutExpired):
            # The API serves the same pinned public asset through a different DNS name.
            partial.unlink(missing_ok=True)
            print(f"Release page download failed for {image.name}; trying the GitHub asset API.", file=sys.stderr, flush=True)
            subprocess.run([*command, "--header", "Accept: application/octet-stream",
                            f"{RELEASE_ASSETS}/{asset_id}?download={uuid.uuid4().hex}"],
                           check=True, timeout=165)
        partial.replace(image)
    finally:
        partial.unlink(missing_ok=True)


def prepare(root, rid):
    asset_id, expected = IMAGES[rid]
    if rid.startswith("win-"):
        name = f"Sunder-1.2.3-app-{rid}-stable-full.nupkg"
    else:
        ext = "dmg" if rid.startswith("osx-") else "AppImage"
        name = f"Sunder-app-{rid}-stable.{ext}"
    root.mkdir()
    image = root / name
    if cached := os.environ.get("SUNDER_TEST_APP_123_ARCHIVE"):
        shutil.copyfile(cached, image)
    else:
        download_image(image, asset_id)
    with image.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != expected:
            raise ValueError("App 1.2.3 image digest mismatch: " + name)
    print(f"App 1.2.3: {name} sha256:{expected}", flush=True)

    if rid.startswith("osx-"):
        mount = root / "mount"
        mount.mkdir()
        subprocess.run(["hdiutil", "attach", "-nobrowse", "-readonly", "-mountpoint", mount, image], check=True)
        try:
            bundle = root / "Sunder.app"
            subprocess.run(["ditto", mount / "Sunder.app", bundle], check=True)
            subprocess.run(["codesign", "--verify", "--strict", bundle], check=True)
        finally:
            subprocess.run(["hdiutil", "detach", mount], check=True)
        app = bundle / "Contents/MacOS"
    elif rid.startswith("linux-"):
        image.chmod(0o700)
        subprocess.run([image, "--appimage-extract"], cwd=root, stdout=subprocess.DEVNULL, check=True)
        assembly, = (root / "squashfs-root").rglob("Sunder.App.dll")
        app = assembly.parent
    else:
        app = root / "app"
        with zipfile.ZipFile(image) as archive:
            for item in archive.infolist():
                if not item.filename.startswith("lib/app/") or item.is_dir():
                    continue
                relative = Path(item.filename.removeprefix("lib/app/"))
                if relative.anchor or ".." in relative.parts:
                    raise ValueError("Invalid App release member: " + item.filename)
                # Keep this profile test out of the user's Windows CLI installation and PATH.
                if relative.parts[0] == "Cli":
                    continue
                target = app / relative
                target.parent.mkdir(exist_ok=True, parents=True)
                with archive.open(item) as source, target.open("xb") as destination:
                    shutil.copyfileobj(source, destination)
    repo = Path(__file__).resolve().parents[2]
    project = repo / "languages/csharp/dotnet/tests/Sunder.App.Integration.Tests/Sunder.App.Integration.Tests.csproj"
    subprocess.run(["dotnet", "msbuild", project, "-t:BuildApp123UpgradeObserver",
                    f"-p:App123Image={app}", f"-p:App123ObserverDirectory={root / 'observer'}"],
                   cwd=repo, check=True, timeout=90)
    (root / "app-path.txt").write_text(str(app), encoding="utf-8")


if __name__ == "__main__":
    prepare(Path(sys.argv[1]).resolve(), sys.argv[2])
