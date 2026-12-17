"""App upgrade preparation keeps its exact release input during download failover."""
from importlib.util import module_from_spec, spec_from_file_location
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

script = Path(__file__).resolve().parents[2] / "ci/app-upgrade-baseline.py"
spec = spec_from_file_location("app_upgrade_baseline", script)
baseline = module_from_spec(spec)
spec.loader.exec_module(baseline)


class AppUpgradeBaselineTests(unittest.TestCase):
    def test_dns_failure_retries_the_pinned_asset_through_the_api(self):
        with tempfile.TemporaryDirectory() as temporary:
            image = Path(temporary) / "Sunder-app-osx-x64-stable.dmg"
            asset_id, _ = baseline.IMAGES["osx-x64"]

            def download(command, **kwargs):
                partial = Path(command[command.index("--output") + 1])
                self.assertFalse(partial.exists())
                if command[-1].startswith(baseline.RELEASE + "/"):
                    partial.write_bytes(b"interrupted transfer")
                    raise subprocess.CalledProcessError(6, command)
                self.assertTrue(command[-1].startswith(f"{baseline.RELEASE_ASSETS}/{asset_id}?"))
                self.assertEqual(command[command.index("--header") + 1], "Accept: application/octet-stream")
                partial.write_bytes(b"release asset")

            with patch.object(baseline.subprocess, "run", side_effect=download) as run:
                baseline.download_image(image, asset_id)

            self.assertEqual(2, run.call_count)
            self.assertEqual(b"release asset", image.read_bytes())
            self.assertEqual([image], list(Path(temporary).iterdir()))

    def test_both_endpoints_failing_leaves_no_usable_archive(self):
        with tempfile.TemporaryDirectory() as temporary:
            image = Path(temporary) / "baseline.dmg"

            def download(command, **kwargs):
                Path(command[command.index("--output") + 1]).write_bytes(b"interrupted transfer")
                raise subprocess.TimeoutExpired(command, kwargs["timeout"])

            with patch.object(baseline.subprocess, "run", side_effect=download) as run:
                with self.assertRaises(subprocess.TimeoutExpired):
                    baseline.download_image(image, 1)

            self.assertEqual(2, run.call_count)
            self.assertEqual([], list(Path(temporary).iterdir()))

    def test_downloaded_bytes_must_match_the_pin_before_extraction(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary) / "baseline"
            with patch.dict(baseline.os.environ, {}, clear=True), \
                 patch.object(baseline, "download_image", side_effect=lambda image, _: image.write_bytes(b"other bytes")), \
                 patch.object(baseline.subprocess, "run") as run:
                with self.assertRaisesRegex(ValueError, "image digest mismatch"):
                    baseline.prepare(root, "osx-x64")
            run.assert_not_called()


if __name__ == "__main__":
    unittest.main()
