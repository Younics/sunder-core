# Sunder Worker Protocol V2

This document defines the clean-break isolated Runtime protocol selected by the exact Host capability
`worker-protocol.v2`. Its wire identity is `sunder.worker.v2` with protocol version `2`.

Worker V2 is the isolated Runtime boundary. A package's module or standalone executable
runs in a supervised process and registers contributions through its Worker SDK. Neither the Host nor the child process
loads, discovers, or adapts `ISunderRuntimePackageModule`.

## Evolution

- Every Manifest V1 Runtime target has exact kind `worker` and requires `worker-protocol.v2`.
- `dotnet`, `process`, a missing Worker capability, or any additional Worker protocol version is invalid.
- The Host selects the protocol before process launch and sets `SUNDER_WORKER_PROTOCOL` to the selected wire identity.
- `host.hello` and `worker.ready` must bind the same exact identity and version.
- There is no in-band negotiation, probing, downgrade, or fallback after launch.
- A Host without V2 support rejects the target during compatibility validation before starting its executable.
- Current .NET and Node tooling emit `worker-protocol.v2`.
- Manifest V3 also accepts `native-worker`, an exact-RID executable with
  `native-worker.v1` and `worker-protocol.v2`. This profile has no execution
  runtime or module ABI. Each approved image runs directly, without arguments,
  under process supervision with the Host account's access.

## Transport

V2 uses a standard-stream transport with fail-closed framing rules:

- standard input is Host-to-worker protocol traffic;
- standard output is worker-to-Host protocol traffic;
- standard error is a bounded emergency diagnostic channel only;
- every frame has exactly one canonical `Content-Length` header followed by strict UTF-8 JSON;
- unknown envelope types, unknown properties, duplicate or ASCII-case-colliding properties, invalid ordering, and reused ids are fatal;
- the Host clears the inherited environment and supplies only explicit package/protocol/path values, activation-owned temporary-directory values, Windows system-root values, and macOS `__CF_USER_TEXT_ENCODING` required for OS runtime support; it supplies no `PATH`, home, locale, or language-runtime selector;
- malformed protocol, lifecycle deadline failure, transport-queue exhaustion, or unexpected process exit faults the exact package activation; per-call stream-consumer exhaustion is isolated as described below. Host-managed bounded recovery creates a new activation after retirement is proven, without replaying calls or retargeting old endpoints.
- The current Host allows up to two minutes for generation commit, migration preparation, and activation acknowledgement. The shorter process-handshake deadline does not bound package-owned generation startup work.

Control frames stay bounded. Data that cannot safely fit after JSON encoding uses a Host-issued ephemeral payload
handle. A transport payload handle only moves bytes for one protocol operation. It is not an RPC content reference
and carries none of the content store's owner, audience, generation, endpoint, expiry, repeatability, or use-count
authority.

### Runtime resource profiles

The Runtime supplies one closed, hashed effective profile during `host.hello`.
The App's saved selection is applied at the next Runtime start, not retroactively
to an active process. Worker SDKs validate and use the reported profile.

| Per-value/item limit | Standard | Large / current ceilings |
| --- | ---: | ---: |
| Encoded RPC request, response or stream event | 32 MiB | 64 MiB |
| JSON value depth (not causal RPC call depth) | 64 | 64 |
| Value nodes | 4,194,304 | 8,388,608 |
| Members per object | 65,536 | 131,072 |
| Decoded inline binary | 4 MiB | 8 MiB |
| Host-mediated content item | 256 MiB | 512 MiB |

These are per-value limits, not session or project totals. Large bytes should use
authority-bound content references and large collections should be paged/streamed.
Existing explicit custom values remain custom; selecting a built-in preset uses
the current definition on the next Runtime start. Older SDKs that cannot support
the Large ceilings reject that profile; there is no silent downgrade.

Write queues remain bounded to eight RPC values and stream-consumer queues to
two values in bytes, with their separate message-count limits. These are admission
ceilings, not reservations or preallocations. Content aggregates remain capped at
1 GiB per call, 4 GiB per package and 8 GiB per Runtime. Content-reference count
scaling uses a fixed 64 MiB reference scale rather than the mutable Standard preset.

## Composition And Lifecycle

Candidates prepare without a writable workspace or ordinary Host calls. Before granting a new writer ownership,
the Host closes admission, drains the retiring generation's calls, and proves the previous Worker stopped.
Unchanged Workers retained across publication keep their ownership. The Host never enumerates, copies, or restores
the persistent workspace for startup, reload, update, or recovery.

