//! One owner for ordering, admission and shutdown. Handlers never run on the
//! pipe threads or under a transport lock. A blocked service cannot hold up
//! unrelated cancellations, logging or Host responses.
use super::{
    Contribution, Error, Failure, Invocation, Limits, Package, Result, Stage, Value, check,
    client::{Access, Command, Context, Lane, Pending, Resources, host_error},
    control,
    identity::Activation,
    json,
    wire::{self, Message, fields, id, integer, text},
};
use crossbeam_channel::{Receiver, Sender, bounded, select};
use std::{
    collections::{HashMap, VecDeque},
    io,
    path::PathBuf,
    sync::{
        Arc,
        atomic::{AtomicBool, AtomicUsize, Ordering},
    },
    thread,
    time::{Duration, Instant},
};

const LIFECYCLE: &str = "@"; // outside the message ID alphabet
const DRAIN: Duration = Duration::from_secs(10);

struct Write {
    body: Vec<u8>,
    flushed: Option<Sender<()>>,
    terminal: Option<(String, Arc<AtomicBool>)>,
}

struct Output {
    queue: Sender<Write>,
    bytes: Arc<AtomicUsize>,
    limits: Limits,
}

#[test]
fn writer_counts_and_bytes_are_reserved_before_publication() {
    let (queue, receiver) = bounded(128);
    let mut limits = Limits::BOOTSTRAP;
    limits.rpc_value_bytes = 16;
    let output = Output {
        queue,
        bytes: Arc::default(),
        limits,
    };
    assert!(output.enqueue(vec![0; 129], None).is_err());
    assert_eq!(output.bytes.load(Ordering::Acquire), 0);
    output.enqueue(vec![0; 128], None).unwrap();
    assert!(output.enqueue(vec![0], None).is_err());
    let size = receiver.recv().unwrap().body.len();
    assert_eq!(output.bytes.fetch_sub(size, Ordering::AcqRel), size);
    for _ in 0..128 {
        output.enqueue(vec![0], None).unwrap();
    }
    assert!(output.enqueue(vec![0], None).is_err());
    assert_eq!(receiver.len(), 128);
    assert_eq!(output.bytes.load(Ordering::Acquire), 128);
}

impl Output {
    fn new(limits: Limits, commands: Sender<Command>) -> Result<(Self, Receiver<()>)> {
        let (queue, receiver) = bounded::<Write>(128);
        let (failed, watch) = bounded(1);
        let bytes = Arc::new(AtomicUsize::new(0));
        let accounting = bytes.clone();
        thread::Builder::new()
            .name("sunder-output".into())
            .spawn(move || {
                let mut out = io::stdout().lock();
                for frame in receiver {
                    accounting.fetch_sub(frame.body.len(), Ordering::Release);
                    if let Some((_, publishing)) = &frame.terminal {
                        publishing.store(true, Ordering::Release);
                    }
                    if wire::write(&mut out, &frame.body).is_err() {
                        let _ = failed.try_send(());
                        break;
                    }
                    if let Some(done) = frame.flushed {
                        let _ = done.try_send(());
                    }
                    if let Some((owner, _)) = frame.terminal
                        && commands.send(Command::Published(owner)).is_err()
                    {
                        break;
                    }
                }
            })
            .map_err(|_| Error::protocol())?;
        Ok((
            Self {
                queue,
                bytes,
                limits,
            },
            watch,
        ))
    }

    fn enqueue(&self, body: Vec<u8>, flushed: Option<Sender<()>>) -> Result<()> {
        self.push(Write {
            body,
            flushed,
            terminal: None,
        })
    }

    fn push(&self, frame: Write) -> Result<()> {
        let size = frame.body.len();
        let queued = self.bytes.fetch_add(size, Ordering::AcqRel);
        if queued + size > self.limits.rpc_value_bytes * 8 || self.queue.try_send(frame).is_err() {
            self.bytes.fetch_sub(size, Ordering::Release);
            return Err(Error::protocol());
        }
        Ok(())
    }

