use super::{
    Error, Failure, HostError, Limits, Result, Value, check, identity::Activation, json, wire,
};
use crossbeam_channel::{Sender, bounded};
use std::{
    collections::{HashMap, HashSet, VecDeque},
    path::{Path, PathBuf},
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering},
    },
    time::Instant,
};

const QUEUE_MESSAGES: usize = 32;

#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum Lane {
    Ordinary,
    Observation,
    Log,
    Cleanup,
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum Access {
    Closed,
    Prepare,
    Activate,
    Active,
    Shutdown,
}

pub(super) enum Command {
    Open {
        id: String,
        frame: Vec<u8>,
        pending: Pending,
    },
    Cancel(String),
    Emit {
        owner: String,
        frame: Vec<u8>,
        flushed: Sender<()>,
    },
    Withdraw {
        frame: Vec<u8>,
        flushed: Sender<()>,
    },
    Finish {
        owner: String,
        result: Result<Value>,
    },
    Published(String),
    Fault,
}

enum Response {
    Event(Value, usize),
    Terminal(Result<Value>),
}

#[derive(Default)]
struct Delivery {
    bytes: AtomicUsize,
    overflow: AtomicBool,
    sent: AtomicBool,
}

pub(super) struct Pending {
    pub owner: String,
    pub lane: Lane,
    pub cancel_deadline: Option<Instant>,
    replies: Sender<Response>,
    delivery: Arc<Delivery>,
}

impl Pending {
    pub fn sent(&self) {
        self.delivery.sent.store(true, Ordering::Release);
    }

    pub fn event(&self, value: Value, size: usize, limits: Limits) -> Result<bool> {
        check(self.lane == Lane::Observation)?;
        if self.cancel_deadline.is_some() {
            return Ok(true);
        }
        // Keep a dedicated terminal slot so a remote error follows all accepted
        // events. A slow observer must never park the protocol reader.
        if self.replies.len() >= QUEUE_MESSAGES
            || !try_reserve(&self.delivery.bytes, size, limits.rpc_value_bytes * 2)
        {
            self.delivery.overflow.store(true, Ordering::Release);
            return Ok(false);
        }
        self.replies
            .try_send(Response::Event(value, size))
            .map_err(|_| Error::protocol())?;
        Ok(true)
    }

    pub fn finish(self, result: Result<Value>) -> Result<()> {
        self.replies
            .try_send(Response::Terminal(result))
            .map_err(|_| Error::protocol())
    }
}

pub(super) fn host_error(mut error: Value) -> Result<Error> {
    let details = error.as_object_mut().and_then(|e| e.remove("details"));
    wire::fields(
        &error,
        &["kind", "code", "message", "dispatchState", "retrySafety"],
    )?;
    let kind = wire::text(&error["kind"], 64)?;
    let code = wire::text(&error["code"], 128)?;
    let message = wire::text(&error["message"], 512)?;
    check(
        matches!(
            kind,
            "domain"
                | "permission-denied"
                | "not-found"
                | "stale-endpoint"
                | "validation"
                | "deadline-exceeded"
                | "cancelled"
                | "resource-exhausted"
                | "unavailable"
                | "provider-faulted"
                | "protocol"
        ) && (details.is_none() || kind == "domain")
            && wire::error_code(code)
            && matches!(
                error["dispatchState"].as_str(),
                Some("not-dispatched" | "possibly-dispatched")
            )
            && matches!(error["retrySafety"].as_str(), Some("safe" | "unsafe")),
    )?;
    Ok(Error(Failure::Host(HostError {
        kind: kind.into(),
        code: code.into(),
        message: message.into(),
        details,
        possibly_dispatched: error["dispatchState"] == "possibly-dispatched",
        retry_safe: error["retrySafety"] == "safe",
    })))
}

#[derive(Default)]
pub(super) struct Resources {
    next: AtomicU64,
    claims: Mutex<Claims>,
    withdrawn: AtomicBool,
    pub scopes: AtomicUsize,
    pub payloads: AtomicUsize,
    pub handles: AtomicUsize,
}

#[derive(Default)]
struct Claims {
    open: HashSet<(&'static str, String)>,
    closed: HashMap<&'static str, VecDeque<String>>,
}

pub(super) struct Claim<'a> {
    resources: &'a Resources,
    key: (&'static str, String),
}

impl Drop for Claim<'_> {
    fn drop(&mut self) {
        let mut claims = self.resources.claims.lock().expect("resource registry");
        claims.open.remove(&self.key);
        let history = claims.closed.entry(self.key.0).or_default();
        history.push_back(std::mem::take(&mut self.key.1));
        if history.len() > 2048 {
            history.pop_front();
        }
    }
}

pub(super) struct Reservation<'a>(&'a AtomicUsize);