1. `host.hello` / `worker.ready`
   - The worker validates the exact sanitized process environment.
   - The worker invokes configuration once and returns one immutable contribution catalog.
   - No background, generation-owned, callback, auth, or RPC work may start.
2. `host.start-candidate` / `worker.candidate-started`
   - A .NET worker awaits every `ISunderWorkerLifecycleService.PrepareCandidateAsync` in registration order, then invokes its optional non-destructive candidate-start callback.
   - Failure prevents publication.
   - A discarded candidate proceeds directly to reverse-order lifecycle-service shutdown without a generation commit or activation.
3. `host.commit-generation` / `worker.generation-committed`
   - The Host supplies the exact activation id and reserved candidate session generation. This fence is not public yet.
   - A .NET worker awaits every lifecycle service's generation commit in registration order, then invokes its optional generation-commit callback; inbound dispatch remains closed.
   - Retrying that exact commit is idempotent; a different commit is fatal.
4. `host.prepare-storage-migrations` / `worker.storage-migrations-prepared` (only for Workers with declared plans)
   - After generation commit and writer retirement, the Host supplies the exact committed activation id and session generation.
   - The worker invokes its optional pre-migration callback with a generation-fenced read-only state surface.
   - Only `worker.state-get`, `worker.state-list`, and required transport-payload cleanup are admitted. Settings,
     state mutation, files, secrets, RPC, callbacks, auth, and provider dispatch remain closed.
   - The Host validates the declared plans and awaits their preparation before sending any activation grant.
5. `host.activate` / `worker.activated`
   - The Host has verified the candidate RPC graph. The candidate is still hidden from the public catalog and external callers.
   - The Host supplies `workspaceRootPath`; the Worker binds it exactly once. Configuration, candidate start, generation commit, and migration preparation have no workspace path.
   - Ordinary Worker-originated Host calls and dependency RPC now resolve against the exact candidate generation. A failed owner's committed writes remain in place.
   - Declared storage migrations run before lifecycle-service and option-level activation callbacks. A .NET Worker awaits each lifecycle service in registration order, then its option-level activation callback, before acknowledging.
   - After every Worker acknowledges, the Host publishes the package and UI snapshot, promotes the candidate provider endpoints, emits `SessionGenerationChanged`, and opens external admission.

Host-mediated logging has a separate lifecycle lane and may be used by candidate, generation, activation, active,
and shutdown callbacks. The worker drains that lane before acknowledging shutdown.

The initial commit fixes the worker activation's minimum session generation, and `host.activate` must echo that
generation exactly. If the same process activation survives a later session publication, an inbound RPC provider
snapshot may carry that later `sessionGeneration`. A value later than the initial commit is valid; a value lower
than the initial commit is a fatal protocol violation.

After successful activation, a .NET worker monitors each lifecycle service's stable `Completion` task. An unexpected
fault or cancellation reports a worker failure for the exact active generation. `worker.generation-fault` reports a bounded failure for the exact active generation. The Host fences the report by
activation and generation and withdraws only that generation. A valid lifecycle fault
retains the control/logging transport during bounded cancellation and shutdown, then
terminates its worker. The report may cross an already-requested shutdown after the
Host has acknowledged that generation's activation. Malformed, duplicate, or foreign
reports remain protocol failures. Protocol failures also fault the process activation
through the supervised process boundary.

`host.shutdown` may retire an active generation or discard a prepared candidate. The worker cancels inbound work,
drains handlers and worker-originated Host calls, releases Host-issued handles and call scopes, runs its option-level
shutdown callback, shuts prepared lifecycle services down in reverse registration order, disposes package-owned
composition, drains logging, sends `worker.shutdown-ack`, and exits. The Host kills the process tree if the shared
shutdown deadline expires.

The .NET SDK uses the same once-only shutdown owner for lifecycle/startup faults and
Host retirement. It drains admitted package work and cancellation callbacks while DI
is usable. A failed activation reports failure and may exit without a successful
shutdown acknowledgement. The Host observes that exit under the same shutdown
deadline. The SDK independently bounds cleanup, including noncooperative callbacks;
expiry never permits disposal beneath unfinished handlers. Broken transport aborts
new Host-call admission and leaves unproven cleanup to process containment.

