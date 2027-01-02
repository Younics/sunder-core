#!/usr/bin/env python3
"""Compare the pinned compiler's public declarations and the four shipped headers."""
import difflib
import hashlib
import html
from pathlib import Path
import re
import sys

ROOT = Path(__file__).resolve().parents[2]
BASELINE = ROOT / "eng/test-oracles/native-sdk.api.txt"


def public_api(docs):
    def text(fragment):
        return " ".join(html.unescape(re.sub(r"<[^>]*>", "", fragment)).split())

    lines = []
    for header in sorted((ROOT / "languages/cpp/include").glob("*.h*")):
        lines.append(f"{header.name} {hashlib.sha256(header.read_bytes()).hexdigest()}")
    items = {}
    for path in docs.rglob("*.html"):
        data = path.read_text(encoding="utf-8")
        declaration = re.search(r'<pre class="rust item-decl">(.*?)</pre>', data, re.DOTALL)
        if not declaration:
            continue  # module index or private-module redirect
        key = path.relative_to(docs).with_suffix("").as_posix()
        if key in ("worker/enum.Value", "worker/macro.json"):
            # Re-exported serde_json APIs have their own implementation and
            # version in Cargo.lock. Keep their public paths in this inventory.
            items[key] = ["re-export"]
            continue
        methods = [text(section) for section in re.findall(r'<h4 class="code-header">(.*?)</h4>', data, re.DOTALL)]
        explicit = data.split('id="synthetic-implementations"', 1)[0].split('id="blanket-implementations"', 1)[0]
        traits = [text(section) for section in re.findall(r'<h3 class="code-header">(.*?)</h3>', explicit, re.DOTALL)]
        items[key] = [text(declaration[1]), *sorted(t for t in traits if " for " in t),
                      *sorted(m for m in methods if m.startswith("pub "))]
    if not {"worker/struct.Context", "worker/trait.Package", "ui/struct.Client"} <= items.keys():
        raise ValueError("Missing compiled native SDK documentation")
    for key in sorted(items):
        lines.extend(["", key, *items[key]])
    return "\n".join(lines) + "\n"


def check(docs):
    expected = BASELINE.read_text(encoding="utf-8")
    actual = public_api(docs)
    if expected != actual:
        print("".join(difflib.unified_diff(expected.splitlines(True), actual.splitlines(True), "reviewed", "compiled")))
        raise ValueError("Review native SDK API changes and version compatibility before updating the inventory")


if __name__ == "__main__":
    print(public_api(Path(sys.argv[1])), end="")
