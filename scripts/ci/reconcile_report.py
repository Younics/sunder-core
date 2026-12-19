"""Reconcile a failed upload of one completed test report, without rerunning tests."""
import argparse
import os
from pathlib import Path
import re
import stat
import tempfile
from zipfile import ZipFile

import report
from release_coordinates import number, require, sha
import read_retry


def report_files(directory):
    require(directory.is_dir() and not directory.is_symlink(), "Missing report directory")
    files = {}
    for path in directory.rglob("*"):
        relative = path.relative_to(directory)
        if any(part.startswith(".") for part in relative.parts):
            continue  # upload-artifact excludes hidden files by default.
        require(not path.is_symlink(), "Report links are not supported")
        if not path.is_dir():
            require(path.is_file(), "Expected regular report files")
            files[relative.as_posix()] = path
    require(files, "Empty test report")
    return files


def compare_zip(path, files):
    remaining = dict(files)
    parents = {p.as_posix() + "/" for name in files for p in Path(name).parents if p != Path(".")}
    with ZipFile(path) as archive:
        for item in archive.infolist():
            kind = stat.S_IFMT(item.external_attr >> 16)
            if item.is_dir():
                require(kind in (0, stat.S_IFDIR) and item.filename in parents, "Unexpected report directory")
                parents.remove(item.filename)
                continue
            source = remaining.pop(item.filename, None)
            require(source and kind in (0, stat.S_IFREG) and item.file_size == source.stat().st_size,
                    "Unexpected or duplicate report member")
            with archive.open(item) as uploaded, source.open("rb") as local:
                while chunk := uploaded.read(1024 * 1024):
                    require(local.read(len(chunk)) == chunk, "Uploaded report bytes differ")
                require(not local.read(1), "Uploaded report is incomplete")
    require(not remaining, "Missing report files")


def reconcile(name, directory, *, allow_absent):
    attempt = number(os.environ["GITHUB_RUN_ATTEMPT"])
    require(re.fullmatch(rf"sunder-(results|diagnostics)-selected-[a-z0-9-]+-attempt-{attempt}", name),
            "Expected a report from the current attempt")
    files = report_files(directory)
    path, origin = report.run_origin()
    response = report.github(f"{path}/artifacts?name={name}&per_page=2")
    rows = response["artifacts"]
    require(type(rows) is list and len(rows) == response["total_count"] and len(rows) <= 1,
            "Ambiguous test report")
    if not rows and allow_absent:
        return None
    require(rows, "The upload retry did not retain the report")
    row = rows[0]
    require(row["name"] == name and row["expired"] is False
            and all(row["workflow_run"].get(k) == v for k, v in origin.items()), "Foreign or expired report")
    identifier = number(row["id"])
    size = int(number(row["size_in_bytes"]))
    require(size <= 2 * 1024**3 and row["digest"].startswith("sha256:"), "Invalid report metadata")
    digest = sha(row["digest"][7:])
    endpoint = f"repos/{os.environ['GITHUB_REPOSITORY']}/actions/artifacts/{identifier}/zip"
    with tempfile.TemporaryDirectory() as scratch:
        archive = Path(scratch) / "report.zip"
        read_retry.verified_download(lambda: ["gh", "api", "--allow-escape-sequences", endpoint],
                                     archive, size, digest, "Core test report")
        compare_zip(archive, files)
    return identifier


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("name")
    parser.add_argument("directory", type=Path)
    parser.add_argument("--allow-absent", action="store_true")
    args = parser.parse_args()
    identifier = reconcile(args.name, args.directory, allow_absent=args.allow_absent)
    if identifier is not None:
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
            output.write(f"artifact_id={identifier}\n")