Runtime binds the projection and records the containment identity before authorizing
package execution. On macOS and Linux the Supervisor receives file descriptors over
a private channel inherited by the Runtime. It launches only the bundled gate.
Runtime verifies the gate's image and process group, then supplies the approved
recipe on that launch's private socket. `execve` preserves the PID and birth identity.
Runtime verifies the new executable and group before attaching the Worker. Only
the Runtime and Worker exchange Worker V2 frames.

The Unix parent waits for root exit with `waitid(WNOWAIT)`, signals the group
while the kernel still reserves the child PID, then reaps the child. Losing the
Runtime channel retires that Runtime's groups. Losing the parent wakes Runtime's
per-Worker lifetime waits. Recovery requires verified process identities and
evidence of an empty group before lease removal. Worker code must not call `setsid`
or move itself or descendants to another process group. Portable Unix process
groups cannot prove containment of an arbitrary descendant after it detaches.

Windows creates the suspended Worker and assigns its kernel-enforced Job in
one operation. Only the three standard pipe handles are inherited. The Host
drains each Worker's synchronous redirected stdout/stderr
pipes on two owned readers, not shared ThreadPool workers. Reads are 4 KiB, with
4-KiB pause / 2-KiB resume backpressure thresholds; idle Workers cannot occupy Runtime's shared dispatch
threads merely by leaving an output pipe open. Consumer cancellation does not
acknowledge native-read settlement: containment disposal awaits the actual readers.
This does not change framing, protocol limits, process containment or App supervision
deadlines.

## Immutable Contributions

`worker.ready` contains one closed contribution catalog:

- `settingsSchema`: an optional canonical settings schema;
- `storageMigrations`: immutable state and secret startup migration plans;
- `callbackHandlers`: the immutable package-local callback-handler ids;
- `authHandler`: whether the reserved authentication handler is present;
- `rpcProviders`: the implemented schema-first RPC provider identities;
- `candidateLifecycle` and `generationLifecycle`: whether the implemented option callbacks or composition lifecycle services exist;
- `migrationPreparationLifecycle`: required `true`, confirming support for the exact-generation preparation barrier.

Registration closes when `worker.ready` is sent. No contribution can appear, disappear, or change for that process
activation. The Host validates manifest declarations, local RPC descriptor hashes, settings schema, RPC providers,
and the required reserved values before constructing `ActiveLoadedPackage` registrations.

The Host creates direct remote handler registrations. It does not create a fake contribution registry, package
module, or managed package lifecycle participant. The supervised child process is the Host-side lifecycle boundary.

## Invocation Envelopes

The only implemented Host-to-worker work envelope is schema-first RPC `host.invoke`. Its root property set is exactly
`type`, `id`, `kind`, `providerId`, `serviceId`, `methodId`, `request`, and `context`. Its `context` property set is
exactly `callerPackageId`, `callerPackageVersion`, `deadlineUtc`, `callDepth`, and `provider`. Its `provider` property
set is exactly `packageId`, `packageVersion`, `providerId`, `contractId`, `contractVersion`, `descriptorSha256`,
`abiSha256`, `activationId`, `activationEpoch`, `sessionGeneration`, `endpointReference`, `catalogRevision`, `state`, and
`faultCode`. Required nullable properties such as `faultCode` are present with JSON `null`; properties are not omitted
and no additional properties are accepted.

```json
{
  "type": "host.invoke",
  "id": "hostCall1",
  "kind": "unary",
  "providerId": "example.provider",
  "serviceId": "messages",
  "methodId": "send",
  "request": { "message": "hello" },
  "context": {
    "callerPackageId": "caller.package",
    "callerPackageVersion": "1.0.0",
    "deadlineUtc": "2026-08-04T12:00:00.0000000Z",
    "callDepth": 1,
    "provider": {
      "packageId": "example.package",
      "packageVersion": "1.0.0",
      "providerId": "example.provider",
      "contractId": "example.rpc",
      "contractVersion": "1.0.0",
      "descriptorSha256": "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
      "abiSha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
      "activationId": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
      "activationEpoch": 1,
      "sessionGeneration": 8,
      "endpointReference": "rpc1_example",
      "catalogRevision": 1,
      "state": "active",
      "faultCode": null
    }
  }
}
```

`kind` is exactly `unary` or `server-stream`. A unary call terminates with `worker.result` or `worker.error`. A
server-stream call emits ordered `worker.event` frames followed by `worker.complete` or `worker.error`.
In either direction a valid remote error follows the events already accepted in the receiver's queue.
Consumers can observe partial results before the error and must not infer success or replay the call.
Local cancellation, queue overflow and transport failure can discard unread events.
The provider snapshot must identify the registered package, process activation, provider, and contract, be active and
unfaulted, and meet the generation floor established by the initial commit. `host.cancel` is advisory but must be
drained to a terminal frame within the cancellation deadline.

