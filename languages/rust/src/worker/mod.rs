//! Host-side services. The generator supplies the registration and typed
//! adapters. Implement [`Package`] directly for lifecycle hooks or low-level
//! integration. The transport owns stdin and stdout for the process lifetime.

mod client;
mod control;
mod data;
mod identity;
mod rpc;
mod session;
#[cfg(test)]
mod tests;
mod wire;

pub use client::{Context, Level};
pub use data::Store;
pub use rpc::{ContentOptions, Rpc};
pub use serde_json::{Value, json};
pub use wire::Limits;

use std::fmt;

pub type Result<T> = std::result::Result<T, Error>;

/// Outbound failures retain the Host's decision locally. A nested failure
/// cannot authorize replay or supply dispatch metadata for an enclosing call.
#[derive(Debug)]
pub struct HostError {
    pub kind: String,
    pub code: String,
    pub message: String,
    pub details: Option<Value>,
    pub possibly_dispatched: bool,
    pub retry_safe: bool,
}

#[derive(Debug)]
enum Failure {
    Cancelled,
    Protocol,
    Handler,
    Diagnosed,
    Limit,
    Capacity(&'static str),
    Deadline,
    Domain {
        code: String,
        message: String,
        details: Option<Value>,
    },
    Host(HostError),
}

/// Only errors declared by the called method can be sent as domain errors.
#[derive(Debug)]
pub struct Error(Failure);

impl Error {
    pub fn domain(code: &str, message: &str, details: Option<Value>) -> Self {
        Self(Failure::Domain {
            code: code.into(),
            message: message.into(),
            details,
        })
    }

    /// An implementation failure. Private diagnostics are never sent as RPC data.
    pub fn failed() -> Self {
        Self(Failure::Handler)
    }

    pub fn host(&self) -> Option<&HostError> {
        if let Failure::Host(error) = &self.0 {
            Some(error)
        } else {
            None
        }
    }

    /// Local error codes carry no dispatch or retry authority. Consult
    /// [`Error::host`] for the authenticated outcome of a nested operation.
    pub fn code(&self) -> &str {
        match &self.0 {
            Failure::Protocol => "rpc.worker.protocol",
            Failure::Cancelled => "rpc.call.cancelled",
            Failure::Handler | Failure::Diagnosed => "rpc.provider.handler-fault",
            Failure::Limit => "rpc.worker.value-limit",
            Failure::Deadline => "rpc.scope.deadline-exceeded",
            Failure::Capacity(code) => code,
            Failure::Host(error) => &error.code,
            Failure::Domain { code, .. } => code,
        }
    }

    pub fn is_cancelled(&self) -> bool {
        matches!(self.0, Failure::Cancelled) || self.host().is_some_and(|e| e.kind == "cancelled")
    }

    fn protocol() -> Self {
        Self(Failure::Protocol)
    }
    fn limit() -> Self {
        Self(Failure::Limit)
    }
    fn cancelled() -> Self {
        Self(Failure::Cancelled)
    }
    fn capacity(code: &'static str) -> Self {
        Self(Failure::Capacity(code))
    }
}

impl fmt::Display for Error {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(match &self.0 {
            Failure::Protocol => "Worker protocol or activation identity mismatch",
            Failure::Cancelled => "Operation cancelled",
            Failure::Handler | Failure::Diagnosed => "Package handler failed",
            Failure::Limit => "Negotiated Worker limit exceeded",
            Failure::Deadline => "Call deadline exceeded",
            _ => self.code(),
        })
    }
}

impl std::error::Error for Error {}

fn check(ok: bool) -> Result<()> {
    if ok { Ok(()) } else { Err(Error::protocol()) }
}

/// The service receives the authenticated caller and provider snapshot.
/// `request` is valid for this invocation only.
pub struct Invocation<'a> {
    pub provider: &'a str,
    pub service: &'a str,
    pub method: &'a str,
    pub request: &'a Value,
    pub context: &'a Value,
    pub streaming: bool,
}

#[derive(Debug, Copy, Clone, PartialEq, Eq)]
pub enum Stage<'a> {
    Candidate,
    Commit,
    PrepareMigrations,
    Activate,
    Shutdown(&'a str),
}

/// Optional Host-dispatched work outside ordinary service invocations.
#[derive(Debug, Copy, Clone, PartialEq, Eq)]
pub enum Contribution {
    CallbackStart,
    CallbackComplete,
    CallbackCancel,
    AuthStatus,
    AuthConnect,
    AuthComplete,
    AuthDisconnect,
}

/// A package is shared across concurrent invocations. Handlers should observe
/// [`Context::check_cancelled`] around work and between stream events.
pub trait Package: Send + Sync + 'static {
    fn lifecycle(&self, _ctx: &Context, _stage: Stage<'_>) -> Result<()> {
        Ok(())
    }

    /// Return the unary response. For streams, use `ctx.emit(...)` followed by
    /// `Ok(Value::Null)` to indicate successful completion.
    fn invoke(&self, _ctx: &Context, _call: Invocation<'_>) -> Result<Value> {
        Err(Error::failed())
    }

    fn contribute(
        &self,
        _ctx: &Context,
        _operation: Contribution,
        _value: &Value,
    ) -> Result<Value> {
        Err(Error::failed())
    }

    /// Resolve a declared dynamic cleanup rule using only a Host-supplied key.
    fn migration(&self, _store: &str, _key: &str) -> Result<Value> {
        Err(Error::failed())
    }
}

/// Parse a single strict Worker JSON value. Used by generated native adapters.
pub fn parse_json(bytes: &[u8], limits: Limits) -> Result<Value> {
    if bytes.len() > limits.rpc_value_bytes {
        return Err(Error::limit());
    }
    wire::parse(
        bytes,
        limits.value_depth,
        limits.value_nodes,
        limits.object_members,
    )
    .map_err(|_| Error::failed())
}

/// Read a canonical padded base64 RPC value within the decoded byte limit.
pub fn decode_bytes(value: &Value, limits: Limits) -> Result<Vec<u8>> {
    use base64::{Engine, engine::general_purpose::STANDARD};
    let encoded = value.as_str().ok_or_else(Error::failed)?;
    if encoded.len() > limits.inline_decoded_bytes.div_ceil(3) * 4 {
        return Err(Error::limit());
    }
    let bytes = STANDARD.decode(encoded).map_err(|_| Error::failed())?;
    if bytes.len() > limits.inline_decoded_bytes {
        return Err(Error::limit());
    }
    Ok(bytes)
}

/// Encode a small octet string. For larger transfers, use [`Rpc::register_content`].
pub fn encode_bytes(bytes: &[u8], limits: Limits) -> Result<Value> {
    use base64::{Engine, engine::general_purpose::STANDARD};
    if bytes.len() > limits.inline_decoded_bytes {
        return Err(Error::limit());
    }
    Ok(STANDARD.encode(bytes).into())
}

/// Run once from the executable entry point and return its process exit code.
/// A broken protocol exits without a shutdown acknowledgement.
pub fn run(registration: &str, package: impl Package) -> u8 {
    match session::run(registration, package) {
        Ok(()) => 0,
        Err(_) => {
            eprintln!("Sunder Worker stopped: activation, lifecycle or protocol failure.");
            65
        }
    }
}
