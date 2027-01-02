//! Process fixture for scripts/test/native/worker_conformance.py. No network
//! access or installed Host is needed. This fixture stays out of the crate.
use std::process::ExitCode;
use sunder::worker::*;

struct Fixture {
    corpus: Value,
}

impl Package for Fixture {
    fn lifecycle(&self, ctx: &Context, stage: Stage<'_>) -> Result<()> {
        let data = &self.corpus["packageData"];
        let key = data["key"].as_str().unwrap();
        match stage {
            Stage::Candidate | Stage::Commit => {
                assert!(ctx.workspace().is_none());
                assert!(ctx.contains_state(key).is_err());
                ctx.log(
                    Level::Information,
                    "prepare",
                    "starting",
                    json!({"committed":ctx.generation().is_some()}),
                )?;
            }
            Stage::PrepareMigrations => {
                assert!(ctx.workspace().is_none());
                assert!(ctx.get(Store::Secrets, key).is_err());
                assert!(ctx.set(Store::State, key, "denied").is_err());
                assert!(ctx.get(Store::State, key)?.is_none());
                assert_eq!(ctx.state_keys(None)?, [key]);
            }
            Stage::Activate => {
                assert!(ctx.workspace().unwrap().is_dir());
                let value = data["value"].as_str().unwrap();
                ctx.set(Store::State, key, value)?;
                assert!(ctx.contains_state(key)?);
                assert_eq!(ctx.get(Store::State, key)?.as_deref(), Some(value));
                ctx.delete(Store::State, key)?;
            }
            Stage::Shutdown(_) => {
                assert!(ctx.contains_state(key).is_err());
                ctx.log(Level::Debug, "retired", "stopped", json!({}))?;
            }
        }
        Ok(())
    }

    fn migration(&self, store: &str, key: &str) -> Result<Value> {
        assert_eq!(store, "state");
        let action = self.corpus["storageMigrations"]["dynamicActions"]
            .as_array()
            .unwrap()
            .iter()
            .find(|action| action["key"] == key)
            .unwrap();
        Ok(action.clone())
    }

    fn invoke(&self, ctx: &Context, call: Invocation<'_>) -> Result<Value> {
        let request = call.request;
        match call.method {
            "echo" => Ok(json!({"accepted":true,"request":request})),
            "watch" => {
                for sequence in 1..=2 {
                    ctx.emit(json!({"sequence":sequence,"request":request}))?;
                }
                Ok(Value::Null)
            }
            "domain" => Err(Error::domain(
                "example.rejected",
                "rejected",
                Some(json!({"reason":"conformance rejection","retryable":false})),
            )),
            "undeclared-domain" => Err(Error::domain(
                "example.undeclared",
                "must remain private",
                None,
            )),
            "oversize" => Ok("x".repeat(ctx.limits().rpc_value_bytes).into()),
            "forward" => {
                let result = ctx.rpc().invoke("remote", "other", "call", request.clone());
                if request.is_boolean() {
                    let err = result.unwrap_err();
                    let host = err.host().unwrap();
                    assert!(!err.is_cancelled() && host.possibly_dispatched && !host.retry_safe);
                    assert_eq!(host.kind, "domain");
                    assert_eq!(host.code, err.code());
                    assert_eq!(err.code(), "example.rejected");
                    assert_eq!(host.details.as_ref().unwrap().as_object().unwrap().len(), 2);
                    return Ok(true.into());
                }
                result
            }
            "relay" => {
                ctx.rpc()
                    .subscribe("remote", "other", "watch", request.clone(), |event| {
                        if event == "pause" {
                            ctx.log(Level::Trace, "paused", "ready", json!({}))?;
                        } else {
                            ctx.emit(event)?;
                        }
                        Ok(())
                    })?;
                Ok(Value::Null)
            }
            "files" => {
                let data = "é".repeat(32_769);
                ctx.set(Store::Secrets, "large", &data)?;
                assert_eq!(ctx.get(Store::Secrets, "large")?, Some(data));
                ctx.delete(Store::Secrets, "large")?;
                assert_eq!(ctx.stored_setting("enabled")?, None);
                assert_eq!(
                    ctx.get(Store::Settings, "enabled")?.as_deref(),
                    Some("true")
                );
                ctx.set(Store::Settings, "enabled", "false")?;
                ctx.delete(Store::Settings, "enabled")?;
                ctx.write_file("folder/data", &[255, 0, 1])?;
                assert_eq!(ctx.read_file("folder/data")?.unwrap(), [255, 0, 1]);
                ctx.delete_file("folder/data")?;
                Ok(Value::Null)
            }
            "scope" => ctx.with_scope(None, true, |rpc| {
                let snapshot = rpc.discover("test.remote")?;
                let provider = rpc.get_provider("remote")?.unwrap();
                assert_eq!(snapshot["providers"][0], provider);
                let path = ctx.content_root().join("input.bin");
                let reference = rpc.register_content(
                    &path,
                    Some("remote"),
                    ContentOptions {
                        media_type: "application/octet-stream",
                        file_name: "input.bin",
                        maximum_uses: 1,
                        expires_at_utc: None,
                    },
                )?;
                let content = rpc.invoke("remote", "other", "call", reference)?;
                rpc.with_content(&content, |source| {
                    let mut data = vec![];
                    source.read_to_end(&mut data).map_err(|_| Error::failed())?;
                    assert_eq!(data, b"content");
                    rpc.invoke("remote", "other", "commit", json!({"size":data.len()}))
                })
            }),
            "withdraw" => {
                ctx.report_generation_fault("fixture.failed")?;
                Ok(Value::Null)
            }
            _ => Err(Error::failed()),
        }
    }

