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

These are SDK and process checks. A starter still needs separate native Host
qualification on each advertised platform and a Browser test of its Wasm view.
