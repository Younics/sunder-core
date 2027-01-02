#!/usr/bin/env python3
"""Build and run standalone starters with exact staged SDKs and no Node or .NET installation on PATH."""
import argparse
from itertools import islice
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import tomllib
import zipfile

import cmake_consumer
import crate_consumer
import generated_worker
import tool_failures
import worker_conformance as wire

sys.path.insert(0, str(wire.ROOT / "scripts/ci"))
from core_ci import check_portable_starter


LANGUAGES = ("rust", "c", "cpp")
ID = "example.copper"
NAME = "Copper & Ink"
METHOD = ID + ".greetings:greetings:greet"
GREETING = wire.compact(json.loads((wire.ROOT / "specs/starters/greetings.rpc.json").read_bytes()))
ICON = "e2ef36ae225d661ba6863501c05572bd46516d9ab4b9467182d2ca6564bf68db"
ABI = "7cac3e632b1c1ff41702255407ebab10b071a770260acbf3418e7d37e310c3fe"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def tools(work, *, rust):
    forbidden = ["node", "npm", "dotnet", "msbuild"]
    if not rust:
        forbidden.extend(["rustc", "cargo"])
    if os.name == "nt":
        # Keep the compiler's adjacent DLLs and Windows SDK on the search path.
        path = os.pathsep.join(d for d in os.environ["PATH"].split(os.pathsep)
                               if d and not any(shutil.which(exe, path=d) for exe in forbidden))
    else:
        # Some systems install Node and the C toolchain together in /usr/bin.
        folder = work / ("rust-tools" if rust else "c-tools")
        folder.mkdir()
        names = ("ar as basename cc c++ clang clang++ cmake cut dirname env gcc g++ git ld ld.lld ld64.lld libtool "
                 "lipo ninja nm objcopy objdump ranlib readlink sed sh strip sw_vers uname wasm-ld xcode-select xcrun").split()
        # Debian's Clang driver invokes wasm-ld-<major> even when launched
        # through the unversioned clang symlink.
        if sys.platform == "linux" and (clang := shutil.which("clang")):
            major = subprocess.check_output([clang, "-dumpversion"], text=True, timeout=15).strip().split(".")[0]
            if major.isdecimal():
                names.append("wasm-ld-" + major)
        if rust:
            names.extend(["cargo", "rustc", "rustup"])
        for name in names:
            if target := shutil.which(name):
                (folder / name).symlink_to(target)
        path = str(folder)
    for exe in forbidden:
        require(not shutil.which(exe, path=path), f"Unexpected authoring dependency: {exe}")
    return path


def environment(work):
    names = set(("PATH HOME USERPROFILE TMP TEMP TMPDIR SYSTEMROOT WINDIR PATHEXT COMSPEC SYSTEMDRIVE "
                 "LOCALAPPDATA PROGRAMFILES PROGRAMFILES(X86) PROGRAMDATA PROCESSOR_ARCHITECTURE "
                 "CC CXX INCLUDE LIB LIBPATH VCTOOLSINSTALLDIR VCINSTALLDIR VSINSTALLDIR WINDOWSSDKDIR "
                 "WINDOWSSDKVERSION UNIVERSALCRTSDKDIR UCRTVERSION MACOSX_DEPLOYMENT_TARGET SDKROOT "
                 "DEVELOPER_DIR LANG LC_ALL CARGO_HOME RUSTUP_HOME RUSTUP_TOOLCHAIN SUNDER_WASM_CC SUNDER_WASM_CXX").split())
    env = {k: v for k, v in os.environ.items() if k.upper() in names
           or re.fullmatch(r"CARGO_TARGET_[A-Z0-9_]+_LINKER", k)}
    env.update(DOTNET_BUNDLE_EXTRACT_BASE_DIR=str(work / "runtime"), CARGO_NET_OFFLINE="true")
    return env


def files(root):
    return {p.relative_to(root).as_posix(): p.read_bytes() for p in root.rglob("*") if p.is_file()}


def compare_rebuild(original, rebuilt):
    with zipfile.ZipFile(original) as a, zipfile.ZipFile(rebuilt) as b:
        for name in sorted(set(a.namelist()) & set(b.namelist())):
            before, after = a.read(name), b.read(name)
            if before != after:
                # Show offsets for linker metadata without logging binary or source bytes.
                positions = (i for i, (x, y) in enumerate(zip(before, after)) if x != y)
                print(name, len(before), len(after), "first changed offsets", list(islice(positions, 64)), flush=True)


def extension(language):
    return "rs" if language == "rust" else language


