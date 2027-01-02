#!/usr/bin/env python3
"""Select releases before installing toolchains, then select their existing test owners."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys

sys.dont_write_bytecode = True
import native_release as native
import native_sdk_release as authoring
import package_metadata as packages
import release_coordinates as c
import sdk_release as sdk
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "ci"))
import metadata
import report

ROOT = Path(__file__).resolve().parents[2]
VALIDATION = ROOT / "artifacts/validation-selection.json"


def requirements(package_rows, native_components, *, recover=False, scopes=None, tooling=False, root=ROOT):
    policy = json.loads((Path(root) / "eng/test-oracles/core-test-policy.json").read_text())
    owners, scenarios = set(), set()
    candidates = [] if recover else [row for row in package_rows if row["selected"]]
    native_sdk = False
    if scopes is not None:
        for scope in scopes:
            if scope in ("all", "sdk", "native-sdk"):
                native_sdk = True
            if scope != "native-sdk":
                owners.update(policy["scopes"][scope])
        if {"dotnet", "host", "npm"} <= owners:
            scenarios.add("interop")
    for kind in {row["kind"] for row in candidates} | set(native_components):
        rule = policy["releaseValidation"][kind]
        owners.update(rule["components"])
        scenarios.update(rule["scenarios"])
    for row in candidates:
        owners.update(policy["packageConsumers"].get(row["name"], []))
    if candidates:
        scenarios.add("generated-templates")
    # The Host portable/native jobs already own both client test projects.
    if "host" in owners:
        scenarios.discard("cli-clients")
    if owners or scenarios or tooling or native_sdk:
        owners.add("ci")
    return dict(schemaVersion=1, components=[metadata.COMPONENTS[owner][0] for owner in policy["scopes"]["all"] if owner in owners],
                scenarios=sorted(scenarios), candidatePackages=bool(candidates), nativeSdk=native_sdk)


def changed_versions(current, previous):
    old = {(row["kind"], row["name"]): row["version"] for row in previous}
    return [dict(row, selected=old.get((row["kind"], row["name"])) != row["version"], latest=old.get((row["kind"], row["name"])))
            for row in current]


def tooling_changed(paths):
    return any(path.startswith((".github/", "scripts/", "eng/")) or path in
               ("global.json", "languages/csharp/dotnet/Directory.Build.props", "languages/csharp/dotnet/Directory.Packages.props")
               for path in paths)


def validation_scope(rows, changed):
    """Resolve product and test changes independently of publication versions."""
    scopes = set()
    dotnet = "languages/csharp/dotnet/"
    for path in changed:
        if path.startswith(("docs/", ".github/")) or path.endswith(".md"):
            continue
        if path.startswith(("languages/rust/", "languages/cpp/", dotnet + "tools/Sunder.Native.Package/",
                            "languages/typescript/node/native/", "scripts/test/native/")):
            scopes.add("native-sdk")
        elif path.startswith(("languages/typescript/node/", dotnet + "packages/")):
            kind = "npm" if path.startswith("languages/typescript/") else "nuget"
            # Test a coordinated local set: a changed SDK can feed an unchanged
            # build task or template. These flags never enter a publication plan.
            for row in rows:
                if row["kind"] == kind:
                    row["selected"] = True
        elif path.startswith(dotnet):
            relative = path[len(dotnet):]
            if relative.startswith("host/Sunder.Browser/"):
                scopes.add("app")
                if relative == "host/Sunder.Browser/wwwroot/presentation.html":
                    scopes.add("dotnet")
            elif relative.startswith(("host/Sunder.App/", "tests/Sunder.App.", "libraries/Sunder.App.Bridge/")):
                scopes.add("app")
            elif relative.startswith(("host/Sunder.Cli/", "tests/Sunder.Cli.")):
                scopes.add("cli")
            elif relative.startswith(("host/Sunder.Runtime.Host/", "host/Sunder.Runtime.LocalState/", "host/Sunder.Host.Guardian/",
                                      "host/Sunder.Host.Supervisor/", "tests/Sunder.Runtime.", "tests/Sunder.Host.")):
                scopes.add("host")
            elif relative.startswith(("tests/Sunder.Package.Build.", "tests/Sunder.Package.Templates.", "tests/Sunder.Sdk.")):
                scopes.add("dotnet")
            else:
                # Shared contracts, hosting, props, code generators and new roots.
                scopes.add("all")
        elif path.startswith("scripts/test/browser/"):
            scopes.update(("app", "dotnet"))
        elif path.startswith(("scripts/release/", "scripts/test/", "scripts/ci/", "scripts/test-oracles/")):
            if path.startswith(("scripts/release/app", "scripts/test/release/test_app", "scripts/test/release/test_macos")):
                scopes.add("app")
        elif path.startswith("eng/release/"):
            scopes.add("repository")
        else:
            scopes.add("all")
    return scopes


def changes_since(base, current):
    rows = changed_versions(current, packages.packages(ROOT, source=base))
    components = {}
    for component in native.PROJECTS:
        version = native.authored_version(component)
        previous = native.authored_version(component, source=base, allow_missing=True)
        if previous is None or packages.version_key(version) > packages.version_key(previous):
            components[component] = version
    for row in rows:
        if row["selected"] and row["latest"] is not None:
            nuget = row["kind"] == "nuget"
            row["selected"] = packages.version_key(row["version"], nuget) > packages.version_key(row["latest"], nuget)
    return rows, components


def outputs(validation, sdk_plan, recover, native_rows, publish):
    owners = ["ci" if scope == "repository" else scope for scope in validation["components"]]
    matrix = metadata.component_matrices(owners=owners)
    if validation.get("portablePlatforms"):
        # CLI and Node have no separate host-platform lane. The ordinary
        # component job already owns Linux x64 and the candidate archives.
        components = matrix["components"]["include"]
        components.extend({**row, **target, "job_name": f"{row['job_name']} · {metadata.platform_name(target['rid'])}"}
                          for row in list(components) if row["scope"] in ("cli", "npm")
                          for target in metadata.platforms()["include"] if target["rid"] != "linux-x64")
    selected_native = [row for row in native_rows if row["action"] != "skip"] if publish else []
    builds = [row for row in selected_native if row["action"] == "build"]
    app_rows, binaries = [], []
    for row in builds:
        for platform in metadata.platforms(profile="app" if row["component"] == "app" else "native")["include"]:
            label = "CLI" if row["component"] == "cli" else row["component"].title()
            item = {**row, **platform, "job_name": f"Package {label} · {metadata.platform_name(platform['rid'])}"}
            (app_rows if row["component"] == "app" else binaries).append(item)
    consumers = [{"scenario": name, "job_name": {"interop": "Test .NET ↔ Node", "generated-templates": "Test package consumers",
                   "cli-clients": "Test CLI clients"}[name]} for name in validation["scenarios"]]
    return dict(publish=publish, work=bool(owners), components=matrix["components"], platform=matrix["platform"],
                native_sdk=validation["nativeSdk"], sdk_matrix=metadata.platforms() if validation["nativeSdk"] else {"include": []},
                consumers=matrix["consumers"], platform_tests=matrix["platform_tests"], consumer_tests=matrix["consumer_tests"],
                scenarios={"include": consumers}, scenario_tests=bool(consumers), candidate_packages=validation["candidatePackages"],
                selected_count=len(sdk.selected(sdk_plan)) if publish else 0,
                nuget_count=len(sdk.selected(sdk_plan, "nuget")) if publish else 0,
                npm_count=len(sdk.selected(sdk_plan, "npm")) if publish else 0, recover=recover,
                native_count=len(selected_native), native_build_count=len(builds),
                app_packages=bool(app_rows), app_matrix={"include": app_rows},
                binary_packages=bool(binaries), binary_matrix={"include": binaries},
                native_matrix={"include": [{**row, "name": "CLI" if row["component"] == "cli" else row["component"].title()}
                                           for row in selected_native]})


def select(mode, scope):
    event = os.environ["GITHUB_EVENT_NAME"]
    source = c.sha(os.environ["GITHUB_SHA"], 40)
    payload = c.decode(Path(os.environ["GITHUB_EVENT_PATH"]).read_bytes())
    publish = event == "push" or event == "workflow_dispatch" and mode == "release"
    c.require(event in ("push", "workflow_dispatch", "pull_request", "merge_group"), "Unsupported selection event")
    current = packages.packages(ROOT)
    distributions = packages.native_packages(ROOT)
    native_rows = []
    sdk_versions = set()
    sdk_release = None
    sdk_recover = False
    recover = False
    base = None
    if publish:
        sdk.source_guard(dict(artifactSourceCommit=source))
        if event == "push":
            base = c.sha(payload["before"], 40)
            c.require(base != "0" * 40, "Automatic releases need an existing main baseline")
            rows, versions = changes_since(base, current)
            eligible = {row["name"] for row in rows if row["selected"]}
            sdk_versions = authoring.increases(distributions, packages.native_packages(ROOT, source=base))
        elif scope == "native-sdk":
            # An initial Rust bootstrap or retained SDK recovery is a deliberate,
            # isolated dispatch; it cannot start unrelated pending releases.
            rows = [dict(row, selected=False, latest=None) for row in current]
            eligible, versions = set(), {}
            sdk_versions = set(packages.NATIVE_KINDS)
        else:
            # Explicit dispatch can resume retained drafts or retry an earlier bump.
            versions = {component: native.authored_version(component) for component in native.PROJECTS}
            eligible = None
        releases = sdk.github_releases(sdk.store_for(current[0])) if versions or eligible is None or eligible or sdk_versions else []
        if eligible is None or eligible:
            sdk_plan, recover = sdk.prepare(ROOT / "artifacts" / sdk.PLAN, releases=releases, eligible=eligible)
        else:
            sdk_plan = dict(schemaVersion=1, artifactSourceCommit=source, packages=rows)
            c.write_new(ROOT / "artifacts" / sdk.PLAN, sdk_plan)
        native_rows = [native.select(component, version, source, releases) for component, version in versions.items()]
        sdk_release, sdk_recover = authoring.choose(distributions, source, sdk_versions, releases,
                                                   explicit=event == "workflow_dispatch" and scope == "native-sdk")
        if sdk_release:
            c.write_new(ROOT / "artifacts" / authoring.PLAN, sdk_release)
        validation = requirements(sdk_plan["packages"], [row["component"] for row in native_rows if row["action"] == "build"],
                                  recover=recover, scopes=["native-sdk"] if sdk_release and not sdk_recover else None)
    else:
        if event in ("pull_request", "merge_group"):
            base = c.sha(payload["pull_request"]["base"]["sha"] if event == "pull_request" else payload["merge_group"]["base_sha"], 40)
            rows, components = changes_since(base, current)
            sdk_versions = authoring.increases(distributions, packages.native_packages(ROOT, source=base))
            # Use the same threshold as a main push. A project can change
            # dependencies or build settings without increasing its version.
            changed = []
            if components or sdk_versions or any(row["selected"] for row in rows):
                paths = c.command("git", "diff", "--no-renames", "--name-only", "-z", base, source, "--", cwd=ROOT)
                changed = [os.fsdecode(path) for path in paths.split(b"\0") if path]
            scopes = validation_scope(rows, changed)
            if sdk_versions:
                scopes.add("native-sdk")
            if "cli" in scopes:
                components["cli"] = native.authored_version("cli")
            validation = requirements(rows, components, scopes=scopes, tooling=tooling_changed(changed))
        else:
            c.require(mode == "validate", "Manual validation requires validate mode")
            rows = [dict(row, selected=False, latest=None) for row in current]
            validation = requirements(rows, [], scopes=[scope])
        sdk_plan = dict(schemaVersion=1, artifactSourceCommit=source, packages=rows)
        c.write_new(ROOT / "artifacts" / sdk.PLAN, sdk_plan)
        if {"cli", "npm"}.intersection(validation["components"]):
            validation["portablePlatforms"] = True
    c.write_new(native.SELECTION, dict(schemaVersion=1, components=native_rows))
    c.write_new(VALIDATION, validation)
    result = outputs(validation, sdk_plan, recover, native_rows, publish)
    sign_tool = bool(sdk_release and not sdk_recover and sdk.selected(sdk_release, "tool"))
    result.update(sdk_publication=bool(sdk_release), sdk_recover=sdk_recover, sign_tool=sign_tool,
                  signing_matrix={"include": [row for row in metadata.platforms(profile="app")["include"]
                                              if sign_tool and row["rid"] in authoring.SIGNED]})
    result["compatibility_base"] = base or ""
    metadata.emit(result)
    lines = ["## Release selection" if publish else "## Validation selection", "", "| Output | Authored | Decision |", "|---|---|---|"]
    for row in sdk_plan["packages"]:
        decision = ("Recover retained artifacts" if recover else "Release" if publish else "Validate") if row["selected"] else "Not selected"
        lines.append(f"| {report.escape(row['name'])} | {row['version']} | {decision} |")
    for row in native_rows:
        lines.append(f"| {row['component'].title()} | {row['version']} | {report.escape(row['reason'])} |")
    for row in distributions:
        selected = sdk_release and dict(row, selected=True) in sdk.selected(sdk_release)
        decision = ("Recover retained artifacts" if sdk_recover else "Release") if selected else (
            "Validate" if validation["nativeSdk"] else "Not selected")
        lines.append(f"| {row['name']} | {row['version']} | {decision} |")
    lines += ["", "Required components: " + (", ".join(validation["components"]) or "none"),
              "Required consumer scenarios: " + (", ".join(validation["scenarios"]) or "none")]
    if result["native_sdk"]:
        lines.append("Native SDKs: test the Rust crate, relocated C/C++ SDK and standalone tool on every platform.")
    if not result["work"] and not result["selected_count"] and not result["native_count"] and not sdk_release:
        lines += ["", "No new versions or selected checks. Finished after selection."]
    report.append(lines)


def summary():
    jobs = json.loads(os.environ["SUNDER_CI_JOB_RESULTS"])
    required = set()
    for selector in ("select", "select-checks"):
        if jobs.get(selector, {}).get("result") != "success":
            continue
        outputs = jobs[selector]["outputs"]
        if outputs.get("work") == "true":
            required.update(("preflight", "validation"))
        if outputs.get("native_sdk") == "true":
            required.update(("sdk-inputs", "sdk-build", "sdk-platform"))
        if outputs.get("sign_tool") == "true":
            required.add("sign-sdk")
        if outputs.get("sdk_publication") == "true":
            required.add("publish-sdk")
        if int(outputs.get("selected_count", "0")) > 0:
            required.update(("stage", "finalize"))
            required.update("publish-" + kind for kind in ("npm", "nuget") if int(outputs.get(kind + "_count", "0")) > 0)
        if int(outputs.get("native_count", "0")) > 0:
            required.add("publish-native")
        if int(outputs.get("native_build_count", "0")) > 0:
            required.add("prepare-native")
        for flag, job in (("app_packages", "package-app"), ("binary_packages", "package-native")):
            if outputs.get(flag) == "true":
                required.add(job)
    failed = sorted({name for name, row in jobs.items() if row["result"] in ("failure", "cancelled")}
                    | {name for name in required if jobs.get(name, {}).get("result") != "success"})
    lines = ["## " + ("Failed" if failed else "Completed"), "", "| Job | Result |", "|---|---|"]
    lines += [f"| {report.escape(name)} | {report.escape(row['result'])} |" for name, row in jobs.items()]
    report.append(lines)
    if failed:
        raise ValueError("Required execution failed or is missing: " + ", ".join(failed))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("select", "summary"))
    parser.add_argument("--mode", choices=("release", "validate"), default="release")
    parser.add_argument("--scope", choices=("all", "sdk", "native-sdk", "npm", "dotnet", "app", "host", "cli", "repository"), default="all")
    args = parser.parse_args()
    if args.action == "summary":
        summary()
    else:
        (ROOT / "artifacts").mkdir(exist_ok=True)
        select(args.mode, args.scope)


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, OSError, subprocess.SubprocessError) as error:
        report.append(["## Selection or publication failed", "", report.escape(error)])
        raise SystemExit(str(error))
