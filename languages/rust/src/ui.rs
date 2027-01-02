//! Allocation-free bindings for a portable view compiled as a separate Wasm
//! module. The generated view adapter supplies a [`Client`] for each event,
//! copies its request synchronously, and completes an accepted call once.
//! Cancelled views still receive a cancellation completion for cleanup.
//!
//! No file, network, Worker, or DOM access is needed in this module.

use core::num::NonZeroU32;

/// Opaque per-view identity, never an RPC endpoint or an authorization token.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
#[repr(transparent)]
pub struct Call(NonZeroU32);

impl Call {
    pub fn new(id: u32) -> Option<Self> {
        NonZeroU32::new(id).map(Self)
    }
    pub fn id(self) -> u32 {
        self.0.get()
    }
}

/// Completion errors are intentionally independent of private Host diagnostics.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Failure {
    Unavailable,
    Cancelled,
    InvalidResponse,
}

pub type Result<T> = core::result::Result<T, Failure>;

/// The generated client supplies fields in declaration order. The adapter
/// checks every field against the selected contract before opening a service.
#[derive(Clone, Copy, PartialEq, Debug)]
pub enum Value<'a> {
    Text(&'a str),
    Boolean(bool),
    Integer(i64),
    Number(f64),
}

/// A single opportunity to submit a generated request. Consume the client in
/// a generated method. A rejected submission never receives a completion.
pub struct Client {
    call: Call,
    send: fn(Call, u32, &[Value<'_>]) -> bool,
}

impl Client {
    pub fn new(call: Call, send: fn(Call, u32, &[Value<'_>]) -> bool) -> Self {
        Self { call, send }
    }

    pub fn call(&self) -> Call {
        self.call
    }

    #[must_use]
    pub fn submit(self, method: u32, fields: &[Value<'_>]) -> bool {
        (self.send)(self.call, method, fields)
    }
}

/// Labels in the shared responsive form. Use the same `sunder.ui.v1` mount
/// contract with a custom renderer for other layouts.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Label {
    Heading,
    Placeholder,
    Action,
    Pending,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn call_borrows_unicode_fields_and_preserves_correlation() {
        assert!(Call::new(0).is_none());
        let client = Client::new(Call::new(u32::MAX).unwrap(), |call, method, fields| {
            call.id() == u32::MAX
                && method == 4
                && fields
                    == [
                        Value::Text("🌻\0"),
                        Value::Boolean(true),
                        Value::Integer(-1),
                        Value::Number(0.5),
                    ]
        });
        assert!(client.submit(
            4,
            &[
                Value::Text("🌻\0"),
                Value::Boolean(true),
                Value::Integer(-1),
                Value::Number(0.5)
            ]
        ));
    }
}