The `server-stream` kind is an RPC provider stream; Manifest V1 has no parallel package-scoped Runtime operation or
stream transport. Callback and auth work use their dedicated Host-stamped lifecycle envelopes, and dynamic storage
key migration uses bounded Host-mediated migration requests.

Worker-to-Host requests use worker-issued ids. They never carry caller identity. The Host stamps identity from the
authenticated process activation and applies the active session lease. A target requiring
`rpc.extended-deadline.v1` receives `SUNDER_RPC_EXTENDED_DEADLINE_V1=1` in its sanitized process environment; this
causes the official SDKs to add nullable `parentInvocationId` to `worker.invoke`, `worker.subscribe`, and
`worker.scope-open`. Non-opted targets omit the field and retain the original strict V1 envelopes. The Host requires
the field exactly for opted-in targets, accepts a non-null value only when it identifies a live Host-owned call, and
derives deadline/depth from Host state, never from worker-supplied values. Without explicit independent-call ownership,
it conservatively inherits the earliest deadline and greatest depth across live calls for that process, so omission or
a null parent cannot escape an inbound invocation. This is a legacy compatibility fallback, not causal attribution.

`rpc.call-ownership.v1` explicitly permits a Worker to run activation-owned work independently
of inbound requests. It uses the same required nullable `parentInvocationId` field in both
official SDKs. A live named parent caps the child's deadline; null starts a root bounded by
the normal Host deadline policy and activation retirement. Other inbound calls, including
watches, do not cap that deadline. The Host still derives identity and parent validity from
its own state. A named child has its named parent's depth plus one; a null parent starts at depth one.
Unrelated watches, independent roots and deeper siblings do not contribute to that depth. Existing call scopes
retain their Host-owned ancestry even when a later request declares a null or shallower parent: opening or reusing
a scope cannot reset nesting. Named children also retain their parent's deadline cap.
This capability deliberately authorizes independent roots; it is not proof that arbitrary
worker code retained its request ancestry. Without the capability, conservative V1 inheritance
is unchanged. Ordinary request-owned work must retain its SDK parent and cancellation token;
activation-owned work must suppress request execution-context flow and use its owning
service's cancellation token. No scope or content authority is extended by starting a root.

The default causal-nesting guard allows 128 levels. It bounds runaway nested recursion, not total requests,
sequential calls, sibling fan-out, observation count or session duration. The first child beyond the guard is
rejected before dispatch with `rpc.call.depth-limit`; its bounded diagnostic includes the attempted depth,
limit and recent package/service/method path, never request arguments. The provider remains active and its
caller may handle the rejection. Independent work is unaffected. If the failure propagates through already
dispatched ancestors, their dispatch metadata still reflects possible effects; it is not rewritten to
`not-dispatched`. Real concurrency, observation, queue, payload, deadline and retirement limits remain separate
and may be reached first. A cycle that completes each call before scheduling another root is not growing
nesting and is not diagnosed as recursion by this guard.

The implemented capabilities are:

| Capability | Methods |
| --- | --- |
| Settings | `worker.settings-get`, `worker.settings-set`, `worker.settings-delete` |
| State | `worker.state-get`, `worker.state-set`, `worker.state-delete`, `worker.state-list` |
| Files | `worker.files-read`, `worker.files-write`, `worker.files-delete` |
| Secrets | `worker.secrets-get`, `worker.secrets-set`, `worker.secrets-delete` |
| Storage migration | `worker.migration-keys`, `worker.migration-apply` |
| Logging | `worker.logging-write`, `worker.provider-fault-diagnostic` |
| RPC | `worker.scope-open`, `worker.scope-close`, `worker.get-provider`, `worker.report-invariant-violation`, `worker.discover`, `worker.watch`, `worker.invoke`, `worker.subscribe`, `worker.content-register`, `worker.content-open`, `worker.content-release` |
| Transport payload | `worker.payload-allocate`, `worker.payload-release` |

Worker requests terminate with `host.result`, ordered `host.event` plus `host.complete`, or `host.error`.
`worker.cancel` is subject to the same terminal-drain rule.

