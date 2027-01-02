"""Exercise the native SDK over its real stdio pipes, without an installed Host.

Build `cargo build --frozen -p worker-conformance`, then pass its executable
as the first argument. Extra arguments select individual unittest cases.
"""
import base64
import copy
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import threading
import unittest


ROOT = Path(__file__).resolve().parents[3]
SPECS = ROOT / "specs/worker/v2/conformance"
CORPUS = json.loads((SPECS / "corpus.json").read_bytes())
LIFE = CORPUS["lifecycle"]
DATA = CORPUS["packageData"]
MIGRATIONS = CORPUS["storageMigrations"]
ACTIVATION = "1" * 32
GENERATION = LIFE["sessionGeneration"]
FENCE = dict(activationId=ACTIVATION, sessionGeneration=GENERATION)
PACKAGE = dict(packageId="test.native", packageVersion="1.0.0")
PROVIDER = dict(providerId="test.native.provider", contractId="test.native.messages",
                contractVersion="1.0.0", descriptorSha256="a" * 64, abiSha256="b" * 64)
END = "9999-12-31T23:59:59.9999999+00:00"
SNAPSHOT = dict(**PACKAGE, **PROVIDER, **FENCE, activationEpoch=1, endpointReference="remote",
                catalogRevision=1, state="active", faultCode=None)
STANDARD = dict(version=1, rpcValueBytes=33554432, valueDepth=64, valueNodes=4194304,
                objectMembers=65536, inlineDecodedBytes=4194304, contentReferenceBytes=268435456)
FLAGS = {"SUNDER_WORKER_OPERATIONAL_OUTCOMES_V1": "1", "SUNDER_RPC_EXTENDED_DEADLINE_V1": "1",
         "SUNDER_RPC_RECEIVER_OWNED_SCOPES": "1"}
EXECUTABLE = None


def compact(value):
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"), allow_nan=False).encode("utf-8")


def digest(data):
    return hashlib.sha256(data).hexdigest()


def unique(pairs):
    keys = [name.encode().lower() for name, _ in pairs]
    if len(set(keys)) != len(keys):
        raise ValueError("case-colliding key")
    return dict(pairs)


