#!/usr/bin/env python3
"""Use a staged .crate, including its registry checksum, in a fresh Cargo consumer."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import tomllib


ROOT = Path(__file__).resolve().parents[3]
NAME = "sunder-sdk"


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def install(archive, sha, vendor):
    match = re.fullmatch(re.escape(NAME) + r"-(\d+\.\d+\.\d+)\.crate", archive.name)
    if not match or digest(archive) != sha:
        raise ValueError("Invalid Rust SDK name or checksum")
    version = match[1]
    folder = vendor / archive.stem
    folder.mkdir()
    files = {}
    with tarfile.open(archive, "r:gz") as t:
        total = 0
        for item in t:
            total += item.size
            prefix, sep, name = item.name.partition("/")
            if (not sep or prefix != archive.stem or not item.isfile() or total > 4 << 20 or len(files) >= 128
                    or not (name in {"Cargo.toml", "Cargo.toml.orig", "Cargo.lock", "LICENSE", "README.md",
                                     ".cargo_vcs_info.json"} or re.fullmatch(r"src/(?:[a-z_]+/)*[a-z_]+\.rs", name))):
                raise ValueError("Unexpected Rust SDK entry")
            p = folder / name
            p.parent.mkdir(parents=True, exist_ok=True)
            with p.open("xb") as f:
                f.write(t.extractfile(item).read())
            files[name] = digest(p)
    if not {"src/lib.rs", "src/ui.rs", "src/worker/mod.rs", "LICENSE", "README.md", "Cargo.lock"} <= files.keys():
        raise ValueError("Incomplete Rust SDK")
    manifest = tomllib.loads((folder / "Cargo.toml").read_text(encoding="utf-8"))
    if (manifest["package"]["name"] != NAME or manifest["package"]["version"] != version
            or manifest["lib"]["name"] != "sunder" or manifest["features"]["default"] != ["worker"]
            or manifest["features"]["ui"] or manifest["package"]["build"] is not False):
        raise ValueError("Invalid Cargo SDK metadata")
    (folder / ".cargo-checksum.json").write_text(json.dumps(dict(files=files, package=sha)), encoding="utf-8")
    return version


def prepare(work, env, archive, sha):
    vendor = work / "vendor"
    version = install(archive, sha, work)
    extracted = work / archive.stem
    # Vendor the dependencies the staged crate actually locked. A later
    # generator release can have a different workspace lock.
    subprocess.run(["cargo", "vendor", "--locked", "--offline", "--respect-source-config", "--versioned-dirs",
                    "--manifest-path", str(extracted / "Cargo.toml"), str(vendor)],
                   cwd=ROOT / "languages/rust", env=env, check=True, timeout=180, stdout=subprocess.PIPE)
    extracted.rename(vendor / archive.stem)
    home = work / "cargo"
    home.mkdir()
    (home / "config.toml").write_text(f"""[source.crates-io]
replace-with = "tested"
[source.tested]
directory = {json.dumps(vendor.as_posix(), ensure_ascii=False)}
[net]
offline = true
""", encoding="utf-8")
    env["CARGO_HOME"] = str(home)
    env["CARGO_NET_OFFLINE"] = "true"
    env["CARGO_TARGET_DIR"] = str(work / "target")
    return version


def check(lock, version, sha):
    packages = tomllib.loads(lock.read_text(encoding="utf-8"))["package"]
    selected = [p for p in packages if p["name"] == NAME]
    if (len(selected) != 1 or selected[0]["version"] != version or selected[0].get("checksum") != sha
            or selected[0].get("source") != "registry+https://github.com/rust-lang/crates.io-index"):
        raise ValueError("Cargo did not resolve the exact staged Rust SDK")


def test(archive, sha):
    env = {k: v for k, v in os.environ.items() if not k.startswith(("CARGO_REGISTR", "NODE", "DOTNET"))
           and k not in ("GH_TOKEN", "GITHUB_TOKEN", "NUGET_API_KEY", "RUSTC_WRAPPER", "RUSTC_WORKSPACE_WRAPPER")}
    with tempfile.TemporaryDirectory() as work:
        work = Path(work).resolve()
        version = prepare(work, env, archive, sha)
        # Cargo's package verification and source builds can otherwise share
        # output paths for the same package name and version.
        unpacked = work / "vendor" / archive.stem
        subprocess.run(["cargo", "test", "--frozen", "--all-features", "--lib", "--target-dir", str(work / "tests")],
                       cwd=unpacked, env=env, check=True, timeout=480)
        project = work / "languages/rust"
        (project / "src").mkdir(parents=True)
        shutil.copyfile(ROOT / "languages/rust/conformance/main.rs", project / "src/main.rs")
        corpus = Path("specs/worker/v2/conformance/corpus.json")
        (work / corpus).parent.mkdir(parents=True)
        shutil.copyfile(ROOT / corpus, work / corpus)
        (project / "Cargo.toml").write_text(f"""[package]
name = "consumer"
version = "1.0.0"
edition = "2024"
publish = false

[dependencies]
sunder = {{ package = "{NAME}", version = "={version}" }}

[workspace]
""", encoding="utf-8")
        subprocess.run(["cargo", "generate-lockfile", "--offline"], cwd=project, env=env, check=True, timeout=60)
        check(project / "Cargo.lock", version, sha)
        subprocess.run(["cargo", "build", "--release", "--frozen"],
                       cwd=project, env=env, check=True, timeout=480)
        exe = work / "target/release" / ("consumer.exe" if os.name == "nt" else "consumer")
        subprocess.run([sys.executable, "-B", str(Path(__file__).with_name("worker_conformance.py").resolve()), str(exe)],
                       cwd=work, env=env, check=True, timeout=300)
        check(project / "Cargo.lock", version, sha)
        if digest(archive) != sha:
            raise ValueError("Crate changed during consumption")
        print("rust", digest(exe), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", required=True, type=Path)
    parser.add_argument("--sha256", required=True)
    args = parser.parse_args()
    test(args.archive.resolve(strict=True), args.sha256)
