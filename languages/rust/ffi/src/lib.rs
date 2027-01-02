//! Implementation of the C ABI in `languages/cpp/include/sunder.h`.
//!
//! The C caller lends valid, immutable byte spans and opaque handles for the
//! duration of a call. A reply is exclusive. No borrowed pointer is stored.
//! Owned results are boxed here and returned only to this allocator. Callback
//! exceptions must be caught on the foreign side of the ABI.
#![deny(unsafe_op_in_unsafe_fn)]

mod host;
mod values;

use std::{
    ffi::c_void,
    marker::PhantomData,
    panic::{AssertUnwindSafe, catch_unwind},
    slice, str,
};
use sunder::worker::*;

/// One representation for both byte spans and UTF-8 views. Do not construct
/// from pointers outside the C boundary.
#[derive(Clone, Copy, Default)]
#[repr(C)]
struct Span<'a> {
    data: *const u8,
    size: usize,
    borrow: PhantomData<&'a [u8]>,
}

impl<'a> Span<'a> {
    fn new(bytes: &'a [u8]) -> Self {
        Self {
            data: bytes.as_ptr(),
            size: bytes.len(),
            borrow: PhantomData,
        }
    }

    fn bytes(self) -> Result<&'a [u8]> {
        if self.size == 0 {
            return Ok(&[]);
        }
        require(!self.data.is_null() && self.size <= 64 << 20)?;
        // SAFETY: the C contract guarantees a live, initialized span of size
        // bytes for the duration of this call. u8 has no alignment requirement.
        Ok(unsafe { slice::from_raw_parts(self.data, self.size) })
    }

    fn text(self) -> Result<&'a str> {
        str::from_utf8(self.bytes()?).map_err(|_| Error::failed())
    }

    fn optional(self) -> Result<Option<&'a str>> {
        if self.size == 0 {
            return Ok(None);
        }
        self.text().map(Some)
    }
}

impl<'a> From<&'a str> for Span<'a> {
    fn from(value: &'a str) -> Self {
        Span::new(value.as_bytes())
    }
}

fn require(valid: bool) -> Result<()> {
    if valid { Ok(()) } else { Err(Error::failed()) }
}

fn boundary<T>(fallback: T, action: impl FnOnce() -> T) -> T {
    catch_unwind(AssertUnwindSafe(action)).unwrap_or(fallback)
}

fn success(action: impl FnOnce() -> Result<()>) -> i32 {
    boundary(0, || i32::from(action().is_ok()))
}

struct Owned {
    result: Result<Value>,
    bytes: Option<Vec<u8>>,
}

impl Owned {
    fn new(result: Result<Value>) -> Box<Self> {
        Box::new(Self {
            result,
            bytes: None,
        })
    }
}

type Handle = Option<Box<Owned>>;

fn result(action: impl FnOnce() -> Result<Value>) -> Handle {
    boundary(None, || Some(Owned::new(action())))
}

fn binary(action: impl FnOnce() -> Result<Option<Vec<u8>>>) -> Handle {
    boundary(None, || {
        Some(match action() {
            Ok(Some(bytes)) => Box::new(Owned {
                result: Ok(Value::Bool(true)),
                bytes: Some(bytes),
            }),
            Ok(None) => Owned::new(Ok(Value::Null)),
            Err(error) => Owned::new(Err(error)),
        })
    })
}

struct Reply {
    max_bytes: usize,
    body: Option<Result<Value>>,
    appending: bool,
}

impl Reply {
    fn receive(ctx: Option<&Context>, invoke: impl FnOnce(*mut Reply) -> i32) -> Result<Value> {
        let mut reply = Self {
            max_bytes: ctx.map_or(65536, |ctx| ctx.limits().rpc_value_bytes),
            body: None,
            appending: false,
        };
        let code = invoke(&mut reply);
        match reply.body {
            Some(Err(e)) => Err(e),
            body if code == 1 => body.unwrap_or(Ok(Value::Null)),
            _ => Err(Error::failed()),
        }
    }

