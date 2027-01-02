#!/usr/bin/env python3
"""Verify an independently identified CMake SDK by building two isolated consumers."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import zipfile

import worker_conformance as peer


# Every public Worker symbol must link from the installed header in both
# languages, including methods not exercised by a particular process fixture.
ABI_V1 = """run_v1 kind count member item get_text get_bool get_integer get_number scalar_count
write write_value write_bool write_integer write_number reply_value domain emit cancelled report_generation_fault
free ok result_value result_bytes error_code result_cancelled result_host_error propagate object parse serialize
get stored_setting set delete contains_state state_keys read_file write_file delete_file log environment scope
discover provider report_invariant watch invoke subscribe register_content read_content""".split()


def linkage(sdk):
    source = (sdk / "include/sunder.h").read_text(encoding="utf-8")
    functions = re.findall(r"^((?:const )?\w+ \*?)(sunder_\w+)\(([^;{}]*)\);", source, re.MULTILINE)
    if sorted(name for _, name, _ in functions) != sorted("sunder_" + name for name in ABI_V1):
        raise ValueError("Unexpected C ABI v1 inventory")
    lines = ["static int check_linkage(void) {"]
    for result, name, args in functions:
        lines += [f"    {result}(*volatile link_{name})({args}) = &{name};",
                  f"    if (!link_{name}) return 0;"]
    lines += ["    return 1;", "}"]
    return lines


def header(sdk):
    rpc = peer.CORPUS["rpc"]
    def literal(value):
        return json.dumps(value, ensure_ascii=False)
    def source(value):
        return literal(peer.compact(value).decode())
    methods = [dict(providerId=peer.PROVIDER["providerId"], serviceId=rpc["serviceId"], methodId=name,
                    kind="server-stream" if name in ("watch", "relay") else "unary",
                    errors=rpc["declaredErrors"].get(name, []))
               for name in ("echo", "watch", "domain", "undeclared-domain", "forward", "relay", "scope", "files", "withdraw")]
    registration = dict(**peer.PACKAGE, candidateLifecycle=True, generationLifecycle=True,
                        authHandler=True, callbackHandlers=["sign-in"], storageMigrations=peer.MIGRATIONS["plans"],
                        providers=[peer.PROVIDER], methods=methods)
    domain = rpc["domainFault"]["error"]
    private = rpc["undeclaredDomainFault"]["thrownError"]
    lines = ["#define REGISTRATION " + source(registration),
             "#define PACKAGE_ID " + literal(peer.PACKAGE["packageId"]),
             "#define SHUTDOWN_REASON " + literal(peer.LIFE["shutdownReason"]),
             "#define DATA_KEY " + literal(peer.DATA["key"]), "#define DATA_VALUE " + literal(peer.DATA["value"]),
             "#define UNARY_MESSAGE " + literal(rpc["unary"]["request"]["message"]),
             "#define UNARY_RESULT " + source(rpc["unary"]["result"]),
             "#define STREAM_MESSAGE " + literal(rpc["stream"]["request"]["message"]),
             "#define DOMAIN_DETAILS " + source(domain["details"]), "#define DOMAIN_CODE " + literal(domain["code"]),
             "#define DOMAIN_MESSAGE " + literal(domain["message"]), "#define UNDECLARED_CODE " + literal(private["code"]),
             "#define UNDECLARED_MESSAGE " + literal(private["message"]),
             "static const char *const events[] = {" + ",".join(map(source, rpc["stream"]["events"])) + "};",
             "struct action { const char *key, *kind, *destination; int precedence; };",
             "static const struct action actions[] = {"]
    for action in peer.MIGRATIONS["dynamicActions"]:
        lines.append("{" + ",".join("0" if action[k] is None else literal(action[k])
                     for k in ("key", "kind", "destinationKey", "precedence")) + "},")
    return "\n".join([*lines, "};", *linkage(sdk), ""])


def install(archive, sha, dest):
    if hashlib.sha256(archive.read_bytes()).hexdigest() != sha:
        raise ValueError("CMake SDK checksum mismatch")
    with zipfile.ZipFile(archive) as z:
        expected = {"lib/cmake/Sunder/SunderConfig.cmake", "lib/cmake/Sunder/SunderConfigVersion.cmake",
                    "LICENSE", "README.md", "include/sunder.h", "include/sunder.hpp", "include/sunder_ui.h",
                     "include/sunder_ui.hpp", "THIRD-PARTY-NOTICES.txt", "rust-library-notices.txt"}
        libraries = {"lib/libsunder_c.a", "lib/sunder_c.lib"}
        if (len(z.namelist()) != len(expected) + 1 or not expected.issubset(z.namelist())
                or not libraries.intersection(z.namelist()) or sum(i.file_size for i in z.infolist()) > 128 << 20):
            raise ValueError("Unexpected CMake package contents")
        if (b"crossbeam-channel " not in z.read("THIRD-PARTY-NOTICES.txt")
                or b"Rust" not in z.read("rust-library-notices.txt")):
            raise ValueError("Incomplete native dependency notices")
        for item in z.infolist():
            path = dest / item.filename
            path.parent.mkdir(parents=True, exist_ok=True)
            with path.open("xb") as f:
                f.write(z.read(item))


def test(archive, sha, env):
    match = re.fullmatch(r"Sunder-(\d+\.\d+\.\d+)-((?:win|linux|osx)-(?:x64|arm64))\.zip", archive.name)
    if not match:
        raise ValueError("Invalid SDK name")
    version, rid = match.groups()
    with tempfile.TemporaryDirectory() as work:
        work = Path(work).resolve()
        sdk = work / "relocated SDK"
        install(archive, sha, sdk)
        project = work / "source"
        shutil.copytree(peer.ROOT / "languages/cpp/tests", project)
        (project / "corpus.h").write_text(header(sdk), encoding="utf-8")
        for lang in ("c", "cpp"):
            directory = work / lang
            def configure(required, build):
                return ["cmake", "-S", str(project), "-B", str(build), "-G", "Ninja", "-DCONSUMER=" + lang,
                        "-DREQUIRED_SDK=" + required, "-DREQUIRED_RID=" + rid, "-DCMAKE_BUILD_TYPE=MinSizeRel",
                        "-DSDK_ROOT=" + str(sdk)]
            wrong = subprocess.run(configure("0.0.0", work / ("wrong-" + lang)), cwd=work, env=env,
                                   stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=60)
            if not wrong.returncode or "SunderConfig.cmake" not in wrong.stdout or "0.0.0" not in wrong.stdout:
                raise ValueError("Missing version refusal: " + wrong.stdout)
            foreign = "x64" if rid.endswith("-arm64") else "arm64"
            wrong = subprocess.run([*configure(version, work / ("foreign-" + lang)), "-DFOREIGN_CPU=" + foreign],
                                   cwd=work, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                   text=True, timeout=60)
            if not wrong.returncode or f"This Sunder distribution requires {rid}/" not in wrong.stdout:
                raise ValueError("Missing architecture refusal: " + wrong.stdout)
            subprocess.run(configure(version, directory), cwd=work, env=env, check=True, timeout=60)
            subprocess.run(["cmake", "--build", str(directory)], cwd=work, env=env, check=True, timeout=120)
            exe = directory / ("consumer.exe" if os.name == "nt" else "consumer")
            cases = ["shared_contract", "candidate_discard_and_legacy_normalization", "authenticated_outcomes",
                     "transport_vectors", "control_tokens", "callback_auth_and_cancellation",
                     "mediated_data_and_single_use_payloads", "generation_fault_withdraws_admission"]
            if lang == "cpp":
                cases += ["independent_lanes", "stream_order_overflow_and_drain", "scoped_content_and_shutdown_order",
                          "late_resource_results_release_before_cancel_terminal", "protocol_rejections"]
            subprocess.run([sys.executable, "-B", peer.__file__, str(exe), *["Worker.test_" + c for c in cases]],
                           cwd=work, env=env, check=True, timeout=300)
            print(lang, hashlib.sha256(exe.read_bytes()).hexdigest(), flush=True)
        if hashlib.sha256(archive.read_bytes()).hexdigest() != sha:
            raise ValueError("SDK changed during consumption")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--archive", required=True, type=Path)
    parser.add_argument("--sha256", required=True)
    args = parser.parse_args()
    env = {k: v for k, v in os.environ.items() if not k.startswith(("CARGO", "RUST", "NODE", "DOTNET"))
           and k not in ("GH_TOKEN", "GITHUB_TOKEN", "NUGET_API_KEY", "Sunder_DIR", "Sunder_ROOT", "CMAKE_PREFIX_PATH")}
    test(args.archive.resolve(strict=True), args.sha256, env)
