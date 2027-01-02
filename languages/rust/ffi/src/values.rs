use super::*;

const SAFE_INTEGER: i64 = 9_007_199_254_740_991;

#[unsafe(no_mangle)]
extern "C" fn sunder_free(result: Handle) {
    boundary((), || drop(result));
}

#[unsafe(no_mangle)]
extern "C" fn sunder_ok(result: Option<&Owned>) -> i32 {
    i32::from(result.is_some_and(|r| r.result.is_ok()))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_result_value(result: Option<&Owned>) -> Option<&Value> {
    result?.result.as_ref().ok()
}

#[unsafe(no_mangle)]
extern "C" fn sunder_result_bytes(result: Option<&Owned>) -> Span<'_> {
    result
        .and_then(|r| r.bytes.as_deref())
        .map(Span::new)
        .unwrap_or_default()
}

#[unsafe(no_mangle)]
extern "C" fn sunder_error_code(result: Option<&Owned>) -> Span<'_> {
    result
        .and_then(|r| r.result.as_ref().err())
        .map(|e| e.code().into())
        .unwrap_or_default()
}

#[unsafe(no_mangle)]
extern "C" fn sunder_result_cancelled(result: Option<&Owned>) -> i32 {
    i32::from(result.is_some_and(|r| r.result.as_ref().is_err_and(Error::is_cancelled)))
}

#[repr(C)]
struct HostFailure<'a> {
    kind: Span<'a>,
    code: Span<'a>,
    message: Span<'a>,
    details: Option<&'a Value>,
    possibly_dispatched: i32,
    retry_safe: i32,
}

#[unsafe(no_mangle)]
extern "C" fn sunder_result_host_error<'a>(
    result: Option<&'a Owned>,
    out: *mut HostFailure<'a>,
) -> i32 {
    let error = result
        .and_then(|r| r.result.as_ref().err())
        .and_then(Error::host);
    output(
        error.map(|e| HostFailure {
            kind: e.kind.as_str().into(),
            code: e.code.as_str().into(),
            message: e.message.as_str().into(),
            details: e.details.as_ref(),
            possibly_dispatched: e.possibly_dispatched.into(),
            retry_safe: e.retry_safe.into(),
        }),
        out,
    )
}

#[unsafe(no_mangle)]
extern "C" fn sunder_reply_value(reply: Option<&Reply>) -> Option<&Value> {
    reply?.body.as_ref()?.as_ref().ok()
}

#[unsafe(no_mangle)]
extern "C" fn sunder_propagate(reply: Option<&mut Reply>, result: Handle) -> i32 {
    Reply::set(reply, || result.ok_or_else(Error::failed)?.result)
}

#[unsafe(no_mangle)]
extern "C" fn sunder_kind(value: Option<&Value>) -> i32 {
    match value {
        None => 0,
        Some(Value::Null) => 1,
        Some(Value::Bool(_)) => 2,
        Some(Value::Number(n)) if n.is_i64() || n.is_u64() => 3,
        Some(Value::Number(_)) => 4,
        Some(Value::String(_)) => 5,
        Some(Value::Array(_)) => 6,
        Some(Value::Object(_)) => 7,
    }
}

#[unsafe(no_mangle)]
extern "C" fn sunder_count(value: Option<&Value>) -> usize {
    match value {
        Some(Value::Array(a)) => a.len(),
        Some(Value::Object(m)) => m.len(),
        _ => 0,
    }
}

#[unsafe(no_mangle)]
extern "C" fn sunder_member<'a>(object: Option<&'a Value>, key: Span<'_>) -> Option<&'a Value> {
    boundary(None, || object?.get(key.text().ok()?))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_item(array: Option<&Value>, index: usize) -> Option<&Value> {
    array?.get(index)
}

fn output<T>(value: Option<T>, output: *mut T) -> i32 {
    if let Some(value) = value
        && !output.is_null()
    {
        // SAFETY: the C caller lends writable, aligned output storage, which
        // need not be initialized. Write without reading the old bits.
        unsafe { output.write(value) };
        1
    } else {
        0
    }
}

#[unsafe(no_mangle)]
extern "C" fn sunder_get_text<'a>(value: Option<&'a Value>, out: *mut Span<'a>) -> i32 {
    output(value.and_then(Value::as_str).map(Span::from), out)
}

#[unsafe(no_mangle)]
extern "C" fn sunder_get_bool(value: Option<&Value>, out: *mut i32) -> i32 {
    output(value.and_then(Value::as_bool).map(i32::from), out)
}

#[unsafe(no_mangle)]
extern "C" fn sunder_get_integer(value: Option<&Value>, out: *mut i64) -> i32 {
    output(
        value
            .and_then(Value::as_i64)
            .filter(|n| (-SAFE_INTEGER..=SAFE_INTEGER).contains(n)),
        out,
    )
}

#[unsafe(no_mangle)]
extern "C" fn sunder_get_number(value: Option<&Value>, out: *mut f64) -> i32 {
    output(value.and_then(Value::as_f64).filter(|n| n.is_finite()), out)
}

#[unsafe(no_mangle)]
extern "C" fn sunder_scalar_count(value: Span<'_>) -> usize {
    value.text().map_or(usize::MAX, |s| s.chars().count())
}

