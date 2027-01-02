#!/usr/bin/env python3
"""Build a relocatable C/C++ SDK with the native Rust toolchain of this runner."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import tomllib
import zipfile

import native_notices


ROOT = Path(__file__).resolve().parents[2]
RUST = ROOT / "languages/rust"
CPP = ROOT / "languages/cpp"
TARGETS = {
    f"{rust_cpu}-{target}": (f"{system}-{arch}", abi)
    for (rust_cpu, arch) in (("x86_64", "x64"), ("aarch64", "arm64"))
    for target, system, abi in (("unknown-linux-gnu", "linux", "gnu"), ("apple-darwin", "osx", "darwin"),
                                ("pc-windows-msvc", "win", "msvc"), ("pc-windows-gnullvm", "win", "gnullvm"))
}


def version():
    with (RUST / "ffi/Cargo.toml").open("rb") as f:
        manifest = tomllib.load(f)
    identity = manifest["package"]
    v = identity["version"]
    with (RUST / "Cargo.toml").open("rb") as f:
        crate = tomllib.load(f)["package"]
    dep = manifest["dependencies"]["sunder"]
    if (identity["name"] != "sunder-c" or identity["publish"] is not False
            or crate["name"] != "sunder-sdk" or dep["package"] != crate["name"] or dep["version"] != "=" + crate["version"]
            or not re.fullmatch(r"(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)", v)
            or (CPP / "CMakeLists.txt").read_text().splitlines()[1] != f"project(Sunder VERSION {v} LANGUAGES NONE)"):
        raise ValueError("Check native SDK versions and the private bridge dependency")
    return v


def system_libraries(messages, abi):
    rows = re.findall(r"^.*?native-static-libs:\s+(.+)$", messages, re.MULTILINE)
    if len(rows) != 1:
        raise ValueError("Expected the compiler's native-static-libs report")
    links = []
    for flag in rows[0].split():
        if abi == "msvc" and flag.lower() == "/defaultlib:libcmt":
            # rustc reports the static release CRT as an MSVC directive.
            # CMake consumes library names, never arbitrary linker switches.
            links.append("libcmt.lib")
        elif abi == "msvc" and re.fullmatch(r"[a-zA-Z0-9_.-]+\.lib", flag, re.IGNORECASE):
            links.append(flag)
        elif abi != "msvc" and re.fullmatch(r"-l[a-zA-Z0-9_.-]+", flag):
            links.append(flag[2:])
        else:
            raise ValueError("Unsupported native link requirement: " + flag)
    if not links:
        raise ValueError("Empty native link list")
    return ";".join(links)


def pack(directory, archive, library, notices):
    expected = {"lib/cmake/Sunder/SunderConfig.cmake", "lib/cmake/Sunder/SunderConfigVersion.cmake",
                "README.md", "LICENSE", "lib/" + library.name}
    expected.update("include/" + name for name in ("sunder.h", "sunder.hpp", "sunder_ui.h", "sunder_ui.hpp"))
    files = {f.relative_to(directory).as_posix(): f for f in directory.rglob("*") if f.is_file()}
    if set(files) != expected or any(f.is_symlink() for f in files.values()):
        raise ValueError("Unexpected SDK distribution inventory")
    for name in expected:
        if name.startswith("lib/cmake/"):
            continue
        source = library if name.startswith("lib/") else ROOT / "LICENSE" if name == "LICENSE" else CPP / name
        if source.read_bytes() != files[name].read_bytes():
            raise ValueError("CMake changed the SDK input: " + name)
    with zipfile.ZipFile(archive, "x") as z:
        for name in sorted(files.keys() | notices.keys()):
            info = zipfile.ZipInfo(name, (1980, 1, 1, 0, 0, 0))
            info.create_system = 3
            info.external_attr = 0o100644 << 16
            data = files[name].read_bytes() if name in files else notices[name]
            z.writestr(info, data, compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)


def source_paths(work, env):
    # Cargo source replacements may live outside both CARGO_HOME and the
    # checkout. Rust embeds file!() and panic locations even in stripped builds.
    cargo = Path(env.get("CARGO_HOME", Path.home() / ".cargo")).resolve()
    paths = {work: "/build", ROOT: "/source", cargo: "/cargo"}
    metadata = subprocess.check_output(["cargo", "metadata", "--frozen", "--format-version", "1"],
                                       cwd=RUST, env=env, timeout=60)
    for package in json.loads(metadata)["packages"]:
        directory = Path(package["manifest_path"]).resolve().parent
        if not any(directory.is_relative_to(root) for root in paths):
            paths[directory] = f"/cargo/vendor/{package['name']}-{package['version']}"
    # rustc applies the last matching prefix. Prefer the most specific root.
    return sorted(paths.items(), key=lambda pair: len(pair[0].parts))


def build(output, rid, rust_docs=None):
    compiler = subprocess.check_output(["rustc", "-vV"], text=True)
    target = re.search(r"^host: (\S+)$", compiler, re.MULTILINE)[1]
    if target not in TARGETS or TARGETS[target][0] != rid:
        raise ValueError(f"{target} cannot produce or qualify {rid} natively")
    abi = TARGETS[target][1]
    archive = output / f"Sunder-{version()}-{rid}.zip"
    if archive.exists():
        raise FileExistsError(archive)
    output.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory() as work:
        work = Path(work).resolve()
        env = os.environ.copy()
        for key in ("CARGO_ENCODED_RUSTFLAGS", "RUSTFLAGS", "CARGO_BUILD_RUSTFLAGS", "RUSTC_WRAPPER",
                    "RUSTC_WORKSPACE_WRAPPER", "CARGO_REGISTRY_TOKEN", "NODE_AUTH_TOKEN", "NUGET_API_KEY",
                    "GH_TOKEN", "GITHUB_TOKEN"):
            env.pop(key, None)
        locations = source_paths(work, env)
        flags = [f"--remap-path-prefix={src}={dest}" for src, dest in locations]
        if abi == "msvc":
            flags.append("-Ctarget-feature=+crt-static")
        env["CARGO_ENCODED_RUSTFLAGS"] = "\x1f".join(flags)
        p = subprocess.run(["cargo", "rustc", "--frozen", "--lib", "--release", "--target", target,
                            "--target-dir", str(work / "target"), "-p", "sunder-c", "--", "--print", "native-static-libs"],
                           cwd=RUST, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=600)
        print(p.stdout, flush=True)
        p.check_returncode()
        links = system_libraries(p.stdout, abi)
        library = work / "target" / target / "release" / ("sunder_c.lib" if abi == "msvc" else "libsunder_c.a")
        data = library.read_bytes()
        if not data.startswith(b"!<arch>\n") or any(os.fsencode(path) in data for src, _ in locations
                                                    for path in (str(src), src.as_posix())):
            raise ValueError("Invalid native library or private build paths in the staged SDK")
        subprocess.run(["cmake", "-S", str(CPP), "-B", str(work / "config"), "-G", "Ninja",
                        "-DSUNDER_ARCHIVE=" + library.as_posix(), "-DSUNDER_RID=" + rid, "-DSUNDER_ABI=" + abi,
                        "-DSUNDER_SYSTEM_LIBRARIES=" + links], env=env, check=True, timeout=60)
        subprocess.run(["cmake", "--install", str(work / "config"), "--prefix", str(work / "install")],
                       env=env, check=True, timeout=60)
        pack(work / "install", archive, library, native_notices.rust(RUST, env, rust_docs))
    print(archive.name, hashlib.sha256(archive.read_bytes()).hexdigest())


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rid", required=True, choices=sorted({rid for rid, abi in TARGETS.values()}))
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--rust-docs", type=Path, help="The matching share/doc/rust from a split compiler installation")
    args = parser.parse_args()
    build(args.output.resolve(), args.rid, args.rust_docs)
