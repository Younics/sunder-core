#!/usr/bin/env python3
"""Build once, consume the staged distributions, then audit all native SDK runners."""
import argparse
import os
from pathlib import Path
import plistlib
import re
import shutil
import subprocess
import sys
import tempfile
import tomllib
import xml.etree.ElementTree as ET
import zipfile

import core_ci as ci
import metadata
import native_api
import report
import build_native_sdk as cmake
import native_notices
import package_metadata as packages
import release_coordinates as c

ROOT = ci.ROOT
OUT = ROOT / "artifacts/native-sdk"
SHARED = OUT / "shared"
BUILT = OUT / "built"
SIGNED = OUT / "signed"
RESULT = OUT / "result"
CHECKS = ROOT / "scripts/test/native"
SCENARIO = "native-template-host"
PREFIX = "sunder-results-selected-native-sdk-"
LANGUAGES = ("rust", "c", "cpp")
RUST = c.decode(c.read(ROOT / "eng/toolchains.json"))["rust"]
NOTICES = ("dotnet-LICENSE.TXT", "dotnet-THIRD-PARTY-NOTICES.TXT")
sys.path.insert(0, str(CHECKS))
import cmake_consumer
import crate_consumer


def source():
    return dict(schemaVersion=1, source=c.sha(os.environ["GITHUB_SHA"], 40), runId=c.number(os.environ["GITHUB_RUN_ID"]))


def digest(path):
    return c.digest(c.read(path, 128 << 20))


def require_runner(rid):
    c.require(c.platform_identity()["actualRid"] == rid and os.environ.get("RUNNER_ENVIRONMENT") == "github-hosted",
              "Use the native hosted runner for " + rid)
    c.local_checkout(source()["source"])
    if os.name == "nt":
        # Git Bash puts its own usr/bin/link.exe first on every new step.
        # Keep the linker next to the selected native cl.exe ahead of it,
        # including in Cargo build scripts and the isolated consumer PATH.
        compiler = Path(shutil.which("cl.exe") or "")
        directory = compiler.parent
        c.require(compiler.is_file() and (directory / "link.exe").is_file()
                  and directory.name.lower() == rid.split("-")[1], "Missing native MSVC compiler and linker")
        os.environ["PATH"] = str(directory) + os.pathsep + os.environ["PATH"]


def install(rid):
    require_runner(rid)
    target, = [name for name, (platform, abi) in cmake.TARGETS.items() if platform == rid and abi != "gnullvm"]
    toolchain = RUST + "-" + target
    ci.run("rustup", "toolchain", "install", toolchain, "--profile", "minimal", "--no-self-update",
           "--component", "rustfmt,clippy", "--target", "wasm32-unknown-unknown")
    ci.publish_environment({"RUSTUP_TOOLCHAIN": toolchain})
    compiler = ci.run("rustc", "-vV", capture=True)
    c.require(f"host: {target}" in compiler.splitlines() and f"release: {RUST}" in compiler.splitlines(),
              "Unexpected Rust compiler target or version")
    print(compiler)
    ci.run("cargo", "fetch", "--locked", cwd=cmake.RUST)


def verify_crate(archive, sha, commit, *, published=False, build_bridge=True):
    with tempfile.TemporaryDirectory() as work:
        crate_consumer.install(archive, sha, Path(work))
        folder = Path(work) / archive.stem
        vcs = c.decode(c.read(folder / ".cargo_vcs_info.json"))
        c.require(vcs == dict(git=dict(sha1=c.sha(commit, 40)), path_in_vcs="languages/rust"),
                  "Crate does not identify a clean checkout of the selected source")
        # A generator-only release uses both attested SDKs as-is. The checkout
        # may already contain later work; none of that Rust code feeds the tool.
        if published and not build_bridge:
            return
        rust = cmake.RUST
        files = {path.relative_to(rust) for path in (rust / "src").rglob("*.rs")}
        c.require({path.relative_to(folder) for path in (folder / "src").rglob("*.rs")} == files
                  and all(c.read(rust / path) == c.read(folder / path) for path in (*files, "LICENSE"))
                  and (published or c.read(rust / "README.md") == c.read(folder / "README.md"))
                  and c.read(rust / "Cargo.toml") == c.read(folder / "Cargo.toml.orig"), "Packaged Rust source differs")
        # The C bridge builds the same Rust sources from the workspace. Its
        # private crates can add dependencies, but cannot change the SDK graph.
        def lock(root):
            return tomllib.loads(c.read(root / "Cargo.lock").decode())["package"]
        workspace = lock(rust)
        c.require(all(item in workspace for item in lock(folder)), "Rust SDK and C bridge dependencies differ")