    fn send(&self, root: &Value) -> Result<()> {
        self.enqueue(wire::encode(root, self.limits)?, None)
    }

    fn acknowledge(&self, shutdown: &Shutdown) -> Result<()> {
        let id = shutdown.id.as_ref().ok_or_else(Error::failed)?;
        let body = wire::encode(
            &json!({"type":"worker.shutdown-ack","shutdownId":id}),
            self.limits,
        )?;
        let (tx, rx) = bounded(1);
        self.enqueue(body, Some(tx))?;
        rx.recv_deadline(shutdown.deadline)
            .map_err(|_| Error::protocol())
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Phase {
    Ready,
    Candidate,
    Committed,
    Prepared,
    Active,
    Retired,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Work {
    Transition(Phase),
    Invoke(usize),
    Contribute(Contribution),
}

struct Task {
    work: Work,
    stream: bool,
    stop: Arc<AtomicBool>,
    host_cancelled: bool,
    deadline: Option<Instant>,
    // Seal cancellation on enqueue, release admission only when the writer
    // takes the terminal, and keep the ID live through the last flushed byte.
    terminal: Option<Arc<AtomicBool>>,
}

struct Shutdown {
    // A failed startup drains package resources but never acknowledges
    // successful activation or retirement to the Host.
    id: Option<String>,
    reason: String,
    deadline: Instant,
}

struct Session {
    activation: Arc<Activation>,
    package: Arc<dyn Package>,
    resources: Arc<Resources>,
    phase: Phase,
    generation: Option<u64>,
    workspace: Option<Arc<PathBuf>>,
    out: Output,
    commands: Sender<Command>,
    active: HashMap<String, Task>,
    pending: HashMap<String, Pending>,
    retired: VecDeque<(String, bool)>,
    shutdown: Option<Shutdown>,
    withdrawn: Option<Instant>,
}

pub(super) fn run(source: &str, package: impl Package) -> Result<()> {
    std::panic::set_hook(Box::new(|_| eprintln!("Sunder Worker handler panicked.")));
    let hello = wire::hello(&mut io::stdin().lock())?;
    let (activation, ready) = Activation::handshake(source, &hello)?;
    let limits = activation.limits;
    let (commands, requests) = bounded(0);
    let (out, failure) = Output::new(limits, commands.clone())?;
    out.send(&ready)?;
    let (write, incoming) = bounded(0);
    thread::Builder::new()
        .name("sunder-input".into())
        .spawn(move || {
            let mut input = io::stdin().lock();
            while let Ok(message) = wire::read(&mut input, limits) {
                if write.send(message).is_err() {
                    break;
                }
            }
        })
        .map_err(|_| Error::protocol())?;
    let mut session = Session {
        activation: Arc::new(activation),
        package: Arc::new(package),
        resources: Arc::default(),
        phase: Phase::Ready,
        generation: None,
        workspace: None,
        out,
        commands,
        active: HashMap::new(),
        pending: HashMap::new(),
        retired: VecDeque::new(),
        shutdown: None,
        withdrawn: None,
    };
    loop {
        if let Some(stop) = &session.shutdown
            && session.active.is_empty()
        {
            check(session.pending.is_empty())?;
            if session.phase == Phase::Retired {
                return session.out.acknowledge(stop);
            }
            session.dispatch(Work::Transition(Phase::Retired), Value::Null)?;
        }
        let deadline = session
            .active
            .values()
            .filter_map(|task| task.deadline)
            .chain(
                session
                    .pending
                    .values()
                    .filter_map(|call| call.cancel_deadline),
            )
            .chain(session.withdrawn)
            .chain(session.shutdown.as_ref().map(|stop| stop.deadline))
            .min();
        let timer = if let Some(end) = deadline {
            check(Instant::now() < end)?;
            crossbeam_channel::at(end)
        } else {
            crossbeam_channel::never()
        };
        select! {
            recv(failure) -> _ => return Err(Error::protocol()),
            recv(timer) -> _ => return Err(Error::protocol()),
            recv(incoming) -> msg => session.receive(msg.map_err(|_| Error::protocol())?)?,
            recv(requests) -> cmd => session.command(cmd.map_err(|_| Error::protocol())?)?,
        }
    }
}

impl Session {
    fn receive(&mut self, message: Message) -> Result<()> {
        let mut root = message.value;
        let kind = text(&root["type"], 64)?;
        match kind {
            "host.result" | "host.event" | "host.complete" | "host.error" => {
                let id = id(&root["id"])?.to_owned();
                if kind == "host.event" {
                    fields(&root, &["type", "id", "value"])?;
                    let call = self.pending.get(&id).ok_or_else(Error::protocol)?;
                    if !call.event(
                        root["value"].take(),
                        message.payload_size,
                        self.activation.limits,
                    )? {
                        self.cancel_request(&id)?;
                    }
                    return Ok(());
                }
                let call = self.pending.remove(&id).ok_or_else(Error::protocol)?;
                let value = match kind {
                    "host.result" if call.lane != Lane::Observation => {
                        fields(&root, &["type", "id", "value"])?;
                        Ok(root["value"].take())
                    }
                    "host.complete" if call.lane == Lane::Observation => {
                        fields(&root, &["type", "id"])?;
                        Ok(Value::Null)
                    }
                    "host.error" => {
                        fields(&root, &["type", "id", "error"])?;
                        Err(host_error(root["error"].take())?)
                    }
                    _ => return Err(Error::protocol()),
                };
                return call.finish(value);
            }
            "host.shutdown" => {
                fields(&root, &["type", "reason", "shutdownId"])?;
                let id = id(&root["shutdownId"])?;
                let reason = text(&root["reason"], 128)?;
                if let Some(stop) = &self.shutdown {
                    // The Host may retire a candidate during fault cleanup.
                    return check(stop.id.is_none());
                }
                self.shutdown = Some(Shutdown {
                    id: Some(id.into()),
                    reason: reason.into(),
                    deadline: Instant::now() + DRAIN,
                });
                self.withdrawn = None;
                for task in self.active.values() {
                    task.stop.store(true, Ordering::Release);
                }
                return self.cancel_owned(None);
            }
            "host.cancel" | "host.contribution-cancel" => {
                let control = kind == "host.contribution-cancel";
                if control {
                    fields(&root, &["type", "id", "activationId", "sessionGeneration"])?;
                    self.exact(&root)?;
                } else {
                    fields(&root, &["type", "id"])?;
                }
                let id = id(&root["id"])?;
                let Some(task) = self.active.get_mut(id) else {
                    // Opposite-direction terminal and cancellation may cross.
                    return check(
                        self.retired
                            .iter()
                            .any(|(old, c)| old == id && *c == control),
                    );
                };
                check(matches!(task.work, Work::Contribute(_)) == control)?;
                if task.terminal.is_some() {
                    return Ok(());
                }
                check(!task.host_cancelled)?;
                task.stop.store(true, Ordering::Release);
                task.host_cancelled = true;
                task.deadline = Some(Instant::now() + DRAIN);
                return self.cancel_owned(Some(id));
            }
            _ => {}
        }
        check(self.shutdown.is_none())?;
        let work = match kind {
            "host.start-candidate" => {
                fields(&root, &["type"])?;
                check(self.phase == Phase::Ready)?;
                Work::Transition(Phase::Candidate)
            }
            "host.commit-generation" => {
                fields(&root, &["type", "activationId", "sessionGeneration"])?;
                let generation = integer(&root["sessionGeneration"])?;
                check(root["activationId"] == self.activation.activation)?;
                if let Some(previous) = self.generation {
                    check(generation == previous)?;
                    if let Some(task) = self.active.get(LIFECYCLE) {
                        return check(task.work == Work::Transition(Phase::Committed));
                    }
                    check(self.phase == Phase::Committed)?;
                    return self.ack(Phase::Committed);
                }
                check(self.phase == Phase::Candidate)?;
                self.generation = Some(generation);
                Work::Transition(Phase::Committed)
            }
            "host.prepare-storage-migrations" => {
                fields(&root, &["type", "activationId", "sessionGeneration"])?;
                self.exact(&root)?;
                check(self.phase == Phase::Committed)?;
                Work::Transition(Phase::Prepared)
            }
            "host.activate" => {
                fields(&root, &["type", "sessionGeneration", "workspaceRootPath"])?;
                check(
                    self.generation == Some(integer(&root["sessionGeneration"])?)
                        && (self.phase == Phase::Prepared
                            || self.phase == Phase::Committed
                                && self.activation.config.storage_migrations.is_empty()),
                )?;
                let workspace =
                    super::identity::directory(text(&root["workspaceRootPath"], 4096)?)?;
                check(
                    workspace != self.activation.content
                        && workspace != self.activation.temporary
                        && self.workspace.is_none(),
                )?;
                self.workspace = Some(Arc::new(workspace));
                Work::Transition(Phase::Active)
            }
            "host.invoke" => {
                check(self.phase == Phase::Active)?;
                Work::Invoke(
                    self.activation
                        .invocation(&root, self.generation.ok_or_else(Error::protocol)?)?,
                )
            }
            _ => {
                check(self.phase == Phase::Active)?;
                fields(
                    &root,
                    &["type", "id", "activationId", "sessionGeneration", "value"],
                )?;
                self.exact(&root)?;
                Work::Contribute(control::validate(
                    kind,
                    &self.activation.config,
                    &root["value"],
                )?)
            }
        };
        self.dispatch(work, root)
    }

    fn exact(&self, root: &Value) -> Result<()> {
        check(
            root["activationId"] == self.activation.activation
                && self.generation == Some(integer(&root["sessionGeneration"])?),
        )
    }

    fn ack(&self, phase: Phase) -> Result<()> {
        self.out.send(&match phase {
            Phase::Candidate => json!({"type":"worker.candidate-started"}),
            Phase::Committed => json!({"type":"worker.generation-committed","activationId":self.activation.activation,"sessionGeneration":self.generation}),
            Phase::Prepared => json!({"type":"worker.storage-migrations-prepared","activationId":self.activation.activation,"sessionGeneration":self.generation}),
            Phase::Active => json!({"type":"worker.activated","sessionGeneration":self.generation}),
            _ => return Err(Error::protocol()),
        })
    }

    fn dispatch(&mut self, work: Work, root: Value) -> Result<()> {
        let stream = matches!(work, Work::Invoke(_)) && root["kind"] == "server-stream";
        let owner = if matches!(work, Work::Transition(_)) {
            LIFECYCLE
        } else {
            id(&root["id"])?
        };
        check(
            !self.active.contains_key(owner) && !self.retired.iter().any(|(old, _)| old == owner),
        )?;
        if self.withdrawn.is_some() {
            // Host work already in the pipe can cross a generation fault.
            check(!matches!(work, Work::Transition(_)))?;
            self.remember(owner, work);
            return Ok(());
        }
        check(
            self.active
                .values()
                .filter(|task| !self.activation.outcomes || task.stream == stream)
                .filter(|task| {
                    !task
                        .terminal
                        .as_ref()
                        .is_some_and(|flag| flag.load(Ordering::Acquire))
                })
                .count()
                < 64,
        )?;
        let access = match work {
            Work::Transition(Phase::Prepared) => Access::Prepare,
            Work::Transition(Phase::Active) => Access::Activate,
            Work::Transition(Phase::Retired) => Access::Shutdown,
            Work::Transition(_) => Access::Closed,
            _ => Access::Active,
        };
        let stop = Arc::new(AtomicBool::new(false));
        let ctx = Context {
            wire: self.commands.clone(),
            activation: self.activation.clone(),
            resources: self.resources.clone(),
            owner: owner.to_owned(),
            invocation: matches!(work, Work::Invoke(_)),
            streaming: stream,
            cancelled: stop.clone(),
            generation: self.generation,
            workspace: self.workspace.clone(),
            access,
        };
        self.active.insert(
            owner.into(),
            Task {
                work,
                stream,
                stop,
                host_cancelled: false,
                deadline: None,
                terminal: None,
            },
        );
        let package = self.package.clone();
        let reason = self.shutdown.as_ref().map(|s| s.reason.clone());
        thread::Builder::new()
            .name("sunder-handler".into())
            .spawn(move || {
                let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                    execute(&ctx, &*package, work, &root, reason.as_deref())
                }))
                .unwrap_or_else(|_| Err(Error::failed()));
                let result = if let Work::Invoke(index) = work {
                    control::provider_result(&ctx, index, result)
                } else {
                    result
                };
                let _ = ctx.send(Command::Finish {
                    owner: ctx.owner.clone(),
                    result,
                });
            })
            .map_err(|_| Error::protocol())?;
        Ok(())
    }

