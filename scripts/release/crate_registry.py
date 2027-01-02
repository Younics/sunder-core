"""Publish the already tested sunder-sdk archive through Cargo's registry Web API."""
import io
from http.client import IncompleteRead
import os
import re
import struct
import tarfile
import time
import tomllib
from urllib.error import HTTPError, URLError
from urllib.request import HTTPRedirectHandler, Request, build_opener

import package_metadata as metadata
import read_retry
import release_coordinates as c

NAME = "sunder-sdk"
API = "https://crates.io/api/v1/crates/"
INDEX = "https://index.crates.io/su/nd/" + NAME
STATIC = "https://static.crates.io/crates/" + NAME + "/"
HEADERS = {"User-Agent": "Sunder SDK publisher (https://github.com/Younics/sunder-core)"}
LIMIT = 4 << 20


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def get(url):
    c.require(url.startswith((API, STATIC)) or url == INDEX, "Unexpected crates.io endpoint")

    def read():
        try:
            with build_opener(NoRedirect).open(Request(url, headers=HEADERS), timeout=30) as response:
                body = response.read(LIMIT + 1)
                c.require(response.status == 200 and 0 < len(body) <= LIMIT, "Invalid crates.io response")
                return body
        except HTTPError as error:
            if error.code != 404:
                raise
            error.close()
            return None

    return read_retry.read(read, "crates.io read")


def history():
    raw = get(INDEX)
    if raw is None:
        # A newly registered name may not have reached the index yet. The
        # registry also treats hyphen/underscore names as equivalent.
        c.require(get(API + NAME) is None and get(API + NAME.replace("-", "_")) is None,
                  "The crate name is already in use or the registry index is behind")
        return {}
    versions = {}
    for line in raw.splitlines():
        item = c.decode(line)
        version = item["vers"]
        metadata.version_key(version)
        c.require(item["name"] == NAME and version not in versions and type(item["yanked"]) is bool,
                  "Ambiguous Rust package history")
        versions[version] = (c.sha(item["cksum"]), item["yanked"])
    c.require(versions, "Missing published crate versions")
    return versions


def owner():
    expected = os.environ.get("CRATES_IO_OWNER_ID")
    c.require(expected, "Configure the approved numeric CRATES_IO_OWNER_ID on the protected release environment")
    return c.number(expected)


def check_owner():
    owners = c.decode(get(API + NAME + "/owners") or b"{}").get("users", [])
    expected = owner()
    c.require(sum(item.get("kind") == "user" and c.number(item["id"]) == expected for item in owners) == 1,
              "The expected crates.io account does not own sunder-sdk")


def channel(version, checksum, *, bootstrap=False):
    """Choose credentials only after checking ownership, versions and existing bytes."""
    versions = history()
    owner()
    if not versions:
        c.require(bootstrap, "The first Rust publication requires an explicit native SDK release")
        return "bootstrap"
    check_owner()
    if version in versions:
        c.require(versions[version] == (c.sha(checksum), False), "Existing crate differs or was yanked")
        return "verified"
    c.require(not bootstrap, "Rust publishing authority changed: the bootstrap name is now occupied")
    c.require(metadata.version_key(version) > max(map(metadata.version_key, versions)),
              "Refusing to backfill a Rust release")
    return "trusted"


