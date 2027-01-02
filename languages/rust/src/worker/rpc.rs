use super::{
    Context, Error, Failure, Result, Value, check, client::reserve, identity::digest, json, wire::*,
};
use sha2::{Digest, Sha256};
use std::{
    fs::File,
    io::{Read, Seek},
    panic::{AssertUnwindSafe, catch_unwind},
    path::Path,
};
use time::OffsetDateTime;

/// A scoped or invocation-owned service client. A scope cannot outlive its
/// closure; the caller retains ownership while the Host decides authority.
pub struct Rpc<'a> {
    ctx: &'a Context,
    scope: Option<(&'a str, OffsetDateTime)>,
}

pub struct ContentOptions<'a> {
    pub media_type: &'a str,
    pub file_name: &'a str,
    pub maximum_uses: u8,
    pub expires_at_utc: Option<&'a str>,
}

// Keep cancellation and scope expiry effective after verification, including
// while a C or C++ consumer is processing a multi-chunk transfer.
struct ContentReader<'a> {
    rpc: &'a Rpc<'a>,
    file: std::io::Take<File>,
}

impl Read for ContentReader<'_> {
    fn read(&mut self, buf: &mut [u8]) -> std::io::Result<usize> {
        self.rpc.ready().map_err(std::io::Error::other)?;
        self.file.read(buf)
    }
}

fn identifier(text: &str, max: usize) -> bool {
    !text.trim().is_empty() && text.encode_utf16().count() <= max
}

fn reference(value: &Value, limits: Limits) -> Result<u64> {
    fields(
        value,
        &[
            "id",
            "length",
            "sha256",
            "mediaType",
            "fileName",
            "expiresAtUtc",
            "repeatability",
        ],
    )?;
    id(&value["id"])?;
    text(&value["mediaType"], 128)?;
    text(&value["fileName"], 255)?;
    timestamp(&value["expiresAtUtc"])?;
    let length = integer(&value["length"])?;
    check(
        length <= limits.content_reference_bytes as u64
            && digest(&text(&value["sha256"], 64)?.to_ascii_lowercase())
            && matches!(
                value["repeatability"].as_str(),
                Some("single-use" | "repeatable")
            ),
    )?;
    Ok(length)
}

fn provider(value: &Value) -> Result<()> {
    fields(
        value,
        &[
            "packageId",
            "packageVersion",
            "providerId",
            "contractId",
            "contractVersion",
            "descriptorSha256",
            "abiSha256",
            "activationId",
            "activationEpoch",
            "sessionGeneration",
            "endpointReference",
            "catalogRevision",
            "state",
            "faultCode",
        ],
    )?;
    for key in [
        "packageId",
        "packageVersion",
        "providerId",
        "contractId",
        "contractVersion",
        "endpointReference",
    ] {
        text(&value[key], 256)?;
    }
    for key in ["descriptorSha256", "abiSha256"] {
        check(digest(text(&value[key], 64)?))?;
    }
    for key in ["activationEpoch", "sessionGeneration", "catalogRevision"] {
        integer(&value[key])?;
    }
    let activation = text(&value["activationId"], 32)?;
    check(
        activation.len() == 32
            && activation.bytes().all(|b| b.is_ascii_hexdigit())
            && matches!(
                value["state"].as_str(),
                Some("active" | "inactive" | "faulted")
            )
            && (value["faultCode"].is_null()
                || value["faultCode"].as_str().is_some_and(error_code)),
    )
}

impl Context {
    pub fn rpc(&self) -> Rpc<'_> {
        Rpc {
            ctx: self,
            scope: None,
        }
    }

    pub fn with_scope<T>(
        &self,
        deadline_utc: Option<&str>,
        receiver_owned: bool,
        action: impl FnOnce(&Rpc<'_>) -> Result<T>,
    ) -> Result<T> {
        if receiver_owned && deadline_utc.is_some() {
            return Err(Error::failed());
        }
        let _slot = reserve(&self.resources.scopes, 64)?;
        let mut args = json!({"deadlineUtc":deadline_utc});
        if deadline_utc.is_some() {
            timestamp(&args["deadlineUtc"]).map_err(|_| Error::failed())?;
        }
        if receiver_owned && self.activation.receiver_scopes {
            args["receiverOwned"] = true.into();
        }
        let value = self.request("worker.scope-open", args)?;
        self.received(fields(&value, &["scopeId", "deadlineUtc"]))?;
        let scope = self.received(id(&value["scopeId"]))?;
        let deadline = self.received(timestamp(&value["deadlineUtc"]))?;
        let _identity = self.claim("scope", scope)?;
        let rpc = Rpc {
            ctx: self,
            scope: Some((scope, deadline)),
        };
        let result = catch_unwind(AssertUnwindSafe(|| {
            rpc.ready()?;
            action(&rpc)
        }))
        .unwrap_or_else(|_| Err(Error::failed()));
        self.cleanup("worker.scope-close", json!({"scopeId":scope}))?;
        result
    }
}

