"""Source-bound native releases, signed subjects and immutable recovery without network access."""
import copy
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "release"))
import native_sdk_release as release
from native_sdk_release import assets, c, packages, sdk
import test_github_release as github

SOURCE = "a" * 40


def published(row):
    return dict(tag_name=row["tag"], draft=False, prerelease=False)


def receipt(rows):
    crate, cmake, tool = rows
    def sha(text):
        return c.digest(text.encode())
    base = dict(schemaVersion=1, source=SOURCE, runId="123")
    inputs = {name: sha(name) for name in (crate["archives"]["any"], "view.css", "view.mjs")}
    for row in release.dependencies(rows):
        if row["kind"] == "crate":
            inputs["crate-source.json"] = sha("original source")
        else:
            inputs.update({name: sha(name) for name in cmake["archives"].values()})
    checksum = c.digest(c.canonical(dict(**base, files=inputs)) + b"\n")
    platforms = {}
    for rid in packages.RIDS:
        hashes = dict(crate=sha(crate["archives"]["any"]), sdk=sha(cmake["archives"][rid]),
                      tool=sha("tool:" + rid), starters=sha("starters:" + rid), distribution=sha(tool["archives"][rid]))
        reports = {key: {language: sha(key + rid + language) for language in ("rust", "c", "cpp")}
                   for key in ("host", "packages")}
        platforms[rid] = dict(**base, rid=rid, inputs=checksum, hashes=hashes, **reports, rust="1.101.0", attempt="1",
                              signed=tool["selected"] and rid in release.SIGNED)
    return dict(**base, inputs=inputs, platforms=platforms)


class NativePublicationTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.current = packages.native_packages()
        self.kinds = set(packages.NATIVE_KINDS)
        self.env = patch.dict(os.environ, GITHUB_RUN_ID="123", GITHUB_EVENT_NAME="workflow_dispatch")
        self.env.start()
        self.addCleanup(self.env.stop)
        with patch.object(release.crate_registry, "history", return_value={}):
            self.plan, recovered = release.choose(self.current, SOURCE, self.kinds, [], explicit=True)
            self.assertTrue(self.plan["bootstrap"] and not recovered)
        self.rows = self.plan["packages"]
        self.proof = receipt(self.rows)

    def test_version_selection_skips_registration_requires_bootstrap_and_does_not_backfill(self):
        self.assertFalse(release.increases(self.current, []))
        self.assertFalse(release.increases(self.current, self.current))
        newer = [dict(row, version="99.0.0") for row in self.current]
        self.assertFalse(release.increases(self.current, newer))
        self.assertEqual({"tool"}, release.increases([*self.current[:2], newer[2]], self.current))
        with patch.object(release.crate_registry, "history", side_effect=AssertionError("Unnecessary registry request")):
            self.assertEqual((None, False), release.choose(self.current, SOURCE, set(), [], explicit=False))
            existing = [published(row) for row in self.current]
            self.assertEqual((None, False), release.choose(self.current, SOURCE, self.kinds, existing, explicit=True))
            existing[2]["tag_name"] = "tool-sunder-native/v99.0.0"
            self.assertEqual((None, False), release.choose(self.current, SOURCE, self.kinds, existing, explicit=True))
            existing[2]["draft"] = True
            with self.assertRaisesRegex(ValueError, "still staged"):
                release.choose(self.current, SOURCE, {"crate"}, existing, explicit=False)
        with patch.object(release.crate_registry, "history", return_value={}):
            for allowed, explicit in ((self.kinds, False), ({"crate"}, True)):
                with self.assertRaisesRegex(ValueError, "initial publication"):
                    release.choose(self.current, SOURCE, allowed, [], explicit=explicit)
        with patch.object(release.crate_registry, "history", return_value={"0.1.0": None}):
            with self.assertRaisesRegex(ValueError, "foreign crate"):
                release.choose(self.current, SOURCE, self.kinds, [], explicit=True)
        with patch.object(release.crate_registry, "history", return_value={"99.0.0": None}):
            with self.assertRaisesRegex(ValueError, "backfill"):
                release.choose(self.current, SOURCE, self.kinds, [], explicit=True)
        for tag in ("crate-sunder", "tool-other", "cmake-other"):
            with self.assertRaises(ValueError):
                assets.GitHubRelease(c.REPOSITORY, tag + "/v1.0.0")

    def test_tool_only_bump_requires_actual_public_crate_and_all_six_cmake_packages(self):
        published_sdks = [published(row) for row in self.current[:2]]
        crate = self.current[0]
        versions = {crate["version"]: ("5" * 64, False)}
        with patch.object(release.crate_registry, "history", return_value=versions):
            for missing in range(2):
                with self.assertRaisesRegex(ValueError, "Missing required published"):
                    release.choose(self.current, SOURCE, {"tool"}, [published_sdks[missing]], explicit=False)
            plan, recover = release.choose(self.current, SOURCE, {"tool"}, published_sdks, explicit=False)
            versions[crate["version"]] = ("5" * 64, True)
            with self.assertRaisesRegex(ValueError, "yanked"):
                release.choose(self.current, SOURCE, {"tool"}, published_sdks, explicit=False)
        self.assertFalse(recover or plan["bootstrap"])
        self.assertEqual(["tool"], [row["kind"] for row in sdk.selected(plan)])
        self.assertEqual(["crate", "cmake"], [row["kind"] for row in release.dependencies(plan["packages"])])
        proof = receipt(plan["packages"])
        self.assertEqual(8, len(release.subjects(plan, proof, "1" * 64)))
        self.assertEqual("none", release.authorize(plan, self.root))
        proof["platforms"]["win-arm64"]["hashes"]["sdk"] = "0" * 64
        with self.assertRaisesRegex(ValueError, "foreign"):
            release.subjects(plan, proof, "1" * 64)

    def test_unsigned_incomplete_or_reused_evidence_cannot_be_attested(self):
        for name in ("host", "packages", "inputs", "sdk", "distribution", "signed", "rid", "source", "runId", "missing"):
            proof = copy.deepcopy(self.proof)
            win, linux = (proof["platforms"][rid] for rid in ("win-arm64", "linux-x64"))
            if name in ("host", "packages"):
                win[name]["c"] = linux[name]["rust"]
            elif name in ("sdk", "distribution"):
                win["hashes"][name] = linux["hashes"][name]
            elif name == "missing":
                del proof["platforms"]["osx-x64"]
            elif name == "signed":
                win[name] = False
            else:
                win[name] = "2" * len(win[name])
            with self.subTest(name=name), self.assertRaises(ValueError):
                release.subjects(self.plan, proof, "1" * 64)
        for name in ("bootstrap", "runId", "artifactSourceCommit", "schemaVersion"):
            with self.assertRaises(ValueError):
                release.validate_plan(dict(self.plan, **{name: None}), self.current)
        with self.assertRaisesRegex(ValueError, "authored"):
            release.validate_plan(dict(self.plan, packages=list(reversed(self.rows))), self.current)

    def inputs(self):
        tested = self.root / "tested"
        tested.mkdir()
        for row in self.rows:
            for name in row["archives"].values():
                (tested / name).write_bytes(name.encode())
        path = tested / release.QUALIFICATION
        c.write_new(path, self.proof)
        return tested, release.digest(path)

    def test_sigstore_statement_must_match_the_complete_named_inventory_and_source(self):
        tested, checksum = self.inputs()
        archive = tested / self.rows[1]["archives"]["linux-arm64"]
        archive.write_bytes(b"substituted")
        with self.assertRaisesRegex(ValueError, "Changed native SDK"):
            release.signing_inputs(self.plan, tested, checksum)
        archive.write_bytes(archive.name.encode())
        expected = release.signing_inputs(self.plan, tested, checksum)
        self.assertEqual(15, len(expected))
        subject = [dict(name=name, digest=dict(sha256=sha)) for name, sha in expected.items()]
        def result(items, run="123"):
            metadata = dict(invocationId=f"https://github.com/Younics/sunder-core/actions/runs/{run}/attempts/2")
            predicate = dict(buildDefinition=dict(buildType="https://actions.github.io/buildtypes/workflow/v1"),
                             runDetails=dict(metadata=metadata))
            statement = dict(predicateType="https://slsa.dev/provenance/v1", predicate=predicate, subject=items)
            return c.canonical([dict(verificationResult=dict(statement=statement))])
        with patch.object(release.read_retry, "command", return_value=result(subject)) as verifier:
            release.verify_bundle(tested, self.plan, expected)
            args = verifier.call_args.args[0]
            for key, value in (("--repo", c.REPOSITORY), ("--source-ref", "refs/heads/main"),
                               ("--source-digest", SOURCE), ("--signer-digest", SOURCE),
                               ("--signer-workflow", c.REPOSITORY + "/" + c.SDK_WORKFLOW)):
                self.assertEqual(value, args[args.index(key) + 1])
            self.assertIn("--deny-self-hosted-runners", args)
            verifier.return_value = result(subject, run="456")
            with self.assertRaisesRegex(ValueError, "attestation run"):
                release.verify_bundle(tested, self.plan, expected)
            for changed in (subject[:-1], [*subject, subject[0]], [*subject[:-1], dict(subject[-1], name="foreign")]):
                verifier.return_value = result(changed)
                with self.assertRaisesRegex(ValueError, "Signed native SDK inventory"):
                    release.verify_bundle(tested, self.plan, expected)

    def test_recovery_reuses_signed_bytes_and_rereads_before_each_promotion(self):
        tested, checksum = self.inputs()
        expected = release.signing_inputs(self.plan, tested, checksum)
        (tested / release.BUNDLE).write_bytes(b"test envelope")
        promoted = []
        interrupted = []
        class Release(github.MemoryRelease):
            def api(self, suffix, method="GET", value=None):
                response = super().api(suffix, method, value)
                if method == "PATCH":
                    promoted.append(self.tag)
                    raise subprocess.TimeoutExpired("lost promotion response", 1)
                return response

            def upload(self, release_id, paths):
                order(paths)
                for path in paths:
                    old = next((item for item in self.value["assets"] if item["name"] == path.name), None)
                    if old:
                        if self.bytes[old["id"]] != path.read_bytes():
                            raise ValueError("Immutable bytes changed")
                        continue
                    self.add(path, path.read_bytes())
                    if not interrupted and path.name in assets.EVIDENCE:
                        interrupted.append(dict(self.bytes))
                        raise TimeoutError("interrupted evidence upload")

        def order(paths):
            self.assertEqual(release.PLAN, paths[0].name)
            self.assertEqual(assets.EVIDENCE, {p.name for p in paths[-len(assets.EVIDENCE):]})

        stores = {}
        for row in self.rows:
            store = Release()
            store.tag = store.value["tag_name"] = row["tag"]
            stores[row["kind"]] = store

        def evidence(command, **kwargs):
            folder = Path(command[-2])
            store, = [stores[row["kind"]] for row in self.rows if (folder / next(iter(row["archives"].values()))).exists()]
            self.assertEqual("sunder-core=" + SOURCE, command[-1])
            github.GitHubReleaseTests.evidence(folder, store, sorted(path.name for path in folder.iterdir()))

        def verify(folder, plan, subjects):
            self.assertEqual((self.plan, expected), (plan, subjects))
            self.assertEqual(b"test envelope", (folder / release.BUNDLE).read_bytes())

        with patch.object(sdk, "store_for", side_effect=lambda row: stores[row["kind"]]), \
                patch.object(c, "remote_tag"), patch.object(release, "verify_bundle", side_effect=verify), \
                patch.object(sdk.subprocess, "run", side_effect=evidence), patch.object(release.crate_registry, "verify") as registry:
            with self.assertRaisesRegex(TimeoutError, "interrupted evidence"):
                release.stage(self.plan, tested, self.root / "interrupted")
            (tested / release.BUNDLE).unlink()
            self.assertTrue(release.original_bundle(self.plan, tested, expected))
            release.stage(self.plan, tested, self.root / "initial")
            self.assertTrue(interrupted[0].items() <= stores["crate"].bytes.items())
            before = {name: dict(store.bytes) for name, store in stores.items()}
            (tested / release.BUNDLE).unlink()
            self.assertTrue(release.original_bundle(self.plan, tested, expected))
            releases = [store.value for store in stores.values()]
            with patch.object(sdk, "source_guard") as guard, patch.object(packages, "native_packages", return_value=self.current):
                with self.assertRaisesRegex(ValueError, "explicit"):
                    release.choose(self.current, SOURCE, self.kinds, releases, explicit=False)
                self.assertEqual((self.plan, True), release.choose(self.current, "b" * 40, self.kinds, releases, explicit=True))
                guard.assert_called_once_with(self.plan, retained=True)
                with self.assertRaisesRegex(ValueError, "Incomplete"):
                    release.choose(self.current, "b" * 40, self.kinds, releases[:-1], explicit=True)
            recovered = self.root / "recovered"
            release.recover(self.plan, recovered)
            registry.side_effect = ValueError("unavailable")
            with self.assertRaisesRegex(ValueError, "unavailable"):
                release.finalize(self.plan, recovered)
            self.assertFalse(promoted)
            registry.side_effect = None
            changed = stores["tool"]
            item = assets.asset(changed.value, self.rows[2]["archives"]["win-x64"])
            changed.bytes[item["id"]] = b"replacement"
            with self.assertRaisesRegex(ValueError, "Downloaded bytes differ"):
                release.finalize(self.plan, recovered)
            self.assertFalse(promoted)
            changed.bytes.update(before["tool"])
            release.finalize(self.plan, recovered)
            release.finalize(self.plan, recovered)
            self.assertEqual([row["tag"] for row in self.rows], promoted)
            self.assertEqual(before, {name: store.bytes for name, store in stores.items()})