    fn contribute(&self, ctx: &Context, op: Contribution, value: &Value) -> Result<Value> {
        use Contribution::*;
        let package = ctx.package_id();
        match op {
            CallbackStart | AuthConnect => {
                if value["purpose"] == "pause" {
                    ctx.contains_state("paused")?;
                }
                let key = if op == CallbackStart {
                    "callbackSessionId"
                } else {
                    "authSessionId"
                };
                Ok(
                    json!({"packageId":package,"callbackSessionId":value[key],"flow":"browser",
                    "launchUrl":"https://provider.invalid/sign-in","message":"Ready"}),
                )
            }
            CallbackComplete => Ok(
                json!({"packageId":package,"callbackSessionId":value["callbackSessionId"],
                "state":"completed","message":"Ready"}),
            ),
            CallbackCancel => Ok(Value::Null),
            AuthStatus | AuthDisconnect | AuthComplete => Ok(json!({"packageId":package,
                "status":"not-connected","message":"Ready","canAuthorize":true,"canDisconnect":false})),
        }
    }
}

fn main() -> ExitCode {
    let corpus: Value = include_str!("../../../specs/worker/v2/conformance/corpus.json")
        .parse()
        .unwrap();
    let provider = "test.native.provider";
    let methods: Vec<_> = [
        "echo",
        "watch",
        "domain",
        "undeclared-domain",
        "oversize",
        "forward",
        "relay",
        "scope",
        "files",
        "withdraw",
    ]
    .iter()
    .map(|&method| {
        json!({"providerId":provider,"serviceId":"messages","methodId":method,
            "kind":if matches!(method,"watch"|"relay") {"server-stream"} else {"unary"},
            "errors":corpus["rpc"]["declaredErrors"].get(method).cloned().unwrap_or(json!([]))
        })
    })
    .collect();
    let registration = json!({
        "packageId":"test.native","packageVersion":"1.0.0","candidateLifecycle":true,"generationLifecycle":true,
        "storageMigrations":corpus["storageMigrations"]["plans"],"authHandler":true,"callbackHandlers":["sign-in"],
        "providers":[{"providerId":provider,"contractId":"test.native.messages","contractVersion":"1.0.0",
            "descriptorSha256":"a".repeat(64),"abiSha256":"b".repeat(64)}],"methods":methods
    });
    ExitCode::from(run(&registration.to_string(), Fixture { corpus }))
}