Admission has independent bounded lanes for finite operations and long-lived observations. Worker-to-Host
`worker.watch` and `worker.subscribe` share the observation lane (default 32); other ordinary requests share the
finite-operation lane (default 32). Host-to-worker provider streams have a separate observation lane (default 64)
from unary/contribution work (default 64). Pending activation waiters and cancelled calls awaiting terminal drain
still consume their own lane. Cleanup and logging retain their separate bounded lanes. Admission never queues a
handler waiting for another handler to release a slot. A valid ordinary request rejected by Host process admission
receives a call-local `resource-exhausted` `host.error` (`rpc.worker.call-limit` or `rpc.worker.stream-limit`) with
`not-dispatched` / `safe`; malformed envelopes, forged parent ids, duplicate ids, and protocol violations remain faults.
Host advertises this admission/outcome support with the sanitized process variable
`SUNDER_WORKER_OPERATIONAL_OUTCOMES_V1=1`. Without that advertisement, a new SDK retains the original combined
worker-to-Host admission count and legacy provider-failure normalization so a Host without the operational-outcomes extension never receives
an unknown operational outcome or more calls than its original combined bound permits.
An SDK recognizing that advertisement acknowledges it with optional
`worker.ready.contributions.operationalOutcomesV1: true`. The property must be absent or true.
Until that exact Worker acknowledgement, a new Host preserves the old combined admission budget
and rejects operational outcomes from that Worker. This also protects old SDKs which ignore the
new environment variable. Callback/auth contribution work shares the finite lane, never the
observation lane, once both peers have opted in.

An SDK-generated or authenticated Host `resource-exhausted`, `unavailable` (except `rpc.provider.handler-fault`), or `deadline-exceeded` failure escaping
a .NET or Node provider is normalized to a **provider-reported operational outcome**, not forwarded Host authority:
`worker.error.error` has exactly `kind: "operational"`, `code`, and bounded `message`. `code` is exactly
`resource-exhausted`, `unavailable`, or `deadline-exceeded`. Details, dispatch/retry claims, and other codes are
forbidden. Host discards the worker message and creates its own kind, message, and `rpc.provider.<code>` error.
The enclosing call is `possibly-dispatched` / `unsafe` unless the broker knows that unary method is idempotent.
A nested admission rejection never proves that an enclosing mutation was not dispatched and never permits replay.
These outcomes neither grant permission nor fault/retire the provider.
The existing `resource-exhausted` / `rpc.worker.response-limit` worker outcome remains separately supported.
A .NET provider can observe retirement of a required service reference before its caller sends `host.cancel`.
When that retirement cancels the handler, the Worker reports `operational` / `unavailable` on the enclosing call.
Cancellation by the provider alone does not establish that a required service retired.

An invocation can also end with a well-formed `worker.error` carrying `kind: "provider-fault"` and
`code: "rpc.provider.handler-fault"` without details. Both SDKs use this fallback for unhandled exceptions,
including local attempts to raise undeclared errors. Host discards the worker message, records a bounded
diagnostic and returns `unavailable` / `rpc.provider.handler-fault` for that call. The usual dispatch and
retry rules apply, including after a stream has emitted events. The exact endpoint, other calls, and package
generation stay active. This works with existing V2 workers, with or without a preceding diagnostic.
If the handler of a nested call fails and the exception escapes the enclosing handler, .NET and Node
Workers from 1.4.0 report a fresh handler failure on the enclosing call. This keeps a failed handler
distinct from a missing dependency. The Host assigns dispatch and retry metadata for each call separately;
the nested message, details and retry metadata never pass through.

Unknown provider faults, invalid output, undeclared domain errors on the wire, forged infrastructure
errors, and protocol violations still fault the provider or process. Explicit generation faults, process
exit and accepted invariant reports still trigger activation retirement.

Each received RPC stream has a nonblocking per-call queue bounded independently by message count and encoded JSON
bytes. If a producer outruns its consumer, the receiver atomically classifies the rejection as `count`, `bytes`, or
`count+bytes`, cancels only that call, and surfaces `rpc.worker.stream-queue-limit` as `resource-exhausted` with
`possibly-dispatched` / `unsafe`. Healthy sibling calls and worker activations remain available. A bounded local
message suffix may identify the limit, queue accounting, operation, and sanitized provider/service/method; it never
includes request data, secrets, paths, call-scope ids, or raw endpoint references. This diagnostic is not
`SunderRpcError.Details` and does not add a wire property.

For V2, every authenticated `host.error.error` object contains `kind`, `code`, `message`,
`dispatchState`, and `retrySafety`. Only a `domain` error can also contain `details`.
`dispatchState` is `not-dispatched` or `possibly-dispatched`, and
`retrySafety` is `safe` or `unsafe`.