impl Drop for Reservation<'_> {
    fn drop(&mut self) {
        self.0.fetch_sub(1, Ordering::Release);
    }
}

// The renamed AtomicUsize::try_update is newer than our minimum toolchain.
#[allow(deprecated)]
fn try_reserve(counter: &AtomicUsize, count: usize, max: usize) -> bool {
    counter
        .fetch_update(Ordering::AcqRel, Ordering::Acquire, |n| {
            n.checked_add(count).filter(|total| *total <= max)
        })
        .is_ok()
}

pub(super) fn reserve(counter: &AtomicUsize, max: usize) -> Result<Reservation<'_>> {
    try_reserve(counter, 1, max)
        .then(|| Reservation(counter))
        .ok_or_else(|| Error::capacity("rpc.worker.handle-limit"))
}

#[derive(Clone, Copy, Debug)]
#[repr(u8)]
pub enum Level {
    Trace,
    Debug,
    Information,
    Warning,
    Error,
    Critical,
}

/// A borrowed capability for one handler. This type cannot be cloned or
/// constructed outside the transport. Cleanup retains a separate admission
/// lane while ordinary requests are cancelled.
pub struct Context {
    pub(super) wire: Sender<Command>,
    pub(super) activation: Arc<Activation>,
    pub(super) resources: Arc<Resources>,
    pub(super) owner: String,
    pub(super) invocation: bool,
    pub(super) streaming: bool,
    pub(super) cancelled: Arc<AtomicBool>,
    pub(super) generation: Option<u64>,
    pub(super) workspace: Option<Arc<PathBuf>>,
    pub(super) access: Access,
}

impl Context {
    pub fn package_id(&self) -> &str {
        &self.activation.config.package_id
    }
    pub fn package_version(&self) -> &str {
        &self.activation.config.package_version
    }
    pub fn activation_id(&self) -> &str {
        &self.activation.activation
    }
    pub fn generation(&self) -> Option<u64> {
        self.generation
    }
    pub fn content_root(&self) -> &Path {
        &self.activation.content
    }
    pub fn temporary_root(&self) -> &Path {
        &self.activation.temporary
    }
    pub fn workspace(&self) -> Option<&Path> {
        self.workspace.as_deref().map(PathBuf::as_path)
    }
    pub fn limits(&self) -> Limits {
        self.activation.limits
    }
    pub fn is_cancelled(&self) -> bool {
        self.cancelled.load(Ordering::Acquire)
    }
    pub fn check_cancelled(&self) -> Result<()> {
        if self.is_cancelled() {
            Err(Error::cancelled())
        } else {
            Ok(())
        }
    }

    /// Withdraw this active generation after a package-wide failure. The Host
    /// supplies the activation identity and decides when to restart. Ordinary
    /// request errors should instead be returned to the caller.
    pub fn report_generation_fault(&self, code: &str) -> Result<()> {
        self.check_cancelled()?;
        if self.access != Access::Active || !wire::error_code(code) {
            return Err(Error::failed());
        }
        let frame = wire::encode(
            &json!({
                "type":"worker.generation-fault", "activationId":self.activation.activation,
                "sessionGeneration":self.generation, "code":code,
                "message":"A package service reported a generation failure."
            }),
            self.limits(),
        )?;
        if self.resources.withdrawn.swap(true, Ordering::AcqRel) {
            return Err(Error::failed());
        }
        let (flushed, done) = bounded(1);
        self.send(Command::Withdraw { frame, flushed })?;
        done.recv().map_err(|_| Error::cancelled())
    }

    pub fn emit(&self, value: Value) -> Result<()> {
        if !self.streaming {
            return Err(Error::failed());
        }
        self.check_cancelled()?;
        let mut event = json!({"type":"worker.event","id":self.owner});
        event["value"] = value;
        let frame = wire::encode(&event, self.limits())?;
        let (flushed, done) = bounded(1);
        self.send(Command::Emit {
            owner: self.owner.clone(),
            frame,
            flushed,
        })?;
        done.recv().map_err(|_| Error::cancelled())
    }

    /// Send only public, structured attributes. No exception, process or caller
    /// state is attached implicitly.
    pub fn log(&self, level: Level, name: &str, message: &str, attributes: Value) -> Result<()> {
        let attrs = attributes.as_object().ok_or_else(Error::failed)?;
        let mut keys = HashSet::new();
        if name.trim().is_empty()
            || name.encode_utf16().count() > 256
            || message.encode_utf16().count() > 16384
            || attrs.len() > 64
            || attrs.iter().any(|(key, v)| {
                key.trim().is_empty()
                    || key.encode_utf16().count() > 128
                    || !keys.insert(key.to_ascii_lowercase())
                    || v.is_object()
                    || v.is_array()
                    || v.as_str().is_some_and(|s| s.encode_utf16().count() > 4096)
            })
        {
            return Err(Error::failed());
        }
        self.unit(
            "worker.logging-write",
            json!({
                "channel":"event","level":level as u8,"category":null,"eventId":0,
                "eventName":name,"message":message,"attributes":attributes,"exceptions":[]
            }),
        )
    }

