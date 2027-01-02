#!/usr/bin/env python3
"""Publish only qualified, signed native authoring packages from the protected Release workflow."""
import argparse
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

import crate_registry
import github_release as assets
import native_release as native
import package_metadata as packages
import read_retry
import release_coordinates as c
import sdk_release as sdk
from metadata import emit

ROOT = Path(__file__).resolve().parents[2]
OUT = ROOT / "artifacts/native-sdk"
PLAN = "native-sdk-plan.json"
QUALIFICATION = "native-sdk-qualification.json"
BUNDLE = "native-sdk.sigstore.json"
RECEIPTS = {PLAN, QUALIFICATION, BUNDLE}
SIGNED = tuple(rid for rid in packages.RIDS if not rid.startswith("linux-"))


def increases(current, previous):
    """Registering pre-existing versions is not a request to publish them."""
    before = {row["kind"]: packages.version_key(row["version"]) for row in previous}
    return {row["kind"] for row in current if row["kind"] in before
            and packages.version_key(row["version"]) > before[row["kind"]]}


def inventory(row):
    return set(row["archives"].values()) | RECEIPTS | assets.EVIDENCE


def validate_plan(plan, current):
    c.closed(plan, "schemaVersion artifactSourceCommit runId packages bootstrap")
    c.require(plan["schemaVersion"] == 1 and type(plan["bootstrap"]) is bool
              and len(plan["packages"]) == len(current) == 3, "Invalid native SDK release plan")
    c.sha(plan["artifactSourceCommit"], 40)
    c.number(plan["runId"])
    for row, expected in zip(plan["packages"], current):
        c.require(type(row.get("selected")) is bool and row == dict(expected, selected=row["selected"]),
                  "Native SDK release differs from the authored projects")
    c.require(sdk.selected(plan) and (not plan["bootstrap"] or len(sdk.selected(plan)) == 3),
              "Incomplete initial native SDK release")
    return plan


def choose(current, source, eligible, releases, *, explicit):
    """Only explicit native SDK dispatches may bootstrap the crate or recover a coordinated release."""
    if not eligible:
        return None, False
    by_tag = {release["tag_name"]: release for release in releases}
    c.require(len(by_tag) == len(releases), "Ambiguous release inventory")
    pending = {name for name, row in by_tag.items() if row["draft"] and name.split("/", 1)[0] in assets.NATIVE_SDK_STREAMS}
    drafts = [row for row in current if row["tag"] in pending]
    c.require(len(pending) == len(drafts), "A different native SDK version is still staged; finish its original release")
    if drafts:
        c.require(explicit, "Resume retained native SDK releases with an explicit native-sdk dispatch")
        previous = by_tag[drafts[0]["tag"]]
        with tempfile.TemporaryDirectory() as work:
            path = Path(work) / PLAN
            sdk.store_for(drafts[0]).download(assets.asset(previous, PLAN), path)
            plan = validate_plan(c.decode(c.read(path)), current)
        sdk.source_guard(plan, retained=True)
        c.require(current == packages.native_packages(source=plan["artifactSourceCommit"]),
                  "The original native SDK versions differ")
        selected = sdk.selected(plan)
        c.require(all(dict(row, selected=True) in selected for row in drafts), "Conflicting native SDK drafts")
        for row in selected:
            item = by_tag.get(row["tag"])
            c.require(item and item["target_commitish"] == plan["artifactSourceCommit"]
                      and {entry["name"] for entry in item["assets"]} == inventory(row),
                      "Incomplete native SDK stage; rerun the original failed job: " + native.original_run(plan))
        return plan, True

    rows = []
    for row in current:
        prefix = row["tag"].split("/")[0]
        versions = [c.tag(item["tag_name"], prefix).split("/v")[1] for item in releases
                    if not item["draft"] and item["tag_name"].startswith(prefix + "/v")]
        selected = row["kind"] in eligible and all(packages.version_key(row["version"]) > packages.version_key(version)
                                                  for version in versions)
        rows.append(dict(row, selected=selected))
    selected = [row for row in rows if row["selected"]]
    if not selected:
        return None, False
    versions = crate_registry.history()
    bootstrap = not versions
    crate = rows[0]
    if bootstrap:
        c.require(explicit and len(selected) == 3 and not any(tag.startswith("crate-sunder-sdk/v") for tag in by_tag),
                  "Use a native-sdk release dispatch for initial publication of all three packages")
    elif crate["selected"]:
        c.require(packages.version_key(crate["version"]) > max(map(packages.version_key, versions)),
                  "The Rust version already exists or would backfill crates.io")
        c.require(any(item["tag_name"].startswith("crate-sunder-sdk/v") and not item["draft"] for item in releases),
                  "Refusing to adopt a foreign crate")
    for row in dependencies(rows):
        c.require(row["tag"] in by_tag and by_tag[row["tag"]]["draft"] is False
                  and by_tag[row["tag"]]["prerelease"] is False,
                  "Missing required published native dependency: " + row["tag"])
        if row["kind"] == "crate":
            c.require(row["version"] in versions and versions[row["version"]][1] is False,
                      "Missing or yanked Rust SDK dependency")
    plan = dict(schemaVersion=1, artifactSourceCommit=source, runId=c.number(os.environ["GITHUB_RUN_ID"]),
                packages=rows, bootstrap=bootstrap)
    return validate_plan(plan, current), False


