"""Recover a current Core run when GitHub never assigned a hosted runner."""
import argparse
import subprocess

import release_coordinates as core

MAX_ATTEMPTS = 3
ACQUISITION_ERROR = "The job was not acquired by Runner of type hosted even after multiple attempts"
CONSEQUENTIAL = {"Verify tests": "Audit selected jobs and exact test coverage",
                 "Summary": "Report validation and publication outcomes"}


def eligible(run, attempt):
    repository = run["repository"]
    head = run.get("head_repository") or {}
    return (run["path"] == core.SDK_WORKFLOW and repository["full_name"] == head.get("full_name") == core.REPOSITORY
            and repository["id"] == head.get("id") and run["status"] == "completed"
            and run["event"] in ("pull_request", "push", "workflow_dispatch")
            and run["conclusion"] in ("failure", "cancelled", "startup_failure")
            and run["run_attempt"] == attempt < MAX_ATTEMPTS)


def current_source(run):
    if run["event"] != "pull_request":
        if run["head_branch"] != "main":
            return False
        branch = core.gh("branches/main")
        return branch["protected"] and branch["commit"]["sha"] == run["head_sha"]
    if len(run["pull_requests"]) != 1:
        return False
    recorded, = run["pull_requests"]
    pull = core.gh(f"pulls/{core.number(recorded['number'])}")
    repository = run["repository"]["id"]
    return (pull["id"] == recorded["id"] and pull["state"] == "open"
            and (pull["head"]["repo"] or {}).get("id") == pull["base"]["repo"]["id"] == repository
            and pull["base"]["ref"] == "main" and pull["base"]["sha"] == recorded["base"]["sha"]
            and pull["head"]["sha"] == run["head_sha"] == recorded["head"]["sha"])


def jobs_for(run_id):
    for page in range(1, 101):
        jobs = core.gh(f"actions/runs/{run_id}/jobs?filter=all&per_page=20&page={page}")["jobs"]
        core.require(type(jobs) is list and len(jobs) <= 20, "Invalid Actions job page")
        yield from jobs
        if len(jobs) < 20:
            return
    raise ValueError("Actions job inventory is too large")


def unavailable_runner(job):
    if (job["status"] != "completed" or job["conclusion"] not in ("cancelled", "failure", "startup_failure")
            or job["runner_id"] not in (0, None) or job["steps"]):
        return False
    check = job["check_run_url"].removeprefix(f"https://api.github.com/repos/{core.REPOSITORY}/check-runs/")
    if not check.isascii() or not check.isdecimal():
        return False
    annotations = core.gh(f"check-runs/{core.number(check)}/annotations?per_page=100")
    return any(note["annotation_level"] == "failure" and note["message"] == ACQUISITION_ERROR for note in annotations)


def rerun_route(run_id, jobs):
    latest = {}
    queued = []
    for job in jobs:
        if job["status"] != "completed":
            queued.append(job)
            continue
        previous = latest.get(job["name"])
        if previous is not None and previous["run_attempt"] == job["run_attempt"]:
            # Several unselected matrix jobs can share a literal placeholder name.
            if all(row["conclusion"] == "skipped" and not row["steps"] and not row["runner_id"]
                   for row in (previous, job)):
                continue
            return None
        if previous is None or previous["run_attempt"] < job["run_attempt"]:
            latest[job["name"]] = job
    for job in queued:
        executed = latest.get(job["name"], {})
        # A partial rerun can leave a queued shadow of an already assigned job.
        if not (job["status"] == "queued" and job["run_attempt"] > 1 and executed.get("runner_id")
                and all(job[key] == executed[key] for key in ("run_attempt", "labels", "created_at"))
                and all(job.get(key) is None for key in ("runner_id", "runner_name", "runner_group_id", "completed_at", "conclusion"))):
            return None
    missing = []
    for job in latest.values():
        if job["conclusion"] in ("success", "skipped"):
            continue
        if unavailable_runner(job):
            missing.append(core.number(job["id"]))
            continue
        failed = [step["name"] for step in job["steps"] if step["conclusion"] in ("failure", "cancelled", "timed_out")]
        if job["conclusion"] != "failure" or failed != [CONSEQUENTIAL.get(job["name"])]:
            return None
    if len(missing) == 1:
        return f"jobs/{missing[0]}/rerun"
    if missing:
        return f"runs/{run_id}/rerun-failed-jobs"
    return None


def retry(run_id, attempt, *, dry_run=False):
    run_id = core.number(run_id)
    route = f"actions/runs/{run_id}"
    run = core.gh(route)
    if not eligible(run, attempt) or not current_source(run):
        print("Run is stale, ineligible, or at its retry limit.")
        return
    rerun = rerun_route(run_id, jobs_for(run_id))
    if rerun is None:
        print("No isolated hosted runner acquisition failure to retry.")
        return
    if not eligible(core.gh(route), attempt) or not current_source(run):
        print("A newer source or attempt superseded this run.")
        return
    if not dry_run:
        subprocess.run(["gh", "api", "--method", "POST", f"repos/{core.REPOSITORY}/actions/{rerun}"],
                       check=True, timeout=45)
    print(f"{'Would request' if dry_run else 'Requested'} retry {attempt + 1}/{MAX_ATTEMPTS}: {rerun}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run")
    parser.add_argument("attempt", type=int)
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args()
    retry(args.run, args.attempt, dry_run=args.dry_run)