    fn command(&mut self, command: Command) -> Result<()> {
        match command {
            Command::Fault => Err(Error::protocol()),
            Command::Open { id, frame, pending } => {
                let task = self
                    .active
                    .get(&pending.owner)
                    .ok_or_else(Error::protocol)?;
                let lane = pending.lane;
                let ordinary = matches!(lane, Lane::Ordinary | Lane::Observation);
                if ordinary && task.stop.load(Ordering::Acquire) {
                    return pending.finish(Err(Error::cancelled()));
                }
                let count = self
                    .pending
                    .values()
                    .filter(|p| {
                        p.lane == lane
                            || ordinary
                                && !self.activation.outcomes
                                && matches!(p.lane, Lane::Ordinary | Lane::Observation)
                    })
                    .count();
                if count >= if lane == Lane::Cleanup { 320 } else { 32 } {
                    return pending.finish(Err(Error::capacity(match lane {
                        Lane::Observation => "rpc.worker.stream-limit",
                        Lane::Log => "rpc.worker.logging-call-limit",
                        _ => "rpc.worker.call-limit",
                    })));
                }
                self.out.enqueue(frame, None)?;
                pending.sent();
                check(self.pending.insert(id, pending).is_none())
            }
            Command::Cancel(id) => self.cancel_request(&id),
            Command::Withdraw { frame, flushed } => {
                if self.shutdown.is_some() {
                    return Ok(());
                }
                check(self.phase == Phase::Active && self.withdrawn.is_none())?;
                self.withdrawn = Some(Instant::now() + DRAIN);
                self.out.enqueue(frame, Some(flushed))?;
                for task in self.active.values() {
                    task.stop.store(true, Ordering::Release);
                }
                self.cancel_owned(None)
            }
            Command::Emit {
                owner,
                frame,
                flushed,
            } => {
                let task = self.active.get(&owner).ok_or_else(Error::protocol)?;
                check(task.stream)?;
                if task.stop.load(Ordering::Acquire) {
                    return Ok(());
                }
                self.out.enqueue(frame, Some(flushed))
            }
            Command::Finish { owner, result } => self.finish(&owner, result),
            Command::Published(owner) => {
                let task = self.active.remove(&owner).ok_or_else(Error::protocol)?;
                check(task.terminal.is_some())?;
                self.remember(&owner, task.work);
                Ok(())
            }
        }
    }