def dependencies(rows):
    """An unchanged SDK consumed by a new generator must be its actual public download."""
    crate, cmake, tool = rows
    return [row for row, needed in ((crate, cmake["selected"] or tool["selected"]), (cmake, tool["selected"]))
            if needed and not row["selected"]]


def load(*, retained=False):
    current = packages.native_packages()
    plan = validate_plan(c.decode(c.read(ROOT / "artifacts" / PLAN)), current)
    sdk.source_guard(plan, retained=retained)
    if not retained:
        c.require(plan["runId"] == os.environ["GITHUB_RUN_ID"], "Foreign native SDK workflow run")
    if plan["artifactSourceCommit"] != os.environ["GITHUB_SHA"]:
        c.require(current == packages.native_packages(source=plan["artifactSourceCommit"]),
                  "Native SDK source versions differ")
    return plan


def subjects(plan, receipt, qualification, *, all_archives=False):
    """Reconstruct every authorized signing subject from the original audit, including all six RIDs."""
    c.closed(receipt, "schemaVersion source runId inputs platforms")
    platforms = receipt["platforms"]
    c.require(receipt["schemaVersion"] == 1 and receipt["source"] == plan["artifactSourceCommit"]
              and receipt["runId"] == plan["runId"] and set(platforms) == set(packages.RIDS),
              "Wrong native SDK qualification source, run or platforms")
    crate, cmake, tool = plan["packages"]
    crate_name = crate["archives"]["any"]
    inputs = receipt["inputs"]
    expected_inputs = {crate_name, "view.css", "view.mjs"}
    for row in dependencies(plan["packages"]):
        if row["kind"] == "crate":
            expected_inputs.add("crate-source.json")
        else:
            expected_inputs.update(row["archives"].values())
    c.require(inputs.keys() == expected_inputs, "Unexpected shared native SDK inputs")
    for value in inputs.values():
        c.sha(value)
    shared = dict(schemaVersion=1, source=receipt["source"], runId=receipt["runId"], files=inputs)
    checksum = c.digest(c.canonical(shared) + b"\n")
    crate_sha = c.sha(inputs[crate_name])
    files = {PLAN: c.digest(c.canonical(plan) + b"\n"), QUALIFICATION: c.sha(qualification)}
    if crate["selected"] or all_archives:
        files[crate_name] = crate_sha
    for rid, record in platforms.items():
        c.closed(record, "schemaVersion source runId rid inputs hashes host attempt rust signed packages")
        hashes = record["hashes"]
        c.closed(hashes, "crate sdk tool distribution starters")
        c.require(record["schemaVersion"] == 1 and record["inputs"] == checksum
                  and record["rid"] == rid and record["source"] == receipt["source"]
                  and record["runId"] == receipt["runId"] and hashes["crate"] == crate_sha
                  and hashes["sdk"] == inputs.get(cmake["archives"][rid], hashes["sdk"])
                  and set(record["host"]) == set(record["packages"]) == {"rust", "c", "cpp"},
                  "Missing or foreign Host qualification")
        c.number(record["attempt"])
        for name in ("tool", "starters", "distribution", "sdk"):
            c.sha(hashes[name])
        if cmake["selected"] or all_archives:
            files[cmake["archives"][rid]] = hashes["sdk"]
        if tool["selected"] or all_archives:
            files[tool["archives"][rid]] = hashes["distribution"]
        c.require(record["signed"] is (tool["selected"] and rid in SIGNED), "Unexpected native tool signing state")
    for field in ("host", "packages"):
        c.require(len({c.sha(sha) for record in platforms.values() for sha in record[field].values()}) == 18,
                  "Repeated native SDK installation evidence")
    for name in ("tool", "starters", "distribution", "sdk"):
        c.require(len({record["hashes"][name] for record in platforms.values()}) == len(packages.RIDS),
                  "Repeated native platform distribution: " + name)
    return files