def minimum_rust():
    """Keep the declared author minimum independent of the distribution compiler."""
    manifest = tomllib.loads((cmake.RUST / "Cargo.toml").read_text(encoding="utf-8"))
    minimum = manifest["package"]["rust-version"]
    c.require(re.fullmatch(r"1\.[0-9]+", minimum), "Expected a Rust major.minor author requirement")
    toolchain = minimum + ".0"
    ci.run("rustup", "toolchain", "install", toolchain, "--profile", "minimal", "--no-self-update",
           "--target", "wasm32-unknown-unknown")
    env = dict(os.environ, RUSTUP_TOOLCHAIN=toolchain, CARGO_TARGET_DIR=str(OUT / "minimum"))
    c.require(f"release: {toolchain}" in ci.run("rustc", "-vV", env=env, capture=True).splitlines(),
              "Unexpected minimum Rust compiler")
    ci.run("cargo", "test", "--workspace", "--all-features", "--frozen", cwd=cmake.RUST, env=env)
    ci.run("cargo", "build", "--release", "--frozen", "--no-default-features", "--features", "ui", "--target",
           "wasm32-unknown-unknown", cwd=cmake.RUST, env=env)


def shared():
    require_runner("linux-x64")
    crate, sdk, _ = packages.native_packages()
    ci.run("cargo", "fmt", "--all", "--", "--check", cwd=cmake.RUST)
    ci.run("cargo", "clippy", "--workspace", "--all-features", "--all-targets", "--frozen", "--", "-D", "warnings", cwd=cmake.RUST)
    ci.run("cargo", "doc", "--workspace", "--all-features", "--frozen", "--no-deps", "--target-dir", OUT / "docs",
           env=dict(os.environ, RUSTDOCFLAGS="-D warnings"), cwd=cmake.RUST)
    native_api.check(OUT / "docs/doc/sunder")
    ci.run("cargo", "build", "--release", "--frozen", "--no-default-features", "--features", "ui", "--target",
           "wasm32-unknown-unknown", cwd=cmake.RUST)
    minimum_rust()
    SHARED.mkdir()
    name = crate["archives"]["any"]
    dependencies = OUT / "dependencies"
    if dependencies.exists():
        allowed = {name, "crate-source.json", *sdk["archives"].values()}
        c.require({p.name for p in dependencies.iterdir()} <= allowed, "Unexpected published SDK input")
        for path in dependencies.iterdir():
            shutil.copyfile(path, SHARED / path.name)
    if not (SHARED / name).exists():
        ci.run("cargo", "package", "--frozen", "--target-dir", OUT / "verification", cwd=cmake.RUST)
        shutil.copyfile(OUT / "verification/package" / name, SHARED / name)
    verify_shared_crate(SHARED / name, digest(SHARED / name), sdk)
    ci.run("npm", "ci", "--prefix", ci.NODE)
    ci.run("node", ci.NODE / "native/build.mjs", SHARED)
    c.local_checkout(source()["source"])
    inputs = dict(**source(), files=shared_files())
    c.write_new(SHARED / "inputs.json", inputs)
    metadata.emit(dict(checksum=digest(SHARED / "inputs.json"), attempt=c.number(os.environ["GITHUB_RUN_ATTEMPT"])))