def run(tool, env, cwd, *args, failure=None):
    completed = subprocess.run([tool, *args, "--json"], cwd=cwd, env=env, stdin=subprocess.DEVNULL,
                               stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=600)
    diagnostic = completed.stderr.decode("utf-8", "replace")
    if failure:
        require(completed.returncode == 1 and not completed.stdout and "sunder-native: " in diagnostic
                and failure in diagnostic, f"Expected refusal ({failure}) for {args[0]}: {diagnostic[-2048:]}")
        return
    require(completed.returncode == 0, f"{args[0]} failed: {diagnostic[-4096:]}")
    return json.loads(completed.stdout, object_pairs_hook=wire.unique)


def start(tool, env, root, worker, view, name=NAME):
    args = ["--language", view or worker, "--package-id", ID, "--package-name", name]
    if not view:
        args.append("--no-ui")
    elif view != worker:
        args.extend(["--service-language", worker])
    definition = run(tool, env, root.parent, "new", root, *args)
    require(definition == json.loads((root / "sunder.package.json").read_bytes())
            and definition["worker"] == worker and definition["name"] == name
            and definition.get("ui") == (dict(language=view, rpcMethods=[METHOD]) if view else None),
            "Wrong project or language selection")
    expected = {"sunder.package.json", ".gitignore", "README.md", "assets/icon.png",
                "src/services/greetings.sunder.json", "tests/greetings.json"}
    expected.add("src/services/greetings." + extension(worker))
    if view:
        expected.add("src/views/main." + extension(view))
    if "rust" in (worker, view):
        expected.add("Cargo.toml")
    if worker != "rust":
        expected.add("CMakeLists.txt")
    source = files(root)
    require(set(source) == expected and wire.digest(source["assets/icon.png"]) == ICON, "Unexpected starter sources")
    generated = run(tool, env, root.parent, "generate", "--project", root)
    require(Path(generated["bindings"]) == root / "build/generated"
            and (root / "build/generated/greetings.rpc.json").read_bytes() == GREETING, "Unexpected starter contract")
    return source, definition


def inspect(root, result, view, name, rid, sdk, work):
    archive = root / f"dist/{ID}.1.0.0.sunderpkg"
    dev = root / "dist/sunder-dev"
    require(result["id"] == ID and result["version"] == "1.0.0" and result["rid"] == rid
            and Path(result["archive"]) == archive and Path(result["development"]) == dev
            and crate_consumer.digest(archive) == result["archiveSha256"], "Unexpected Pack result")
    with zipfile.ZipFile(archive) as z:
        data = {n: z.read(n) for n in z.namelist()}
        require(len(data) == len(z.infolist()) and data == files(dev), "Development/archive disagreement")
    manifest = data["manifest/sunder-package.json"]
    index = data["manifest/content-index.json"]
    require({e["path"]: (e["size"], e["sha256"]) for e in json.loads(index)["files"]}
            == {k: (len(b), wire.digest(b)) for k, b in data.items() if k != "manifest/content-index.json"},
            "Content index disagreement")
    identity = wire.digest(bytes.fromhex(wire.digest(manifest) + wire.digest(index)))
    require(identity == result["sourcePackageContentIdentity"], "Incorrect source content identity")
    m = json.loads(manifest)
    entry = "bin/worker.exe" if rid.startswith("win-") else "bin/worker"
    runtime = f"payload/runtime/{rid}/{entry}"
    contract = ID + ".greetings"
    provider = dict(providerId=contract + ".provider", contractId=contract, contractVersion="1.0.0",
                    descriptorSha256=wire.digest(GREETING), abiSha256=ABI, role="runtime", audience="owner")
    require(m["id"] == ID and m["version"] == "1.0.0" and m["name"] == name and m["manifestVersion"] == 3
            and m["provides"] == [provider] and m["targets"] == [dict(role="runtime", kind="native-worker",
                entryPoint=entry, rid=rid, sdkVersion=sdk,
                requiredHostCapabilities=["core.v1", "native-worker.v1", "rpc.v1", "worker-protocol.v2"])]
            and data["payload/shared/contracts/greetings.rpc.json"] == GREETING
            and wire.digest(data["payload/shared/assets/icon.png"]) == ICON,
            "Unexpected native starter manifest")
    require([k for k in data if k.startswith("payload/runtime/")] == [runtime], "Unexpected Worker payload")
    for directory in (work, wire.ROOT):
        for path in {str(directory), directory.as_posix()}:
            for encoding in ("utf-8", "utf-16-le"):
                require(all(path.encode(encoding) not in b for b in data.values()), "Build path in released files")
    panel = {}
    if view:
        check_portable_starter(archive, view, native_rid=rid)
        inventory = data["ui/objects.json"]
        require(wire.digest(inventory) == m["ui"]["inventorySha256"], "Invalid UI inventory")
        for file in json.loads(inventory)["files"]:
            blob = data["ui/objects/" + file["sha256"]]
            require(len(blob) == file["size"] and wire.digest(blob) == file["sha256"], "Invalid UI object")
            panel[file["path"]] = blob
        require(panel["bindings.json"] == (root / "build/generated/bindings.json").read_bytes(), "Stale bindings")
    else:
        require("ui" not in m and not m["usesContracts"] and not any(k.startswith("ui/") for k in data),
                "Headless starter has a UI or UI access")
    return archive, panel, wire.digest(data[runtime])