def digest(path):
    return assets.file_identity(path)[1][7:]


def signing_inputs(plan, directory, qualification):
    path = directory / QUALIFICATION
    c.require(digest(path) == c.sha(qualification), "Native SDK qualification checksum changed")
    receipt = c.decode(c.read(path))
    tested = subjects(plan, receipt, qualification, all_archives=True)
    c.require({p.name for p in directory.iterdir()} == tested.keys() - {PLAN},
              "Expected the thirteen audited native SDK downloads")
    for name, sha in tested.items():
        if name != PLAN:
            c.require(digest(directory / name) == sha, "Changed native SDK publication input: " + name)
    c.write_new(directory / PLAN, plan)
    return subjects(plan, receipt, qualification)


def verify_bundle(directory, plan, expected):
    """Verify one Sigstore envelope and require its complete, exact set of named subjects."""
    source = plan["artifactSourceCommit"]
    command = ["gh", "attestation", "verify", str(directory / PLAN), "--repo", c.REPOSITORY,
               "--bundle", str(directory / BUNDLE), "--deny-self-hosted-runners", "--source-ref", "refs/heads/main",
               "--source-digest", source, "--signer-digest", source, "--signer-workflow", c.REPOSITORY + "/" + c.SDK_WORKFLOW,
               "--format", "json"]
    verified = c.decode(read_retry.command(command, "Native SDK provenance", timeout=90))
    c.require(len(verified) == 1, "Expected exactly one native SDK signing statement")
    statement = verified[0]["verificationResult"]["statement"]
    predicate = statement["predicate"]
    invocation = predicate["runDetails"]["metadata"]["invocationId"]
    run, _, attempt = invocation.rpartition("/attempts/")
    c.require(statement["predicateType"] == "https://slsa.dev/provenance/v1"
              and predicate["buildDefinition"]["buildType"] == "https://actions.github.io/buildtypes/workflow/v1"
              and run == f"https://github.com/{c.REPOSITORY}/actions/runs/{plan['runId']}" and c.number(attempt),
              "Unexpected native SDK attestation run")
    subjects = statement["subject"]
    c.require(len(subjects) == len(expected)
              and {item["name"]: item["digest"] for item in subjects} == {k: {"sha256": v} for k, v in expected.items()},
              "Signed native SDK inventory differs from the tested downloads")


