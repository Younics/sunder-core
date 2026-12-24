"""Reject a nested helper or library that needs Rosetta on its target Mac."""
import os
from pathlib import Path
import subprocess
import sys


# Thin and universal Mach-O magic, including the 64-bit fat header.
MAGIC = {bytes.fromhex(word) for word in ("feedface", "feedfacf", "cafebabe", "cafebabf")}
MAGIC |= {word[::-1] for word in MAGIC}


def verify(root: Path, rid: str) -> None:
    arch = {"osx-arm64": "arm64", "osx-x64": "x86_64"}[rid]
    count = 0

    def fail(error):
        raise error

    for directory, _, files in os.walk(root, onerror=fail):
        for name in files:
            path = Path(directory) / name
            if path.is_symlink():
                continue  # The real file has its own entry in the signed bundle.
            with path.open("rb") as stream:
                if stream.read(4) not in MAGIC:
                    continue
            if subprocess.run(["lipo", str(path), "-verify_arch", arch], check=False).returncode:
                raise ValueError(f"{path.relative_to(root)} lacks required native architecture {arch}")
            count += 1
    if not count:
        raise ValueError(f"No Mach-O files found in {root}")
    print(f"Verified {arch} in {count} native components of {root.name}")


if __name__ == "__main__":
    verify(Path(sys.argv[1]).resolve(strict=True), sys.argv[2])