def scalars(tool, env, root, language, definition, dest, rid):
    # Keep the original greeting provider. Only the new score method gets
    # a view binding; the other two methods are available to Worker tests.
    fixtures = Path(__file__).with_name("scalars")
    suffix = extension(language)
    for file in ("time.sunder.json", "time." + suffix):
        shutil.copyfile(fixtures / file, root / "src/services" / file)
    if language != "rust":
        with (root / "CMakeLists.txt").open("a", encoding="utf-8") as f:
            f.write(f"\ntarget_sources(worker PRIVATE src/services/time.{suffix})\n")
    definition["ui"]["rpcMethods"] = [ID + ".time:time:score"]
    (root / "sunder.package.json").write_bytes(wire.compact(definition))
    shutil.copyfile(fixtures / ("main." + suffix), root / "src/views" / ("main." + suffix))
    (root / "tests/time.json").write_bytes(
        b'[{"service":"time","method":"accept","request":{"value":-0.5e1},"expected":true}]')
    checked = run(tool, env, root, "test", "--locked")
    require(checked["testsPassed"] == 5, "Generated scalar tests did not run")
    dev = Path(checked["development"])
    calls = generated_worker.services(dev, rid, scalars=True)
    panel = {}
    for item in json.loads((dev / "ui/objects.json").read_bytes())["files"]:
        if item["path"] in ("bindings.json", "panel.wasm"):
            blob = (dev / "ui/objects" / item["sha256"]).read_bytes()
            require(wire.digest(blob) == item["sha256"], "Unexpected scalar panel bytes")
            panel[item["path"]] = item["sha256"]
            (dest / ("scalar-" + item["path"])).write_bytes(blob)
    return dict(calls=calls, files=panel)


def check_cargo(source, worker, view, version):
    manifest = tomllib.loads(source["Cargo.toml"].decode())
    targets = {}
    for language, target, feature in [(worker, 'cfg(not(target_arch = "wasm32"))', "worker"),
                                      (view, 'cfg(target_arch = "wasm32")', "ui")]:
        if language == "rust":
            dep = {"package": "sunder-sdk", "version": "=" + version, "default-features": False, "features": [feature]}
            targets[target] = {"dependencies": {"sunder": dep}}
    require(manifest["target"] == targets, "Unexpected Rust SDK, feature selection or dependency pin")