def verify_release(row, directory, info, *, plan=None):
    files = assets.local_files(directory)
    c.require(set(files) == inventory(row), "Unexpected native SDK release assets")
    stored = c.decode(c.read(files[PLAN]))
    source = c.sha(stored["artifactSourceCommit"], 40)
    c.require(info["tag_name"] == row["tag"] and info["target_commitish"] == source and info["prerelease"] is False
              and (plan is None or plan == stored) and dict(row, selected=True) in sdk.selected(stored),
              "Native SDK tag, source or plan differs")
    c.remote_tag(row["tag"], source)
    expected = subjects(stored, c.decode(c.read(files[QUALIFICATION])), digest(files[QUALIFICATION]))
    verify_bundle(directory, stored, expected)
    for name in (PLAN, QUALIFICATION, *row["archives"].values()):
        c.require(digest(files[name]) == expected[name], "Retained bytes differ from the qualified SDK: " + name)
    assets.verify_evidence(files, info["id"], c.REPOSITORY, row["tag"], source, stored["runId"])
    return stored


def download(row, folder, *, plan=None, public=False):
    store = sdk.store_for(row)
    release = store.resolve()
    c.require(release is not None, "Missing native SDK release: " + row["tag"])
    info = store.get(release["id"], draft=False if public else None)
    c.require({a["name"] for a in info["assets"]} == inventory(row), "Native SDK release inventory differs")
    folder.mkdir(parents=True, exist_ok=True)
    for item in info["assets"]:
        store.download(item, folder / item["name"])
    original = verify_release(row, folder, info, plan=plan)
    return info, original


def fetch_dependencies(plan, destination):
    for row in dependencies(plan["packages"]):
        with tempfile.TemporaryDirectory() as work:
            folder = Path(work)
            _, previous = download(row, folder, public=True)
            destination.mkdir(exist_ok=True, parents=True)
            if row["kind"] == "crate":
                archive = folder / row["archives"]["any"]
                crate_registry.verify(row["version"], digest(archive), require_owner=False)
                c.write_new(destination / "crate-source.json", previous["artifactSourceCommit"])
            for name in row["archives"].values():
                shutil.copyfile(folder / name, destination / name)


def original_bundle(plan, target, expected):
    # A previous attempt can have uploaded an attestation before losing the response.
    # Reuse identical, verified bytes across all three drafts.
    for row in sdk.selected(plan):
        store = sdk.store_for(row)
        old = store.resolve()
        if not old:
            continue
        info = store.get(old["id"])
        c.require(info["target_commitish"] == plan["artifactSourceCommit"]
                  and {a["name"] for a in info["assets"]} <= inventory(row), "Conflicting native SDK draft")
        for item in info["assets"]:
            name = item["name"]
            if name in expected:
                c.require(item["digest"] == "sha256:" + expected[name], "Immutable native SDK asset changed: " + name)
            if name == BUNDLE:
                store.download(item, target / BUNDLE)
    if (target / BUNDLE).exists():
        verify_bundle(target, plan, expected)
        return True
    return False


def stage(plan, tested, retained):
    receipt = tested / QUALIFICATION
    expected = subjects(plan, c.decode(c.read(receipt)), digest(receipt))
    verify_bundle(tested, plan, expected)
    for name, sha in expected.items():
        c.require(digest(tested / name) == sha, "Changed signed native SDK input: " + name)
    source = plan["artifactSourceCommit"]
    for row in sdk.selected(plan):
        store = sdk.store_for(row)
        folder = sdk.release_directory(retained, row)
        folder.mkdir(parents=True)
        for name in (*RECEIPTS, *row["archives"].values()):
            shutil.copyfile(tested / name, folder / name)
        sdk.retain(store, row, source, folder, PLAN)
        info = store.resolve()
        verify_release(row, folder, info, plan=plan)
        store.verify(info["id"], assets.local_files(folder))


def recover(plan, retained):
    for row in sdk.selected(plan):
        download(row, sdk.release_directory(retained, row), plan=plan)


def crate_input(plan, retained):
    row, = sdk.selected(plan, "crate")
    folder = sdk.release_directory(retained, row)
    archive = folder / row["archives"]["any"]
    proof = c.decode(c.read(folder / QUALIFICATION))
    sha = c.sha(proof["inputs"][archive.name])
    c.require(digest(archive) == sha, "The retained crate differs from the signed qualification")
    return archive, row["version"], sha