    fn cancel_owned(&mut self, owner: Option<&str>) -> Result<()> {
        let ids: Vec<_> = self
            .pending
            .iter()
            .filter(|(_, call)| {
                owner.is_none_or(|id| id == call.owner)
                    && matches!(call.lane, Lane::Ordinary | Lane::Observation)
            })
            .map(|(id, _)| id.clone())
            .collect();
        for id in ids {
            self.cancel_request(&id)?;
        }
        Ok(())
    }

    fn cancel_request(&mut self, id: &str) -> Result<()> {
        if let Some(call) = self.pending.get_mut(id)
            && call.cancel_deadline.is_none()
        {
            call.cancel_deadline = Some(Instant::now() + DRAIN);
            self.out.send(&json!({"type":"worker.cancel","id":id}))?;
        }
        Ok(())
    }

    fn finish(&mut self, owner: &str, result: Result<Value>) -> Result<()> {
        let task = self.active.get_mut(owner).ok_or_else(Error::protocol)?;
        check(task.terminal.is_none())?;
        check(!self.pending.values().any(|p| p.owner == owner))?;
        if matches!(result, Err(Error(Failure::Protocol))) {
            return Err(Error::protocol());
        }
        if let Work::Transition(phase) = task.work {
            self.active.remove(owner);
            if self.shutdown.is_some() && phase != Phase::Retired {
                return Ok(());
            }
            if result.is_err() && phase != Phase::Retired {
                self.shutdown = Some(Shutdown {
                    id: None,
                    reason: "lifecycle-faulted".into(),
                    deadline: Instant::now() + DRAIN,
                });
                return Ok(());
            }
            result?;
            self.phase = phase;
            if phase == Phase::Retired {
                return Ok(());
            }
            return self.ack(phase);
        }
        if (self.shutdown.is_some() || self.withdrawn.is_some()) && !task.host_cancelled {
            let work = task.work;
            self.active.remove(owner);
            self.remember(owner, work);
            return Ok(());
        }
        let body = if let Work::Contribute(op) = task.work {
            control::reply(
                op,
                owner,
                &self.activation,
                self.generation,
                result,
                task.host_cancelled,
            )?
        } else {
            control::terminal(
                owner,
                task.stream,
                result,
                task.host_cancelled,
                &self.activation,
            )?
        };
        let publishing = Arc::new(AtomicBool::new(false));
        task.terminal = Some(publishing.clone());
        self.out.push(Write {
            body,
            flushed: None,
            terminal: Some((owner.into(), publishing)),
        })
    }

