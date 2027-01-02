# Sunder for C and C++

Use the signed SDK archive for your **Host target**. Verify the signature and checksum before extracting it. Set `CMAKE_PREFIX_PATH` to the extracted directory, or set `Sunder_DIR` to its `lib/cmake/Sunder` directory. Do not copy the library into a package. CMake links it into a single Worker executable.

```cmake
cmake_minimum_required(VERSION 3.24)
project(Example LANGUAGES CXX)
set(CMAKE_MSVC_RUNTIME_LIBRARY MultiThreaded)
find_package(Sunder 1.0.0 EXACT CONFIG REQUIRED)
add_executable(worker main.cpp)
target_link_libraries(worker PRIVATE Sunder::Cpp)
```

For C, use `LANGUAGES C`, `main.c`, `c_std_17` and `Sunder::C`. For C++ use C++20 with exceptions enabled for the Worker. Windows MSVC builds use the release static CRT. A Windows LLVM-MinGW UCRT archive is specific to that toolchain. Linux targets use glibc. A single distribution cannot be used for multiple operating systems or architectures. The SDK consumer needs no Rust, Node or .NET installation.

## Services

The package generator writes registration data, typed requests, clients and a Worker entry point from `src/services/*.sunder.json`. Keep your service implementation in `src/services`. `sunder.h` exposes ABI version 1. `sunder.hpp` provides C++ views, owning results and an exception boundary over that interface. Use the generated entry point or call `sunder_run_v1` once and return its code immediately. Never print to stdout: stdin and stdout are reserved for Worker V2.

Handlers may run concurrently. All input spans are UTF-8 bytes with an explicit size, including embedded zeroes. Copy borrowed values before retaining them. Only use the context, RPC client, call and reply inside their handler. Check cancellation between steps. A successful stream sends events with `sunder_emit` and finishes with an empty reply. A failed operation is never replayed by the SDK.

Free each owning `sunder_result` with `sunder_free`, or transfer it once to `sunder_propagate` to preserve an authenticated nested failure. `sunder::result` owns that allocation automatically. Observe a Host file or content handle only inside its callback. The SDK drains cancellations and closes scoped resources before acknowledging shutdown.

## Views

Build the view separately for `wasm32-unknown-unknown` using Clang and `wasm-ld`, with `sunder_ui.h` or `sunder_ui.hpp`. These freestanding headers do not link native code. The adapter copies request fields on submission and delivers one completion for each accepted call. Release view-local resources on cancellation and ignore late data. Service access is granted per view and checked by the Host.

Native Workers run with the Host account's access. Installation and development each require approval of the complete verified package identity. Process containment provides lifecycle management, with no sandbox.