Caller-owned RPC scope envelopes have these exact authority fields:

- `worker.scope-open` carries `id` and nullable `deadlineUtc`; an `rpc.extended-deadline.v1` target also carries
  nullable `parentInvocationId`. Its `host.result.value` contains the opaque
  Host-issued `scopeId` and Host-clamped `deadlineUtc`. When the Host advertises
  `SUNDER_RPC_RECEIVER_OWNED_SCOPES=1`, a Worker can send `receiverOwned: true`
  with `deadlineUtc: null` for a subscription. The scope inherits its parent
  deadline; without one, the returned deadline is `DateTimeOffset.MaxValue`
  and neither endpoint arms a timer. Unary dispatches remain bounded.
  Workers omit the optional field for older Hosts. Already-built Workers that
  arm a private deadline timer retain their SDK's limit.
- `worker.scope-close` carries `id` and `scopeId`. A successful result is JSON `null`. Closing an unknown or
  already closed scope is a protocol violation; closing is otherwise idempotent in the SDK.
- Scope disposal cancels pending work before sending the close. The .NET SDK checks cancellation again
  when queuing a serialized request. For compatibility with earlier Workers, the Host rejects a request
  that crosses a close with `unavailable` / `rpc.scope.unavailable`, `not-dispatched` / `safe`. It never
  reopens the scope or dispatches the request. Each activation remembers only the last
  `MaxRememberedMessageIds` explicitly closed scope IDs, independently of Worker message IDs. Unknown
  and evicted scope IDs remain protocol violations.
- Scoped `worker.get-provider`, `worker.report-invariant-violation`, `worker.discover`, `worker.watch`, `worker.invoke`, and `worker.subscribe`
  retain their unscoped fields and add `scopeId`; opted-in scoped invoke/subscribe retain nullable
  `parentInvocationId`.
- `worker.report-invariant-violation` carries the exact `endpointReference` and a sanitized `exceptionMessage` of at
  most 512 characters. The Host accepts it only from the designated Agent orchestrator and only while that endpoint
  remains visible and belongs to the current activation; stale or unauthorized reports return `false`.
- Scoped `worker.content-register` carries `id`, `scopeId`, the exact target `endpointReference`, a contained
  worker `filePath`, and registration `options`.
- Scoped `worker.content-open` carries `id`, `scopeId`, and the content `reference`. Its result is a transport-only
  `handleId` and contained Host-materialized `filePath`.
- `worker.content-release` carries `id`, either `scopeId` or `invocationId`, and `handleId`. A successful result
  is JSON `null`.

The Host maps `scopeId` only to an internally created scope for the authenticated process activation. It bounds
open scopes and materialized handles, rejects reused or fabricated identifiers, and revokes scope calls, references,
leases, and files on close, deadline, caller retirement, shutdown, or process failure. A worker never supplies a
caller package, activation, session generation, content owner, or content audience.

`scope-close` and `content-release` use a separately bounded control-call lane reserved
from ordinary RPC call capacity. Scope and handle capacity remains reserved until cleanup receives a terminal Host
response, and materialized-handle capacity is reserved before content is acquired. The configured control bound must
cover every permitted open scope, materialized content handle, and transport payload handle, so ordinary call
saturation or resource churn cannot prevent authority cleanup. Cancellation that crosses a successful
resource-producing result still releases the returned scope or handle before normal work continues.

### Settings, State, Files, Secrets, And Transport Payloads

V2 settings and state calls expose the existing `IPackageSettings` and `IPackageKeyValueStore` contracts. The normal
surfaces are valid only during activation and active operation. During migration preparation, the dedicated read-only
context may issue only `worker.state-get` and `worker.state-list`; the Host binds those requests to the exact generation
from the enclosing barrier. Requests never carry package or generation identity and use these exact envelopes:

