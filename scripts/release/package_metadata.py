#!/usr/bin/env python3
"""Public package identities come from projects, never a second version ledger."""
import json
import os
from pathlib import Path
import re
import subprocess
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
INVENTORY = "eng/test-oracles/core-public-packages.json"
NATIVE_KINDS = ("crate", "cmake", "tool")
RIDS = tuple(f"{system}-{arch}" for system in ("win", "linux", "osx") for arch in ("x64", "arm64"))


def version_key(value, nuget=False):
    match = re.fullmatch(r"(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:\.(0|[1-9][0-9]*))?"
                         r"(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?", value)
    if not match or match[4] is not None and not nuget:
        raise ValueError("Invalid package SemVer: " + value)
    pre = match[5]
    if pre and any(item.isdigit() and len(item) > 1 and item.startswith("0") for item in pre.split(".")):
        raise ValueError("Numeric prerelease identifiers cannot have leading zeroes")
    if nuget and pre:
        pre = pre.lower()
    return (*map(int, match.group(1, 2, 3)), int(match[4] or 0), pre is None,
            tuple((0, int(item)) if item.isdigit() else (1, item) for item in pre.split(".")) if pre else ())


def archive_name(kind, name, version, rid=None):
    if kind in ("cmake", "tool") and rid in RIDS:
        return f"{name}-{version}-{rid}.zip"
    if rid is None:
        if kind == "crate": return f"{name}-{version}.crate"
        if kind == "nuget": return f"{name}.{version}.nupkg"
        if kind == "npm": return f"{name.lstrip('@').replace('/', '-')}-{version}.tgz"
    raise ValueError(f"Unknown package kind/target: {kind}/{rid}")


def native_packages(root=ROOT, *, source=None):
    """Resolve the public native distributions without running any toolchains."""
    import tomllib
    root = Path(root)
    def read(path):
        return subprocess.check_output(["git", "show", f"{source}:{path}"], cwd=root) if source else (root / path).read_bytes()
    items = json.loads(read(INVENTORY)).get("native", [])
    if not items and source:
        return []  # A baseline predating the first native distribution inventory.
    if tuple(item["kind"] for item in items) != NATIVE_KINDS:
        raise ValueError("Expected the Rust crate, CMake SDK and standalone tool in dependency order")
    crate, cmake, tool = items
    rust = tomllib.loads(read(crate["project"]).decode())
    bridge = tomllib.loads(read("languages/rust/ffi/Cargo.toml").decode())
    cpp = re.findall(r"^project\((\w+) VERSION (\S+) LANGUAGES NONE\)\s*$",
                     read(cmake["project"]).decode(), re.MULTILINE)
    project = ET.fromstring(read(tool["project"]))

    def prop(name):
        values = [(group, node) for group in project.findall("PropertyGroup") for node in group.findall(name)]
        if len(values) != 1 or any(node.get("Condition") for node in values[0]):
            raise ValueError("Expected one unconditional native tool property: " + name)
        return values[0][1].text

    version = rust["package"]["version"]
    dependency = bridge["dependencies"]["sunder"]
    if (rust["package"]["name"] != "sunder-sdk" or rust["lib"]["name"] != "sunder"
            or rust["package"].get("publish", True) is not True or bridge["package"]["publish"] is not False
            or bridge["package"]["name"] != "sunder-c" or dependency["package"] != "sunder-sdk"
            or dependency["path"] != ".." or dependency["version"] != "=" + version
            or cpp != [("Sunder", bridge["package"]["version"])] or prop("AssemblyName") != "sunder-native"
            or prop("NativeRustSdkVersion") != version or prop("NativeCMakeSdkVersion") != cpp[0][1]):
        raise ValueError("Native SDK identities or exact distribution dependency pins differ")
    packages = []
    for item, name, value in zip(items, ("sunder-sdk", "Sunder", "sunder-native"), (version, cpp[0][1], prop("Version"))):
        kind = item["kind"]
        if set(item) != {"kind", "name", "project"} or item["name"] != name or not re.fullmatch(r"\d+\.\d+\.\d+", value):
            raise ValueError("Invalid native package identity/version: " + name)
        version_key(value)
        archives = {rid or "any": archive_name(kind, name, value, rid) for rid in ((None,) if kind == "crate" else RIDS)}
        packages.append(dict(item, version=value, tag=f"{kind}-{name.lower()}/v{value}", archives=archives))
    return packages


def packages(root=ROOT, *, evaluate=False, source=None, names=None):
    root = Path(root)
    def read(path):
        return subprocess.check_output(["git", "show", f"{source}:{path}"], cwd=root) if source else (root / path).read_bytes()
    inventory = json.loads(read(INVENTORY))
    result = []
    for kind in ("nuget", "npm"):
        for item in inventory[kind]:
            project = item["project"]
            if kind == "nuget":
                tree = ET.fromstring(read(project))
                name = tree.findtext("./PropertyGroup/PackageId") or Path(project).stem
                versions = [(group, item) for group in tree.findall("PropertyGroup") for item in group.findall("Version")]
                if len(versions) != 1 or any(node.get("Condition") for node in versions[0]):
                    raise ValueError("Package needs one unconditional authored Version: " + project)
                version = versions[0][1].text
                if evaluate and (names is None or name in names):
                    env = {key: value for key, value in os.environ.items() if key not in
                           ("GH_TOKEN", "GITHUB_TOKEN", "NODE_AUTH_TOKEN", "NUGET_API_KEY")}
                    output = subprocess.check_output(["dotnet", "msbuild", project, "-p:Configuration=Release",
                        "-p:ContinuousIntegrationBuild=true", "-getProperty:PackageId,PackageVersion"], cwd=root, env=env)
                    properties = json.loads(output)["Properties"]
                    if (properties["PackageId"], properties["PackageVersion"]) != (name, version):
                        raise ValueError("Evaluated package metadata differs from authored metadata: " + project)
            else:
                manifest = json.loads(read(project + "/package.json"))
                name, version = manifest["name"], manifest["version"]
                if manifest.get("private"):
                    raise ValueError("Public package inventory contains a private workspace")
            if name != item.get("packageId", item.get("name")) or not isinstance(version, str):
                raise ValueError("Public package identity/version differs: " + project)
            version_key(version)
            if "+" in version:
                raise ValueError("Publication versions cannot contain build metadata: " + project)
            key = kind + "-" + name.lower().lstrip("@").replace("/", "-").replace(".", "-")
            result.append(dict(kind=kind, name=name, version=version, project=project,
                               tag=key + "/v" + version, archive=archive_name(kind, name, version)))
    if len({item["name"] for item in result}) != len(result):
        raise ValueError("Duplicate public package identity")
    return result