def verify_shared_crate(archive, sha, sdk):
    path = SHARED / "crate-source.json"
    published = path.exists()
    commit = c.sha(c.decode(c.read(path)), 40) if published else source()["source"]
    verify_crate(archive, sha, commit, published=published,
                 build_bridge=not all((SHARED / name).is_file() for name in sdk["archives"].values()))


def shared_files():
    crate, sdk, _ = packages.native_packages()
    required = {crate["archives"]["any"], "view.css", "view.mjs"}
    names = {path.name for path in SHARED.iterdir()} - {"inputs.json"}
    if "crate-source.json" in names:
        required.add("crate-source.json")
    if names.intersection(sdk["archives"].values()):
        required.update(sdk["archives"].values())
    c.require(names == required, "Incomplete or unexpected shared SDK inputs")
    return {name: digest(SHARED / name) for name in sorted(names)}


def inputs(checksum):
    path = SHARED / "inputs.json"
    c.require(digest(path) == c.sha(checksum), "Incorrect shared input receipt")
    files = shared_files()
    c.require(c.decode(c.read(path)) == dict(**source(), files=files), "Foreign or changed shared SDK inputs")
    return files


def executable(rid):
    return "sunder-native.exe" if rid.startswith("win-") else "sunder-native"


def verify_macos(binary, *, distribution):
    """The standalone .NET tool needs JIT, but loads no third-party native libraries."""
    requirement = ["-R=anchor apple generic and certificate leaf[field.1.2.840.113635.100.6.1.13] exists"] if distribution else []
    ci.run("codesign", "--verify", "--strict", *requirement, binary)
    details = subprocess.check_output(["codesign", "--display", "--verbose=4", binary], stderr=subprocess.STDOUT, text=True)
    flags = re.search(r"\bflags=0x[0-9a-f]+\(([^)]+)\)", details)
    c.require("Identifier=com.younics.sunder.native" in details.splitlines()
              and flags and "runtime" in flags[1].split(",")
              and (not distribution or re.search(r"^Timestamp=.+$", details, re.MULTILINE)),
              "Missing standalone tool identifier, hardened runtime or secure timestamp")
    # Recent codesign versions default to a human-readable entitlement dump.
    xml = subprocess.check_output(["codesign", "--display", "--entitlements", "-", "--xml", binary])
    entitlements = plistlib.loads(xml, fmt=plistlib.FMT_XML)
    c.require(isinstance(entitlements, dict) and len(entitlements) == 1
              and entitlements.get("com.apple.security.cs.allow-jit") is True,
              "Unexpected standalone tool entitlements")