    pub(super) fn send(&self, command: Command) -> Result<()> {
        self.wire.send(command).map_err(|_| Error::protocol())
    }

    pub(super) fn claim(&self, kind: &'static str, id: &str) -> Result<Claim<'_>> {
        let key = (kind, id.to_owned());
        let reserved = {
            let mut claims = self
                .resources
                .claims
                .lock()
                .map_err(|_| Error::protocol())?;
            !claims
                .closed
                .get(kind)
                .is_some_and(|history| history.contains(&key.1))
                && claims.open.insert(key.clone())
        };
        self.received(check(reserved))?;
        Ok(Claim {
            resources: &self.resources,
            key,
        })
    }

    pub(super) fn cleanup(&self, op: &'static str, args: Value) -> Result<()> {
        self.received(self.unit(op, args).map_err(|_| Error::protocol()))
    }

    pub(super) fn received<T>(&self, result: Result<T>) -> Result<T> {
        // A handler may catch a domain error. A forged Host result always
        // withdraws the transport, even if a handler catches the error.
        if matches!(result, Err(Error(Failure::Protocol))) {
            self.send(Command::Fault)?;
        }
        result
    }

    pub(super) fn unit(&self, op: &'static str, args: Value) -> Result<()> {
        let value = self.request(op, args)?;
        self.received(check(value.is_null()))
    }

    pub(super) fn request(&self, op: &'static str, args: Value) -> Result<Value> {
        self.exchange(op, args, None, &mut false)
    }

    pub(super) fn exchange(
        &self,
        op: &'static str,
        mut args: Value,
        mut observer: Option<&mut dyn FnMut(Value) -> Result<()>>,
        submitted: &mut bool,
    ) -> Result<Value> {
        let lane = match op {
            "worker.logging-write" | "worker.provider-fault-diagnostic" => Lane::Log,
            "worker.scope-close" | "worker.content-release" | "worker.payload-release" => {
                Lane::Cleanup
            }
            "worker.watch" | "worker.subscribe" => Lane::Observation,
            _ => Lane::Ordinary,
        };
        if !matches!(lane, Lane::Log | Lane::Cleanup) {
            self.check_cancelled()?;
            if !matches!(self.access, Access::Active | Access::Activate)
                && !(self.access == Access::Prepare
                    && matches!(op, "worker.state-get" | "worker.state-list"))
            {
                return Err(Error::failed());
            }
        }
        let id = format!("w{}", self.resources.next.fetch_add(1, Ordering::Relaxed));
        args["type"] = op.into();
        args["id"] = id.clone().into();
        if self.activation.parent_ids
            && matches!(
                op,
                "worker.invoke" | "worker.subscribe" | "worker.scope-open"
            )
        {
            args["parentInvocationId"] = json!(self.invocation.then_some(&self.owner));
        }
        let frame = wire::encode(&args, self.limits())?;
        drop(args);
        let (replies, read) = bounded(if observer.is_some() {
            QUEUE_MESSAGES + 1
        } else {
            1
        });
        let delivery = Arc::new(Delivery::default());
        let pending = Pending {
            owner: self.owner.clone(),
            lane,
            cancel_deadline: None,
            replies,
            delivery: delivery.clone(),
        };
        self.send(Command::Open {
            id: id.clone(),
            frame,
            pending,
        })?;
        let mut stopped = None;
        loop {
            let response = read.recv().map_err(|_| Error::protocol())?;
            *submitted = delivery.sent.load(Ordering::Acquire);
            let overflow = delivery.overflow.load(Ordering::Acquire);
            match response {
                Response::Event(value, bytes) => {
                    delivery.bytes.fetch_sub(bytes, Ordering::AcqRel);
                    if stopped.is_none() && !overflow && !self.is_cancelled() {
                        let observe = observer.as_mut().ok_or_else(Error::protocol)?;
                        let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                            observe(value)
                        }))
                        .unwrap_or_else(|_| Err(Error::failed()));
                        if let Err(e) = result {
                            stopped = Some(e);
                            self.send(Command::Cancel(id.clone()))?;
                        }
                    }
                }
                Response::Terminal(result) => {
                    if overflow {
                        return Err(Error::capacity("rpc.worker.stream-queue-limit"));
                    }
                    if let Some(e) = stopped {
                        return Err(e);
                    }
                    // A late successful acquisition may still carry a handle.
                    // Its owner must release it even after cancellation.
                    return result;
                }
            }
        }
    }
}
