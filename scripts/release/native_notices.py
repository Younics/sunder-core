"""Include the license texts from the resolved compiler and runtime inputs."""
import json
from pathlib import Path
import subprocess

ROOT = Path(__file__).resolve().parents[2]


def dotnet(project, rid):
    assets = json.loads((project.parent / "obj/project.assets.json").read_bytes())
    version = json.loads((ROOT / "eng/toolchains.json").read_bytes())["dotnetRuntime"]
    package = "microsoft.netcore.app.runtime." + rid
    packs = [Path(folder) / package / version for folder in assets["packageFolders"]]
    directory, = [pack for pack in packs if pack.is_dir()]
    result = {"dotnet-" + name: (directory / name).read_bytes() for name in ("LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT")}
    if not all(b".NET" in data and b"Permission is hereby granted" in data for data in result.values()):
        raise ValueError("Missing .NET distribution notices")
    return result


def rust(directory, env, docs=None):
    metadata = subprocess.check_output(["cargo", "metadata", "--frozen", "--format-version", "1"],
                                       cwd=directory, env=env, timeout=60)
    if not docs:
        sysroot = subprocess.check_output(["rustc", "--print", "sysroot"], cwd=directory, env=env, text=True, timeout=30)
        docs = Path(sysroot.strip()) / "share/doc/rust"
    copyright = next((docs / name for name in ("COPYRIGHT-library.html", "COPYRIGHT.html", "COPYRIGHT")
                      if (docs / name).is_file()), None)
    if not copyright:
        raise ValueError("Missing Rust copyright notices; use a complete toolchain or --rust-docs")
    sections = []
    for package in sorted(json.loads(metadata)["packages"], key=lambda item: (item["name"], item["version"])):
        if package["source"] is None:
            continue
        path = Path(package["manifest_path"]).parent
        license = package["license"]
        if license not in {"MIT", "MIT OR Apache-2.0", "Apache-2.0 OR MIT", "Unlicense OR MIT",
                           "(MIT OR Apache-2.0) AND Unicode-3.0"}:
            raise ValueError("Review native SDK dependency licensing: " + package["name"])
        sections.extend([f"{package['name']} {package['version']} ({license})",
                         (path / "LICENSE-MIT").read_text(encoding="utf-8").strip()])
        for notice in ("LICENSE-THIRD-PARTY", "LICENSE-UNICODE", "NOTICE"):
            if (path / notice).exists():
                sections.append((path / notice).read_text(encoding="utf-8").strip())
    if not sections:
        raise ValueError("No native SDK dependency notices")
    return {"rust-library-notices.txt": copyright.read_bytes(),
            "THIRD-PARTY-NOTICES.txt": ("\n\n".join(sections) + "\n").encode()}