def build(rid, checksum):
    require_runner(rid)
    files = inputs(checksum)
    _, sdk, tool = packages.native_packages()
    BUILT.mkdir()
    ci.run("cargo", "test", "--workspace", "--frozen", "--all-features", cwd=cmake.RUST)
    name = sdk["archives"][rid]
    if name in files:
        shutil.copyfile(SHARED / name, BUILT / name)
    else:
        cmake.build(BUILT, rid)
    project = ROOT / tool["project"]
    props = ["-p:Configuration=Release", "-p:PublishSingleFile=true", "-p:SelfContained=true",
             "-p:GeneratePackageOnBuild=false", "-p:NativeUiBundle=" + str(SHARED),
             f"-p:NuGetLockFilePath=obj/packages.{rid}.lock.json"]
    # RID-specific framework packs are absent from the source lock. Resolve
    # once into a separate lock and require that exact graph for publication.
    ci.run("dotnet", "restore", project, "--locked-mode")
    ci.run("dotnet", "restore", project, "-r", rid, *props, "-p:RestoreLockedMode=false")
    ci.run("dotnet", "restore", project, "-r", rid, *props, "--locked-mode")
    ci.run("dotnet", "publish", project, "-r", rid, "--no-restore", "-o", OUT / "publish", *props,
           "-p:IncludeNativeLibrariesForSelfExtract=true", "-p:EnableCompressionInSingleFile=true", "-warnaserror")
    path = OUT / "publish" / executable(rid)
    if rid.startswith("osx-"):
        # Exercise the actual hardened runtime on both Macs even for validation
        # without release credentials. Only the protected job can sign for distribution.
        ci.run("codesign", "--force", "--options", "runtime", "--sign", "-", "--identifier", "com.younics.sunder.native",
               "--entitlements", ROOT / "scripts/release/macos/native-tool.entitlements.plist", path)
        verify_macos(path, distribution=False)
    c.require(ci.run(path, "--version", capture=True) == tool["version"], "Evaluated generator version differs")
    shutil.copyfile(path, BUILT / path.name)
    for notice, data in native_notices.dotnet(project, rid).items():
        (BUILT / notice).write_bytes(data)
    inputs(checksum)
    c.local_checkout(source()["source"])
    receipt = BUILT / "build.json"
    c.write_new(receipt, build_record(rid, checksum, os.environ["GITHUB_RUN_ATTEMPT"]))
    sha = digest(receipt)
    metadata.emit({rid: sha, "checksum": sha})


def build_record(rid, checksum, attempt):
    sdk = packages.native_packages()[1]["archives"][rid]
    names = {sdk, executable(rid), *NOTICES}
    c.require({path.name for path in BUILT.iterdir()} - {"build.json"} == names,
              "Unexpected native SDK build inventory")
    return dict(**source(), rid=rid, inputs=c.sha(checksum), attempt=c.number(attempt),
                files={name: digest(BUILT / name) for name in sorted(names)})


def verify_build(rid, checksum, expected):
    path = BUILT / "build.json"
    c.require(digest(path) == c.sha(expected), "Native SDK build receipt changed")
    record = c.decode(c.read(path))
    c.require(int(c.number(record["attempt"])) <= int(c.number(os.environ["GITHUB_RUN_ATTEMPT"]))
              and record == build_record(rid, checksum, record["attempt"]), "Foreign or changed native SDK build")
    return record["files"]


def tool_docs():
    readme = c.read(ROOT / "docs/native-packages.md").replace(b"\r\n", b"\n")
    files = {"LICENSE": c.read(ROOT / "LICENSE")}
    for language in ("rust", "cpp"):
        name = f"languages/{language}/README.md"
        files[language + ".md"] = c.read(ROOT / name)
        readme = readme.replace(("../" + name).encode(), (language + ".md").encode())
    return dict(files, **{"README.md": readme})


