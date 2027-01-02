# Build a Sunder package in Rust, C or C++

`sunder-native` creates a package, generates bindings, builds the Worker and
view, runs service tests and writes a `.sunderpkg`. The executable includes the
packager, browser adapter, font and starter sources. Package authors need no
Node.js, npm, .NET SDK or .NET runtime installation.

The Worker runs on your Host. The optional view is a separate WebAssembly
module that runs in the same portable panel on Desktop and Browser. A paired
device never runs the native executable.

## Choose your tools

Choose the `tool-sunder-native/v…` release for your build machine from
[Sunder Core releases](https://github.com/Younics/sunder-core/releases).
For a C or C++ Worker, take the `cmake-sunder/v…` release matching the
version in your generated `CMakeLists.txt`. Each ZIP has an OS and CPU suffix:
`win`, `linux` or `osx`, followed by `x64` or `arm64`.

Verify each ZIP before extracting it. Download `native-sdk.sigstore.json` from
the **same release** as that ZIP. With the GitHub CLI, for example:

```sh
gh attestation verify sunder-native-1.0.0-linux-x64.zip --repo Younics/sunder-core \
  --bundle native-sdk.sigstore.json --source-ref refs/heads/main \
  --signer-workflow Younics/sunder-core/.github/workflows/sunder-sdk-release.yml \
  --deny-self-hosted-runners
```

Replace the example filename with your download. Check the version and
platform in the signed subjects and the digest in `SHA256SUMS`. Put the
extracted tool directory on `PATH`, then run `sunder-native --version`.

| What you write | Additional tools |
| --- | --- |
| Rust Worker | Rust 1.88 or later and Cargo. Cargo retrieves the `sunder-sdk` crate. |
| Rust view | Rust, Cargo and `rustup target add wasm32-unknown-unknown`. |
| C or C++ Worker | CMake 3.24+, Ninja, a C17 or C++20 compiler and the matching signed Sunder CMake SDK. Set `SUNDER_SDK` to the extracted SDK directory. |
| C or C++ view | Clang with a wasm32 target and `wasm-ld` on `PATH`. Use `SUNDER_WASM_CC` or `SUNDER_WASM_CXX` to select an alternate Clang executable. |

Match the CMake SDK's operating system, CPU and compiler ABI. On Windows,
use a developer shell for MSVC and the static release CRT. On macOS, install
the Xcode command line tools and put LLVM's `ld64.lld` on `PATH`. Use a full
LLVM installation for Wasm if the system compiler lacks the target.
The [CMake SDK](../languages/cpp/README.md) includes the compiled Worker
library. C and C++ projects need Rust only if you choose Rust for the other role.

## Create a project

Choose **one** command. The directory must be new.

```sh
sunder-native new Copper --language rust --package-id example.copper --package-name "Copper & Ink"
sunder-native new Copper --language c --package-id example.copper --package-name "Copper & Ink"
sunder-native new Copper --language cpp --package-id example.copper --package-name "Copper & Ink"
```

By default both roles use the same language. Add `--service-language rust`,
`--service-language c` or `--service-language cpp` to use a different Worker.
For example, `--language cpp --service-language rust` builds a C++ view and
a Rust Worker. Add `--no-ui` for a Worker alone; in that case `--language`
selects the Worker.

Use a lowercase, dot-separated package ID of at most 109 characters. The
starter reserves space for the `.greetings.provider` suffix.

```sh
cd Copper
sunder-native test
sunder-native pack --locked
sunder dev package validate dist/sunder-dev
```

Build and test only trusted sources. Compilers can execute project code, and
`test` runs the compiled Worker under your account with a temporary workspace.
It sends the cases in `tests/*.json` through Worker V2 pipes. It does not use a
running Host, installed package, account or model.

`test`, `build` and `pack` generate bindings automatically. Run
`sunder-native generate` to refresh editor inputs without compiling. Use
`--project <directory>` to work from another directory. Add `--json` to
receive one JSON result on stdout; diagnostics go to stderr.

For Rust, review and commit `Cargo.lock` after the first successful build.
`--locked` refuses to create it. Subsequent builds always honor the lock.
The project records the required tool version in `sunder.package.json` and
selects exact SDK versions in `Cargo.toml` or `CMakeLists.txt`. Upgrade these
deliberately and review the resulting dependency and content changes.

On macOS, the starter uses LLVM's linker to generate the required Mach-O
UUID from the linked contents and final name. This keeps the UUID stable
across clean builds and preserves the linker signature on Apple Silicon.

## Run and change the greeting

Use a Sunder CLI and Host that support manifest V3 and `native-worker.v1`.
Review the generated files and the **content identity** from validation.
Native Workers run with your Host account's access and have no sandbox.
For trusted code, replace `CONTENT_SHA256` below with the reviewed identity.

```sh
sunder dev package run dist/sunder-dev --approve-native-worker CONTENT_SHA256
```

Open **Copper & Ink**. It starts with `Hello from Copper & Ink: Sunder App`.
Enter `Ada` and press Enter or **Say hello** to see
`Hello from Copper & Ink: Ada`. Edit the greeting in `src/services/greetings`
with your language's extension, update `tests/greetings.json`, and run
`sunder-native test` again. Review and approve the new content after changes.
Native development does not support `--watch`.

| Path | Purpose |
| --- | --- |
| `src/services/greetings.sunder.json` | Authoritative request, result and method declaration. |
| `src/services/greetings.rs`, `.c` or `.cpp` | Service implementation. |
| `src/views/main.rs`, `.c` or `.cpp` | Labels, submission and completion in the portable panel. |
| `assets/icon.png` | Shared package and view artwork. |
| `sunder.package.json` | Package metadata, Worker and view languages and explicit view grants. |
| `build/generated/` | Regenerated types, adapters, RPC descriptors and registration. |
| `dist/sunder-dev/` | Validated development package. |
| `dist/example.copper.1.0.0.sunderpkg` | Self-contained package for this Host platform. |

Keep `build/` and `dist/` out of source control. The archive SHA-256 identifies
the ZIP download. The content identity binds native execution approval to the
verified manifest and content index. Use the content identity for approval.

## Add a service

Add a declaration named `src/services/<service>.sunder.json` and a matching
implementation file. For C and C++, also add the implementation to the
`worker` target in `CMakeLists.txt`. For Rust, generation includes the module
automatically. A second service can look like this:

```json
{
  "service": "units",
  "methods": {
    "doublevalue": {
      "idempotency": "idempotent",
      "request": { "value": { "type": "integer", "minimum": -100, "maximum": 100 } },
      "result": { "type": "integer", "minimum": -200, "maximum": 200 }
    }
  }
}
```

Run `sunder-native generate` and use the generated signatures. The Rust
implementation of `greet` takes `GreetRequest<'_>` and returns `String`.
C++ receives `GreetRequest` with borrowed text and returns `std::string`.
C uses `handle_greet(greet_request request, sunder_reply *reply)`; the
`handle_` prefix keeps global C symbols separate from system functions.
Write the reply with the SDK's length-aware functions. Stdin and stdout
belong to the Worker protocol.

The generator supports owner-only unary services with 1–32 required scalar
fields per request and one scalar result. Use lowercase service and method
names beginning with a letter, distinct method names across services, and
lower camel case or lowercase field names. Avoid language keywords. Choose
`none` or `idempotent` for `idempotency`.

| Type | Bounds |
| --- | --- |
| `string` | Required `minLength` and `maxLength`, measured in Unicode scalar values. Minimum 0, maximum 1–8192. |
| `integer` | Optional inclusive `minimum` and `maximum` within ±9,007,199,254,740,991. |
| `number` | Finite binary64. |
| `boolean` | `true` or `false`. |

Each method you expose to a panel needs a grant in `ui.rpcMethods`, for
example `example.copper.units:units:doublevalue`. Only those methods get
view bindings. The Host checks access again when the panel invokes a service.
The generated view client copies borrowed fields during submission. Each
accepted call gets one completion, including cancellation when the view
closes. Keep view callbacks short and release any per-call state on cancellation.

The starter provides a responsive form. For a different layout, see the
`sunder.ui.v1` presentation contract. For lower-level capabilities such as
streaming and Host-mediated storage, see the [Rust](../languages/rust/README.md)
and [C and C++](../languages/cpp/README.md) SDKs.