    fn remember(&mut self, owner: &str, work: Work) {
        self.retired
            .push_back((owner.into(), matches!(work, Work::Contribute(_))));
        if self.retired.len() > 2048 {
            self.retired.pop_front();
        }
    }
}

fn execute(
    ctx: &Context,
    package: &dyn Package,
    work: Work,
    root: &Value,
    reason: Option<&str>,
) -> Result<Value> {
    let config = &ctx.activation.config;
    match work {
        Work::Invoke(index) => {
            let method = &config.methods[index];
            package.invoke(
                ctx,
                Invocation {
                    provider: &method.provider_id,
                    service: &method.service_id,
                    method: &method.method_id,
                    request: &root["request"],
                    context: &root["context"],
                    streaming: ctx.streaming,
                },
            )
        }
        Work::Contribute(op) => {
            let reply = package.contribute(ctx, op, &root["value"])?;
            control::validate_reply(op, ctx.package_id(), &root["value"], &reply)?;
            Ok(reply)
        }
        Work::Transition(phase) => {
            match phase {
                Phase::Candidate if config.candidate_lifecycle => {
                    package.lifecycle(ctx, Stage::Candidate)?
                }
                Phase::Committed if config.generation_lifecycle => {
                    package.lifecycle(ctx, Stage::Commit)?
                }
                Phase::Prepared => package.lifecycle(ctx, Stage::PrepareMigrations)?,
                Phase::Active => {
                    ctx.apply_migrations(package)?;
                    package.lifecycle(ctx, Stage::Activate)?;
                }
                Phase::Retired => {
                    package.lifecycle(ctx, Stage::Shutdown(reason.ok_or_else(Error::protocol)?))?
                }
                _ => {}
            }
            Ok(Value::Null)
        }
    }
}