def tool_archive(path, binary, sha, notices):
    c.require(digest(binary) == c.sha(sha), "Standalone executable changed")
    files = {binary.name: binary.read_bytes(), **tool_docs(), **notices}
    with zipfile.ZipFile(path, "x") as archive:
        for name in sorted(files):
            entry = zipfile.ZipInfo(name)
            entry.create_system = 3
            entry.external_attr = (0o100755 if name == binary.name else 0o100644) << 16
            archive.writestr(entry, files[name], compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
    return digest(path)


def unpack_tool(path, rid, sha, dest):
    c.require(digest(path) == c.sha(sha), "Standalone distribution changed")
    name = executable(rid)
    docs = tool_docs()
    with zipfile.ZipFile(path) as archive:
        c.require(archive.namelist() == sorted([name, *docs, *NOTICES])
                  and sum(item.file_size for item in archive.infolist()) < 128 << 20
                  and archive.getinfo(name).external_attr >> 16 == 0o100755
                  and all(archive.read(k) == v for k, v in docs.items())
                  and all(b".NET" in archive.read(n) for n in archive.namelist() if n.startswith("dotnet-")),
                  "Invalid standalone distribution inventory")
        dest.mkdir()
        binary = dest / name
        binary.write_bytes(archive.read(name))
        binary.chmod(0o755)
        return binary


def sign(rid, checksum, *, pack):
    # This job only inspects and signs data from the producer. It never
    # executes the candidate, compiles code or installs package dependencies.
    import native_sdk_release as release
    plan = release.load()
    c.require(release.sdk.selected(plan, "tool") and rid in release.SIGNED,
              "No native tool signing authority for this platform")
    files = verify_build(rid, checksum, os.environ["SDK_BUILD_SHA256"])
    binary = OUT / executable(rid)
    if not pack:
        shutil.copyfile(BUILT / binary.name, binary)
        binary.chmod(0o755)
        c.require(digest(binary) == files[binary.name], "Signing input changed")
        metadata.emit(dict(unsigned=files[binary.name]))
        return
    sha = digest(binary)
    c.require(sha == c.sha(os.environ["SDK_SIGNED_EXECUTABLE_SHA256"]) and sha != files[binary.name],
              "Expected the exact executable returned by the signing step")
    SIGNED.mkdir()
    archive = SIGNED / plan["packages"][2]["archives"][rid]
    archive_sha = tool_archive(archive, binary, sha, {name: c.read(BUILT / name) for name in NOTICES})
    metadata.emit({rid: archive_sha, "checksum": archive_sha, "archive": archive.as_posix()})


def requires_signature(rid):
    return os.environ.get("SDK_SIGN_TOOL") == "true" and not rid.startswith("linux-")


def consumers(rid, checksum):
    require_runner(rid)
    files = inputs(checksum)
    built = verify_build(rid, checksum, os.environ["SDK_BUILD_SHA256"])
    crate, sdk, tool = packages.native_packages()
    rust = SHARED / crate["archives"]["any"]
    library = RESULT / sdk["archives"][rid]
    archive = RESULT / tool["archives"][rid]
    RESULT.mkdir()
    shutil.copyfile(BUILT / library.name, library)
    sdk_sha = built[library.name]
    c.require(digest(library) == files.get(library.name, sdk_sha) == sdk_sha, "CMake distribution changed")
    if requires_signature(rid):
        archive_sha = c.sha(os.environ["SDK_SIGNED_SHA256"])
        shutil.copyfile(SIGNED / archive.name, archive)
    else:
        archive_sha = tool_archive(archive, BUILT / executable(rid), built[executable(rid)],
                                   {name: c.read(BUILT / name) for name in NOTICES})
    binary = unpack_tool(archive, rid, archive_sha, OUT / "installed")
    tool_sha = digest(binary)
    c.require((tool_sha != built[binary.name]) == requires_signature(rid), "Unexpected executable signing state")
    if rid.startswith("osx-"):
        verify_macos(binary, distribution=requires_signature(rid))
    elif requires_signature(rid):
        ci.run("pwsh", "-NoProfile", "-File", ROOT / "scripts/release/sign-native-tool.ps1", "-Verify", binary)
    c.require(ci.run(binary, "--version", capture=True) == tool["version"], "Wrong extracted generator version")
    if "crate-source.json" in files:
        # Its original dependency lock can predate the current workspace.
        with tempfile.TemporaryDirectory() as work:
            crate_consumer.install(rust, files[rust.name], Path(work))
            ci.run("cargo", "fetch", "--locked", cwd=Path(work) / rust.stem)
    for kind, file, sha in (("crate", rust, files[rust.name]), ("cmake", library, sdk_sha)):
        ci.run(sys.executable, "-B", CHECKS / (kind + "_consumer.py"), "--archive", file, "--sha256", sha)
    projects = RESULT / "starters"
    ci.run(sys.executable, "-B", CHECKS / "tool_consumer.py", "--output", projects, "--rid", rid,
           "--crate", rust, "--crate-sha256", files[rust.name], "--sdk", library, "--sdk-sha256", sdk_sha,
           "--tool", binary, "--tool-sha256", tool_sha)
    starter_sha = digest(projects / "starters.json")
    ci.run("node", CHECKS / "panels.mjs", projects, starter_sha)
    c.require(digest(archive) == archive_sha and digest(library) == sdk_sha and digest(binary) == tool_sha,
              "Native distribution changed during consumption")
    inputs(checksum)
    metadata.emit(dict(starters=starter_sha, archive=archive_sha, sdk=sdk_sha, tool=tool_sha))


def check_starters(receipt, rid, tool, hashes):
    c.closed(receipt, "rid tool version sdk crate projects")
    c.require(receipt["rid"] == rid and receipt["version"] == tool["version"]
              and all(receipt[key] == hashes[key] for key in ("tool", "sdk", "crate")), "Unexpected staged SDKs")
    expected = {}
    for index, worker in enumerate(LANGUAGES):
        for view in (worker, None, LANGUAGES[(index + 1) % len(LANGUAGES)]):
            key = worker if worker == view else worker + "-" + (view or "headless")
            expected[key] = (worker, view)
    rows = receipt["projects"]
    c.require(rows.keys() == expected.keys(), "Missing or unexpected native starter")
    for key, (worker, view) in expected.items():
        row = rows[key]
        c.closed(row, "worker view tests sha256 identity executable" + (" calls scalars files" if worker == view else ""))
        c.require((row["worker"], row["view"]) == (worker, view) and row["tests"] == 4, "Incomplete native starter tests")
        for field in ("sha256", "executable", "identity"):
            c.sha(row[field])
        if worker == view:
            c.require(row["calls"] == 19 and row["scalars"]["calls"] == 21
                      and set(row["files"]) == {"panel.wasm", "bindings.json", "view.css", "view.mjs"}
                      and set(row["scalars"]["files"]) == {"bindings.json", "panel.wasm"}, "Incomplete generated Worker coverage")
            c.closed(row["scalars"], "calls files")
            for value in (*row["files"].values(), *row["scalars"]["files"].values()):
                c.sha(value)
    return rows


def check_host(path, rid, starter):
    summary = c.decode(c.read(path / "core-test-summary.json"))
    c.require(summary["accepted"] is True and summary["counts"]["passed"] == 1
              and summary["counts"]["skipped"] == summary["counts"]["failed"] == 0 and not summary["issues"],
              "Missing native Host execution")
    trx = ci.one(path.rglob("*.trx"))
    c.require(trx.name == "Sunder.Runtime.Host.Tests.trx", "Unexpected Host result")
    data = c.read(trx)
    outputs = ET.fromstring(data).findall("./{*}Results/{*}UnitTestResult/{*}Output/{*}StdOut")
    expected = f"Sunder native template: {rid} {c.sha(starter['sha256'])} {c.sha(starter['identity'])}"
    c.require(len(outputs) == 1 and (outputs[0].text or "").strip() == expected, "Host tested a different native package")
    return c.digest(data)


def host(rid, checksum, starters_sha, sdk_sha, tool_sha, archive_sha):
    require_runner(rid)
    files = inputs(checksum)
    crate, sdk, tool = packages.native_packages()
    path = RESULT / "starters/starters.json"
    c.require(digest(path) == c.sha(starters_sha), "Unexpected starter receipt")
    hashes = dict(crate=files[crate["archives"]["any"]], sdk=c.sha(sdk_sha), tool=c.sha(tool_sha),
                  distribution=c.sha(archive_sha), starters=starters_sha)
    rows = check_starters(c.decode(c.read(path)), rid, tool, hashes)
    ci.source("host", scenario=SCENARIO, prepare_node=False)
    results = {}
    for language in LANGUAGES:
        archive = path.parent / language / "example.copper.1.0.0.sunderpkg"
        sha = rows[language]["sha256"]
        c.require(digest(archive) == sha, "Changed starter archive")
        directory = RESULT / "host" / language
        with ci.local_environment():
            os.environ.update(SUNDER_NATIVE_TEMPLATE_ARCHIVE=str(archive), SUNDER_NATIVE_TEMPLATE_ARCHIVE_SHA256=sha)
            ci.dotnet_tests("scenario", SCENARIO, scope="host", directory=directory)
        c.require(digest(archive) == sha, "Starter changed during Host execution")
        results[language] = check_host(directory, rid, rows[language])
    c.require(digest(RESULT / sdk["archives"][rid]) == hashes["sdk"]
              and digest(RESULT / tool["archives"][rid]) == hashes["distribution"], "Native SDK bytes changed")
    c.local_checkout(source()["source"])
    c.write_new(RESULT / "qualification.json", dict(**source(), rid=rid, inputs=checksum, hashes=hashes, host=results,
                attempt=c.number(os.environ["GITHUB_RUN_ATTEMPT"]), rust=RUST, signed=requires_signature(rid)))


def audit_platform(path, rid, checksum, files, distributions):
    record = c.decode(c.read(path / "qualification.json"))
    hashes = record["hashes"]
    c.closed(hashes, "crate sdk tool distribution starters")
    attempt = c.number(record["attempt"])
    c.require(int(attempt) <= int(c.number(os.environ["GITHUB_RUN_ATTEMPT"]))
              and record == dict(**source(), rid=rid, inputs=checksum, hashes=hashes, host=record["host"],
                                 attempt=attempt, rust=RUST, signed=requires_signature(rid)), "Wrong native SDK source, runner or attempt")
    crate, sdk, tool = distributions
    library = path / sdk["archives"][rid]
    archive = path / tool["archives"][rid]
    receipt = path / "starters/starters.json"
    c.require(hashes["crate"] == files[crate["archives"]["any"]] and digest(receipt) == hashes["starters"]
              and digest(library) == files.get(library.name, hashes["sdk"]) == hashes["sdk"]
              and digest(archive) == hashes["distribution"], "Changed SDK or receipt")
    if requires_signature(rid):
        c.require(c.decode(os.environ["SDK_SIGNATURES"])[rid] == hashes["distribution"], "Different signed tool")
    c.require({p.name for p in path.iterdir()} == {library.name, archive.name, "qualification.json", "starters", "host"}
              and {p.name for p in receipt.parent.iterdir()} == {*LANGUAGES, receipt.name}
              and {p.name for p in (path / "host").iterdir()} == set(LANGUAGES), "Unexpected native report contents")
    with tempfile.TemporaryDirectory() as work:
        binary = unpack_tool(archive, rid, hashes["distribution"], Path(work) / "tool")
        c.require(digest(binary) == hashes["tool"], "Tested tool differs from the distribution")
        installed = Path(work) / "SDK"
        cmake_consumer.install(library, hashes["sdk"], installed)
        config = (installed / "lib/cmake/Sunder/SunderConfig.cmake").read_text(encoding="utf-8")
        c.require(f'set(Sunder_RID "{rid}")' in config.splitlines()
                  and all(c.read(installed / "include" / p.name) == c.read(p)
                          for p in (cmake.CPP / "include").glob("*.h*")), "Wrong CMake target or public headers")
    rows = check_starters(c.decode(c.read(receipt)), rid, tool, hashes)
    tests = {}
    for language in LANGUAGES:
        folder = receipt.parent / language
        row = rows[language]
        panel = {**row["files"], **{"scalar-" + name: value for name, value in row["scalars"]["files"].items()}}
        c.require({p.name for p in folder.iterdir()} == {*panel, "example.copper.1.0.0.sunderpkg"}
                  and digest(folder / "example.copper.1.0.0.sunderpkg") == row["sha256"]
                  and all(digest(folder / name) == sha for name, sha in panel.items())
                  and all(panel[name] == files[name] for name in ("view.css", "view.mjs")), "Changed starter or view bytes")
        tests[language] = check_host(path / "host" / language, rid, row)
    c.require(record["host"] == tests and len(set(tests.values())) == 3, "Missing or repeated Host evidence")
    return dict(record, packages={lang: rows[lang]["sha256"] for lang in LANGUAGES})


def check_executions(receipts, selected):
    expected = {f"{PREFIX}{rid}-attempt-{receipts[rid]['attempt']}": PREFIX + rid for rid in packages.RIDS}
    c.require({name: row["path"] for name, row in selected.items() if name.startswith(PREFIX)} == expected,
              "Wrong native SDK report attempt")
    for key in ("host", "packages"):
        c.require(len({value for row in receipts.values() for value in row[key].values()}) == len(packages.RIDS) * len(LANGUAGES),
                  "Repeated native SDK execution or package: " + key)


def audit(directory, checksum, manifest):
    files = inputs(checksum)
    distributions = packages.native_packages()
    crate, sdk, tool = distributions
    c.require(len(packages.RIDS) == 6 and {item["rid"] for item in metadata.platforms()["include"]} == set(packages.RIDS),
              "CI runners differ from the native distribution targets")
    signed = {rid for rid in packages.RIDS if requires_signature(rid)}
    if signed:
        c.require(c.decode(os.environ["SDK_SIGNATURES"]).keys() == signed, "Unexpected native signing job outputs")
    expected = {PREFIX + rid for rid in packages.RIDS}
    c.require({path.name for path in directory.glob(PREFIX + "*")} == expected, "Expected six native SDK reports")
    output = OUT / "tested"
    output.mkdir()
    rust = SHARED / crate["archives"]["any"]
    verify_shared_crate(rust, files[rust.name], sdk)
    shutil.copyfile(rust, output / rust.name)
    receipts = {}
    for rid in packages.RIDS:
        # Audit these consumers separately: all 18 deliberately execute the
        # same Host test declaration with different, independently pinned bytes.
        path = OUT / rid
        (directory / (PREFIX + rid)).rename(path)
        receipts[rid] = audit_platform(path, rid, checksum, files, distributions)
        for item in (sdk, tool):
            name = item["archives"][rid]
            shutil.copyfile(path / name, output / name)
    check_executions(receipts, c.decode(c.read(manifest)))
    ci.run("node", CHECKS / "host.mjs", OUT, *packages.RIDS)
    c.write_new(output / "native-sdk-qualification.json", dict(**source(), inputs=files, platforms=receipts))
    metadata.emit(dict(qualification=digest(output / "native-sdk-qualification.json")))
    report.append(["## Native SDK qualification", "", "Six native runners, 54 generated projects and 18 Host lifecycles.",
                   "", "| Platform | CMake SDK SHA-256 | Tool ZIP SHA-256 |", "|---|---|---|",
                   *[f"| {rid} | `{row['hashes']['sdk']}` | `{row['hashes']['distribution']}` |" for rid, row in receipts.items()]])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("install", "shared", "build", "sign-input", "sign-output", "consumers", "host", "audit"))
    parser.add_argument("--rid", choices=packages.RIDS)
    args = parser.parse_args()
    if args.action == "install":
        install(args.rid)
    elif args.action == "shared":
        shared()
    else:
        checksum = os.environ["SDK_INPUTS_SHA256"]
        if args.action == "build":
            build(args.rid, checksum)
        elif args.action in ("sign-input", "sign-output"):
            sign(args.rid, checksum, pack=args.action == "sign-output")
        elif args.action == "audit":
            audit(ROOT / "artifacts/ci-results/selected", checksum, Path(os.environ["RUNNER_TEMP"]) / "core-test-artifacts.json")
        elif args.action == "host":
            hashes = os.environ["SDK_CMAKE_SHA256"], os.environ["SDK_TOOL_SHA256"]
            host(args.rid, checksum, os.environ["SDK_STARTERS_SHA256"], *hashes, os.environ["SDK_ARCHIVE_SHA256"])
        else:
            consumers(args.rid, checksum)