    fn set(reply: Option<&mut Self>, value: impl FnOnce() -> Result<Value>) -> i32 {
        boundary(0, || {
            let Some(reply) = reply else {
                return 0;
            };
            reply.body = Some(if reply.body.is_some() {
                Err(Error::failed())
            } else {
                value()
            });
            i32::from(matches!(reply.body, Some(Ok(_))))
        })
    }
}

#[repr(C)]
#[derive(Default)]
struct Call<'a> {
    operation: u32,
    context: Option<&'a Context>,
    rpc: Option<&'a Rpc<'a>>,
    provider: Span<'a>,
    service: Span<'a>,
    method: Span<'a>,
    request: Option<&'a Value>,
    metadata: Option<&'a Value>,
    reason: Span<'a>,
    store: Span<'a>,
    key: Span<'a>,
}

// Mirrors the installed C/C++ header on every supported 64-bit platform.
const _: () = {
    use std::mem::{offset_of, size_of};
    assert!(size_of::<Span>() == 16);
    assert!(size_of::<Call>() == 136);
    assert!(offset_of!(Call, request) == 72);
    assert!(offset_of!(Call, key) == 120);
};

struct Handler(extern "C" fn(&Call<'_>, *mut Reply) -> i32);

impl Handler {
    fn dispatch(&self, ctx: &Context, call: Call<'_>) -> Result<Value> {
        let rpc = ctx.rpc();
        let call = Call {
            context: Some(ctx),
            rpc: Some(&rpc),
            ..call
        };
        Reply::receive(Some(ctx), |reply| (self.0)(&call, reply))
    }
}

impl Package for Handler {
    fn lifecycle(&self, ctx: &Context, stage: Stage<'_>) -> Result<()> {
        let (operation, reason) = match stage {
            Stage::Candidate => (10, ""),
            Stage::Commit => (11, ""),
            Stage::PrepareMigrations => (12, ""),
            Stage::Activate => (13, ""),
            Stage::Shutdown(reason) => (14, reason),
        };
        let value = self.dispatch(
            ctx,
            Call {
                operation,
                reason: reason.into(),
                ..Call::default()
            },
        )?;
        require(value.is_null())
    }

    fn invoke(&self, ctx: &Context, call: Invocation<'_>) -> Result<Value> {
        self.dispatch(
            ctx,
            Call {
                operation: if call.streaming { 2 } else { 1 },
                provider: call.provider.into(),
                service: call.service.into(),
                method: call.method.into(),
                request: Some(call.request),
                metadata: Some(call.context),
                ..Call::default()
            },
        )
    }

    fn contribute(&self, ctx: &Context, operation: Contribution, value: &Value) -> Result<Value> {
        let operation = match operation {
            Contribution::CallbackStart => 20,
            Contribution::CallbackComplete => 21,
            Contribution::CallbackCancel => 22,
            Contribution::AuthStatus => 23,
            Contribution::AuthConnect => 24,
            Contribution::AuthComplete => 25,
            Contribution::AuthDisconnect => 26,
        };
        self.dispatch(
            ctx,
            Call {
                operation,
                request: Some(value),
                ..Call::default()
            },
        )
    }

    fn migration(&self, store: &str, key: &str) -> Result<Value> {
        let call = Call {
            operation: 30,
            store: store.into(),
            key: key.into(),
            ..Call::default()
        };
        Reply::receive(None, |reply| (self.0)(&call, reply))
    }
}

#[unsafe(no_mangle)]
extern "C" fn sunder_run_v1(
    registration: Span<'_>,
    callback: Option<extern "C" fn(&Call<'_>, *mut Reply) -> i32>,
) -> i32 {
    boundary(65, || {
        let (Some(callback), Ok(source)) = (callback, registration.text()) else {
            return 65;
        };
        i32::from(run(source, Handler(callback)))
    })
}