class Worker(unittest.TestCase):
    def setUp(self):
        self.assertEqual(CORPUS["formatVersion"], 1)
        self.assertEqual(set(CORPUS["categories"]), {
            "shutdown-order", "framing", "resource-profile", "transport-bounds", "json", "safe-integers",
            "data", "logging", "migration", "callback", "auth", "content", "scope", "cancel"})
        self.assertEqual(CORPUS["categories"]["shutdown-order"]["requirements"], [
            "cancel-and-drain-worker-originated-calls", "close-scopes-and-release-content-handles",
            "invoke-on-shutdown", "close-and-drain-logging-lane", "write-and-flush-shutdown-ack"])
        self.assertEqual(digest(compact(STANDARD)), "193ef7db23f37ba14b8a95a2b3e8f95324c5aae6f2f05313351eb8636a24dc9e")
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.content = self.root / "content"
        self.tmp = self.root / "temporary"
        self.workspace = self.root / "workspace"
        for path in (self.content, self.tmp / "payload", self.tmp / "rpc-content", self.workspace):
            path.mkdir(parents=True)
        (self.content / "input.bin").write_bytes(b"content")
        self.peer = None

    def start(self, flags=FLAGS, profile=STANDARD, *, executable=None, package=PACKAGE, providers=None):
        self.assertIsNone(self.peer)
        env = dict(SUNDER_WORKER_PROTOCOL=CORPUS["protocol"]["identity"],
                   SUNDER_PACKAGE_ID=package["packageId"], SUNDER_PACKAGE_VERSION=package["packageVersion"],
                   SUNDER_ACTIVATION_ID=ACTIVATION, SUNDER_SESSION_ID="test-session",
                   SUNDER_PACKAGE_CONTENT_ROOT=str(self.content), SUNDER_WORKER_TEMP_ROOT=str(self.tmp),
                   TEMP=str(self.tmp), TMP=str(self.tmp), TMPDIR=str(self.tmp), **flags)
        if os.name == "nt":
            env.update(SystemRoot=os.environ["SystemRoot"], WINDIR=os.environ["SystemRoot"])
        peer = subprocess.Popen([executable or EXECUTABLE], env=env, cwd=self.content, stdin=subprocess.PIPE,
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, close_fds=True)
        self.peer = peer
        self.addCleanup(self.close, peer)
        timer = threading.Timer(45, peer.kill)
        timer.start()
        self.addCleanup(timer.join)
        self.addCleanup(timer.cancel)
        self.ident = dict(**package, protocol=env["SUNDER_WORKER_PROTOCOL"], protocolVersion=CORPUS["protocol"]["version"],
                          sessionId=env["SUNDER_SESSION_ID"], activationId=ACTIVATION,
                          resourceProfileHash=digest(compact(profile)), challenge=LIFE["challenge"])
        self.hello = dict(type="host.hello", **self.ident,
                          providers=[PROVIDER] if providers is None else providers, resourceProfile=profile)
        self.ids = set()

    @staticmethod
    def close(peer):
        if peer.poll() is None:
            peer.kill()
        peer.wait(timeout=10)
        for stream in (peer.stdin, peer.stdout, peer.stderr):
            stream.close()

    def send(self, kind, /, **properties):
        self.frame(compact(dict(type=kind, **properties)))

    def frame(self, body, header="Content-Length: {{length}}\r\n\r\n"):
        frame = header.replace("{{length}}", str(len(body))).encode() + body
        for part in (frame[:3], frame[3:17], frame[17:21], frame[21:-1], frame[-1:]):
            self.peer.stdin.write(part)
            self.peer.stdin.flush()

    def expect(self, kind, /, **properties):
        header = self.peer.stdout.readline(128)
        match = re.fullmatch(rb"Content-Length: ([1-9][0-9]{0,7})\r\n", header)
        if not match:
            self.fail(f"Expected {kind}, invalid header: {header!r} (exit: {self.peer.poll()})")
        size = int(match[1])
        self.assertLessEqual(size, 64 * 1024 * 1024 + 65536)
        self.assertEqual(self.peer.stdout.read(2), b"\r\n")
        received = json.loads(self.peer.stdout.read(size).decode("utf-8"), object_pairs_hook=unique)
        self.assertEqual(received["type"], kind, received)
        if kind in CORPUS["envelopePropertySets"]:
            self.assertEqual(set(received), set(CORPUS["envelopePropertySets"][kind]))
        for key, value in properties.items():
            self.assertEqual(received[key], value, key)
        if "id" in received and "id" not in properties:
            self.assertRegex(received["id"], r"^[A-Za-z0-9_-]{1,128}$")
            self.assertNotIn(received["id"], self.ids)
            self.ids.add(received["id"])
        return received

    def answer(self, request, value=None):
        self.send("host.result", id=request["id"], value=value)

    def refuse(self, request, kind="cancelled", code="rpc.test.denied"):
        self.send("host.error", id=request["id"], error=dict(kind=kind, code=code, message="private host data",
                  dispatchState="not-dispatched", retrySafety="safe"))

    def ready(self, flags=FLAGS, profile=STANDARD):
        self.start(flags, profile)
        self.send("host.hello", **{k: v for k, v in self.hello.items() if k != "type"})
        contributions = dict(settingsSchema=None, storageMigrations=MIGRATIONS["plans"], callbackHandlers=["sign-in"],
                             authHandler=True, rpcProviders=[PROVIDER], candidateLifecycle=True, generationLifecycle=True,
                             migrationPreparationLifecycle=True)
        if "SUNDER_WORKER_OPERATIONAL_OUTCOMES_V1" in flags:
            contributions["operationalOutcomesV1"] = True
        self.expect("worker.ready", **self.ident, contributions=contributions)
        self.send("host.start-candidate")
        self.answer(self.expect("worker.logging-write", channel="event", level=2, eventName="prepare",
                                attributes={"committed": False}, exceptions=[]))
        self.expect("worker.candidate-started")

    def commit(self):
        self.send("host.commit-generation", **FENCE)
        self.answer(self.expect("worker.logging-write", attributes={"committed": True}))
        self.expect("worker.generation-committed", **FENCE)

    def activate(self, flags=FLAGS, profile=STANDARD):
        self.ready(flags, profile)
        self.commit()
        self.send("host.commit-generation", **FENCE)
        self.expect("worker.generation-committed", **FENCE)
        self.send("host.prepare-storage-migrations", **FENCE)
        self.answer(self.expect("worker.state-get", key=DATA["key"], mode="value"), dict(kind="inline", value=None))
        self.answer(self.expect("worker.state-list", prefix=None), dict(kind="inline", keys=[DATA["key"]]))
        self.expect("worker.storage-migrations-prepared", **FENCE)
        self.send("host.activate", sessionGeneration=GENERATION, workspaceRootPath=str(self.workspace))
        self.answer(self.expect("worker.migration-keys", store="state"), dict(keys=MIGRATIONS["dynamicKeys"]))
        for plan in copy.deepcopy(MIGRATIONS["plans"]):
            for rule in plan["rules"]:
                if rule["kind"] == "dynamic-cleanup":
                    rule["actions"] = MIGRATIONS["dynamicActions"]
            self.answer(self.expect("worker.migration-apply", **plan))
        item = dict(kind="inline", value=DATA["value"])
        self.answer(self.expect("worker.state-set", key=DATA["key"], value=item))
        self.answer(self.expect("worker.state-get", key=DATA["key"], mode="contains"), True)
        self.answer(self.expect("worker.state-get", key=DATA["key"], mode="value"), item)
        self.answer(self.expect("worker.state-delete", key=DATA["key"]))
        self.expect("worker.activated", sessionGeneration=GENERATION)

    def invocation(self, method, name, request=None, *, generation=GENERATION):
        provider = dict(SNAPSHOT, sessionGeneration=generation)
        context = dict(callerPackageId="client", callerPackageVersion="1.0.0", callDepth=1,
                       deadlineUtc=END, provider=provider)
        kind = "server-stream" if method in ("watch", "relay") else "unary"
        return dict(type="host.invoke", id=name, kind=kind, providerId=PROVIDER["providerId"],
                    serviceId=CORPUS["rpc"]["serviceId"], methodId=method, request=request, context=context)

    def invoke(self, *args, **kwargs):
        self.frame(compact(self.invocation(*args, **kwargs)))

    def stop(self):
        self.send("host.shutdown", shutdownId=LIFE["shutdownId"], reason=LIFE["shutdownReason"])

    def exit(self, code):
        self.assertEqual(self.peer.wait(timeout=10), code)
        self.assertEqual(self.peer.stdout.read(), b"")
        diagnostic = self.peer.stderr.read()
        if code == 0:
            self.assertEqual(diagnostic, b"")
        self.assertLess(len(diagnostic), 512)
        self.assertNotIn(b"private", diagnostic)
        self.peer = None

    def shutdown(self, *, sent=False):
        if not sent:
            self.stop()
        self.answer(self.expect("worker.logging-write", eventName="retired", level=1))
        self.expect("worker.shutdown-ack", shutdownId=LIFE["shutdownId"])
        self.exit(0)

    def diagnostic(self, name):
        request = self.expect("worker.provider-fault-diagnostic", invocationId=name, providerId=PROVIDER["providerId"])
        self.assertEqual(request["exceptionFingerprint"], digest(request["exceptionType"].encode()))
        self.assertNotIn(b"private", compact(request))
        self.answer(request)

    def test_shared_contract(self):
        self.activate()
        for operation in ("unary", "stream", "domainFault", "undeclaredDomainFault"):
            spec = CORPUS["rpc"][operation]
            name = spec["id"]
            self.invoke(spec["methodId"], name, spec["request"], generation=GENERATION + 1)
            if "result" in spec:
                self.expect("worker.result", id=name, value=spec["result"])
            elif "events" in spec:
                for event in spec["events"]:
                    self.expect("worker.event", id=name, value=event)
                self.expect("worker.complete", id=name)
            else:
                if spec.get("diagnosticRequired"):
                    self.diagnostic(name)
                self.expect("worker.error", id=name, error=spec["error"])
            self.send("host.cancel", id=name)
        self.shutdown()

    def test_transport_vectors(self):
        # Exercise the shared bytes through the installed Worker. Embed each
        # raw JSON fragment unchanged as the result of a live nested call.
        vectors = json.loads((SPECS / "transport-vectors.json").read_bytes())
        self.assertEqual(vectors["formatVersion"], 1)
        for case in vectors["vectors"]:
            with self.subTest(case=case["name"]):
                limits = dict(STANDARD)
                raw = (case["bodyUtf8"].encode() if "bodyUtf8" in case
                       else base64.b64decode(case["bodyBase64"], validate=True))
                if "maxMessageDepth" in case:
                    limits["valueDepth"] = case["maxMessageDepth"]
                if "maxFrameBytes" in case:
                    # Preserve the vector's excess over the effective frame ceiling.
                    limits["rpcValueBytes"] = 2048
                self.activate(profile=limits)
                self.invoke("forward", "transport")
                pending = self.expect("worker.invoke")
                outer = compact(dict(type="host.result", id=pending["id"], value=None))
                body = outer[:-5] + raw + b"}"
                if "maxFrameBytes" in case:
                    size = limits["rpcValueBytes"] + 65536 + len(raw) - case["maxFrameBytes"]
                    self.peer.stdin.write(f"Content-Length: {size}\r\n\r\n".encode())
                    self.peer.stdin.flush()
                else:
                    self.frame(body, case["header"])
                if case["valid"]:
                    self.expect("worker.result", id="transport", value=json.loads(raw))
                    self.shutdown()
                else:
                    self.exit(65)

    def test_control_tokens(self):
        version = CORPUS["semanticVersionBoundary"]
        unary = CORPUS["rpc"]["unary"]
        for case in [*CORPUS["safeIntegerTokens"],
                     dict(name="acceptedSuffixLength", valid=True), dict(name="rejectedSuffixLength", valid=False)]:
            with self.subTest(case=case["name"]):
                self.activate()
                call = self.invocation("echo", "check", unary["request"])
                if "token" in case:
                    prefix = b'"activationEpoch":'
                    raw = compact(call)
                    self.assertEqual(raw.count(prefix + b"1,"), 1)
                    body = raw.replace(prefix + b"1,", prefix + case["token"].encode() + b",")
                else:
                    call["context"]["callerPackageVersion"] = version["prefix"] + (
                        version["suffixCharacter"] * version[case["name"]])
                    body = compact(call)
                self.frame(body)
                if case["valid"]:
                    self.expect("worker.result", id="check", value=unary["result"])
                    self.shutdown()
                else:
                    self.exit(65)

    def test_profile_bounds_and_sibling(self):
        self.activate(profile=dict(STANDARD, rpcValueBytes=1024))
        self.invoke("oversize", "huge")
        error = self.expect("worker.error", id="huge")["error"]
        self.assertEqual(error["code"], "rpc.worker.response-limit")
        self.invoke("echo", "healthy")
        self.expect("worker.result", id="healthy", value=dict(accepted=True, request=None))
        self.shutdown()

    def test_candidate_discard_and_legacy_normalization(self):
        self.ready(flags={}, profile=dict(version=1, rpcValueBytes=67108864, valueDepth=64, valueNodes=8388608,
                                           objectMembers=131072, inlineDecodedBytes=8388608, contentReferenceBytes=536870912))
        self.shutdown()
        # A handler failure during a transition must run shutdown once. It
        # cannot produce a successful commit or a spurious shutdown ack.
        self.ready()
        self.send("host.commit-generation", **FENCE)
        self.refuse(self.expect("worker.logging-write", attributes={"committed": True}), "unavailable")
        self.answer(self.expect("worker.logging-write", eventName="retired", level=1))
        self.exit(65)
        self.activate(flags={})
        self.invoke("forward", "legacy")
        call = self.expect("worker.invoke")
        self.assertNotIn("parentInvocationId", call)
        self.refuse(call, "resource-exhausted")
        self.diagnostic("legacy")
        self.expect("worker.error", id="legacy", error=CORPUS["rpc"]["undeclaredDomainFault"]["error"])
        self.shutdown()

    def test_authenticated_outcomes(self):
        self.activate()
        self.invoke("forward", "handled", True)
        nested = self.expect("worker.invoke", parentInvocationId="handled", request=True)
        self.send("host.error", id=nested["id"], error=dict(CORPUS["rpc"]["domainFault"]["error"],
                  dispatchState="possibly-dispatched", retrySafety="unsafe"))
        self.expect("worker.result", id="handled", value=True)
        for outcome in CORPUS["operationalOutcomes"]:
            name = outcome["code"]
            self.invoke("forward", name)
            self.refuse(self.expect("worker.invoke", parentInvocationId=name), name)
            self.expect("worker.error", id=name, error=dict(kind="operational", code=name,
                        message="The provider could not complete the RPC operation."))
        self.invoke("forward", "nested")
        self.refuse(self.expect("worker.invoke", parentInvocationId="nested"), "unavailable", "rpc.provider.handler-fault")
        self.diagnostic("nested")
        self.expect("worker.error", id="nested", error=CORPUS["rpc"]["undeclaredDomainFault"]["error"])
        # A diagnostic accepted before the Host noticed cancellation commits
        # this invocation to the generic provider-fault terminal.
        self.invoke("undeclared-domain", "crossed")
        diagnostic = self.expect("worker.provider-fault-diagnostic", invocationId="crossed")
        self.send("host.cancel", id="crossed")
        self.answer(diagnostic)
        self.expect("worker.error", id="crossed", error=CORPUS["rpc"]["undeclaredDomainFault"]["error"])
        unary = CORPUS["rpc"]["unary"]
        self.invoke("echo", "after", unary["request"])
        self.expect("worker.result", id="after", value=unary["result"])
        self.shutdown()

    def test_stream_order_overflow_and_drain(self):
        self.activate(profile=dict(STANDARD, rpcValueBytes=2048))
        self.invoke("relay", "partial")
        call = self.expect("worker.subscribe", parentInvocationId="partial")
        self.send("host.event", id=call["id"], value="kept")
        self.refuse(call, "unavailable")
        self.expect("worker.event", id="partial", value="kept")
        self.assertEqual(self.expect("worker.error", id="partial")["error"]["code"], "unavailable")
        for name, count, event in (("count", 33, 1), ("bytes", 3, "x" * 1900)):
            self.invoke("relay", name)
            call = self.expect("worker.subscribe", parentInvocationId=name)
            self.send("host.event", id=call["id"], value="pause")
            paused = self.expect("worker.logging-write", eventName="paused")
            for _ in range(count):
                self.send("host.event", id=call["id"], value=event)
            self.expect("worker.cancel", id=call["id"])
            self.refuse(call)
            self.answer(paused)
            self.assertEqual(self.expect("worker.error", id=name)["error"]["code"], "resource-exhausted")
        self.shutdown()

    def test_independent_lanes(self):
        self.activate()
        streams = {}
        for i in range(32):
            name = f"relay{i}"
            self.invoke("relay", name)
            call = self.expect("worker.subscribe", parentInvocationId=name)
            streams[name] = call
        self.invoke("relay", "over")
        self.assertEqual(self.expect("worker.error", id="over")["error"]["code"], "resource-exhausted")
        self.invoke("forward", "finite")
        self.answer(self.expect("worker.invoke", parentInvocationId="finite"), "done")
        self.expect("worker.result", id="finite", value="done")
        for name, call in streams.items():
            self.send("host.cancel", id=name)
            self.expect("worker.cancel", id=call["id"])
            self.refuse(call)
            self.assertEqual(self.expect("worker.error", id=name)["error"]["kind"], "cancelled")
        self.shutdown()

    def upload(self, name, operation, field, contents):
        allocation = self.expect("worker.payload-allocate", length=len(contents))
        path = self.tmp / "payload" / name
        path.touch()
        self.answer(allocation, dict(handleId=name, length=len(contents), filePath=str(path)))
        mutation = self.expect(operation, **{field: dict(kind="payload", handleId=name,
                                                        length=len(contents), sha256=digest(contents))})
        self.assertEqual(path.read_bytes(), contents)
        path.unlink()
        self.answer(mutation)

    def download(self, name, operation, contents):
        path = self.tmp / "payload" / name
        path.write_bytes(contents)
        self.answer(self.expect(operation), dict(kind="payload", handleId=name, length=len(contents),
                                                filePath=str(path), sha256=digest(contents)))
        release = self.expect("worker.payload-release", handleId=name)
        path.unlink()
        self.answer(release)

    def test_mediated_data_and_single_use_payloads(self):
        self.activate()
        self.invoke("files", "files")
        large = "é".encode() * 32769
        self.upload("up", "worker.secrets-set", "value", large)
        self.download("down", "worker.secrets-get", large)
        self.answer(self.expect("worker.secrets-delete", key="large"))
        self.answer(self.expect("worker.settings-get", mode="stored"), dict(kind="inline", value=None))
        self.answer(self.expect("worker.settings-get", mode="effective"), dict(kind="inline", value="true"))
        self.answer(self.expect("worker.settings-set", value=dict(kind="inline", value="false")))
        self.answer(self.expect("worker.settings-delete", key="enabled"))
        self.upload("upload", "worker.files-write", "contents", b"\xff\0\1")
        self.download("download", "worker.files-read", b"\xff\0\1")
        self.answer(self.expect("worker.files-delete", relativePath="folder/data"))
        self.expect("worker.result", id="files", value=None)
        self.shutdown()

    def open_content(self):
        self.invoke("scope", "own")
        self.answer(self.expect("worker.scope-open", deadlineUtc=None, parentInvocationId="own", receiverOwned=True),
                    dict(scopeId="scope", deadlineUtc=END))
        self.answer(self.expect("worker.discover", scopeId="scope"), dict(revision=1, sequence=1,
                    providers=[SNAPSHOT], resetRequired=False))
        self.answer(self.expect("worker.get-provider", scopeId="scope", endpointReference="remote"), SNAPSHOT)
        register = self.expect("worker.content-register", scopeId="scope", endpointReference="remote")
        self.assertEqual(Path(register["filePath"]).resolve(), self.content / "input.bin")
        reference = dict(id="ref", length=7, sha256=digest(b"content"), mediaType="application/octet-stream",
                         fileName="input.bin", expiresAtUtc=END, repeatability="single-use")
        self.answer(register, reference)
        self.answer(self.expect("worker.invoke", scopeId="scope", parentInvocationId="own", request=reference), reference)
        return self.expect("worker.content-open", scopeId="scope", reference=reference)

    def test_scoped_content_and_shutdown_order(self):
        self.activate()
        call = self.open_content()
        path = self.tmp / "rpc-content" / "data"
        path.write_bytes(b"content")
        self.answer(call, dict(handleId="read", filePath=str(path)))
        pending = self.expect("worker.invoke", parentInvocationId="own", request={"size": 7})
        self.stop()
        self.expect("worker.cancel", id=pending["id"])
        self.refuse(pending)
        release = self.expect("worker.content-release", scopeId="scope", handleId="read")
        path.unlink()
        self.answer(release)
        self.answer(self.expect("worker.scope-close", scopeId="scope"))
        self.shutdown(sent=True)

    def test_late_resource_results_release_before_cancel_terminal(self):
        self.activate()
        for method, operation, cleanup in (("scope", "worker.scope-open", "worker.scope-close"),
                                           ("files", "worker.payload-allocate", "worker.payload-release")):
            self.invoke(method, method)
            call = self.expect(operation)
            self.send("host.cancel", id=method)
            self.expect("worker.cancel", id=call["id"])
            if method == "scope":
                self.answer(call, dict(scopeId="late", deadlineUtc=END))
            else:
                path = self.tmp / "payload" / "late"
                path.touch()
                self.answer(call, dict(handleId="late", length=call["length"], filePath=str(path)))
            self.answer(self.expect(cleanup))
            self.assertEqual(self.expect("worker.error", id=method)["error"]["kind"], "cancelled")
        call = self.open_content()
        self.send("host.cancel", id="own")
        self.expect("worker.cancel", id=call["id"])
        path = self.tmp / "rpc-content" / "late"
        path.write_bytes(b"content")
        self.answer(call, dict(handleId="late", filePath=str(path)))
        self.answer(self.expect("worker.content-release", scopeId="scope", handleId="late"))
        self.answer(self.expect("worker.scope-close", scopeId="scope"))
        self.assertEqual(self.expect("worker.error", id="own")["error"]["kind"], "cancelled")
        self.shutdown()

    def test_callback_auth_and_cancellation(self):
        self.activate()
        start = dict(callbackSessionId="session", handlerId="sign-in",
                     callbackUri="https://callback.invalid/", purpose=None, parameters={"key": "value"})
        for op, response, args in (
            ("callback-start", "callback-started", start),
            ("callback-complete", "callback-completed", dict(handlerId="sign-in", callbackSessionId="session", queryValues={"key": None})),
            ("callback-cancel", "callback-cancelled", dict(handlerId="sign-in", callbackSessionId="session", reason="expired")),
            ("auth-status", "auth-status", {}),
            ("auth-connect", "auth-connected", dict(authSessionId="auth", callbackUri=start["callbackUri"])),
            ("auth-complete", "auth-completed", dict(authSessionId="auth", queryValues={})),
            ("auth-disconnect", "auth-disconnected", {}),
        ):
            self.send("host." + op, **FENCE, id=op, value=args)
            value = self.expect("worker." + response, **FENCE, id=op)["value"]
            if op == "callback-cancel":
                self.assertIsNone(value)
            else:
                self.assertEqual(value["packageId"], PACKAGE["packageId"])
        self.send("host.callback-start", **FENCE, id="paused", value=dict(start, purpose="pause"))
        pending = self.expect("worker.state-get", mode="contains")
        self.send("host.contribution-cancel", **FENCE, id="paused")
        self.expect("worker.cancel", id=pending["id"])
        self.refuse(pending)
        self.assertEqual(self.expect("worker.contribution-error", **FENCE, id="paused")["error"]["code"],
                         "worker.contribution-cancelled")
        self.shutdown()

    def test_generation_fault_withdraws_admission(self):
        self.activate()
        self.invoke("withdraw", "retiring")
        self.expect("worker.generation-fault", **FENCE, code="fixture.failed")
        self.invoke("echo", "crossed")
        self.send("host.cancel", id="crossed")
        self.shutdown()

    def test_protocol_rejections(self):
        for case in ("profile", "activation", "unknown", "duplicate", "stale", "fence", "commit", "authority",
                     "unprepared", "extra", "forged", "unsorted", "reused", "damaged", "escaped"):
            with self.subTest(case=case):
                if case in ("profile", "activation"):
                    self.start()
                    request = dict(self.hello)
                    request.pop("type")
                    request["resourceProfileHash" if case == "profile" else "activationId"] = "0" * 64
                    self.send("host.hello", **request)
                elif case in ("commit", "unprepared", "unsorted"):
                    self.ready()
                    self.commit()
                    if case == "commit":
                        self.send("host.commit-generation", activationId=ACTIVATION, sessionGeneration=GENERATION + 1)
                    elif case == "unprepared":
                        self.send("host.activate", sessionGeneration=GENERATION, workspaceRootPath=str(self.workspace))
                    else:
                        self.send("host.prepare-storage-migrations", **FENCE)
                        self.answer(self.expect("worker.state-get"), dict(kind="inline", value=None))
                        self.answer(self.expect("worker.state-list"), dict(kind="inline", keys=["z", "a"]))
                else:
                    self.activate()
                    if case == "unknown":
                        self.send("host.cancel", id="unknown")
                    elif case == "duplicate":
                        self.invoke("forward", "dup")
                        pending = self.expect("worker.invoke")
                        self.send("host.cancel", id="dup")
                        self.expect("worker.cancel", id=pending["id"])
                        self.send("host.cancel", id="dup")
                    elif case == "stale":
                        self.invoke("echo", "stale", generation=GENERATION - 1)
                    elif case == "fence":
                        self.send("host.auth-status", id="wrong", activationId=ACTIVATION,
                                  sessionGeneration=GENERATION + 1, value={})
                    elif case == "authority":
                        self.send("host.result", id="unknown", value=None)
                    elif case == "extra":
                        self.send("host.auth-status", id="extra", **FENCE, value={"extra": True})
                    elif case == "forged":
                        self.invoke("forward", "outer")
                        call = self.expect("worker.invoke")
                        self.send("host.error", id=call["id"], error=dict(kind="unavailable", code="rpc.busy",
                                  message="private", dispatchState="not-dispatched", retrySafety="safe", details={}))
                    elif case == "reused":
                        self.invoke("files", "files")
                        large = "é".encode() * 32769
                        self.upload("reused", "worker.secrets-set", "value", large)
                        path = self.tmp / "payload" / "reused"
                        path.write_bytes(large)
                        self.answer(self.expect("worker.secrets-get"), dict(kind="payload", handleId="reused",
                                    filePath=str(path), length=len(large), sha256=digest(large)))
                    elif case in ("damaged", "escaped"):
                        call = self.open_content()
                        path = self.tmp / ("rpc-content" if case == "damaged" else "payload") / "untrusted"
                        path.write_bytes(b"corrupt" if case == "damaged" else b"content")
                        self.answer(call, dict(handleId="read", filePath=str(path)))
                        self.answer(self.expect("worker.content-release", scopeId="scope", handleId="read"))
                self.exit(65)


if __name__ == "__main__":
    EXECUTABLE = Path(sys.argv.pop(1)).resolve(strict=True)
    unittest.main(verbosity=2)