- `worker.settings-get` carries `id`, `key`, and `mode` (`effective` or `stored`).
- `worker.settings-set` carries `id`, `key`, and a non-null data `value`.
- `worker.settings-delete` carries `id` and `key`.
- `worker.state-get` carries `id`, `key`, and `mode` (`value` or `contains`).
- `worker.state-set` carries `id`, `key`, and a non-null data `value`.
- `worker.state-delete` carries `id` and `key`.
- `worker.state-list` carries `id` and nullable `prefix`.
- `worker.secrets-get` carries `id` and `key`.
- `worker.secrets-set` carries `id`, `key`, and a non-null data `value`.
- `worker.secrets-delete` carries `id` and `key`.
- `worker.migration-keys` carries `id` and `store` (`state` or `secrets`) and returns a unique, ordinally sorted physical-key snapshot for a declared dynamic-cleanup rule.
- `worker.migration-apply` carries `id`, `store`, and 1 to 32 rules exactly matching that store's immutable declaration. Dynamic rules carry key-only actions resolved from the returned snapshot; secret values never cross the worker boundary.
- `worker.files-read` carries `id` and `relativePath`.
- `worker.files-write` carries `id`, `relativePath`, and upload payload `contents`.
- `worker.files-delete` carries `id` and `relativePath`.

String results and set values use either an inline form or a transport payload. Missing get results use an inline
JSON `null`; empty strings remain valid values. Inline strings and the complete serialized inline key array are
limited to 65,536 UTF-8 bytes inclusive; larger values use a transport payload:

```json
{ "kind": "inline", "value": "text" }
{ "kind": "inline", "value": null }
{ "kind": "payload", "handleId": "...", "filePath": "...", "length": 1048576, "sha256": "..." }
```

`state-get` with `mode: "contains"` returns a JSON Boolean. `state-list` returns either
`{ "kind": "inline", "keys": [...] }` or a payload whose strict UTF-8 bytes are the complete JSON key array. Keys
must be unique and ordinally sorted. Secret values use the same data forms but remain non-enumerable. File reads
return JSON `null` for a missing file or a Host-issued payload descriptor; file writes always use an upload payload.
Settings, state, and secret values are limited to 1,048,576 UTF-8 bytes, while file payloads are limited to
16,777,216 bytes. A complete serialized state key list that exceeds the 1,048,576-byte data-payload bound returns
`resource-exhausted`; callers should use a narrower prefix when possible.

Declared migrations run automatically after plan preparation and before the activation
callback. The Host accepts them only while the exact generation is activating, rejects undeclared, changed, duplicate,
or incomplete plans, and revalidates a dynamic physical-key snapshot inside the storage transaction before mutation.
The Host derives a stable migration id from the exact package version and store, hashes the canonical declared plan,
and records completion for each Worker that acknowledges activation. A completed exact id/hash is skipped on retry.
An interruption before completion is recorded can repeat the migration: a declared transformation must be repeatable
against the current store. Failure closes admission and retires the candidate. Owned writes remain in place for the
next owner, including writes made before a failed readiness acknowledgement. A Worker without a plan needs no
migration journal operation. `worker.activated` is invalid until every declared store migration completes.

For worker-to-Host payloads, `worker.payload-allocate` carries `id` and the exact byte `length`. Its result contains
the Host-issued `handleId`, contained `filePath`, and echoed `length`. After writing the file, the worker references
it as `{ "kind": "payload", "handleId": "...", "length": ..., "sha256": "..." }`; a structurally valid set call
consumes and deletes that upload handle whether the storage mutation succeeds, is rejected, or is cancelled.

For Host-to-worker payloads, the result descriptor includes the contained file path and SHA-256. The worker verifies
the path, length, hash, strict UTF-8, and capability-specific bounds before use, then sends
`worker.payload-release` with `id` and `handleId`. Explicit payload release uses the control lane and returns JSON
`null`. Unknown, reused, wrong-direction, malformed, or hash-mismatched handles are protocol violations. Handles and
files are activation-scoped, separately bounded, and revoked on shutdown or process failure; they do not carry RPC
content authority.

Settings, state, file, and secret argument failures return an authenticated `validation` error without exposing
stored values or canonical filesystem paths. Storage corruption and I/O failures return sanitized `unavailable`
errors. Mutation cancellation is terminal-authoritative: `worker.cancel` remains advisory, a crossed successful
Host result reports success after commit, and a Host cancellation error reports cancellation before commit.

### Logging

`worker.logging-write` carries `id`, `channel`, integer `level`, nullable `category`, integer `eventId`, nullable
`eventName`, `message`, scalar `attributes`, and bounded `exceptions`. The `event` channel requires an event name and
routes to `IPackageEventLogger`; the `logger` channel requires a category and routes through the package-scoped
`ILoggerFactory`. A successful write returns JSON `null`.

Messages are limited to 16,384 characters. Categories and event names are limited to 256 characters. Each entry may
contain at most 64 unique attributes with 128-character keys and scalar values limited to 4,096 characters, plus an
exception chain of at most five entries. The Host owns package identity, sink selection, retention, formatting, and
sensitive-key redaction. Attributes cannot replace Host-owned provenance fields. Message and exception text are not
secret-safe and must never contain credentials.