impl Rpc<'_> {
    fn ready(&self) -> Result<()> {
        self.ctx.check_cancelled()?;
        if let Some((_, deadline)) = self.scope
            && deadline <= OffsetDateTime::now_utc()
        {
            return Err(Error(Failure::Deadline));
        }
        Ok(())
    }

    fn args(&self, mut args: Value) -> Result<Value> {
        self.ready()?;
        if let Some((scope, _)) = self.scope {
            args["scopeId"] = scope.into();
        }
        Ok(args)
    }

    fn authority(&self) -> Result<Value> {
        if let Some((scope, _)) = self.scope {
            return Ok(json!({"scopeId":scope}));
        }
        if !self.ctx.invocation {
            return Err(Error::failed());
        }
        Ok(json!({"invocationId":self.ctx.owner}))
    }

    pub fn get_provider(&self, endpoint: &str) -> Result<Option<Value>> {
        if !identifier(endpoint, 256) {
            return Err(Error::failed());
        }
        let result = self.ctx.request(
            "worker.get-provider",
            self.args(json!({"endpointReference":endpoint}))?,
        )?;
        if result.is_null() {
            return Ok(None);
        }
        self.ctx.received(provider(&result))?;
        Ok(Some(result))
    }

    pub fn discover(&self, contract: &str) -> Result<Value> {
        if !identifier(contract, 256) {
            return Err(Error::failed());
        }
        let value = self.ctx.request(
            "worker.discover",
            self.args(json!({"contractId":contract}))?,
        )?;
        self.ctx.received((|| {
            fields(
                &value,
                &["revision", "sequence", "providers", "resetRequired"],
            )?;
            integer(&value["revision"])?;
            integer(&value["sequence"])?;
            check(value["resetRequired"].is_boolean())?;
            for p in value["providers"].as_array().ok_or_else(Error::protocol)? {
                provider(p)?;
            }
            Ok(())
        })())?;
        Ok(value)
    }

    pub fn watch(
        &self,
        after_revision: u64,
        after_sequence: u64,
        mut observe: impl FnMut(Value) -> Result<()>,
    ) -> Result<()> {
        let args =
            self.args(json!({"afterRevision":after_revision,"afterSequence":after_sequence}))?;
        for key in ["afterRevision", "afterSequence"] {
            integer(&args[key]).map_err(|_| Error::failed())?;
        }
        self.ctx
            .exchange(
                "worker.watch",
                args,
                Some(&mut |event| {
                    self.ctx.received((|| {
                        fields(&event, &["revision", "sequence", "kind", "provider"])?;
                        integer(&event["revision"])?;
                        integer(&event["sequence"])?;
                        check(matches!(
                            event["kind"].as_str(),
                            Some(
                                "added"
                                    | "removed"
                                    | "activated"
                                    | "deactivated"
                                    | "faulted"
                                    | "reset-required"
                            )
                        ))?;
                        if !event["provider"].is_null() {
                            provider(&event["provider"])?;
                        }
                        Ok(())
                    })())?;
                    observe(event)
                }),
                &mut false,
            )
            .map(|_| ())
    }

    fn invocation(
        &self,
        endpoint: &str,
        service: &str,
        method: &str,
        request: Value,
    ) -> Result<Value> {
        if !identifier(endpoint, 256) || !error_code(service) || !error_code(method) {
            return Err(Error::failed());
        }
        let mut args = self.args(json!({
            "endpointReference":endpoint,"serviceId":service,"methodId":method,"deadlineUtc":null
        }))?;
        args["request"] = request;
        Ok(args)
    }

    pub fn invoke(
        &self,
        endpoint: &str,
        service: &str,
        method: &str,
        request: Value,
    ) -> Result<Value> {
        self.ctx.request(
            "worker.invoke",
            self.invocation(endpoint, service, method, request)?,
        )
    }

    pub fn subscribe(
        &self,
        endpoint: &str,
        service: &str,
        method: &str,
        request: Value,
        mut observe: impl FnMut(Value) -> Result<()>,
    ) -> Result<()> {
        self.ctx
            .exchange(
                "worker.subscribe",
                self.invocation(endpoint, service, method, request)?,
                Some(&mut observe),
                &mut false,
            )
            .map(|_| ())
    }

    pub fn report_invariant_violation(&self, endpoint: &str) -> Result<bool> {
        if !identifier(endpoint, 256) {
            return Err(Error::failed());
        }
        let value = self.ctx.request("worker.report-invariant-violation",self.args(json!({
            "endpointReference":endpoint,"exceptionMessage":"The provider returned an invalid response."
        }))?)?;
        self.ctx
            .received(value.as_bool().ok_or_else(Error::protocol))
    }

    /// Register a file under the package content or temporary root. A caller
    /// scope requires a destination endpoint; an incoming call already has one.
    pub fn register_content(
        &self,
        path: &Path,
        endpoint: Option<&str>,
        options: ContentOptions<'_>,
    ) -> Result<Value> {
        self.ready()?;
        if !path.is_absolute()
            || path.is_symlink()
            || !path.is_file()
            || endpoint.is_some() != self.scope.is_some()
            || endpoint.is_some_and(|s| !identifier(s, 256))
            || !(1..=32).contains(&options.maximum_uses)
            || !identifier(options.media_type, 128)
            || !identifier(options.file_name, 255)
        {
            return Err(Error::failed());
        }
        let file = path.canonicalize().map_err(|_| Error::failed())?;
        if !file.starts_with(self.ctx.temporary_root())
            && !file.starts_with(self.ctx.content_root())
        {
            return Err(Error::failed());
        }
        let length = file.metadata().map_err(|_| Error::failed())?.len();
        if length > self.ctx.limits().content_reference_bytes as u64 {
            return Err(Error::limit());
        }
        let mut args = self.authority()?;
        if let Some(endpoint) = endpoint {
            args["endpointReference"] = endpoint.into();
        }
        let name = path.to_str().ok_or_else(Error::failed)?;
        #[cfg(windows)]
        let name = name
            .strip_prefix(r"\\?\")
            .filter(|p| !p.starts_with("UNC\\"))
            .unwrap_or(name);
        args["filePath"] = name.into();
        args["options"] = json!({
            "mediaType":options.media_type,"fileName":options.file_name,"length":length,
            "expiresAtUtc":options.expires_at_utc,"maximumUses":options.maximum_uses,
            "repeatability":if options.maximum_uses == 1 { "single-use" } else { "repeatable" }
        });
        if options.expires_at_utc.is_some() {
            timestamp(&args["options"]["expiresAtUtc"]).map_err(|_| Error::failed())?;
        }
        let value = self.ctx.request("worker.content-register", args)?;
        self.ctx.received(check(
            self.ctx.received(reference(&value, self.ctx.limits()))? == length,
        ))?;
        Ok(value)
    }

    /// Verify length and SHA-256 through the same file handle before exposing
    /// any bytes. Always release the Host handle, including on panic or cancel.
    pub fn with_content<T>(
        &self,
        value: &Value,
        action: impl FnOnce(&mut dyn Read) -> Result<T>,
    ) -> Result<T> {
        self.ready()?;
        let length = reference(value, self.ctx.limits()).map_err(|_| Error::failed())?;
        let _slot = reserve(&self.ctx.resources.handles, 128)?;
        let mut args = self.authority()?;
        args["reference"] = value.clone();
        let handle = self.ctx.request("worker.content-open", args)?;
        self.ctx
            .received(fields(&handle, &["handleId", "filePath"]))?;
        let handle_id = self.ctx.received(id(&handle["handleId"]))?;
        let _identity = self.ctx.claim("content", handle_id)?;
        let result = catch_unwind(AssertUnwindSafe(|| {
            self.ready()?;
            let path = self.ctx.host_file("rpc-content", &handle["filePath"])?;
            let mut file = File::open(path).map_err(|_| Error::protocol())?;
            check(file.metadata().map_err(|_| Error::protocol())?.len() == length)?;
            let mut digest = Sha256::new();
            let mut data = [0u8; 32 * 1024];
            let mut total = 0u64;
            loop {
                self.ready()?;
                let n = file.read(&mut data).map_err(|_| Error::protocol())?;
                if n == 0 {
                    break;
                }
                total += n as u64;
                check(total <= length)?;
                digest.update(&data[..n]);
            }
            check(
                total == length
                    && text(&value["sha256"], 64)?
                        .eq_ignore_ascii_case(&hex_digest(&digest.finalize())),
            )?;
            file.rewind().map_err(|_| Error::protocol())?;
            self.ready()?;
            let result = action(&mut ContentReader {
                rpc: self,
                file: file.take(length),
            });
            self.ready()?;
            result
        }))
        .unwrap_or_else(|_| Err(Error::failed()));
        let mut args = self.authority()?;
        args["handleId"] = handle_id.into();
        self.ctx.cleanup("worker.content-release", args)?;
        self.ctx.received(result)
    }
}