def upload_body(raw, version, commit):
    """Read Cargo's normalized manifest and preserve the original tarball verbatim."""
    c.require(0 < len(raw) <= LIMIT and re.fullmatch(r"\d+\.\d+\.\d+", version), "Invalid Rust SDK input")
    prefix = f"{NAME}-{version}/"
    selected = {}
    with tarfile.open(fileobj=io.BytesIO(raw), mode="r:gz") as archive:
        expanded = 0
        for index, item in enumerate(archive):
            expanded += item.size
            c.require(index < 128 and item.isfile() and item.name.startswith(prefix) and expanded <= LIMIT,
                      "Invalid crate contents")
            name = item.name[len(prefix):]
            if name in ("Cargo.toml", "README.md", ".cargo_vcs_info.json"):
                c.require(name not in selected, "Duplicate crate metadata")
                selected[name] = archive.extractfile(item).read()
    c.require(c.decode(selected[".cargo_vcs_info.json"]) == dict(git=dict(sha1=c.sha(commit, 40)),
              path_in_vcs="languages/rust"), "Rust SDK came from another source")
    manifest = tomllib.loads(selected["Cargo.toml"].decode())
    package = manifest["package"]
    c.require(manifest.keys() <= {"package", "features", "lib", "dependencies", "profile"}
              and package["name"] == NAME and package["version"] == version
              and manifest["lib"]["name"] == "sunder" and package["build"] is False
              and package["repository"] == "https://github.com/" + c.REPOSITORY and package["readme"] == "README.md"
              and not {"license-file", "links", "publish"}.intersection(package), "Unexpected Rust SDK manifest")
    deps = []
    for name, dep in sorted(manifest["dependencies"].items()):
        c.require(dep.keys() <= {"features", "version", "optional", "default-features"}
                  and re.fullmatch(r"\d+(?:\.\d+){0,2}", dep["version"]), "Review the new Rust dependency form")
        deps.append(dict(name=name, version_req="^" + dep["version"], features=dep.get("features", []),
                         optional=dep.get("optional", False), default_features=dep.get("default-features", True),
                         target=None, kind="normal", registry=None))
    payload = dict(name=NAME, vers=version, deps=deps, features=manifest["features"],
                   authors=package.get("authors", []), description=package["description"],
                   homepage=package.get("homepage"), documentation=package.get("documentation"),
                   keywords=package.get("keywords", []), categories=package.get("categories", []),
                   readme=selected["README.md"].decode(), readme_file=package["readme"], repository=package["repository"],
                   license=package["license"], license_file=None, badges={}, links=None, rust_version=package["rust-version"])
    return b"".join(struct.pack("<I", len(data)) + data for data in (c.canonical(payload), raw))


def submit(data, token):
    c.require(token and token.isascii() and all(32 < ord(char) < 127 for char in token), "Missing or invalid crates.io credential")
    headers = dict(HEADERS, Authorization=token, Accept="application/json")
    headers["Content-Type"] = "application/octet-stream"
    request = Request(API + "new", data=data, headers=headers, method="PUT")
    try:
        with build_opener(NoRedirect).open(request, timeout=90) as response:
            reply = response.read(65537)
            c.require(response.status == 200 and len(reply) <= 65536 and not c.decode(reply).get("errors"),
                      "crates.io did not accept the upload")
    except HTTPError as error:
        error.close()
        if error.code not in (409, 408, 429, 500, 502, 503, 504):
            raise ValueError(f"crates.io rejected the upload (HTTP {error.code})") from None
    except (URLError, ConnectionError, IncompleteRead, TimeoutError):
        pass  # Resolve an uncertain response by reading; never repeat a PUT.


def verify(version, checksum, *, wait=False, require_owner=True):
    name = metadata.archive_name("crate", NAME, version)
    for delay in ((0, 2, 4, 8, 15, 30, 45) if wait else (0,)):
        if delay:
            time.sleep(delay)
        raw = get(INDEX)
        if raw is None:
            continue
        rows = [c.decode(line) for line in raw.splitlines()]
        matches = [row for row in rows if row["vers"] == version]
        if not matches:
            continue
        c.require(len(matches) == 1 and matches[0]["name"] == NAME and matches[0]["yanked"] is False
                  and matches[0]["cksum"] == c.sha(checksum), "Published Rust SDK index differs")
        data = get(STATIC + name)
        if data is not None:
            c.require(c.digest(data) == checksum, "Published Rust SDK bytes differ")
            if require_owner:
                check_owner()
            return
    raise ValueError("The exact Rust SDK is not available yet; preserve the tested archive and resume publication")


def publish(archive, version, sha, commit, credential):
    raw = c.read(archive, LIMIT)
    c.require(archive.name == metadata.archive_name("crate", NAME, version) and c.digest(raw) == c.sha(sha),
              "Unexpected retained Rust archive")
    payload = upload_body(raw, version, commit)
    selected = channel(version, sha, bootstrap=credential == "bootstrap")
    if selected != "verified":
        c.require(credential == selected, "Rust publishing authority changed")
        submit(payload, os.environ.get("CARGO_REGISTRY_TOKEN"))
    verify(version, sha, wait=True)
