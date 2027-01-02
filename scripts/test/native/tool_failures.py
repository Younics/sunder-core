"""Exercise refusal and crash recovery using disposable projects and the staged tool."""
import json
import os
from pathlib import Path
import shutil
import uuid


MARKER = ".sunder-generated-output"
JOURNAL = ".sunder-output-transaction.json"


def must(ok, message):
    if not ok:
        raise ValueError(message)


def unchanged(root, expected):
    must(snapshot(root) == expected, f"Unexpected changes in {root.name}")


def snapshot(root):
    return {p.relative_to(root): p.read_bytes() for p in root.rglob("*") if p.is_file()}


def diagnostics(root, invoke):
    invoke("new", root, "--language", "c", "--package-id", "test.new", "--package-name", "Test",
           failure="does not exist")
    invoke("generate", "--project", root, "--project", root, failure="Repeated argument")
    invoke("generate", "--locked", failure="Unknown argument")
    invoke("build", "--project", failure="Missing value")
    for package_id, error in [("a" * 110, "109"), ("../outside", "Package id"), ("con.example", "reserved")]:
        target = root.parent / "refused"
        invoke("new", target, "--language", "c", "--package-id", package_id, "--package-name", "Test", failure=error)
        must(not target.exists(), "Invalid project was created")
    generated = root / "build/generated"
    expected = snapshot(generated)
    project = root / "sunder.package.json"
    service = root / "src/services/greetings.sunder.json"
    for path, before, after, error in [
            (project, b'"toolVersion": "', b'"toolVersion": "9.', "exact sunder-native version"),
            (project, b":greet\"", b":another\"", "Unknown or repeated"),
            (service, b'"greet"', b'"submit"', "portable native identifier"),
            (service, b'"name"', b'"class"', "portable native identifier"),
            (service, b'"name"', b'"../name"', "portable native identifier"),
            (service, b'"idempotent"', b'"unexpected"', "idempotency"),
            (service, b'"maxLength": 256', b'"maxLength": 8193', "bounded string"),
            (service, b'"string"', b'null', "Omit optional fields")]:
        data = path.read_bytes()
        must(data.count(before) >= 1, "Missing negative test input")
        path.write_bytes(data.replace(before, after, 1))
        invoke("generate", failure=error)
        unchanged(generated, expected)
        path.write_bytes(data)
    second = service.with_name("another.sunder.json")
    second.write_bytes(service.read_bytes().replace(b'"greetings"', b'"another"'))
    invoke("generate", failure="Duplicate native function")
    second.unlink()
    marker = Path(str(generated) + MARKER)
    data = marker.read_bytes()
    marker.unlink()
    invoke("generate", failure="without a sunder-native ownership marker")
    marker.write_bytes(b"other generator")
    invoke("generate", failure="Unrecognized ownership marker")
    marker.write_bytes(data)
    unchanged(generated, expected)
    if os.name != "nt":
        saved = root / "retained"
        generated.rename(saved)
        generated.symlink_to(saved, target_is_directory=True)
        invoke("generate", failure="symbolic link")
        generated.unlink()
        saved.rename(generated)
        unchanged(generated, expected)


def changed_sources(root, invoke):
    dist = root / "dist"
    before = snapshot(dist)
    cmake = root / "CMakeLists.txt"
    original = cmake.read_bytes()
    # Force the change after the tool captured the inputs and before the
    # compiler returns. No polling, filesystem timing or slow build is needed.
    for name in ("sunder.package.json", "Cargo.lock" if (root / "Cargo.lock").exists() else "build/generated/bindings.json"):
        path = root / name
        data = path.read_bytes()
        cmake.write_bytes(original + f'\nfile(APPEND "${{CMAKE_CURRENT_SOURCE_DIR}}/{name}" " ")\n'.encode())
        invoke("pack", "--locked", failure="Project inputs changed")
        must(path.read_bytes() == data + b" ", "The source edit was not exercised")
        unchanged(dist, before)
        path.write_bytes(data)
    cmake.write_bytes(original)