Logging uses a separately bounded lane from ordinary worker calls and cleanup control calls. Structured event writes
are awaitable. Conventional `ILogger` calls are detached and failure-isolated, but remain bounded and are drained
before lifecycle shutdown acknowledgement. Logging is accepted from the completed `worker.ready` barrier through the
shutdown callback; malformed logging envelopes remain protocol violations.

Before a provider-fault `worker.error`, the .NET V2 worker attempts a `worker.provider-fault-diagnostic` call carrying
only `id`, `invocationId`, `providerId`, `serviceId`, `methodId`, a 256-character exception `exceptionType`, and the
lowercase SHA-256 `exceptionFingerprint` of that bounded type. The Host verifies the invocation and provider/method
identity against its active call, recomputes the fingerprint, and durably writes a Host-authored package event before
returning JSON `null`. Exception messages, stacks, payloads, stderr, settings, and secrets are never diagnostic fields;
Worker stderr is drained without forwarding its contents to Host logging. Diagnostic sink failure is isolated and the
original generic provider-fault error remains terminal. A diagnostic cannot authenticate another error kind, and a
non-provider terminal error after an accepted diagnostic is a protocol violation.

## Host Authority

The Host remains authoritative for all cross-process effects:

- package identity, activation identity, session generation, caller identity, and target registration;
- archive, target, SDK capability, RPC descriptor, request, response, and event validation;
- session leases, admission, retirement, deadlines, concurrency, nesting, stream rate, and resource limits;
- settings schema validation and effective values;
- atomic state/settings persistence and storage-key migration;
- path-contained files and activation-owned role-local workspace;
- secret encryption, key protection, persistence, and non-enumerability;
- package log routing, retention, and structured-attribute redaction;
- loopback callback listener, callback session ids, expiry, cancellation, and one-time completion;
- auth projection over the reserved `auth` callback handler;
- RPC permissions, discovery, catalog revisions, endpoint references, call scopes, and content authority;
- classification of provider faults, generation faults, and protocol faults.

A worker-supplied identity or generation is only an echoed fence. It never grants authority. Settings, state, files,
and secrets use Host-mediated requests even for local workers so validation, atomicity, recovery, and App/worker
consistency remain centralized. Host ownership of callbacks, auth, storage migration, or generation-fault policy does
not imply that those reserved surfaces are exposed by Worker V2.

## Local Paths

Package content and an activation-owned temporary directory are supplied in the sanitized launch environment. The
Host supplies the canonical role-local workspace only through the private `host.activate` control envelope, after
the previous writer has stopped and its calls have drained. The worker context retains one stable workspace
capability object, but its root and path resolution fail closed before that activation-time binding. Canonical
settings, state, and secret document paths are not capability APIs and are not exposed to a V2 worker. A future
non-local transport may omit local path capabilities without changing the mediated APIs.

## Package Authoring

Rust implements the transport in `sunder::worker`. The C ABI and C++20 wrappers
use that same implementation. The generated entry point supplies an immutable
registration and one handler. A handler can borrow its `Context` for the
duration of a call and check cancellation during long work. Caller-owned
scopes and content readers release their handles before their callbacks return
to the enclosing handler. A startup callback failure invokes bounded shutdown
and exits unsuccessfully. An invalid transport terminates the process.
See the [Rust](../languages/rust/README.md) and [C and C++](../languages/cpp/README.md) guides.

`Sunder.Sdk.Worker` exposes a V2 entry point that creates a worker context and an immutable options object. The
context supplies Host-mediated services, including RPC. Options contain RPC provider registrations, an optional
settings schema, callback/auth handlers, and lifecycle callbacks. Package code retains ordinary service and handler
classes behind an executable `Program`.

The SDK invokes configuration before `worker.ready`, candidate startup during `host.start-candidate`, generation
participants during `host.commit-generation`, activation callbacks before `worker.activated`, and shutdown callbacks
before `worker.shutdown-ack`.

## Implementation Status

Implemented: exact V2 selection, immutable RPC providers and optional settings schema, staged lifecycle callbacks,
Host-to-worker unary and server-stream RPC, worker-originated RPC scopes and content authority, settings, state,
files, secrets, logging, callbacks/auth, dynamic storage-key migration, generation-fault reporting, and transport
payloads. Package-scoped Runtime operations and streams are intentionally absent; owner RPC replaces them.
