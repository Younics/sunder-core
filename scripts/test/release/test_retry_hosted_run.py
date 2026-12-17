"""A green predecessor and a confirmed runner failure permit only a partial retry."""
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "release"))
import retry_hosted_run as retry


def job(name, identifier, conclusion, *, attempt=1, runner=0, steps=()):
    return dict(name=name, id=identifier, status="completed", conclusion=conclusion,
                run_attempt=attempt, runner_id=runner, steps=list(steps),
                check_run_url=f"https://api.github.com/repos/{retry.core.REPOSITORY}/check-runs/{identifier}")


class HostedRetryTests(unittest.TestCase):
    def test_missing_runner_can_retry_with_only_consequential_report_failures(self):
        missing = job("Test App · macOS ARM64", 10, "cancelled")
        second = job("Test Host · macOS ARM64", 11, "cancelled")
        audit = job("Verify tests", 21, "failure", runner=30, steps=[
            dict(name="Audit selected jobs and exact test coverage", conclusion="failure")])
        summary = job("Summary", 22, "failure", runner=30, steps=[
            dict(name="Report validation and publication outcomes", conclusion="failure")])
        real = job("Test App", 50, "failure", runner=33, steps=[dict(name="Test .NET projects", conclusion="failure")])
        annotation = [{"annotation_level": "failure", "message": retry.ACQUISITION_ERROR}]
        skipped = [job("matrix.job_name", identifier, "skipped") for identifier in (30, 31)]
        success = dict(job("Test Host", 32, "success", attempt=2, runner=30), labels=["ubuntu-24.04"], created_at="10")
        shadow = dict(success, runner_id=None, conclusion=None, status="queued")
        with patch.object(retry.core, "gh", return_value=annotation):
            self.assertEqual("jobs/10/rerun", retry.rerun_route(7, [missing, audit, summary]))
            self.assertEqual("jobs/10/rerun", retry.rerun_route(7, [missing, audit, summary, *skipped, success, shadow]))
            self.assertIsNone(retry.rerun_route(7, [missing, success, dict(shadow, created_at="11")]))
            self.assertEqual("runs/7/rerun-failed-jobs", retry.rerun_route(7, [missing, second, audit, summary]))
            self.assertIsNone(retry.rerun_route(7, [missing, audit, real]))
            self.assertIsNone(retry.rerun_route(7, [dict(missing, status="queued")]))
            self.assertIsNone(retry.rerun_route(7, [missing, dict(missing, id=99)]))
            self.assertIsNone(retry.rerun_route(7, [missing, dict(missing, run_attempt=2, conclusion="success"), audit]))
            self.assertIsNone(retry.rerun_route(7, [missing, dict(summary, steps=[dict(name="Checkout", conclusion="failure")])]))
        with patch.object(retry.core, "gh", return_value=[{"annotation_level": "notice", "message": retry.ACQUISITION_ERROR}]):
            self.assertIsNone(retry.rerun_route(7, [missing, summary]))

    def test_run_is_bound_to_current_protected_main_or_exact_open_pull_request(self):
        repository = dict(id=1, full_name=retry.core.REPOSITORY)
        sha, base = "a" * 40, "b" * 40
        run = dict(repository=repository, head_repository=repository, path=retry.core.SDK_WORKFLOW, event="push",
                   head_branch="main", head_sha=sha, run_attempt=2, status="completed", conclusion="failure")
        self.assertTrue(retry.eligible(run, 2))
        self.assertFalse(retry.eligible(run, 1))
        self.assertFalse(retry.eligible(dict(run, run_attempt=3), 3))
        self.assertFalse(retry.eligible(dict(run, head_repository=dict(repository, id=2)), 2))
        self.assertFalse(retry.eligible(dict(run, event="merge_group"), 2))
        with patch.object(retry.core, "gh", return_value=dict(protected=True, commit=dict(sha=sha))):
            self.assertTrue(retry.current_source(run))
            self.assertFalse(retry.current_source(dict(run, head_branch="feature")))
            self.assertFalse(retry.current_source(dict(run, head_sha=base)))
        recorded = dict(id=5, number=6, head=dict(sha=sha), base=dict(sha=base))
        pull = dict(id=5, state="open", head=dict(sha=sha, repo=repository),
                    base=dict(sha=base, ref="main", repo=repository))
        pr = dict(run, event="pull_request", pull_requests=[recorded])
        with patch.object(retry.core, "gh", return_value=pull):
            self.assertTrue(retry.current_source(pr))
            self.assertFalse(retry.current_source(dict(pr, head_sha=base)))
            pull["base"]["sha"] = "c" * 40
            self.assertFalse(retry.current_source(pr))


if __name__ == "__main__":
    unittest.main()
