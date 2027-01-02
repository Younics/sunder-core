# Sunder for Rust

Write Host services in Rust and compile portable views separately for WebAssembly. The crate name on crates.io is `younics-sunder-sdk`. Import it as `sunder`. The minimum Rust version is 1.88.

```toml
[dependencies]
sunder = { package = "younics-sunder-sdk", version = "=1.0.0" }
```

The default `worker` feature provides the Worker V2 transport. A service declaration in `src/services/*.sunder.json` supplies the generated types, clients, adapters and registration. The generated entry point calls `sunder::worker::run` once and exits immediately with its return code. For example, a greeting implementation borrows the input and returns owned text:

```rust,ignore
pub fn greet(request: GreetRequest<'_>) -> String {
    format!("Hello from Copper & Ink: {}", request.name)
}
```

For custom integrations, implement `worker::Package`. Handlers may run concurrently. Check `Context::check_cancelled` between steps. Return a JSON value from a unary method. A stream sends `Context::emit` events and returns `Value::Null`. Use `Context::log` for public structured diagnostics. Stdin and stdout are reserved for the transport; never print to stdout.

`Context` also provides Host-mediated state, settings, secrets, files and service calls. `Context::with_scope` and `Rpc::with_content` release capabilities on exit. A Host error exposes the dispatch and retry decision for that operation only. The SDK never replays mutations. Native Workers run with the Host account's access and require exact-content approval. Process containment is not a sandbox.

## Portable views

Compile the view as its own target for `wasm32-unknown-unknown`, with **only** the `ui` feature. There are no Worker or allocator dependencies in this build.

```toml
[dependencies]
sunder = { package = "younics-sunder-sdk", version = "=1.0.0", default-features = false, features = ["ui"] }
```

`ui::Client` represents one submission from a view event. The generated method copies borrowed fields synchronously. An accepted call receives exactly one completion, including cancellation when the view is disposed. The Host checks the method grant independently of the view.
