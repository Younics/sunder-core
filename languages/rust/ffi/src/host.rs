//! C entry points deliberately share Worker policies and the caller's lifetime.
use super::*;
use std::path::Path;

fn required<T>(value: Option<T>) -> Result<T> {
    value.ok_or_else(Error::failed)
}

fn store(id: i32) -> Result<Store> {
    match id {
        1 => Ok(Store::State),
        2 => Ok(Store::Settings),
        3 => Ok(Store::Secrets),
        _ => Err(Error::failed()),
    }
}

fn unit(action: impl FnOnce() -> Result<()>) -> Handle {
    result(|| action().map(|()| Value::Null))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_environment(ctx: Option<&Context>) -> Handle {
    result(|| {
        let ctx = required(ctx)?;
        Ok(json!({
            "packageId":ctx.package_id(), "packageVersion":ctx.package_version(),
            "activationId":ctx.activation_id(), "generation":ctx.generation(),
            "contentRoot":ctx.content_root(), "temporaryRoot":ctx.temporary_root(),
            "workspace":ctx.workspace(), "limits":ctx.limits()
        }))
    })
}

#[unsafe(no_mangle)]
extern "C" fn sunder_cancelled(ctx: Option<&Context>) -> i32 {
    i32::from(ctx.is_none_or(Context::is_cancelled))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_report_generation_fault(ctx: Option<&Context>, code: Span<'_>) -> i32 {
    success(|| required(ctx)?.report_generation_fault(code.text()?))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_emit(ctx: Option<&Context>, value: Option<&Value>) -> i32 {
    success(|| required(ctx)?.emit(required(value)?.clone()))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_get(ctx: Option<&Context>, id: i32, key: Span<'_>) -> Handle {
    result(|| Ok(required(ctx)?.get(store(id)?, key.text()?)?.into()))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_stored_setting(ctx: Option<&Context>, key: Span<'_>) -> Handle {
    result(|| Ok(required(ctx)?.stored_setting(key.text()?)?.into()))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_set(ctx: Option<&Context>, id: i32, key: Span<'_>, value: Span<'_>) -> Handle {
    unit(|| required(ctx)?.set(store(id)?, key.text()?, value.text()?))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_delete(ctx: Option<&Context>, id: i32, key: Span<'_>) -> Handle {
    unit(|| required(ctx)?.delete(store(id)?, key.text()?))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_state_keys(ctx: Option<&Context>, prefix: Span<'_>) -> Handle {
    result(|| Ok(required(ctx)?.state_keys(prefix.optional()?)?.into()))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_contains_state(ctx: Option<&Context>, key: Span<'_>) -> Handle {
    result(|| Ok(required(ctx)?.contains_state(key.text()?)?.into()))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_read_file(ctx: Option<&Context>, path: Span<'_>) -> Handle {
    binary(|| required(ctx)?.read_file(path.text()?))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_write_file(ctx: Option<&Context>, path: Span<'_>, bytes: Span<'_>) -> Handle {
    unit(|| required(ctx)?.write_file(path.text()?, bytes.bytes()?))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_delete_file(ctx: Option<&Context>, path: Span<'_>) -> Handle {
    unit(|| required(ctx)?.delete_file(path.text()?))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_log(
    ctx: Option<&Context>,
    level: i32,
    event_name: Span<'_>,
    message: Span<'_>,
    attrs: Option<&Value>,
) -> Handle {
    let levels = [
        Level::Trace,
        Level::Debug,
        Level::Information,
        Level::Warning,
        Level::Error,
        Level::Critical,
    ];
    unit(|| {
        required(ctx)?.log(
            *required(levels.get(level as usize))?,
            event_name.text()?,
            message.text()?,
            attrs.cloned().unwrap_or_else(|| json!({})),
        )
    })
}

type State = *mut c_void;
type Observer = extern "C" fn(State, &Value) -> i32;
type Scope = extern "C" fn(State, &Rpc<'_>, *mut Reply) -> i32;
type Reader = extern "C" fn(State, Span<'_>) -> i32;

#[unsafe(no_mangle)]
extern "C" fn sunder_scope(
    ctx: Option<&Context>,
    deadline: Span<'_>,
    receiver_owned: i32,
    action: Option<Scope>,
    state: State,
) -> Handle {
    result(|| {
        let action = required(action)?;
        require(matches!(receiver_owned, 0 | 1))?;
        required(ctx)?.with_scope(deadline.optional()?, receiver_owned == 1, |rpc| {
            Reply::receive(ctx, |reply| action(state, rpc, reply))
        })
    })
}

#[unsafe(no_mangle)]
extern "C" fn sunder_discover(rpc: Option<&Rpc<'_>>, contract: Span<'_>) -> Handle {
    result(|| required(rpc)?.discover(contract.text()?))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_provider(rpc: Option<&Rpc<'_>>, endpoint: Span<'_>) -> Handle {
    result(|| {
        Ok(required(rpc)?
            .get_provider(endpoint.text()?)?
            .unwrap_or(Value::Null))
    })
}

#[unsafe(no_mangle)]
extern "C" fn sunder_report_invariant(rpc: Option<&Rpc<'_>>, endpoint: Span<'_>) -> Handle {
    result(|| {
        Ok(required(rpc)?
            .report_invariant_violation(endpoint.text()?)?
            .into())
    })
}

#[unsafe(no_mangle)]
extern "C" fn sunder_watch(
    rpc: Option<&Rpc<'_>>,
    revision: u64,
    sequence: u64,
    observer: Option<Observer>,
    state: State,
) -> Handle {
    unit(|| {
        let observer = required(observer)?;
        required(rpc)?.watch(revision, sequence, |event| {
            require(observer(state, &event) == 1)
        })
    })
}

#[unsafe(no_mangle)]
extern "C" fn sunder_invoke(
    rpc: Option<&Rpc<'_>>,
    endpoint: Span<'_>,
    service: Span<'_>,
    method: Span<'_>,
    request: Option<&Value>,
) -> Handle {
    result(|| {
        required(rpc)?.invoke(
            endpoint.text()?,
            service.text()?,
            method.text()?,
            required(request)?.clone(),
        )
    })
}

#[unsafe(no_mangle)]
extern "C" fn sunder_subscribe(
    rpc: Option<&Rpc<'_>>,
    endpoint: Span<'_>,
    service: Span<'_>,
    method: Span<'_>,
    request: Option<&Value>,
    observer: Option<Observer>,
    state: State,
) -> Handle {
    unit(|| {
        let observer = required(observer)?;
        required(rpc)?.subscribe(
            endpoint.text()?,
            service.text()?,
            method.text()?,
            required(request)?.clone(),
            |event| require(observer(state, &event) == 1),
        )
    })
}

#[repr(C)]
struct Options<'a> {
    media_type: Span<'a>,
    file_name: Span<'a>,
    expires_at_utc: Span<'a>,
    maximum_uses: u8,
}

const _: () = assert!(std::mem::size_of::<Options>() == 56);

#[unsafe(no_mangle)]
extern "C" fn sunder_register_content(
    rpc: Option<&Rpc<'_>>,
    path: Span<'_>,
    endpoint: Span<'_>,
    options: Options<'_>,
) -> Handle {
    result(|| {
        required(rpc)?.register_content(
            Path::new(path.text()?),
            endpoint.optional()?,
            ContentOptions {
                media_type: options.media_type.text()?,
                file_name: options.file_name.text()?,
                expires_at_utc: options.expires_at_utc.optional()?,
                maximum_uses: options.maximum_uses,
            },
        )
    })
}

#[unsafe(no_mangle)]
extern "C" fn sunder_read_content(
    rpc: Option<&Rpc<'_>>,
    reference: Option<&Value>,
    reader: Option<Reader>,
    state: State,
) -> Handle {
    unit(|| {
        let reader = required(reader)?;
        required(rpc)?.with_content(required(reference)?, |source| {
            let mut chunk = [0; 32 * 1024];
            loop {
                let n = source.read(&mut chunk).map_err(|_| Error::failed())?;
                if n == 0 {
                    return Ok(());
                }
                require(reader(state, Span::new(&chunk[..n])) == 1)?;
            }
        })
    })
}
