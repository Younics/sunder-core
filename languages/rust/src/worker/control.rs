use super::{
    Context, Contribution as Op, Error, Failure, Result, Value, check,
    identity::{Activation, Registration},
    json,
    wire::{self, fields, id, text},
};

fn parameters(value: &Value, nullable: bool) -> Result<()> {
    let values = value.as_object().ok_or_else(Error::protocol)?;
    check(values.len() <= 16)?;
    let mut total = 0;
    for (name, value) in values {
        let length = name.encode_utf16().count();
        check(!name.trim().is_empty() && length <= 64)?;
        total += length;
        if nullable && value.is_null() {
            continue;
        }
        let size = value
            .as_str()
            .ok_or_else(Error::protocol)?
            .encode_utf16()
            .count();
        check(size <= 2048)?;
        total += size;
    }
    check(total <= 8192)
}

fn url(value: &Value) -> Result<()> {
    let url = text(value, 4096)?;
    let (scheme, rest) = url.split_once("://").ok_or_else(Error::protocol)?;
    let authority = rest.split(['/', '?', '#']).next().unwrap_or_default();
    check(
        matches!(scheme, "http" | "https")
            && !authority.is_empty()
            && !authority.contains('@')
            && !url.contains('\\')
            && !url.chars().any(|c| c.is_control() || c.is_whitespace()),
    )
}

pub(super) fn validate(kind: &str, config: &Registration, value: &Value) -> Result<Op> {
    if kind.starts_with("host.callback-") {
        let handler = text(&value["handlerId"], 128)?;
        check(if handler.eq_ignore_ascii_case("auth") {
            config.auth_handler
        } else {
            config.callback_handlers.iter().any(|s| s == handler)
        })?;
        id(&value["callbackSessionId"])?;
    } else {
        check(config.auth_handler)?;
    }
    Ok(match kind {
        "host.callback-start" => {
            fields(
                value,
                &[
                    "handlerId",
                    "callbackSessionId",
                    "callbackUri",
                    "purpose",
                    "parameters",
                ],
            )?;
            url(&value["callbackUri"])?;
            if !value["purpose"].is_null() {
                text(&value["purpose"], 128)?;
            }
            parameters(&value["parameters"], false)?;
            Op::CallbackStart
        }
        "host.callback-complete" => {
            fields(value, &["handlerId", "callbackSessionId", "queryValues"])?;
            parameters(&value["queryValues"], true)?;
            Op::CallbackComplete
        }
        "host.callback-cancel" => {
            fields(value, &["handlerId", "callbackSessionId", "reason"])?;
            check(matches!(
                value["reason"].as_str(),
                Some("expired" | "package-unloaded" | "host-shutdown" | "caller-requested")
            ))?;
            Op::CallbackCancel
        }
        "host.auth-status" => {
            fields(value, &[])?;
            Op::AuthStatus
        }
        "host.auth-connect" => {
            fields(value, &["authSessionId", "callbackUri"])?;
            id(&value["authSessionId"])?;
            url(&value["callbackUri"])?;
            Op::AuthConnect
        }
        "host.auth-complete" => {
            fields(value, &["authSessionId", "queryValues"])?;
            id(&value["authSessionId"])?;
            parameters(&value["queryValues"], true)?;
            Op::AuthComplete
        }
        "host.auth-disconnect" => {
            fields(value, &[])?;
            Op::AuthDisconnect
        }
        _ => return Err(Error::protocol()),
    })
}

pub(super) fn validate_reply(
    op: Op,
    package_id: &str,
    request: &Value,
    value: &Value,
) -> Result<()> {
    let valid = || -> Result<()> {
        if value.is_null() {
            return check(matches!(
                op,
                Op::CallbackCancel | Op::CallbackStart | Op::AuthConnect
            ));
        }
        check(
            value["packageId"] == package_id
                && value["message"].as_str().is_some_and(|s| {
                    s.encode_utf16().count() <= 2048
                        && !s.chars().any(|c| c.is_control() && c != '\t')
                }),
        )?;
        match op {
            Op::CallbackStart | Op::AuthConnect => {
                fields(
                    value,
                    &[
                        "packageId",
                        "callbackSessionId",
                        "flow",
                        "launchUrl",
                        "message",
                    ],
                )?;
                let selected = if op == Op::AuthConnect {
                    "authSessionId"
                } else {
                    "callbackSessionId"
                };
                check(
                    value["callbackSessionId"] == request[selected] && value["flow"] == "browser",
                )?;
                url(&value["launchUrl"])
            }
            Op::CallbackComplete => {
                fields(
                    value,
                    &["packageId", "callbackSessionId", "state", "message"],
                )?;
                check(
                    value["callbackSessionId"] == request["callbackSessionId"]
                        && matches!(
                            value["state"].as_str(),
                            Some("completed" | "cancelled" | "failed")
                        ),
                )
            }
            Op::CallbackCancel => Err(Error::failed()),
            _ => {
                fields(
                    value,
                    &[
                        "packageId",
                        "status",
                        "message",
                        "canAuthorize",
                        "canDisconnect",
                    ],
                )?;
                check(
                    matches!(
                        value["status"].as_str(),
                        Some("unavailable" | "not-connected" | "connected" | "failed")
                    ) && value["canAuthorize"].is_boolean()
                        && value["canDisconnect"].is_boolean(),
                )
            }
        }
    };
    valid().map_err(|_| Error::failed())
}

