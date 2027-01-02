"""Cargo publishing checks use inert archives and in-memory registry responses."""
import io
import os
from pathlib import Path
import struct
import sys
import tarfile
import unittest
from unittest.mock import patch
from urllib.error import HTTPError

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "release"))
import crate_registry as registry
from crate_registry import c

SOURCE = "1" * 40
VERSION = "1.0.0"
NAME = "sunder-sdk-1.0.0.crate"
OWNER = b'{"users":[{"kind":"user","id":123}]}'


def fixture(extra=""):
    manifest = """[package]
name="sunder-sdk"
version="1.0.0"
description="Service support"
license="GPL-3.0-only"
rust-version="1.88"
repository="https://github.com/Younics/sunder-core"
build=false
readme="README.md"
[lib]
name="sunder"
[features]
worker=["dep:example"]
[dependencies.example]
optional=true
version="1.2"
features=["example"]
""" + extra
    result = io.BytesIO()
    with tarfile.open(fileobj=result, mode="w:gz") as archive:
        for key, data in {"Cargo.toml": manifest.encode(), "README.md": "Test — Rust".encode(),
                          ".cargo_vcs_info.json": c.canonical(dict(git=dict(sha1=SOURCE), path_in_vcs="languages/rust"))}.items():
            member = tarfile.TarInfo("sunder-sdk-1.0.0/" + key)
            member.size = len(data)
            archive.addfile(member, io.BytesIO(data))
    return result.getvalue()


def row(sha, **changes):
    return c.canonical(dict(dict(vers=VERSION, name="sunder-sdk", cksum=sha, yanked=False), **changes))


class RustPublicationTests(unittest.TestCase):
    def setUp(self):
        self.raw = fixture()
        self.sha = c.digest(self.raw)
        env = patch.dict(os.environ, CRATES_IO_OWNER_ID="123", CARGO_REGISTRY_TOKEN="test-only")
        env.start()
        self.addCleanup(env.stop)

    def test_cargo_request_preserves_archive_and_requires_exact_manifest_and_source(self):
        body = registry.upload_body(self.raw, VERSION, SOURCE)
        length, = struct.unpack_from("<I", body)
        header = c.decode(body[4:4 + length])
        self.assertEqual(len(self.raw), struct.unpack_from("<I", body, length + 4)[0])
        self.assertEqual(self.raw, body[length + 8:])
        self.assertEqual(("sunder-sdk", VERSION, "Test — Rust", "1.88"),
                         tuple(header[key] for key in ("name", "vers", "readme", "rust_version")))
        self.assertEqual([dict(name="example", optional=True, default_features=True, features=["example"], target=None,
                              kind="normal", registry=None, version_req="^1.2")], header["deps"])
        for body, source in ((self.raw, "2" * 40), (fixture('registry="other"\n'), SOURCE), (fixture("[build-dependencies]\n"), SOURCE)):
            with self.assertRaises(ValueError):
                registry.upload_body(body, VERSION, source)

    def test_initial_publish_is_explicit_and_an_unrelated_crate_cannot_be_adopted(self):
        with patch.object(registry, "get", return_value=None):
            self.assertEqual("bootstrap", registry.channel(VERSION, self.sha, bootstrap=True))
            with self.assertRaisesRegex(ValueError, "explicit"):
                registry.channel(VERSION, self.sha)
        with patch.object(registry, "get", side_effect=[None, None, b"{}"]), self.assertRaisesRegex(ValueError, "already in use"):
            registry.channel(VERSION, self.sha, bootstrap=True)
        with patch.object(registry, "get", side_effect=[row(self.sha), b'{"users":[{"kind":"team","id":123}]}']), \
                self.assertRaisesRegex(ValueError, "does not own"):
            registry.channel(VERSION, self.sha)
        with patch.dict(os.environ, CRATES_IO_OWNER_ID=""), patch.object(registry, "get", return_value=None), \
                self.assertRaisesRegex(ValueError, "CRATES_IO_OWNER_ID"):
            registry.channel(VERSION, self.sha, bootstrap=True)

    def test_trusted_publishing_requires_a_newer_version_and_exact_recovery_requires_non_yanked_bytes(self):
        with patch.object(registry, "get", side_effect=[row(self.sha), OWNER] * 2):
            self.assertEqual("trusted", registry.channel("1.0.1", self.sha))
            self.assertEqual("verified", registry.channel(VERSION, self.sha))
        for index in (row("2" * 64), row(self.sha, yanked=True), row(self.sha, vers="1.0.1"),
                      row(self.sha, name="sunder_sdk"), row(self.sha) + b"\n" + row(self.sha)):
            with patch.object(registry, "get", side_effect=[index, OWNER]), self.assertRaises(ValueError):
                registry.channel(VERSION, self.sha)
        for changed in ([row(self.sha), b"substitution"], [row(self.sha, yanked=True)], [None]):
            with patch.object(registry, "get", side_effect=changed), self.assertRaises(ValueError):
                registry.verify(VERSION, self.sha)

    def test_lost_publish_response_reads_the_index_and_actual_download_without_replaying(self):
        with patch.object(registry, "get", side_effect=[None, None, None, None, row(self.sha), self.raw, OWNER]), \
                patch.object(registry, "build_opener") as opener, patch.object(registry.time, "sleep"), \
                patch.object(c, "read", return_value=self.raw):
            opener.return_value.open.side_effect = TimeoutError()
            registry.publish(Path(NAME), VERSION, self.sha, SOURCE, "bootstrap")
            opener.return_value.open.assert_called_once()
            request = opener.return_value.open.call_args.args[0]
            self.assertEqual(("PUT", "https://crates.io/api/v1/crates/new", "test-only"),
                             (request.method, request.full_url, request.get_header("Authorization")))
            self.assertTrue(request.data.endswith(self.raw))
        with patch.object(registry, "get", side_effect=[row(self.sha), OWNER, row(self.sha), self.raw, OWNER]), \
                patch.object(registry, "submit") as submit, patch.object(c, "read", return_value=self.raw):
            registry.publish(Path(NAME), VERSION, self.sha, SOURCE, "verified")
            submit.assert_not_called()
        with patch.object(registry, "get", side_effect=[row(self.sha, vers="0.9.0"), OWNER]), \
                patch.object(registry, "submit") as submit, patch.object(c, "read", return_value=self.raw), \
                self.assertRaisesRegex(ValueError, "authority changed"):
            registry.publish(Path(NAME), VERSION, self.sha, SOURCE, "bootstrap")
        submit.assert_not_called()

    def test_tokens_are_never_sent_to_read_endpoints_or_forwarded_on_redirect(self):
        with patch.object(registry, "build_opener") as opener:
            opener.return_value.open.side_effect = HTTPError(registry.INDEX, 404, "", {}, io.BytesIO())
            self.assertIsNone(registry.get(registry.INDEX))
            self.assertIsNone(opener.return_value.open.call_args.args[0].get_header("Authorization"))
        with patch.object(registry, "build_opener") as opener, self.assertRaisesRegex(ValueError, "HTTP 307"):
            opener.return_value.open.side_effect = HTTPError(registry.API, 307, "", {}, io.BytesIO())
            registry.submit(b"", "test-only")
        opener.return_value.open.assert_called_once()
        self.assertIsNone(registry.NoRedirect().redirect_request(None))
        with self.assertRaisesRegex(ValueError, "endpoint"):
            registry.get("https://registry.invalid")
