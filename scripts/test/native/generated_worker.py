"""Verify generated service boundaries independently of sunder-native's test client."""
import json
import os

import worker_conformance as wire


def services(package, rid, *, scalars=False):
    peer = wire.Worker()
    peer.setUp()
    try:
        manifest = json.loads((package / "manifest/sunder-package.json").read_bytes(), object_pairs_hook=wire.unique)
        owner = dict(packageId=manifest["id"], packageVersion=manifest["version"])
        providers = [{k: row[k] for k in wire.PROVIDER} for row in manifest["provides"]]
        providers.sort(key=lambda row: row["providerId"])
        entry = "worker.exe" if os.name == "nt" else "worker"
        image = peer.content / entry
        image.write_bytes((package / "payload/runtime" / rid / "bin" / entry).read_bytes())
        image.chmod(0o500)
        peer.start(executable=image, package=owner, providers=providers)
        peer.frame(wire.compact(peer.hello))
        peer.expect("worker.ready", **peer.ident, contributions=dict(settingsSchema=None, storageMigrations=[],
                    callbackHandlers=[], authHandler=False, candidateLifecycle=False, generationLifecycle=False,
                    migrationPreparationLifecycle=True, operationalOutcomesV1=True, rpcProviders=providers))
        peer.send("host.start-candidate")
        peer.expect("worker.candidate-started")
        peer.send("host.commit-generation", **wire.FENCE)
        peer.expect("worker.generation-committed", **wire.FENCE)
        peer.send("host.prepare-storage-migrations", **wire.FENCE)
        peer.expect("worker.storage-migrations-prepared", **wire.FENCE)
        peer.send("host.activate", sessionGeneration=wire.GENERATION, workspaceRootPath=str(peer.workspace))
        peer.expect("worker.activated", sessionGeneration=wire.GENERATION)
        cases = 0

        def call(method, request, expected=None, *, literal=None):
            nonlocal cases
            cases += 1
            service = "greetings" if method == "greet" else "time"
            provider, = [p for p in providers if p["contractId"] == owner["packageId"] + "." + service]
            name = "call-" + str(cases)
            invoke = peer.invocation(method, name, request)
            invoke.update(providerId=provider["providerId"], serviceId=service)
            invoke["context"].update(callerPackageId=owner["packageId"], callerPackageVersion=owner["packageVersion"])
            invoke["context"]["provider"].update(owner, **provider)
            body = wire.compact(invoke)
            if literal is not None:
                # Keep the original JSON numeric token, including digits that
                # a conversion to binary64 would round away.
                peer.assertEqual(body.count(b'"TOKEN"'), 1)
                body = body.replace(b'"TOKEN"', literal.encode("ascii"))
            peer.frame(body)
            if expected is not None:
                result = peer.expect("worker.result", id=name, value=expected)
                if isinstance(expected, bool):
                    peer.assertIs(result["value"], expected)
            else:
                diagnostic = peer.expect("worker.provider-fault-diagnostic", invocationId=name,
                                         providerId=provider["providerId"], serviceId=service, methodId=method)
                peer.assertEqual(diagnostic["exceptionFingerprint"], wire.digest(diagnostic["exceptionType"].encode()))
                peer.assertNotIn(b"private", wire.compact(diagnostic))
                peer.answer(diagnostic)
                peer.expect("worker.error", id=name, error=dict(kind="provider-fault", code="rpc.provider.handler-fault",
                                                               message="The process provider handler failed."))

        if scalars:
            score = dict(label="🌻\0a", itemCount=-4, ratio=0.5, enabled=True)
            call("score", score, -4)
            call("score", dict(score, enabled=False), 0)
            call("score", dict(score, label=""), 0)
            for invalid in [dict(label="🌻" * 4), dict(itemCount=9), dict(itemCount=1.5),
                            dict(enabled=1), dict(ratio="0.5"), dict(extra="private")]:
                call("score", dict(score, **invalid))
            call("score", dict(score, itemCount=5))  # Valid request; out-of-bounds result.
            call("scale", dict(factor=1e308))  # Finite input; overflow in the handler.
            call("scale", dict(factor=1.25), 2.5)
            for number, expected in [("-9007199254740991", True), ("9007199254740991.0", False), ("-0", False),
                                     ("-0.01e+2", True), ("-3.0", True), ("9007199254740992", None),
                                     ("1.00000000000000000001", None), ("-1e-500", None)]:
                call("accept", dict(value="TOKEN"), expected, literal=number)
            call("score", score, -4)
        else:
            for name in ("Sunder App", "Ada", 'A & B: "C"', "Český  日本語", "🌻  Noor", "a\0b", "🌻" * 256):
                call("greet", dict(name=name), f"Hello from {manifest['name']}: {name}")
            for invalid in (None, [], {}, "private", dict(name=1), dict(name=False), dict(name=None),
                            dict(name=""), dict(name="🌻" * 257), dict(name="Ada", extra=True), dict(Name="Ada")):
                call("greet", invalid)
            call("greet", dict(name="Retry"), f"Hello from {manifest['name']}: Retry")
        peer.stop()
        peer.expect("worker.shutdown-ack", shutdownId=wire.LIFE["shutdownId"])
        peer.exit(0)
        return cases
    finally:
        peer.doCleanups()