def recovery(root, invoke):
    # Exercise Pack's four renames as one unit. Stop after recovery with the
    # CMake SDK intentionally absent so no subsequent build obscures the result.
    parent = root / "dist"
    dev = parent / "sunder-dev"
    archive, = parent.glob("*.sunderpkg")
    journal = Path(str(dev) + JOURNAL)
    sidecar = Path(str(archive) + MARKER)
    own = sidecar.read_bytes()
    sidecar.unlink()
    invoke("pack", failure="without a sunder-native ownership marker")
    must(archive.is_file(), "Unowned archive removed")
    sidecar.write_bytes(own)
    for name in (dev.name + ".stage-manual", archive.name + ".backup-user", journal.name + ".write-mine"):
        (parent / name).write_bytes(b"author data")
    original = snapshot(parent)

    def stage():
        token = str(uuid.uuid4())
        entries = []
        for final in (dev, archive):
            staged = Path(str(final) + ".stage-" + uuid.uuid4().hex)
            if final == dev:
                staged.mkdir()
                (staged / "new").write_bytes(b"new")
            else:
                staged.write_bytes(b"new archive")
            Path(str(staged) + MARKER).write_bytes(own)
            for suffix in ("", MARKER):
                entries.append(dict(finalPath=str(final) + suffix, stagedPath=str(staged) + suffix,
                                    backupPath=str(final) + suffix + ".backup-" + token, existed=True))
        record = dict(schemaVersion=1, token=token, coordinatorPath=str(dev), outputs=entries)
        journal.write_text(json.dumps(record), encoding="utf-8")
        return record

    record = stage()
    saved = journal.read_bytes()
    # A syntactically valid archive name outside dist is never recoverable.
    outsider = root / archive.name
    outsider.write_bytes(b"keep")
    for row in record["outputs"][2:]:
        for key in ("finalPath", "stagedPath", "backupPath"):
            row[key] = row[key].replace(str(archive), str(outsider))
    journal.write_text(json.dumps(record), encoding="utf-8")
    before = snapshot(parent)
    invoke("build", failure="unsafe paths")
    unchanged(parent, before)
    must(outsider.read_bytes() == b"keep", "Recovery followed a foreign path")
    journal.write_bytes(saved)
    record = json.loads(saved)
    entries = record["outputs"]
    for entry in entries:
        Path(entry["finalPath"]).rename(entry["backupPath"])
    # A new owner at a backed-up path must survive even if the build died
    # before the first stage made it to the destination.
    dev.mkdir()
    (dev / "unrelated").write_bytes(b"keep")
    before = snapshot(parent)
    invoke("build", failure="preserving both versions")
    unchanged(parent, before)
    shutil.rmtree(dev)
    for entry in entries[:3]:
        Path(entry["stagedPath"]).rename(entry["finalPath"])
    backup = Path(entries[3]["backupPath"])
    backup.unlink()
    before = snapshot(parent)
    invoke("build", failure="Refusing to recover unowned output")
    unchanged(parent, before)
    backup.write_bytes(b"another owner")
    before = snapshot(parent)
    invoke("build", failure="Unrecognized ownership marker")
    unchanged(parent, before)
    backup.write_bytes(own)
    project = root / "sunder.package.json"
    definition = json.loads(project.read_bytes())
    definition.update(id="renamed.project", version="2.0.0-rc.2")
    project.write_text(json.dumps(definition), encoding="utf-8")
    Path(str(journal) + ".installed").write_bytes(record["token"][:8].encode())
    invoke("build", failure="Set SUNDER_SDK")
    unchanged(parent, original)
    record = stage()
    for entry in record["outputs"]:
        Path(entry["finalPath"]).rename(entry["backupPath"])
        Path(entry["stagedPath"]).rename(entry["finalPath"])
    Path(str(journal) + ".installed").write_text(record["token"] + "\n", encoding="ascii")
    invoke("build", failure="Set SUNDER_SDK")
    must(archive.read_bytes() == b"new archive" and (dev / "new").read_bytes() == b"new",
         "Committed output was rolled back")
    must(not journal.exists() and not any(Path(entry["backupPath"]).exists() for entry in record["outputs"]),
         "Transaction was not retired")
    # A previously absent destination may have appeared between the ownership
    # check and the attempted rename. Its still-present stage proves it is foreign.
    shutil.rmtree(dev)
    Path(str(dev) + MARKER).unlink()
    record = stage()
    for entry in record["outputs"][:2]:
        entry["existed"] = False
    journal.write_text(json.dumps(record), encoding="utf-8")
    dev.mkdir()
    (dev / "unrelated").write_bytes(b"keep")
    invoke("build", failure="without a sunder-native ownership marker")
    must((dev / "unrelated").read_bytes() == b"keep", "Rollback deleted an unrelated destination")
    for entry, content in original.items():
        if content == b"author data":
            must((parent / entry).read_bytes() == content, "Removed user-owned neighbor")