def test(args, work):
    tool, output = args.tool.resolve(strict=True), args.output.resolve()
    require(crate_consumer.digest(tool) == args.tool_sha256, "Tool checksum mismatch")
    env = environment(work)
    sdk = work / "Sunder SDK"
    cmake_consumer.install(args.sdk, args.sdk_sha256, sdk)
    match = re.fullmatch(r"Sunder-(\d+\.\d+\.\d+)-((?:win|osx|linux)-(?:x64|arm64))\.zip", args.sdk.name)
    require(match and match[2] == args.rid, "Wrong CMake SDK")
    paths = {rust: tools(work, rust=rust) for rust in (True, False)}
    version = crate_consumer.prepare(work, env, args.crate.resolve(strict=True), args.crate_sha256)
    env.pop("CARGO_TARGET_DIR")
    tool_version = subprocess.check_output([tool, "--version"], env=dict(env, PATH=paths[False]),
                                           cwd=work, timeout=30, text=True).strip()
    require(re.fullmatch(r"\d+\.\d+\.\d+", tool_version), "Invalid tool version")
    output.mkdir(parents=True)
    rows = {}
    for worker in LANGUAGES:
        for view in (worker, None, LANGUAGES[(LANGUAGES.index(worker) + 1) % 3]):
            key = worker if worker == view else worker + "-" + (view or "headless")
            root = work / ("Project " + key)
            rust = "rust" in (worker, view)
            settings = dict(env, PATH=paths[rust])
            if worker != "rust":
                settings["SUNDER_SDK"] = str(sdk)
            name = NAME if view == worker else 'Clock "🌻" & Ink \\ 9??/'
            source, definition = start(tool, settings, root, worker, view, name)
            require(definition["toolVersion"] == tool_version, "Unpinned package tool")
            if rust:
                check_cargo(source, worker, view, version)
                run(tool, settings, root, "build", "--locked", failure="Missing Cargo.lock")
            checked = run(tool, settings, root, "test")
            require(checked["testsPassed"] == 4, "Expected four service tests")
            if sys.platform == "darwin" and worker == view:
                image = Path(checked["development"]) / "payload/runtime" / args.rid / "bin/worker"
                uuid = subprocess.check_output(["dwarfdump", "--uuid", image], text=True, timeout=30)
                require(re.match(r"UUID: [0-9A-Fa-f-]{36} ", uuid), "Missing Worker UUID")
                if args.rid == "osx-arm64":
                    subprocess.run(["codesign", "--verify", "--strict", image], check=True, timeout=30)
            if rust:
                crate_consumer.check(root / "Cargo.lock", version, args.crate_sha256)
            first = run(tool, settings, root, "pack", "--locked")
            require(first["sourcePackageContentIdentity"] == checked["sourcePackageContentIdentity"], "Untested archive")
            archived = crate_consumer.digest(Path(first["archive"]))
            second = run(tool, settings, root, "pack", "--locked")
            require(first == second and archived == second["archiveSha256"], "Repeat Pack changed the archive")
            archive, panel, executable = inspect(root, second, view, name, args.rid,
                                                  version if worker == "rust" else match[1], work)
            require(all((root / f).read_bytes() == b for f, b in source.items()), "Authored files were modified")
            rows[key] = dict(worker=worker, view=view, tests=checked["testsPassed"], sha256=archived,
                             identity=first["sourcePackageContentIdentity"], executable=executable)

            def invoke(*args, **kwargs):
                return run(tool, settings, root, *args, **kwargs)

            if key == "c":
                tool_failures.diagnostics(root, invoke)
                tool_failures.changed_sources(root, invoke)
            if key == "cpp-rust":
                tool_failures.changed_sources(root, invoke)
            if key == "c-headless":
                no_sdk = {k: v for k, v in settings.items() if k != "SUNDER_SDK"}
                tool_failures.recovery(root, lambda *a, **kw: run(tool, no_sdk, root, *a, **kw))
            if view == worker:
                # Incremental reuse could mask a PE timestamp or embedded build
                # path. Rebuild under a new absolute path with no compiler cache.
                moved = work / ("Clean " + key)
                for path, data in source.items():
                    (moved / path).parent.mkdir(exist_ok=True, parents=True)
                    (moved / path).write_bytes(data)
                if rust:
                    shutil.copyfile(root / "Cargo.lock", moved / "Cargo.lock")
                clean = run(tool, settings, moved, "pack", "--locked")
                if clean["archiveSha256"] != archived or crate_consumer.digest(Path(clean["archive"])) != archived:
                    compare_rebuild(archive, clean["archive"])
                    raise ValueError(f"Clean {worker} rebuild changed the package")
                shutil.rmtree(moved)
                dest = output / key
                dest.mkdir()
                shutil.copyfile(archive, dest / archive.name)
                for file, data in panel.items():
                    (dest / file).write_bytes(data)
                rows[key]["files"] = {k: wire.digest(b) for k, b in panel.items()}
                rows[key]["calls"] = generated_worker.services(Path(first["development"]), args.rid)
                rows[key]["scalars"] = scalars(tool, settings, root, worker, definition, dest, args.rid)
            print(key, archived, flush=True)
            shutil.rmtree(root)
    for source in ("tool", "sdk", "crate"):
        require(crate_consumer.digest(getattr(args, source)) == getattr(args, source + "_sha256"), "Input changed")
    receipt = dict(rid=args.rid, tool=args.tool_sha256, version=tool_version, sdk=args.sdk_sha256,
                   crate=args.crate_sha256, projects=rows)
    with (output / "starters.json").open("xb") as stream:
        stream.write(wire.compact(receipt) + b"\n")
    print("starters.json", crate_consumer.digest(output / "starters.json"), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for item in ("tool", "sdk", "crate"):
        parser.add_argument("--" + item, type=Path, required=True)
        parser.add_argument("--" + item + "-sha256", required=True)
    parser.add_argument("--rid", required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as work:
        test(args, Path(work).resolve())
