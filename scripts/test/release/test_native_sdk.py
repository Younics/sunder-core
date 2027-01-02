"""Native SDK distribution and handoff failures using only inert fixtures."""
import copy
import os
from pathlib import Path
import plistlib
import shutil
import sys
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "ci"))
import native_sdk as sdk
import native_sdk_release as publication
from native_sdk import c, packages


class NativeSdkTests(unittest.TestCase):
    def setUp(self):
        work = tempfile.TemporaryDirectory()
        self.addCleanup(work.cleanup)
        self.root = Path(work.name).resolve()
        self.crate, self.cmake, self.tool = packages.native_packages()
        patcher = patch.dict(os.environ, GITHUB_SHA="1" * 40, GITHUB_RUN_ID="11", GITHUB_RUN_ATTEMPT="2")
        patcher.start()
        self.addCleanup(patcher.stop)

    def test_exact_native_coordinates_refuse_missing_targets_and_disagreeing_pins(self):
        self.assertEqual(["crate", "cmake", "tool"], [item["kind"] for item in packages.native_packages()])
        self.assertEqual({"any": "sunder-sdk-" + self.crate["version"] + ".crate"}, self.crate["archives"])
        targets = {row["rid"] for row in sdk.metadata.platforms()["include"]}
        self.assertEqual(6, len(targets))
        for item in (self.cmake, self.tool):
            self.assertEqual(targets, item["archives"].keys())
            for rid in targets:
                self.assertEqual(f"{item['name']}-{item['version']}-{rid}.zip", item["archives"][rid])
        for kind, rid in (("cmake", None), ("tool", "linux"), ("crate", "win-x64"), ("unknown", None)):
            with self.assertRaises(ValueError):
                packages.archive_name(kind, "test", "1.0.0", rid)
        for name in (packages.INVENTORY, "languages/rust/ffi/Cargo.toml",
                     *(row["project"] for row in packages.native_packages())):
            target = self.root / name
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(sdk.ROOT / name, target)
        project = self.root / self.tool["project"]
        original = project.read_bytes()
        for prop in ("NativeRustSdkVersion", "NativeCMakeSdkVersion"):
            project.write_bytes(original.replace(f"<{prop}>".encode(), f"<{prop}>99.".encode()))
            with self.assertRaisesRegex(ValueError, "pins"):
                packages.native_packages(self.root)
        project.write_bytes(original.replace(b"<Version>", b"<Version Condition=\"'X' == 'X'\">"))
        with self.assertRaisesRegex(ValueError, "unconditional"):
            packages.native_packages(self.root)

    def test_msvc_static_crt_directive_becomes_a_library_without_accepting_other_switches(self):
        report = "note: native-static-libs: kernel32.lib ntdll.lib /defaultlib:libcmt\n"
        self.assertEqual("kernel32.lib;ntdll.lib;libcmt.lib", sdk.cmake.system_libraries(report, "msvc"))
        for flag in ("/defaultlib:msvcrt", "/defaultlib:../../other", "/nodefaultlib"):
            with self.assertRaisesRegex(ValueError, "Unsupported native link"):
                sdk.cmake.system_libraries(report.replace("/defaultlib:libcmt", flag), "msvc")

    def test_tool_zip_runs_only_the_declared_entry_and_rejects_replaced_inputs(self):
        binary = self.root / "sunder-native"
        binary.write_bytes(b"synthetic distribution")
        sha = sdk.digest(binary)
        archive = self.root / "tool.zip"
        notices = dict.fromkeys(("dotnet-LICENSE.TXT", "dotnet-THIRD-PARTY-NOTICES.TXT"), b".NET example")
        with self.assertRaisesRegex(ValueError, "changed"):
            sdk.tool_archive(archive, binary, "0" * 64, notices)
        expected = sdk.tool_archive(archive, binary, sha, notices)
        self.assertEqual(sha, sdk.digest(sdk.unpack_tool(archive, "osx-arm64", expected, self.root / "ok")))
        with self.assertRaisesRegex(ValueError, "inventory"):
            sdk.unpack_tool(archive, "win-arm64", expected, self.root / "wrong")
        with ZipFile(archive, "a") as z:
            z.writestr("extra", b"unreviewed")
        for digest, message in ((expected, "changed"), (sdk.digest(archive), "inventory")):
            with self.assertRaisesRegex(ValueError, message):
                sdk.unpack_tool(archive, "osx-arm64", digest, self.root / "rejected")

    def test_mac_tool_requires_hardened_jit_only_and_a_timestamp_for_distribution(self):
        entitlements = (sdk.ROOT / "scripts/release/macos/native-tool.entitlements.plist").read_bytes()
        identifier = "Identifier=com.younics.sunder.native\n"
        ad_hoc = identifier + "CodeDirectory v=20500 flags=0x10002(adhoc,runtime)\n"
        signed = identifier + "CodeDirectory v=20500 flags=0x10000(runtime)\nTimestamp=Jan 1, 2027\n"
        extra = plistlib.dumps({**plistlib.loads(entitlements), "com.apple.security.cs.disable-library-validation": True})
        with patch.object(sdk.ci, "run") as verify, patch.object(sdk.subprocess, "check_output") as inspect:
            inspect.side_effect = [ad_hoc, entitlements, signed, entitlements]
            sdk.verify_macos("tool", distribution=False)
            sdk.verify_macos("tool", distribution=True)
            self.assertIn("anchor apple generic", verify.call_args.args[-2])
            inspect.assert_called_with(["codesign", "--display", "--entitlements", "-", "--xml", "tool"])
            for details, permissions in ((ad_hoc, entitlements), (signed.replace("(runtime)", "(none)"), entitlements),
                                         (signed.replace(identifier, ""), entitlements), (signed, extra),
                                         (signed, plistlib.dumps({"com.apple.security.cs.allow-jit": 1}))):
                inspect.side_effect = [details, permissions]
                with self.assertRaises(ValueError):
                    sdk.verify_macos("tool", distribution=True)

    def test_shared_adapter_and_crate_must_come_from_original_producer(self):
        for name in ("view.css", "view.mjs", self.crate["archives"]["any"]):
            (self.root / name).write_bytes(name.encode())
        files = {path.name: sdk.digest(path) for path in self.root.iterdir()}
        receipt = self.root / "inputs.json"
        c.write_new(receipt, dict(**sdk.source(), files=files))
        checksum = sdk.digest(receipt)
        with patch.object(sdk, "SHARED", self.root):
            self.assertEqual(files, sdk.inputs(checksum))
            with patch.dict(os.environ, GITHUB_RUN_ID="12"), self.assertRaisesRegex(ValueError, "Foreign"):
                sdk.inputs(checksum)
            with self.assertRaisesRegex(ValueError, "receipt"):
                sdk.inputs("0" * 64)
            (self.root / "view.css").write_bytes(b"changed")
            with self.assertRaisesRegex(ValueError, "changed"):
                sdk.inputs(checksum)

    def test_build_handoff_checks_every_input_before_signing_or_running_the_generator(self):
        rid, checksum = "win-arm64", "9" * 64
        root = self.root / "built"
        root.mkdir()
        names = [*sdk.NOTICES, sdk.executable(rid), self.cmake["archives"][rid]]
        for name in names:
            (root / name).write_bytes(name.encode())
        with patch.object(sdk, "BUILT", root):
            receipt = root / "build.json"
            original = sdk.build_record(rid, checksum, "1")
            c.write_new(receipt, original)
            sha = sdk.digest(receipt)
            self.assertEqual(original["files"], sdk.verify_build(rid, checksum, sha))
            for name in names:
                (root / name).write_bytes(b"substitution")
                with self.assertRaisesRegex(ValueError, "changed native SDK"):
                    sdk.verify_build(rid, checksum, sha)
                (root / name).write_bytes(name.encode())
            for key, value in (("GITHUB_RUN_ID", "22"), ("GITHUB_SHA", "2" * 40)):
                with patch.dict(os.environ, {key: value}), self.assertRaisesRegex(ValueError, "Foreign"):
                    sdk.verify_build(rid, checksum, sha)
            for values in ((rid, "4" * 64, sha), (rid, checksum, "5" * 64), ("win-x64", checksum, sha)):
                with self.assertRaises(ValueError):
                    sdk.verify_build(*values)
            receipt.unlink()
            c.write_new(receipt, dict(original, attempt="3"))
            with self.assertRaisesRegex(ValueError, "Foreign"):
                sdk.verify_build(rid, checksum, sdk.digest(receipt))

    def test_published_cmake_inputs_must_include_all_targets(self):
        for name in ("view.css", "view.mjs", "crate-source.json", self.crate["archives"]["any"]):
            (self.root / name).write_bytes(name.encode())
        with patch.object(sdk, "SHARED", self.root):
            for index, name in enumerate(self.cmake["archives"].values()):
                (self.root / name).write_bytes(name.encode())
                if index + 1 < len(packages.RIDS):
                    with self.assertRaisesRegex(ValueError, "Incomplete"):
                        sdk.shared_files()
            self.assertEqual(10, len(sdk.shared_files()))

    def test_signing_handoff_packages_only_the_independently_returned_digest(self):
        rid, checksum = "win-arm64", "9" * 64
        built = self.root / "built"
        built.mkdir()
        signed = self.root / "signed"
        plan = dict(packages=[dict(row, selected=True) for row in packages.native_packages()])
        binary = self.root / sdk.executable(rid)
        for name in (*sdk.NOTICES, binary.name, self.cmake["archives"][rid]):
            (built / name).write_bytes(b".NET fixture " + name.encode())
        with patch.multiple(sdk, BUILT=built, SIGNED=signed, OUT=self.root), \
                patch.object(publication, "load", return_value=plan), \
                patch.object(sdk.ci, "run", side_effect=AssertionError("Execution in a signing job")), \
                patch.object(sdk.metadata, "emit") as output, patch.dict(os.environ):
            c.write_new(built / "build.json", sdk.build_record(rid, checksum, "1"))
            os.environ["SDK_BUILD_SHA256"] = sdk.digest(built / "build.json")
            sdk.sign(rid, checksum, pack=False)
            original = output.call_args.args[0]["unsigned"]
            self.assertEqual(sdk.digest(binary), original)
            os.environ["SDK_SIGNED_EXECUTABLE_SHA256"] = original
            for data in (binary.read_bytes(), b"unapproved replacement"):
                binary.write_bytes(data)
                with self.assertRaisesRegex(ValueError, "exact executable"):
                    sdk.sign(rid, checksum, pack=True)
            self.assertFalse(signed.exists())
            binary.write_bytes(b"fixture signing output")
            os.environ["SDK_SIGNED_EXECUTABLE_SHA256"] = sdk.digest(binary)
            sdk.sign(rid, checksum, pack=True)
            result = output.call_args.args[0]
            archive = signed / self.tool["archives"][rid]
            self.assertEqual(result, {rid: sdk.digest(archive), "checksum": sdk.digest(archive), "archive": archive.as_posix()})
            installed = sdk.unpack_tool(archive, rid, result[rid], self.root / "extracted")
            self.assertEqual(binary.read_bytes(), installed.read_bytes())
            with self.assertRaisesRegex(ValueError, "signing authority"):
                sdk.sign("linux-x64", checksum, pack=False)
            plan["packages"][2]["selected"] = False
            with self.assertRaisesRegex(ValueError, "signing authority"):
                sdk.sign(rid, checksum, pack=False)

    def test_starters_bind_all_language_pairs_to_the_consumed_artifacts(self):
        hashes = dict(tool="a" * 64, sdk="b" * 64, crate="c" * 64)
        rows = {}
        for worker, view in (("rust", "c"), ("c", "cpp"), ("cpp", "rust")):
            base = dict(worker=worker, sha256="d" * 64, identity="e" * 64, executable="f" * 64, tests=4)
            rows[worker + "-" + view] = dict(base, view=view)
            rows[worker + "-headless"] = dict(base, view=None)
            rows[worker] = dict(base, view=worker, calls=19,
                                files=dict.fromkeys(("view.css", "view.mjs", "panel.wasm", "bindings.json"), "1" * 64),
                                scalars=dict(calls=21, files=dict.fromkeys(("bindings.json", "panel.wasm"), "2" * 64)))
        receipt = dict(**hashes, rid="linux-x64", version=self.tool["version"], projects=rows)
        args = ("linux-x64", self.tool, hashes)
        self.assertEqual(rows, sdk.check_starters(receipt, *args))
        for changed in ("tool", "sdk", "crate", "rid", "version"):
            with self.assertRaisesRegex(ValueError, "Unexpected staged"):
                sdk.check_starters(dict(receipt, **{changed: "other"}), *args)
        for key in list(rows):
            altered = copy.deepcopy(receipt)
            del altered["projects"][key]
            with self.assertRaisesRegex(ValueError, "Missing"):
                sdk.check_starters(altered, *args)
        for field in ("tests", "view", "calls", "scalars"):
            altered = copy.deepcopy(receipt)
            altered["projects"]["rust"][field] = dict(calls=0) if field == "scalars" else 0
            with self.assertRaisesRegex(ValueError, "Incomplete"):
                sdk.check_starters(altered, *args)

    def test_foreign_or_incomplete_platform_evidence_cannot_enter_aggregate(self):
        with patch.object(sdk, "inputs", return_value={}), self.assertRaisesRegex(ValueError, "six native SDK"):
            sdk.audit(self.root, "1" * 64, self.root / "selected.json")
        with patch.object(sdk, "inputs", return_value={}), \
                patch.dict(os.environ, SDK_SIGN_TOOL="true", SDK_SIGNATURES='{"win-x64":"only-one"}'), \
                self.assertRaisesRegex(ValueError, "signing job outputs"):
            sdk.audit(self.root, "1" * 64, self.root / "selected.json")
        record = dict(**sdk.source(), rid="linux-arm64", inputs="2" * 64, attempt="1", rust=sdk.RUST, host={},
                      signed=False, hashes=dict.fromkeys(("crate", "sdk", "tool", "distribution", "starters"), "3" * 64))
        path = self.root / "qualification.json"
        for change in (dict(rid="win-arm64"), dict(attempt="3"), dict(source="4" * 40), dict(runId="2"),
                       dict(inputs="5" * 64), dict(signed=True)):
            c.write_new(path, dict(record, **change))
            with self.assertRaisesRegex(ValueError, "source, runner or attempt"):
                sdk.audit_platform(self.root, "linux-arm64", record["inputs"], {}, packages.native_packages())
            path.unlink()

    def test_passing_host_report_must_identify_the_selected_archive_and_actual_platform(self):
        c.write_new(self.root / "core-test-summary.json", dict(accepted=True, counts=dict(passed=1, skipped=0, failed=0), issues=[]))
        starter = dict(sha256="b" * 64, identity="c" * 64)
        path = self.root / "Sunder.Runtime.Host.Tests.trx"
        path.write_text("<TestRun><Results><UnitTestResult><Output><StdOut>Sunder native template: linux-arm64 "
                        + starter["sha256"] + " " + starter["identity"] + "</StdOut></Output></UnitTestResult></Results></TestRun>")
        self.assertEqual(sdk.digest(path), sdk.check_host(self.root, "linux-arm64", starter))
        for rid, item in (("linux-x64", starter), ("linux-arm64", dict(starter, sha256="d" * 64)),
                          ("linux-arm64", dict(starter, identity="e" * 64))):
            with self.assertRaisesRegex(ValueError, "different native package"):
                sdk.check_host(self.root, rid, item)
        shutil.copyfile(path, self.root / "repeated.trx")
        with self.assertRaisesRegex(ValueError, "exactly one"):
            sdk.check_host(self.root, "linux-arm64", starter)

    def test_collection_selects_the_right_attempt_and_rejects_reuse_across_platforms(self):
        receipts, selected = {}, {}
        for index, rid in enumerate(packages.RIDS):
            attempt = str(1 + index % 2)
            receipts[rid] = dict(attempt=attempt, **{
                key: {language: c.digest(f"{key}:{rid}:{language}".encode()) for language in sdk.LANGUAGES}
                for key in ("host", "packages")})
            selected[f"{sdk.PREFIX}{rid}-attempt-{attempt}"] = dict(path=sdk.PREFIX + rid)
        sdk.check_executions(receipts, selected)
        for key in ("host", "packages"):
            altered = copy.deepcopy(receipts)
            altered["win-arm64"][key]["c"] = altered["linux-arm64"][key]["c"]
            with self.assertRaisesRegex(ValueError, "Repeated"):
                sdk.check_executions(altered, selected)
        prefix = sdk.PREFIX + "win-arm64"
        selected[prefix + "-attempt-1"] = selected.pop(prefix + "-attempt-2")
        with self.assertRaisesRegex(ValueError, "attempt"):
            sdk.check_executions(receipts, selected)


if __name__ == "__main__":
    unittest.main()