pub(super) fn reply(
    op: Op,
    owner: &str,
    activation: &Activation,
    generation: Option<u64>,
    result: Result<Value>,
    cancelled: bool,
) -> Result<Vec<u8>> {
    let kind = match op {
        Op::CallbackStart => "worker.callback-started",
        Op::CallbackComplete => "worker.callback-completed",
        Op::CallbackCancel => "worker.callback-cancelled",
        Op::AuthStatus => "worker.auth-status",
        Op::AuthConnect => "worker.auth-connected",
        Op::AuthComplete => "worker.auth-completed",
        Op::AuthDisconnect => "worker.auth-disconnected",
    };
    let identity =
        json!({"id":owner, "activationId":activation.activation, "sessionGeneration":generation});
    if let Ok(value) = result
        && !cancelled
    {
        let mut frame = identity.clone();
        frame["type"] = kind.into();
        frame["value"] = value;
        if let Ok(body) = wire::encode(&frame, activation.limits) {
            return Ok(body);
        }
    }
    let mut frame = identity;
    frame["type"] = "worker.contribution-error".into();
    frame["error"] = if cancelled {
        json!({"code":"worker.contribution-cancelled","message":"The worker contribution call was cancelled."})
    } else {
        json!({"code":"worker.contribution-fault","message":"The worker contribution handler failed."})
    };
    wire::encode(&frame, activation.limits)
}

fn operational(failure: &Failure) -> Option<&str> {
    match failure {
        Failure::Capacity(_) => Some("resource-exhausted"),
        Failure::Deadline => Some("deadline-exceeded"),
        Failure::Host(host)
            if host.code != "rpc.provider.handler-fault"
                && matches!(
                    host.kind.as_str(),
                    "unavailable" | "resource-exhausted" | "deadline-exceeded"
                ) =>
        {
            Some(&host.kind)
        }
        _ => None,
    }
}

pub(super) fn provider_result(ctx: &Context, index: usize, result: Result<Value>) -> Result<Value> {
    let err = match result {
        Ok(v) if !ctx.streaming || v.is_null() => return Ok(v),
        Ok(_) => Error::failed(),
        Err(e) => e,
    };
    if ctx.is_cancelled()
        || matches!(err.0, Failure::Limit | Failure::Protocol)
        || ctx.activation.outcomes && operational(&err.0).is_some()
    {
        return Err(err);
    }
    let method = &ctx.activation.config.methods[index];
    if let Failure::Domain { code, .. } = &err.0
        && method.errors.contains(code)
    {
        return Err(err);
    }
    // Neither exception text nor undeclared domain data crosses the boundary.
    let label = "Sunder.Native.HandlerFailure";
    let diagnostic = ctx.unit("worker.provider-fault-diagnostic", json!({
        "invocationId":ctx.owner, "providerId":method.provider_id, "serviceId":method.service_id,
        "methodId":method.method_id, "exceptionType":label,"exceptionFingerprint":wire::sha256(label.as_bytes())
    }));
    match diagnostic {
        Ok(()) => Err(Error(Failure::Diagnosed)),
        Err(e @ Error(Failure::Protocol)) => Err(e),
        Err(_) => Err(Error::failed()),
    }
}

fn normalize(failure: Failure, outcomes: bool) -> Value {
    if outcomes && let Some(code) = operational(&failure) {
        return json!({"kind":"operational","code":code,"message":"The provider could not complete the RPC operation."});
    }
    match failure {
        Failure::Domain {
            code,
            message,
            details,
        } => {
            let mut size = 0;
            let message: String = message
                .chars()
                .filter(|c| !c.is_control())
                .take_while(|c| {
                    size += c.len_utf16();
                    size <= 512
                })
                .collect();
            let message = if message.is_empty() {
                "The provider rejected the request."
            } else {
                &message
            };
            let mut error = json!({"kind":"domain","code":code,"message":message});
            if let Some(details) = details {
                error["details"] = details;
            }
            error
        }
        Failure::Limit => json!({"kind":"resource-exhausted","code":"rpc.worker.response-limit",
            "message":"The RPC response exceeds the negotiated worker transport limits."}),
        _ => json!({"kind":"provider-fault","code":"rpc.provider.handler-fault",
            "message":"The process provider handler failed."}),
    }
}

pub(super) fn terminal(
    owner: &str,
    streaming: bool,
    result: Result<Value>,
    cancelled: bool,
    activation: &Activation,
) -> Result<Vec<u8>> {
    let mut reply = json!({"type":"worker.error","id":owner});
    // A Host can cancel while it is persisting the diagnostic. Once
    // acknowledged, only a provider fault may follow that diagnostic.
    if cancelled && !matches!(result, Err(Error(Failure::Diagnosed))) {
        reply["error"] = json!({"kind":"cancelled","code":"rpc.call.cancelled","message":"The RPC call was cancelled."});
    } else {
        match result {
            Ok(_) if streaming => reply["type"] = "worker.complete".into(),
            Ok(value) => {
                reply["type"] = "worker.result".into();
                reply["value"] = value;
            }
            Err(error) => reply["error"] = normalize(error.0, activation.outcomes),
        }
    }
    wire::encode(&reply, activation.limits).or_else(|_| {
        wire::encode(
            &json!({"type":"worker.error","id":owner,"error":normalize(Failure::Limit, false)}),
            activation.limits,
        )
    })
}