#[unsafe(no_mangle)]
extern "C" fn sunder_write(reply: Option<&mut Reply>, text: Span<'_>) -> i32 {
    boundary(0, || {
        let Some(reply) = reply else {
            return 0;
        };
        if reply.body.is_none() {
            reply.body = Some(Ok(Value::String(String::new())));
            reply.appending = true;
        }
        if reply.appending
            && let Some(Ok(Value::String(buffer))) = &mut reply.body
            && let Ok(s) = text.text()
            && buffer.len() + s.len() <= reply.max_bytes
        {
            buffer.push_str(s);
            return 1;
        }
        reply.body = Some(Err(Error::failed()));
        0
    })
}

#[unsafe(no_mangle)]
extern "C" fn sunder_write_value(reply: Option<&mut Reply>, value: Option<&Value>) -> i32 {
    Reply::set(reply, || value.cloned().ok_or_else(Error::failed))
}

fn boolean(value: i64) -> Result<Value> {
    require(matches!(value, 0 | 1))?;
    Ok((value == 1).into())
}

fn integer(value: i64) -> Result<Value> {
    require((-SAFE_INTEGER..=SAFE_INTEGER).contains(&value))?;
    Ok(value.into())
}

fn number(value: f64) -> Result<Value> {
    require(value.is_finite())?;
    Ok(value.into())
}

#[unsafe(no_mangle)]
extern "C" fn sunder_write_bool(reply: Option<&mut Reply>, value: i32) -> i32 {
    Reply::set(reply, || boolean(i64::from(value)))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_write_integer(reply: Option<&mut Reply>, value: i64) -> i32 {
    Reply::set(reply, || integer(value))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_write_number(reply: Option<&mut Reply>, value: f64) -> i32 {
    Reply::set(reply, || number(value))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_domain(
    reply: Option<&mut Reply>,
    code: Span<'_>,
    message: Span<'_>,
    details: Option<&Value>,
) -> i32 {
    success(|| {
        let reply = reply.ok_or_else(Error::failed)?;
        let empty = reply.body.is_none();
        reply.body = Some(Err(Error::failed()));
        require(empty && code.size <= 128 && message.size <= 2048)?;
        reply.body = Some(Err(Error::domain(
            code.text()?,
            message.text()?,
            details.cloned(),
        )));
        Ok(())
    })
}

#[repr(C)]
struct Field<'a> {
    name: Span<'a>,
    kind: u32,
    text: Span<'a>,
    integer: i64,
    number: f64,
}

const _: () = {
    use std::mem::{offset_of, size_of};
    assert!(size_of::<HostFailure>() == 64);
    assert!(size_of::<Field>() == 56);
    assert!(offset_of!(Field, integer) == 40);
};

#[unsafe(no_mangle)]
extern "C" fn sunder_object(fields: *const Field<'_>, count: usize) -> Handle {
    result(|| {
        let mut object = json!({});
        if count == 0 {
            return Ok(object);
        }
        require(!fields.is_null() && count <= 131_072)?;
        // SAFETY: fields is a borrowed, properly aligned array of count
        // initialized sunder_field structures, guaranteed by the C caller.
        let fields = unsafe { slice::from_raw_parts(fields, count) };
        let mut keys = std::collections::HashSet::new();
        let mut size = 0;
        for field in fields {
            let name = field.name.text()?;
            size += name.len();
            if field.kind == 5 {
                size = size
                    .checked_add(field.text.size)
                    .ok_or_else(Error::failed)?;
            }
            require(size <= 64 << 20 && keys.insert(name.to_ascii_lowercase()))?;
            object[name] = match field.kind {
                1 => Value::Null,
                2 => boolean(field.integer)?,
                3 => integer(field.integer)?,
                4 => number(field.number)?,
                5 => field.text.text()?.into(),
                _ => return Err(Error::failed()),
            };
        }
        Ok(object)
    })
}

#[unsafe(no_mangle)]
extern "C" fn sunder_parse(ctx: Option<&Context>, json: Span<'_>) -> Handle {
    result(|| parse_json(json.bytes()?, ctx.ok_or_else(Error::failed)?.limits()))
}

#[unsafe(no_mangle)]
extern "C" fn sunder_serialize(value: Option<&Value>) -> Handle {
    binary(|| {
        Ok(Some(
            value.ok_or_else(Error::failed)?.to_string().into_bytes(),
        ))
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn mixing_complete_replies_and_appends_cannot_publish_partial_data() {
        let mut reply = Reply {
            max_bytes: 8,
            body: None,
            appending: false,
        };
        let value = Value::from("first");
        assert_eq!(sunder_write_value(Some(&mut reply), Some(&value)), 1);
        assert_eq!(sunder_write(Some(&mut reply), "x".into()), 0);
        assert!(matches!(reply.body, Some(Err(_))));
        reply.body = None;
        assert_eq!(sunder_write(Some(&mut reply), "a\0b".into()), 1);
        assert_eq!(sunder_write(Some(&mut reply), "🌻".into()), 1);
        assert_eq!(sunder_reply_value(Some(&reply)).unwrap(), "a\0b🌻");
        assert_eq!(
            sunder_domain(Some(&mut reply), "denied".into(), "failed".into(), None),
            0
        );
        assert!(matches!(reply.body, Some(Err(_))));
        assert_eq!(sunder_write(Some(&mut reply), "z".into()), 0);
        assert!(sunder_reply_value(Some(&reply)).is_none());
    }
}
