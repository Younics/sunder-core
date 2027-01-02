use super::{Error, Result, Value, check, json, wire::*};
use serde::{Deserialize, Serialize};
use std::{
    collections::HashSet,
    env,
    path::{Path, PathBuf},
};

const PROTOCOL: &str = "sunder.worker.v2";

#[derive(Deserialize, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Provider {
    provider_id: String,
    contract_id: String,
    contract_version: String,
    descriptor_sha256: String,
    abi_sha256: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(super) struct Method {
    pub provider_id: String,
    pub service_id: String,
    pub method_id: String,
    pub kind: String,
    #[serde(default)]
    pub errors: Vec<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub(super) struct Registration {
    pub package_id: String,
    pub package_version: String,
    providers: Vec<Provider>,
    pub methods: Vec<Method>,
    #[serde(default)]
    pub callback_handlers: Vec<String>,
    #[serde(default)]
    pub auth_handler: bool,
    #[serde(default)]
    pub storage_migrations: Vec<Value>,
    #[serde(default)]
    settings_schema: Value,
    #[serde(default)]
    pub candidate_lifecycle: bool,
    #[serde(default)]
    pub generation_lifecycle: bool,
}

pub(super) struct Activation {
    pub config: Registration,
    pub activation: String,
    session: String,
    pub content: PathBuf,
    pub temporary: PathBuf,
    pub parent_ids: bool,
    pub outcomes: bool,
    pub receiver_scopes: bool,
    pub limits: Limits,
}

pub(super) fn version(s: &str) -> bool {
    fn number(s: &str) -> bool {
        !s.is_empty() && (s == "0" || !s.starts_with('0')) && s.bytes().all(|b| b.is_ascii_digit())
    }
    fn identifiers(s: &str, build: bool) -> bool {
        s.split('.').all(|segment| {
            !segment.is_empty()
                && segment
                    .bytes()
                    .all(|b| b.is_ascii_alphanumeric() || b == b'-')
                && (build || !segment.bytes().all(|b| b.is_ascii_digit()) || number(segment))
        })
    }
    if s.len() > 256 {
        return false;
    }
    let (version, build) = s.split_once('+').map_or((s, None), |(a, b)| (a, Some(b)));
    let (core, pre) = version
        .split_once('-')
        .map_or((version, None), |(a, b)| (a, Some(b)));
    core.split('.').count() == 3
        && core.split('.').all(number)
        && pre.is_none_or(|s| identifiers(s, false))
        && build.is_none_or(|s| identifiers(s, true))
}

fn package_id(s: &str) -> bool {
    s.len() <= 128
        && s.split('.').all(|segment| {
            !segment.is_empty()
                && segment
                    .bytes()
                    .all(|b| b.is_ascii_lowercase() || b.is_ascii_digit())
        })
}

pub(super) fn digest(s: &str) -> bool {
    s.len() == 64
        && s.bytes()
            .all(|b| b.is_ascii_hexdigit() && !b.is_ascii_uppercase())
}

pub(super) fn directory(path: &str) -> Result<PathBuf> {
    let p = Path::new(path);
    check(path.encode_utf16().count() <= 4096 && p.is_absolute() && p.is_dir() && !p.is_symlink())?;
    p.canonicalize().map_err(|_| Error::protocol())
}

impl Registration {
    fn parse(source: &str) -> Result<Self> {
        check(source.len() <= 1024 * 1024)?;
        let value = parse(source.as_bytes(), 64, 131_072, 65_536)?;
        let mut this: Self = serde_json::from_value(value).map_err(|_| Error::protocol())?;
        check(package_id(&this.package_id) && version(&this.package_version))?;
        this.providers
            .sort_by(|a, b| a.provider_id.cmp(&b.provider_id));
        let mut providers = HashSet::new();
        for p in &this.providers {
            check(
                providers.insert(&p.provider_id)
                    && !p.provider_id.is_empty()
                    && p.provider_id.len() <= 256
                    && !p.contract_id.is_empty()
                    && p.contract_id.len() <= 256
                    && version(&p.contract_version)
                    && digest(&p.descriptor_sha256)
                    && digest(&p.abi_sha256),
            )?;
        }
        let mut names = HashSet::new();
        for method in &this.methods {
            check(
                providers.contains(&method.provider_id)
                    && names.insert((&method.provider_id, &method.service_id, &method.method_id))
                    && matches!(method.kind.as_str(), "unary" | "server-stream")
                    && error_code(&method.service_id)
                    && error_code(&method.method_id)
                    && method.errors.iter().all(|s| error_code(s)),
            )?;
        }
        this.callback_handlers.sort();
        let mut handlers = HashSet::new();
        check(
            this.callback_handlers.len() <= 32
                && this.callback_handlers.iter().all(|s| {
                    error_code(s)
                        && !s.eq_ignore_ascii_case("auth")
                        && handlers.insert(s.to_ascii_lowercase())
                }),
        )?;
        let mut stores = HashSet::new();
        for plan in &this.storage_migrations {
            fields(plan, &["store", "rules"])?;
            let store = text(&plan["store"], 16)?;
            check(
                matches!(store, "state" | "secrets")
                    && stores.insert(store)
                    && plan["rules"]
                        .as_array()
                        .is_some_and(|rules| (1..=32).contains(&rules.len())),
            )?;
        }
        Ok(this)
    }
}

impl Activation {
    pub fn handshake(source: &str, hello: &Value) -> Result<(Self, Value)> {
        let get = |key| env::var(key).map_err(|_| Error::protocol());
        let flag = |key| match env::var(key) {
            Err(env::VarError::NotPresent) => Ok(false),
            Ok(s) if s == "1" => Ok(true),
            _ => Err(Error::protocol()),
        };
        let config = Registration::parse(source)?;
        let activation = get("SUNDER_ACTIVATION_ID")?;
        let session = get("SUNDER_SESSION_ID")?;
        check(
            env::args_os().len() == 1
                && get("SUNDER_WORKER_PROTOCOL")? == PROTOCOL
                && get("SUNDER_PACKAGE_ID")? == config.package_id
                && get("SUNDER_PACKAGE_VERSION")? == config.package_version
                && activation.len() == 32
                && activation.bytes().all(|b| b.is_ascii_hexdigit())
                && session.len() <= 256
                && safe_id(&session),
        )?;
        let content = directory(&get("SUNDER_PACKAGE_CONTENT_ROOT")?)?;
        let temporary = directory(&get("SUNDER_WORKER_TEMP_ROOT")?)?;
        check(content != temporary)?;
        let this = Self {
            config,
            activation,
            session,
            content,
            temporary,
            parent_ids: flag("SUNDER_RPC_EXTENDED_DEADLINE_V1")?,
            outcomes: flag("SUNDER_WORKER_OPERATIONAL_OUTCOMES_V1")?,
            receiver_scopes: flag("SUNDER_RPC_RECEIVER_OWNED_SCOPES")?,
            limits: Limits::negotiate(hello)?,
        };
        let ready = this.ready(hello)?;
        Ok((this, ready))
    }

    fn ready(&self, hello: &Value) -> Result<Value> {
        fields(
            hello,
            &[
                "type",
                "protocol",
                "protocolVersion",
                "challenge",
                "packageId",
                "packageVersion",
                "activationId",
                "sessionId",
                "providers",
                "resourceProfile",
                "resourceProfileHash",
            ],
        )?;
        let config = &self.config;
        let challenge = text(&hello["challenge"], 128)?;
        check(
            hello["type"] == "host.hello"
                && hello["protocol"] == PROTOCOL
                && integer(&hello["protocolVersion"])? == 2
                && hello["packageId"] == config.package_id
                && hello["packageVersion"] == config.package_version
                && hello["activationId"] == self.activation
                && hello["sessionId"] == self.session,
        )?;
        let mut declared: Vec<Provider> =
            serde_json::from_value(hello["providers"].clone()).map_err(|_| Error::protocol())?;
        declared.sort_by(|a, b| a.provider_id.cmp(&b.provider_id));
        check(declared == config.providers)?;
        let mut contributions = json!({
            "settingsSchema":config.settings_schema, "storageMigrations":config.storage_migrations,
            "callbackHandlers":config.callback_handlers, "authHandler":config.auth_handler,
            "rpcProviders":config.providers, "candidateLifecycle":config.candidate_lifecycle,
            "generationLifecycle":config.generation_lifecycle, "migrationPreparationLifecycle":true
        });
        if self.outcomes {
            contributions["operationalOutcomesV1"] = true.into();
        }
        Ok(json!({
            "type":"worker.ready", "protocol":PROTOCOL, "protocolVersion":2, "challenge":challenge,
            "packageId":config.package_id, "packageVersion":config.package_version,
            "activationId":self.activation, "sessionId":self.session,
            "resourceProfileHash":hello["resourceProfileHash"], "contributions":contributions
        }))
    }

    pub fn invocation(&self, root: &Value, generation: u64) -> Result<usize> {
        fields(
            root,
            &[
                "type",
                "id",
                "kind",
                "providerId",
                "serviceId",
                "methodId",
                "request",
                "context",
            ],
        )?;
        id(&root["id"])?;
        let ctx = &root["context"];
        fields(
            ctx,
            &[
                "callerPackageId",
                "callerPackageVersion",
                "deadlineUtc",
                "callDepth",
                "provider",
            ],
        )?;
        text(&ctx["callerPackageId"], 256)?;
        check(
            version(text(&ctx["callerPackageVersion"], 256)?)
                && (1..=i32::MAX as u64).contains(&integer(&ctx["callDepth"])?),
        )?;
        timestamp(&ctx["deadlineUtc"])?;
        let p = &ctx["provider"];
        fields(
            p,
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
        let config = &self.config;
        let provider = config
            .providers
            .iter()
            .find(|p| root["providerId"] == p.provider_id)
            .ok_or_else(Error::protocol)?;
        text(&p["endpointReference"], 256)?;
        integer(&p["activationEpoch"])?;
        integer(&p["catalogRevision"])?;
        check(
            p["packageId"] == config.package_id
                && p["packageVersion"] == config.package_version
                && p["providerId"] == provider.provider_id
                && p["contractId"] == provider.contract_id
                && p["contractVersion"] == provider.contract_version
                && p["descriptorSha256"] == provider.descriptor_sha256
                && p["abiSha256"] == provider.abi_sha256
                && p["activationId"] == self.activation
                && integer(&p["sessionGeneration"])? >= generation
                && p["state"] == "active"
                && p["faultCode"].is_null(),
        )?;
        config
            .methods
            .iter()
            .position(|m| {
                m.provider_id == provider.provider_id
                    && root["serviceId"] == m.service_id
                    && root["methodId"] == m.method_id
                    && root["kind"] == m.kind
            })
            .ok_or_else(Error::protocol)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn semver_and_ids() {
        for bad in [
            "0.1",
            "1.01.0",
            "1.0.0-01",
            "1.0.0+",
            "1.0.0-+a",
            "1.0.0+α",
            "1.0.0+a+b",
        ] {
            assert!(!version(bad), "{bad}");
        }
        assert!(version("1.0.0-beta.0+001"));
        assert!(package_id("example.copper"));
        assert!(!package_id("Example.copper"));
        assert!(!package_id("example..copper"));
    }
}
