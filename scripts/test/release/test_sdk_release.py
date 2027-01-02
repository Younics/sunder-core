"""Project-version selection and retained-byte publication; no remote writes."""
import copy
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
from urllib.error import HTTPError
from urllib.parse import unquote
import zipfile

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "release"))
import package_metadata as metadata
import sdk_release as sdk
from test_github_release import MemoryRelease

SOURCE = "a" * 40


class PackageReleaseTests(unittest.TestCase):
    def setUp(self):
        self.packages = metadata.packages()
        self.addCleanup(patch.stopall)

    def history(self, versions):
        def get(url):
            return dict(versions=versions) if "nuget.org" in url else dict(name=unquote(url.rsplit("/", 1)[1]), versions=dict.fromkeys(versions, {}))
        return get

    def test_never_published_newer_equal_and_lower_versions(self):
        packages = [dict(package, version="1.0.0") for package in self.packages]
        for published, expected in ((None, True), (["0.9.0"], True), (["1.0.0"], False), (["1.10.0"], False)):
            with self.subTest(published=published):
                get = (lambda _: None) if published is None else self.history(published)
                plan = sdk.select(packages, SOURCE, [], get)
                self.assertTrue(all(row["selected"] is expected for row in plan["packages"]))

    def test_independent_versions_and_mixed_registry_selection(self):
        for candidate in ("Sunder.Sdk", "Sunder.Package.Build"):
            with self.subTest(candidate=candidate):
                packages = {row["name"]: dict(row) for row in self.packages}
                published = {name.lower(): row["version"] for name, row in packages.items()}
                for name, authored, latest in ((candidate, "4.2.0", "4.1.0"), ("Sunder.Sdk.Worker", "3.4.0", "3.5.0")):
                    row = packages[name]
                    row.update(version=authored, tag=row["tag"].split("/v", 1)[0] + "/v" + authored,
                               archive=metadata.archive_name(row["kind"], name, authored))
                    published[name.lower()] = latest

                def get(url):
                    name = url.split("/")[-2] if "nuget.org" in url else unquote(url.rsplit("/", 1)[1])
                    return self.history([published[name.lower()]])(url)

                # Select the newer package without a previous GitHub cohort.
                plan = sdk.select(list(packages.values()), SOURCE, [], get)
                self.assertEqual([candidate], [row["name"] for row in sdk.selected(plan)])
                self.assertEqual([candidate], [row["name"] for row in sdk.selected(plan, "nuget")])
                self.assertEqual([], sdk.selected(plan, "npm"))

    def test_historical_combined_releases_are_recognized_by_package_assets(self):
        owner = next(row for row in self.packages if row["name"] == "Sunder.Sdk")
        all_names = {row["name"] for row in self.packages}
        for draft in (False, True):
            with self.subTest(draft=draft):
                old = dict(tag_name="sdk/v3.0.0", draft=draft, assets=[dict(name=owner["archive"])])
                plan = sdk.select(self.packages, SOURCE, [old], lambda _: None)
                expected = all_names if draft else all_names - {owner["name"]}
                self.assertEqual(expected, {row["name"] for row in sdk.selected(plan)})

    def test_semver_is_not_lexical_or_a_mutable_channel(self):
        versions = ["1.1.0-2", "1.1.0-10", "1.1.0-alpha", "1.1.0-alpha.1", "1.1.0", "1.2.0", "1.10.0"]
        self.assertEqual(versions, sorted(reversed(versions), key=metadata.version_key))
        self.assertEqual(metadata.version_key("1.1.0"), metadata.version_key("1.1.0+other"))
        self.assertGreater(metadata.version_key("1.1.0.1", True), metadata.version_key("1.1.0", True))
        for bad in ("01.1.0", "1.1.0-01", "1.1.0-", "missing"):
            with self.subTest(bad=bad), self.assertRaises(ValueError): metadata.version_key(bad)

    def test_registry_failures_are_not_missing_publications(self):
        for code in (401, 403, 404, 429, 503):
            with self.subTest(code=code), patch.object(sdk, "build_opener") as opener:
                error = HTTPError("url", code, "fixture", {}, io.BytesIO())
                self.addCleanup(error.close)
                opener.return_value.open.side_effect = error
                if code == 404: self.assertIsNone(sdk.registry_json("https://registry.npmjs.org/test"))
                else:
                    with self.assertRaisesRegex(ValueError, str(code)): sdk.registry_json("https://registry.npmjs.org/test")
        for malformed in ({}, {"versions": []}):
            with self.assertRaises(ValueError): sdk.package_history("nuget", "Sunder.Sdk", "1.1.0", lambda _: malformed)

    def test_metadata_evaluation_does_not_receive_publication_credentials(self):
        def evaluate(command, **kwargs):
            self.assertFalse({"GH_TOKEN", "GITHUB_TOKEN", "NODE_AUTH_TOKEN", "NUGET_API_KEY"} & kwargs["env"].keys())
            project = next(row for row in self.packages if row["project"] == command[2])
            return json.dumps(dict(Properties=dict(PackageId=project["name"], PackageVersion=project["version"]))).encode()
        with patch.dict(os.environ, GH_TOKEN="secret", NODE_AUTH_TOKEN="secret"), patch.object(metadata.subprocess, "check_output", side_effect=evaluate):
            self.assertEqual(self.packages, metadata.packages(evaluate=True))

    def test_plan_cannot_substitute_a_project_version(self):
        plan = sdk.select(self.packages, SOURCE, [], lambda _: None)
        with tempfile.TemporaryDirectory() as temporary:
            path = Path(temporary) / sdk.PLAN
            path.write_bytes(sdk.c.canonical(plan))
            self.assertEqual(plan, sdk.load(path))
            plan["packages"][0]["version"] = "99.0.0"
            path.write_bytes(sdk.c.canonical(plan))
            with self.assertRaisesRegex(ValueError, "project metadata"): sdk.load(path)

    def test_mixed_template_feed_keeps_independent_versions_and_exact_published_sdk_closure(self):
        def archive(name, version, dependency=""):
            output = io.BytesIO()
            with zipfile.ZipFile(output, "w") as package:
                package.writestr(name + ".nuspec", f'<package><metadata><id>{name}</id><version>{version}</version>{dependency}</metadata></package>')
            return output.getvalue()
        sdk_row = dict(kind="nuget", name="Sunder.Sdk", version="3.0.0", archive="Sunder.Sdk.3.0.0.nupkg", selected=True)
        worker_row = dict(kind="nuget", name="Sunder.Sdk.Worker", version="0.9.0", archive="Sunder.Sdk.Worker.0.9.0.nupkg", selected=False)
        plan = dict(packages=[sdk_row, worker_row])
        original = copy.deepcopy(plan)
        worker = archive("Sunder.Sdk.Worker", "2.0.0", '<dependencies><dependency id="Sunder.Sdk" version="[1.5.0]" /></dependencies>')
        def response(url, **kwargs):
            data = worker if "sunder.sdk.worker" in url else archive("Sunder.Sdk", "1.5.0")
            value = io.BytesIO(data)
            value.status = 200
            value.headers = {"Content-Length": str(len(data))}
            return value
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary); candidate = root / "candidate"; candidate.mkdir()
            (candidate / sdk_row["archive"]).write_bytes(archive("Sunder.Sdk", "3.0.0"))
            with patch.object(sdk, "registry_json", return_value=dict(versions=["2.0.0"])), patch.object(sdk, "build_opener") as opener:
                opener.return_value.open.side_effect = response
                sdk.feed(plan, candidate, root / "feed")
            self.assertEqual(original, plan)
            self.assertEqual({"Sunder.Sdk.3.0.0.nupkg", "Sunder.Sdk.Worker.2.0.0.nupkg", "Sunder.Sdk.1.5.0.nupkg", "test-feed.json"},
                             {path.name for path in (root / "feed").iterdir()})
            self.assertEqual(["3.0.0", "2.0.0"], [row["version"] for row in sdk.c.decode((root / "feed/test-feed.json").read_bytes())["packages"]])

    def test_template_feed_retains_packed_project_pins_without_replacing_candidates(self):
        build, worker, template = "Sunder.Package.Build", "Sunder.Sdk.Worker", "Sunder.Package.Templates"
        primary = [
            dict(kind="nuget", name=name, version=version, archive=metadata.archive_name("nuget", name, version), selected=selected)
            for name, version, selected in ((build, "4.2.0", True), (worker, "3.5.0", True), (template, "6.0.0", False))
        ]
        template_files = {
            "authors/.template.config/template.json": "{}",
            "authors/Package.csproj": f'<Project Sdk="Other.Sdk;{build}/4.1.0"><Import Project="Feature.props" /></Project>',
            "authors/Feature.props": f'<Project><ItemGroup><PackageReference Include="{worker}" Version="[3.4.0]" /></ItemGroup></Project>',
            "unrelated/Example.csproj": f'<Project Sdk="{build}/9.0.0" />',
        }

        def write_package(path, name, version):
            with zipfile.ZipFile(path, "w") as package:
                package.writestr(name + ".nuspec", f'<package><metadata><id>{name}</id><version>{version}</version></metadata></package>')
                if name == template:
                    for member, text in template_files.items():
                        package.writestr(member, text)
                if name == build and version == "4.1.0":
                    package.writestr("Sdk/Sdk.props", """<Project><PropertyGroup>
                        <_SunderDefaultWorkerVersion>3.3.0</_SunderDefaultWorkerVersion>
                        <_SunderDefaultAvaloniaVersion>1.8.0</_SunderDefaultAvaloniaVersion>
                        <_SunderDefaultStacksVersion>1.9.0</_SunderDefaultStacksVersion>
                    </PropertyGroup></Project>""")

        def download(row, directory):
            write_package(directory / row["archive"], row["name"], row["version"])

        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            candidate, feed = root / "candidates", root / "feed"
            candidate.mkdir()
            for row in primary[:-1]:
                write_package(candidate / row["archive"], row["name"], row["version"])
            candidate_bytes = {path.name: path.read_bytes() for path in candidate.iterdir()}
            plan = dict(packages=primary)
            original = copy.deepcopy(plan)
            with patch.object(sdk, "package_history", return_value={"present": True}), \
                 patch.object(sdk, "download_dependency", side_effect=download) as fetched:
                sdk.feed(plan, candidate, feed)
            self.assertEqual({(template, "6.0.0"), (build, "4.1.0"), (worker, "3.4.0"), (worker, "3.3.0"),
                              ("Sunder.Sdk.Avalonia", "1.8.0"), ("Sunder.Sdk.Stacks", "1.9.0")},
                             {(call.args[0]["name"], call.args[0]["version"]) for call in fetched.call_args_list})
            self.assertEqual(original, plan)
            self.assertEqual(candidate_bytes, {name: (feed / name).read_bytes() for name in candidate_bytes})
            with zipfile.ZipFile(feed / primary[-1]["archive"]) as package:
                for member, text in template_files.items():
                    self.assertEqual(text.encode(), package.read(member))
            records = sdk.c.decode((feed / "test-feed.json").read_bytes())["packages"]
            self.assertEqual([(row["name"], row["version"]) for row in primary],
                             [(row["name"], row["version"]) for row in records])
            self.assertFalse(any("retainedLegacyStarter" in row or "retainedContract" in row for row in records))

            creator = "@younics/create-sunder-package"
            for selected, template_version, creator_version in (
                    (True, "1.5.0", "1.4.0"), (False, "1.5.0", "1.4.0"), (True, "1.6.0", "1.5.0"),
                    (False, "1.6.0", "1.5.0"), (False, "1.7.0", "1.6.0")):
                with self.subTest(candidate=selected, template=template_version, creator=creator_version):
                    rows = [dict(kind=kind, name=name, version=version, archive=metadata.archive_name(kind, name, version), selected=selected)
                            for kind, name, version in (("nuget", template, template_version), ("npm", creator, creator_version))]
                    for row in rows:
                        write_package(candidate / row["archive"], row["name"], row["version"])
                    output = root / f"{selected}-{template_version}"
                    with patch.object(sdk, "package_history", return_value={"present": True}), \
                         patch.object(sdk, "download_dependency", side_effect=download):
                        sdk.feed(dict(packages=rows), candidate, output)
                    for row in sdk.c.decode((output / "test-feed.json").read_bytes())["packages"]:
                        old_preset = row["version"] == ("1.4.0" if row["name"] == creator else "1.5.0")
                        self.assertEqual(not selected and old_preset, row.get("retainedLegacyStarter", False))
                        old_contract = "sample" if row["name"] == template else "messages"
                        self.assertEqual(None if selected or template_version == "1.7.0" else old_contract, row.get("retainedContract"))

    def test_protected_main_source_is_automatic_not_an_approval_variable(self):
        plan = sdk.select(self.packages, SOURCE, [], lambda _: None)
        env = dict(GITHUB_REPOSITORY=sdk.c.REPOSITORY, GITHUB_REF="refs/heads/main", GITHUB_EVENT_NAME="push",
            GITHUB_REF_PROTECTED="true", GITHUB_SHA=SOURCE, GITHUB_WORKFLOW_SHA=SOURCE,
            GITHUB_WORKFLOW_REF=f"{sdk.c.REPOSITORY}/{sdk.c.SDK_WORKFLOW}@refs/heads/main")
        with patch.dict(os.environ, env, clear=True), patch.object(sdk.c, "command", side_effect=lambda *args, **kwargs: SOURCE.encode() if args[1] == "rev-parse" else b""):
            sdk.source_guard(plan)
            for name, value in (("GITHUB_REF", "refs/pull/1/merge"), ("GITHUB_WORKFLOW_SHA", "b" * 40), ("GITHUB_REF_PROTECTED", "false")):
                for retained in (False, True):
                    with self.subTest(name=name, retained=retained), patch.dict(os.environ, {name: value}), self.assertRaises(ValueError):
                        sdk.source_guard(plan, retained=retained)

    def test_later_workflow_can_only_recover_retained_artifacts_from_its_ancestor(self):
        plan = sdk.select(self.packages, SOURCE, [], lambda _: None)
        current = "b" * 40
        env = dict(GITHUB_REPOSITORY=sdk.c.REPOSITORY, GITHUB_REF="refs/heads/main", GITHUB_EVENT_NAME="push",
            GITHUB_REF_PROTECTED="true", GITHUB_SHA=current, GITHUB_WORKFLOW_SHA=current,
            GITHUB_WORKFLOW_REF=f"{sdk.c.REPOSITORY}/{sdk.c.SDK_WORKFLOW}@refs/heads/main")
        def command(*args, **kwargs):
            return current.encode() if args[1] == "rev-parse" else b""
        with patch.dict(os.environ, env, clear=True), patch.object(sdk.c, "command", side_effect=command) as git:
            with self.assertRaisesRegex(ValueError, "New package artifacts"):
                sdk.source_guard(plan)
            sdk.source_guard(plan, retained=True)
            git.assert_called_with("git", "merge-base", "--is-ancestor", SOURCE, current, cwd=sdk.ROOT)
            def nonancestor(*args, **kwargs):
                if args[1] == "merge-base": raise subprocess.CalledProcessError(1, args)
                return command(*args, **kwargs)
            git.side_effect = nonancestor
            with self.assertRaisesRegex(ValueError, "must be an ancestor"):
                sdk.source_guard(plan, retained=True)

    def test_subset_stage_download_publish_and_finalize_preserve_exact_tested_bytes(self):
        plan = sdk.select(self.packages, SOURCE, [], self.history(["1.1.0"]))
        for row in plan["packages"]:
            row["selected"] = row["name"] in ("Sunder.Sdk.Worker", "@younics/sunder-package-tool")
        stores = {}
        for row in sdk.selected(plan):
            store = MemoryRelease()
            store.tag = store.value["tag_name"] = row["tag"]
            stores[row["name"]] = store
        def evidence(command, **kwargs):
            script_index = command.index(str(sdk.ROOT / "scripts/release/generate-release-evidence.sh"))
            folder = Path(command[script_index + 1])
            store = next(store for row in sdk.selected(plan) for store in [stores[row["name"]]] if (folder / row["archive"]).exists())
            records = [dict(path=path.name, size=path.stat().st_size, sha256=sdk.c.digest(path.read_bytes())) for path in sorted(folder.iterdir())]
            invocation = dict(repository=sdk.c.REPOSITORY, releaseId=12, sha=SOURCE, ref="refs/heads/main", refName="main", runId="123", runAttempt="1",
                workflowRef=f"{sdk.c.REPOSITORY}/{sdk.c.SDK_WORKFLOW}@refs/heads/main")
            (folder / "release-provenance.json").write_bytes(sdk.c.canonical(dict(schemaVersion=1, buildType="https://sunderapp.io/provenance/github-actions/v1",
                invocation=invocation, sources=[dict(name="sunder-core", sha=SOURCE)], artifacts=records)))
            (folder / "SHA256SUMS").write_text("".join(f"{item['sha256']}  {item['path']}\n" for item in records))
            (folder / "toolchain.txt").write_text("tested toolchain")
            (folder / "release-sbom.spdx.json").write_bytes(sdk.c.canonical(dict(spdxVersion="SPDX-2.3", dataLicense="CC0-1.0",
                files=[dict(fileName="./" + item["path"], checksums=[dict(algorithm="SHA256", checksumValue=item["sha256"])]) for item in records])))
        def upload(store, release_id, paths):
            for path in paths:
                existing = [item for item in store.value["assets"] if item["name"] == path.name]
                if not existing: store.add(path, path.read_bytes())
                elif store.bytes[existing[0]["id"]] != path.read_bytes(): raise ValueError("Immutable conflict")
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            candidate = root / "candidate"; candidate.mkdir()
            for row in sdk.selected(plan): (candidate / row["archive"]).write_bytes((row["name"] + " tested bytes").encode())
            with patch.object(sdk, "source_guard"), patch.object(sdk.c, "remote_tag"), \
                 patch.object(sdk, "store_for", side_effect=lambda row: stores[row["name"]]), \
                 patch.object(MemoryRelease, "upload", upload), patch.object(sdk.subprocess, "run", side_effect=evidence):
                sdk.stage(plan, candidate, root / "staged")
            original = {name: copy.deepcopy(store.bytes) for name, store in stores.items()}
            # A publishing-tool fix on later main consumes the complete original plan;
            # it must not select/repack current-source replacements under these tags.
            with patch.dict(os.environ, GITHUB_SHA="b" * 40, GITHUB_OUTPUT=str(root / "outputs")), \
                 patch.object(sdk, "source_guard") as guard, patch.object(metadata, "packages", return_value=self.packages), \
                 patch.object(sdk, "store_for", return_value=next(iter(stores.values()))), \
                 patch.object(sdk, "github_releases", return_value=[copy.deepcopy(store.value) for store in stores.values()]), \
                 patch.object(sdk.assets, "GitHubRelease", side_effect=lambda repository, tag: next(store for store in stores.values() if store.tag == tag)), \
                 patch.object(sdk, "select", side_effect=AssertionError("Recovery must not reselect current-source candidates")):
                sdk.prepare(root / sdk.PLAN)
                self.assertEqual(plan, sdk.load(root / sdk.PLAN))
                guard.assert_called_once_with(plan, retained=True)
                self.assertIn("recover=true", (root / "outputs").read_text())
            with patch.object(sdk, "source_guard"), patch.object(sdk.c, "remote_tag"), \
                 patch.object(sdk, "store_for", side_effect=lambda row: stores[row["name"]]), patch.object(sdk.subprocess, "run") as publish, \
                 patch.object(sdk, "registry_json", side_effect=AssertionError("Finalization must not query registries")):
                sdk.download(plan, root / "recovered")
                sdk.publish(plan, root / "recovered", "npm")
                row = next(row for row in sdk.selected(plan, "npm"))
                folder = sdk.release_directory(root / "recovered", row)
                self.assertEqual(sdk.bash_runtime.command(sdk.ROOT / "scripts/release/publish-sdk.sh", "npm", row["name"],
                    row["version"], folder / row["archive"], SOURCE), publish.call_args.args[0])
                sdk.finalize(plan, root / "recovered")
                sdk.finalize(plan, root / "recovered")
                sdk.publish(plan, root / "recovered", "npm")
                sdk.publish(plan, root / "recovered", "nuget")
                publish.assert_called_once()
                self.assertTrue(all(not store.value["draft"] for store in stores.values()))
                self.assertEqual(original, {name: store.bytes for name, store in stores.items()})

    def test_recovery_rejects_incomplete_or_mixed_source_staging_before_publication(self):
        plan = sdk.select(self.packages, SOURCE, [], lambda _: None)
        for corruption in ("missing archive", "different source", "conflicting plan"):
            with self.subTest(corruption=corruption), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                releases = [dict(tag_name=row["tag"], target_commitish=SOURCE, draft=True,
                    assets=[dict(name=name) for name in (row["archive"], sdk.PLAN, *sdk.assets.EVIDENCE)]) for row in self.packages]
                retained = copy.deepcopy(plan)
                if corruption == "missing archive": releases[-1]["assets"] = [dict(name=sdk.PLAN)]
                if corruption == "different source": releases[-1]["target_commitish"] = "c" * 40
                if corruption == "conflicting plan": retained["packages"][-1]["selected"] = False
                def download(item, path): path.write_bytes(sdk.c.canonical(retained))
                with patch.dict(os.environ, GITHUB_SHA="b" * 40), patch.object(sdk, "source_guard"), \
                     patch.object(metadata, "packages", return_value=self.packages), \
                     patch.object(sdk, "github_releases", return_value=releases), \
                     patch.object(sdk.assets.GitHubRelease, "download", side_effect=download), \
                     self.assertRaisesRegex(ValueError, "Staging was interrupted|Conflicting unfinished"):
                    sdk.prepare(root / sdk.PLAN)


if __name__ == "__main__":
    unittest.main()