def authorize(plan, retained):
    if not sdk.selected(plan, "crate"):
        return "none"
    archive, version, checksum = crate_input(plan, retained)
    crate_registry.upload_body(c.read(archive, crate_registry.LIMIT), version, plan["artifactSourceCommit"])
    return crate_registry.channel(version, checksum, bootstrap=plan["bootstrap"]
                                  and os.environ["GITHUB_EVENT_NAME"] == "workflow_dispatch")


def finalize(plan, retained):
    # Re-read every staged stream before changing the first one. A resumed
    # promotion never rebuilds or signs anything and can verify already public streams.
    recover(plan, retained)
    if sdk.selected(plan, "crate"):
        _, version, checksum = crate_input(plan, retained)
        crate_registry.verify(version, checksum)
    for row in dependencies(plan["packages"]):
        # A generator-only release still depends on the exact immutable SDKs consumed.
        with tempfile.TemporaryDirectory() as work:
            folder = Path(work)
            download(row, folder, public=True)
            tool = sdk.selected(plan)[-1]
            receipt = c.decode(c.read(sdk.release_directory(retained, tool) / QUALIFICATION))
            for rid, name in row["archives"].items():
                if row["kind"] == "crate":
                    sha = receipt["inputs"][name]
                    crate_registry.verify(row["version"], sha)
                else:
                    sha = receipt["platforms"][rid]["hashes"]["sdk"]
                c.require(digest(folder / name) == sha, "Published dependency changed since qualification")
    for row in sdk.selected(plan):
        store = sdk.store_for(row)
        folder = sdk.release_directory(retained, row)
        files = assets.local_files(folder)
        info = store.resolve()
        verify_release(row, folder, info, plan=plan)
        before = store.verify(info["id"], files)
        if before["draft"]:
            c.require(before["target_commitish"] == plan["artifactSourceCommit"] and before["prerelease"] is False,
                      "Native SDK draft changed before promotion")
            try:
                store.api("releases/" + str(info["id"]), "PATCH", dict(draft=False, make_latest="false"))
            except (ValueError, subprocess.TimeoutExpired):
                pass  # Resolve an uncertain response with verified public downloads.
        public = store.verify(info["id"], files, draft=False)
        verify_release(row, folder, public, plan=plan)
        print("Verified public release:", row["tag"], flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("dependencies", "prepare", "stage", "recover", "authorize", "publish", "finalize"))
    action = parser.parse_args().action
    plan = load(retained=action in ("recover", "authorize", "publish", "finalize"))
    tested = OUT / "tested"
    retained = OUT / "retained"
    if action == "dependencies":
        fetch_dependencies(plan, OUT / "dependencies")
    elif action == "prepare":
        expected = signing_inputs(plan, tested, os.environ["SDK_QUALIFICATION_SHA256"])
        (OUT / "subjects.txt").write_bytes("".join(f"{sha}  {name}\n" for name, sha in sorted(expected.items())).encode())
        emit({"reuse": original_bundle(plan, tested, expected)})
    elif action == "stage":
        if not (tested / BUNDLE).exists():
            shutil.copyfile(os.environ["SDK_BUNDLE"], tested / BUNDLE)
        stage(plan, tested, retained)
    elif action == "recover":
        recover(plan, retained)
    elif action == "authorize":
        emit({"credential": authorize(plan, retained)})
    elif action == "publish":
        credential = os.environ["SDK_CRATE_AUTHORITY"]
        c.require(credential in ("trusted", "bootstrap") and (credential != "bootstrap" or
                  plan["bootstrap"] and os.environ["GITHUB_EVENT_NAME"] == "workflow_dispatch"),
                  "Unexpected Rust publication authority")
        crate_registry.publish(*crate_input(plan, retained), plan["artifactSourceCommit"], credential)
    elif action == "finalize":
        finalize(plan, retained)


if __name__ == "__main__":
    main()
