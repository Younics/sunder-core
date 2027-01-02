"""Version-first scheduling and event boundaries without builds or remote writes."""
import json
import os
from pathlib import Path, PurePosixPath
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "release"))
import select_releases as selection

SOURCE, BASE = "a" * 40, "b" * 40


class ReleaseSelectionTests(unittest.TestCase):
    def setUp(self):
        self.rows = [dict(row, selected=False, latest=row["version"]) for row in selection.packages.packages()]
        self.distributions = selection.packages.native_packages()
        # Event fixtures use inert roots and unrelated baselines. Native version
        # comparisons have their own fixtures; hold these projects unchanged here.
        versions = patch.object(selection.packages, "native_packages", return_value=self.distributions)
        versions.start()
        self.addCleanup(versions.stop)

    def candidates(self, *names):
        return [dict(row, selected=row["name"] in names) for row in self.rows]

    def test_automatic_workflow_paths_cover_every_authored_version(self):
        workflow = (selection.ROOT / ".github/workflows/sunder-sdk-release.yml").read_text()
        paths = workflow.split("    paths: &version-files\n")[1].split("  pull_request:\n    paths: *version-files\n")[0]
        patterns = [line.removeprefix("      - ") for line in paths.splitlines()]
        inputs = [selection.packages.INVENTORY, "languages/csharp/dotnet/host/BundledHostVersion.props",
                  *selection.native.PROJECTS.values()]
        inputs.extend(row["project"] + ("/package.json" if row["kind"] == "npm" else "") for row in self.rows)
        inputs.extend(row["project"] for row in self.distributions)
        inputs.append("languages/rust/ffi/Cargo.toml")
        for path in inputs:
            self.assertTrue(any(PurePosixPath(path).match(pattern) for pattern in patterns), path)

    def test_no_new_versions_select_no_tests_platforms_or_packages(self):
        required = selection.requirements(self.rows, [])
        outputs = selection.outputs(required, dict(packages=self.rows), False, [], True)
        for key in ("work", "platform_tests", "consumer_tests", "scenario_tests", "candidate_packages", "app_packages", "binary_packages", "native_sdk"):
            self.assertIs(False, outputs[key], key)
        for key in ("components", "platform", "consumers", "scenarios", "app_matrix", "binary_matrix", "native_matrix", "sdk_matrix"):
            self.assertEqual({"include": []}, outputs[key], key)
        self.assertEqual(0, outputs["selected_count"])

    def test_native_authoring_checks_require_every_host_but_no_registry_or_other_package_matrix(self):
        expected = {"win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-x64", "osx-arm64"}
        for scope in ("native-sdk", "sdk", "all"):
            required = selection.requirements(self.rows, [], scopes=[scope])
            outputs = selection.outputs(required, dict(packages=self.rows), False, [], False)
            self.assertTrue(outputs["native_sdk"])
            self.assertEqual(expected, {row["rid"] for row in outputs["sdk_matrix"]["include"]})
            self.assertFalse(outputs["publish"] or outputs["candidate_packages"] or outputs["selected_count"])
            if scope == "native-sdk":
                self.assertEqual(["repository"], required["components"])
                self.assertFalse(outputs["platform_tests"] or outputs["consumer_tests"] or outputs["scenario_tests"])
        for path in ("languages/rust/src/ui.rs", "languages/cpp/include/sunder.h", "scripts/test/native/panels.mjs",
                     "languages/csharp/dotnet/tools/Sunder.Native.Package/Compiler.cs", "languages/typescript/node/native/view.mjs"):
            self.assertEqual({"native-sdk"}, selection.validation_scope(self.rows, [path]))

    def test_each_native_component_selects_its_dependencies_and_not_sdk_build_shards(self):
        for component, owners, scenarios in (("app", {"app", "host", "cli", "repository"}, []),
                                             ("host", {"host", "repository"}, []),
                                             ("cli", {"cli", "repository"}, ["cli-clients"])):
            with self.subTest(component=component):
                required = selection.requirements(self.rows, [component])
                self.assertEqual(owners, set(required["components"]))
                self.assertEqual(scenarios, required["scenarios"])
                native = [dict(component=component, version="1.0.0", tag=component + "/v1.0.0", action="build", channel="stable")]
                output = selection.outputs(required, dict(packages=self.rows), False, native, True)
                self.assertFalse(any(row["partition"].startswith("package-build") for row in output["platform"]["include"]))
                self.assertEqual(6, len(output["app_matrix" if component == "app" else "binary_matrix"]["include"]))

    def test_package_selection_requires_its_consumers_without_selecting_another_registry(self):
        cases = (("Sunder.Sdk", {"dotnet", "host", "cli", "repository"}),
                 ("Sunder.Sdk.Avalonia", {"dotnet", "host", "cli", "app", "repository"}),
                 ("@younics/sunder-sdk", {"npm", "host", "repository"}))
        for name, owners in cases:
            with self.subTest(name=name):
                rows = self.candidates(name)
                required = selection.requirements(rows, [])
                self.assertEqual(owners, set(required["components"]))
                self.assertEqual(["generated-templates", "interop"], required["scenarios"])
                output = selection.outputs(required, dict(packages=rows), False, [], True)
                self.assertEqual(1, output["selected_count"])
                self.assertEqual((0, 1) if name.startswith("@") else (1, 0), (output["nuget_count"], output["npm_count"]))
                if name.startswith("@"):
                    self.assertFalse(any(row["partition"].startswith("package-build") for row in output["platform"]["include"]))

    def test_mixed_selections_deduplicate_shared_tests_and_recovery_does_not_rebuild_sdk(self):
        rows = self.candidates("Sunder.Sdk")
        required = selection.requirements(rows, ["app", "host", "cli"])
        output = selection.outputs(required, dict(packages=rows), False, [], True)
        self.assertEqual(len(required["components"]), len(set(required["components"])))
        platform = output["platform"]["include"]
        self.assertEqual(len(platform), len({(row["scope"], row["rid"], row["partition"]) for row in platform}))
        self.assertNotIn("cli-clients", required["scenarios"])
        recovered = selection.requirements(rows, ["app"], recover=True)
        self.assertEqual({"app", "host", "cli", "repository"}, set(recovered["components"]))
        self.assertFalse(recovered["candidatePackages"])
        self.assertEqual([], recovered["scenarios"])

    def test_validation_version_comparison_is_per_package_and_tooling_changes_are_explicit(self):
        previous = [{key: value for key, value in row.items() if key not in ("selected", "latest")} for row in self.rows]
        current = [dict(row) for row in previous]
        current[2]["version"] = "2.0.0"
        rows = selection.changed_versions(current, previous)
        self.assertEqual([current[2]["name"]], [row["name"] for row in rows if row["selected"]])
        self.assertFalse(selection.tooling_changed(["README.md", "languages/csharp/dotnet/host/Sunder.App/MainWindow.axaml"]))
        self.assertTrue(selection.tooling_changed([".github/workflows/sunder-sdk-release.yml"]))
        self.assertEqual(["repository"], selection.requirements(self.rows, [], tooling=True)["components"])
        for scope in ("all", "sdk", "host", "cli", "repository"):
            required = selection.requirements(self.rows, [], scopes=[scope])
            self.assertFalse(required["candidatePackages"])
            self.assertNotIn("generated-templates", required["scenarios"])

    def test_push_noop_performs_no_toolchain_evaluation_and_writes_auditable_selection(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary); (root / "artifacts").mkdir()
            event = root / "event.json"; event.write_text(json.dumps(dict(before=BASE)))
            outputs = root / "outputs"
            env = dict(GITHUB_EVENT_NAME="push", GITHUB_SHA=SOURCE, GITHUB_EVENT_PATH=str(event), GITHUB_OUTPUT=str(outputs))
            plan = dict(schemaVersion=1, artifactSourceCommit=SOURCE, packages=self.rows)
            def native(component, version, *_):
                return dict(component=component, version=version, action="skip", reason="Already published")
            with patch.dict(os.environ, env), patch.object(selection, "ROOT", root), \
                 patch.object(selection, "VALIDATION", root / "artifacts/validation-selection.json"), \
                 patch.object(selection.native, "SELECTION", root / "artifacts/native-release-selection.json"), \
                 patch.object(selection.packages, "packages", return_value=self.rows), patch.object(selection.sdk, "source_guard"), \
                 patch.object(selection.sdk, "github_releases", return_value=[]), patch.object(selection.sdk, "prepare", return_value=(plan, False)) as sdk, \
                 patch.object(selection.native, "authored_version", return_value="1.0.0") as version, \
                 patch.object(selection.native, "select", side_effect=native), patch.object(selection.c, "command", return_value=b""), \
                 patch.object(selection.subprocess, "check_output", side_effect=AssertionError("No toolchain execution during selection")):
                selection.select("release", "all")
            self.assertIn("work=false", outputs.read_text())
            self.assertEqual([], json.loads((root / "artifacts/validation-selection.json").read_text())["components"])
            self.assertEqual(3, sum(call.kwargs.get("source") == BASE for call in version.call_args_list))
            sdk.assert_not_called()

    def test_push_selects_only_increases_in_this_merge_even_if_an_unchanged_version_is_unpublished(self):
        current = [dict(row) for row in self.rows]
        current[0]["version"] = "9.0.0"
        current[1]["version"] = "0.1.0"
        def version(component, **options):
            return "2.0.0" if component == "app" and not options else "1.0.0"
        with patch.object(selection.packages, "packages", return_value=self.rows), \
             patch.object(selection.native, "authored_version", side_effect=version):
            rows, versions = selection.changes_since(BASE, current)
        self.assertEqual({"app": "2.0.0"}, versions)
        eligible = {row["name"] for row in rows if row["selected"]}
        self.assertEqual({current[0]["name"]}, eligible)
        plan = selection.sdk.select(current, SOURCE, [], lambda _: None, eligible=eligible)
        self.assertEqual([current[0]["name"]], [row["name"] for row in selection.sdk.selected(plan)])

    def test_native_authoring_bootstrap_is_isolated_and_assigns_signers_only_on_protected_release(self):
        for mode in ("validate", "release"):
            with self.subTest(mode=mode), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                out = root / "artifacts"
                out.mkdir()
                event = root / "event.json"
                event.write_text("{}")
                env = dict(GITHUB_EVENT_NAME="workflow_dispatch", GITHUB_SHA=SOURCE, GITHUB_RUN_ID="123",
                           GITHUB_EVENT_PATH=str(event))
                with patch.dict(os.environ, env, clear=True), patch.object(selection, "ROOT", root), \
                        patch.object(selection, "VALIDATION", out / "validation-selection.json"), \
                        patch.object(selection.native, "SELECTION", out / "native-release-selection.json"), \
                        patch.object(selection.packages, "packages", return_value=self.rows), \
                        patch.object(selection.sdk, "source_guard") as guard, \
                        patch.object(selection.sdk, "github_releases", return_value=[]) as releases, \
                        patch.object(selection.authoring.crate_registry, "history", return_value={}) as registry, \
                        patch.object(selection.native, "select", side_effect=AssertionError("Unrelated desktop release")), \
                        patch.object(selection.sdk, "prepare", side_effect=AssertionError("Unrelated developer packages")), \
                        patch.object(selection.metadata, "emit") as emit:
                    selection.select(mode, "native-sdk")
                outputs = emit.call_args.args[0]
                self.assertEqual(0, outputs["selected_count"] + outputs["native_count"])
                self.assertEqual(6, len(outputs["sdk_matrix"]["include"]))
                self.assertTrue(outputs["work"] and outputs["native_sdk"] and not outputs["sdk_recover"])
                for flag in ("sign_tool", "sdk_publication", "publish"):
                    self.assertIs(outputs[flag], mode == "release")
                for call in (guard, releases, registry):
                    self.assertEqual(int(mode == "release"), call.call_count)
                signers = {row["rid"]: row["os"] for row in outputs["signing_matrix"]["include"]}
                plan = out / selection.authoring.PLAN
                if mode == "release":
                    self.assertEqual(set(selection.authoring.SIGNED), set(signers))
                    self.assertEqual(signers["win-x64"], signers["win-arm64"])
                    self.assertTrue(json.loads(plan.read_bytes())["bootstrap"])
                else:
                    self.assertFalse(signers or plan.exists())

    def test_pr_merge_queue_and_explicit_validation_use_read_only_event_selection(self):
        for event, mode, scope in (("pull_request", "validate", "all"), ("merge_group", "validate", "all"),
                                    ("workflow_dispatch", "validate", "all"), ("workflow_dispatch", "validate", "cli")):
            with self.subTest(event=event, scope=scope), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary); (root / "artifacts").mkdir()
                payload = root / "event.json"
                payload.write_text(json.dumps(dict(pull_request=dict(base=dict(sha=BASE)), merge_group=dict(base_sha=BASE))))
                current = [{key: value for key, value in row.items() if key not in ("selected", "latest")} for row in self.rows]
                previous = [dict(row) for row in current]
                previous[0]["version"] = "0.9.0"
                env = dict(GITHUB_EVENT_NAME=event, GITHUB_SHA=SOURCE, GITHUB_EVENT_PATH=str(payload))
                def version(component, **options):
                    return None if options.get("source") and component == "cli" else "1.0.0"
                with patch.dict(os.environ, env, clear=True), patch.object(selection, "ROOT", root), \
                     patch.object(selection, "VALIDATION", root / "artifacts/validation-selection.json"), \
                     patch.object(selection.native, "SELECTION", root / "artifacts/native-release-selection.json"), \
                     patch.object(selection.packages, "packages", side_effect=lambda _, **options: previous if options.get("source") else current), \
                     patch.object(selection.native, "authored_version", side_effect=version), \
                     patch.object(selection.sdk, "prepare", side_effect=AssertionError("Validation cannot prepare publication")), \
                     patch.object(selection.sdk, "github_releases", side_effect=AssertionError("Validation cannot query private drafts")), \
                      patch.object(selection.c, "command", return_value=b"README.md\0"), patch.object(selection.metadata, "emit") as emit:
                    selection.select(mode, scope)
                result = emit.call_args.args[0]
                self.assertFalse(result["publish"])
                self.assertEqual(0, result["selected_count"] + result["native_count"])
                selected = json.loads((root / "artifacts/validation-selection.json").read_text())
                if event in ("pull_request", "merge_group"):
                    self.assertTrue(selected["candidatePackages"])
                    self.assertEqual({"dotnet", "host", "cli", "repository"}, set(selected["components"]))
                    self.assertEqual(BASE, result["compatibility_base"])
                else:
                    self.assertFalse(selected["candidatePackages"])
                    self.assertEqual({"npm", "dotnet", "host", "cli", "app", "repository"} if scope == "all" else {"cli", "repository"},
                                     set(selected["components"]))

    def test_final_summary_rejects_skipped_or_missing_selected_publication(self):
        outputs = dict(work="true", selected_count="1", nuget_count="1", npm_count="0", native_count="1", native_sdk="true",
                       native_build_count="1", app_packages="true", binary_packages="false")
        outputs.update(sdk_publication="true", sign_tool="true")
        required = ("preflight", "validation", "stage", "publish-nuget", "finalize", "prepare-native", "package-app", "publish-native",
                    "sdk-inputs", "sdk-build", "sign-sdk", "sdk-platform", "publish-sdk")
        jobs = {name: dict(result="success") for name in required}
        jobs.update(select=dict(result="success", outputs=outputs), **{"select-checks": dict(result="skipped"), "publish-npm": dict(result="skipped")})
        with patch.object(selection.report, "append"):
            with patch.dict(os.environ, SUNDER_CI_JOB_RESULTS=json.dumps(jobs)):
                selection.summary()
            for name in required:
                for outcome in ("failure", "cancelled", "skipped", "missing"):
                    with self.subTest(job=name, outcome=outcome):
                        changed = dict(jobs, **{name: dict(result=outcome)})
                        if outcome == "missing": del changed[name]
                        with patch.dict(os.environ, SUNDER_CI_JOB_RESULTS=json.dumps(changed)), self.assertRaisesRegex(ValueError, name):
                            selection.summary()

    def test_browser_checks_select_their_consumers_without_selecting_publication(self):
        for path, owners in [
            ("languages/csharp/dotnet/host/Sunder.Browser/BrowserShell.axaml", {"app"}),
            ("languages/csharp/dotnet/host/Sunder.Browser/wwwroot/presentation.html", {"app", "dotnet"}),
            ("scripts/test/browser/run-browser-check.mjs", {"app", "dotnet"}),
        ]:
            with self.subTest(path=path):
                rows = [dict(row, selected=False) for row in self.rows]
                self.assertEqual(owners, selection.validation_scope(rows, [path]))
                self.assertFalse(any(row["selected"] for row in rows))

    def test_pr_and_merge_queue_stop_at_selection_for_equal_or_lower_versions(self):
        for event in ("pull_request", "merge_group"):
            with self.subTest(event=event), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                (root / "artifacts").mkdir()
                payload = root / "event.json"
                payload.write_text(json.dumps(dict(pull_request=dict(base=dict(sha=BASE)), merge_group=dict(base_sha=BASE))))
                current = [dict(row) for row in self.rows]
                current[0]["version"] = "0.1.0"
                def version(component, **options):
                    return "2.0.0" if component == "app" and options.get("source") else "1.0.0"
                with patch.dict(os.environ, dict(GITHUB_EVENT_NAME=event, GITHUB_SHA=SOURCE, GITHUB_EVENT_PATH=str(payload)), clear=True), \
                     patch.object(selection, "ROOT", root), patch.object(selection, "VALIDATION", root / "validation.json"), \
                     patch.object(selection.native, "SELECTION", root / "native.json"), \
                     patch.object(selection.packages, "packages", side_effect=[current, self.rows]), \
                     patch.object(selection.native, "authored_version", side_effect=version), \
                     patch.object(selection.c, "command", side_effect=AssertionError("No path expansion")), \
                     patch.object(selection.metadata, "emit") as emit:
                    selection.select("validate", "all")
                output = emit.call_args.args[0]
                self.assertFalse(output["work"] or output["publish"] or output["candidate_packages"])
                self.assertEqual([], output["platform"]["include"])

    def test_versioned_pr_includes_other_affected_owners_without_selecting_publication(self):
        cases = (("app", "tests/Sunder.App.Integration.Tests/SharedBrowserProcessProbe.cs"),
                 ("app", "host/Sunder.App/MainWindow.axaml"),
                 ("dotnet", "packages/Sunder.Package.Build/Tasks/Build.cs"),
                 ("cli", "host/Sunder.Cli/Program.cs"),
                 ("npm", "../../typescript/node/packages/sdk/src/index.ts"),
                 ("app", "shared/PackageSessionDirectories.cs"),
                 ("app", "host/Sunder.App/Sunder.App.csproj"),
                 ("host", "host/Sunder.Runtime.Host/Services/AppProcessPolicySessions.cs"),
                 ("host", "host/Sunder.Host.Guardian/ExecutionRuntimeProcessGuardian.cs"),
                 ("host", "host/BundledHostVersion.props"),
                 ("host", "tests/Sunder.Runtime.Host.Tests/AppProcessPolicySessionsTests.cs"))
        for event, owner, relative in ((event, owner, path) for event in ("pull_request", "merge_group") for owner, path in cases):
            with self.subTest(event=event, path=relative), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                (root / "artifacts").mkdir()
                payload = root / "event.json"
                payload.write_text(json.dumps(dict(pull_request=dict(base=dict(sha=BASE)), merge_group=dict(base_sha=BASE))))
                path = ("languages/csharp/dotnet/" + relative + "\0").replace("csharp/dotnet/../../", "").encode()
                with patch.dict(os.environ, dict(GITHUB_EVENT_NAME=event, GITHUB_SHA=SOURCE, GITHUB_EVENT_PATH=str(payload)), clear=True), \
                     patch.object(selection, "ROOT", root), patch.object(selection, "VALIDATION", root / "validation.json"), \
                     patch.object(selection.native, "SELECTION", root / "native.json"), \
                     patch.object(selection.packages, "packages", return_value=self.rows), \
                     patch.object(selection.native, "authored_version", side_effect=lambda component, **options:
                                  "1.1.2" if component == "host" and options.get("source") else "1.1.3"), \
                     patch.object(selection.c, "command", return_value=path), patch.object(selection.metadata, "emit") as emit:
                    selection.select("validate", "all")
                output = emit.call_args.args[0]
                self.assertIn(owner, json.loads((root / "validation.json").read_bytes())["components"])
                jobs = output["components" if owner in ("cli", "npm") else "platform"]["include"]
                self.assertEqual({"win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-x64", "osx-arm64"},
                                 {r.get("rid", "linux-x64") for r in jobs if r["scope"] == owner})
                self.assertFalse(output["publish"] or output["native_count"] or output["selected_count"])


if __name__ == "__main__": unittest.main()
