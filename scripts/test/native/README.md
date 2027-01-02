# Native SDK checks

The Rust crate owns the Worker V2 transport. The private `sunder-c` bridge
links it into the CMake SDK. Use Rust 1.88 or later, the
`wasm32-unknown-unknown` standard library, CMake 3.24 or later, Ninja,
native C17 and C++20 compilers, and Python 3.11 or later. Run these commands
from the repository root.

```sh
cargo fetch --locked --manifest-path languages/rust/Cargo.toml
cargo test --workspace --frozen --all-features --manifest-path languages/rust/Cargo.toml
cargo build --frozen --release --no-default-features --features ui --target wasm32-unknown-unknown --manifest-path languages/rust/Cargo.toml
cargo build --frozen -p worker-conformance --manifest-path languages/rust/Cargo.toml
python -B scripts/test/native/worker_conformance.py languages/rust/target/debug/worker-conformance
```

On Windows add `.exe` to the process path. The test peer opens real pipes and
disposable directories. It uses the shared [Worker V2 corpus](../../../specs/worker/v2/conformance/)
and no running Host. Select an individual case by passing, for example,
`Worker.test_scoped_content_and_shutdown_order` after the executable.

## Staged consumers

Use a fresh output directory outside the checkout for each build. Set `OUT`
to its absolute path and `RID` to the runner's exact platform identifier.
Keep Cargo package verification separate from the checkout target directory:
Cargo can reuse outputs of different sources with the same package identity.

```sh
cargo package --frozen --manifest-path languages/rust/Cargo.toml --target-dir "$OUT/verify"
python -B scripts/release/build_native_sdk.py --rid "$RID" --output "$OUT"
```

Supply the producer's archive paths and independently recorded lowercase SHA-256
values. Both checks refuse changed inputs. Rust tests the unpacked crate and
then uses an exact locked registry dependency with a private source replacement.
The CMake check relocates the ZIP, rejects foreign versions and architectures,
links all C exports from both languages, then exercises the installed consumers
against the same process peer. CMake consumers require no Rust compiler.

```sh
python -B scripts/test/native/crate_consumer.py --archive "$CRATE" --sha256 "$CRATE_SHA256"
python -B scripts/test/native/cmake_consumer.py --archive "$ZIP" --sha256 "$ZIP_SHA256"
```

## Standalone generator

Maintainers build the shared JavaScript adapter once with the locked Node
workspace. The [author workflow](../../../docs/native-packages.md) uses the
completed, self-contained tool. The following commands show a local build;
use an empty directory outside the checkout for `OUT`.

```sh
npm ci --prefix languages/typescript/node
node languages/typescript/node/native/build.mjs "$OUT/ui"
project=languages/csharp/dotnet/tools/Sunder.Native.Package/Sunder.Native.Package.csproj
dotnet publish "$project" -c Release -r "$RID" --self-contained -o "$OUT/tool" \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -p:NativeUiBundle="$OUT/ui" \
  -p:NuGetLockFilePath="obj/packages.$RID.lock.json" -p:RestoreLockedMode=false
```

Use the tool path and SHA-256 from the producer. Keep the Rust dependency
cache populated by `cargo fetch --locked`. Set up native compilers and
Clang with Wasm support before invoking the consumer.

```sh
python -B scripts/test/native/tool_consumer.py --rid "$RID" --output "$OUT/starters" \
  --tool "$TOOL" --tool-sha256 "$TOOL_SHA256" \
  --crate "$CRATE" --crate-sha256 "$CRATE_SHA256" \
  --sdk "$ZIP" --sdk-sha256 "$ZIP_SHA256"
node scripts/test/native/panels.mjs "$OUT/starters" "$STARTERS_SHA256"
```

The Python consumer removes Node, npm, dotnet and MSBuild from the authoring
path. C and C++ projects without Rust sources also run without Cargo or rustc.
It checks matching, mixed and headless projects, actual Worker responses,
numeric and Unicode bounds, clean builds in relocated directories, recovery
and ownership. It emits `starters.json` and its SHA-256. Supply that digest as
`STARTERS_SHA256` to the separate Wasm and bundled-panel checks.

For each matching language, pass its exact archive from `starters/<language>/`
and its recorded `projects.<language>.sha256` to the `native-template-host`
scenario as `SUNDER_NATIVE_TEMPLATE_ARCHIVE` and
`SUNDER_NATIVE_TEMPLATE_ARCHIVE_SHA256`. Keep the three result directories
separate. Host execution must run on the advertised platform. The panel
checks above use a simulated DOM; interactive Browser qualification is separate.
