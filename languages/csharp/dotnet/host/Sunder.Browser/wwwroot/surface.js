// The shell owns the iframe, all file transfers and both lifetime transitions.
// A visible presentation can request a declared view link. Selection, caller
// identity, pairing data and service authority stay with the shell.
export function create() {
    const frame = document.createElement("iframe");
    frame.title = "Package view";
    frame.setAttribute("sandbox", "allow-scripts");
    frame.referrerPolicy = "no-referrer";
    frame.allow = "camera 'none'; microphone 'none'; geolocation 'none'; clipboard-read 'none'; clipboard-write 'none'";
    frame.style.cssText = "position:absolute;visibility:hidden;border:none;display:block;z-index:1";
    frame.inert = true;
    return { frame, rows: [], closed: false, queue: [], queued: 0, last: 0, calls: new Map(), requests: 0,
        placement: 0, interactive: false };
}

// The untrusted child supplies only the operation body and local call number.
// The managed companion attaches the selected inventory, view and surface.
function enqueue(surface, message) {
    const { call, action } = message ?? {};
    let body = message?.body;
    if (!Number.isInteger(call) || call < 1 || call > 2147483647 || typeof body !== "string" ||
        surface.queue.length >= 64 || surface.queued + body.length > 1048576) return false;
    if (action === "submit") {
        if (surface.calls.size >= 32 || call !== surface.last + 1 || body.length === 0) return false;
        surface.last = call;
        let state = "waiting";
        if (surface.settingsPackage) {
            let request;
            try { request = JSON.parse(body); }
            catch { return false; }
            // An empty request preserves the call sequence and fails at the
            // Host without dispatching an unsolicited or stale Worker operation.
            if (request?.operation === "callbacks.start") {
                if (!startSignIn(surface, call)) body = "{}";
            } else if (request?.operation === "callbacks.launch") {
                state = "launch";
                const flow = surface.signIn;
                if (flow?.ticket && !flow.launch && request.arguments?.launchUri === flow.ticket &&
                    document.activeElement === surface.frame && document.hasFocus()) flow.launch = call;
                else body = "{}";
            } else if (request?.operation === "callbacks.cancel" && surface.signIn?.ticket &&
                surface.signIn.ticket === "sunder-callback:" + request.arguments?.callbackSessionId) {
                surface.signIn.finish(false, false);
            }
        }
        surface.calls.set(call, state);
    } else if (surface.calls.get(call) === "item" &&
        ((action === "advance" && !body) || (action === "supply" && body.length <= 27308))) {
        // One base64-encoded 20 KiB fragment at most. Empty supply means EOF.
        surface.calls.set(call, "waiting");
    } else if (action === "cancel" && call <= surface.last && !body) {
        // A start reply in transit still owns a pending sign-in, even after
        // this shell removed its call from the ordinary service table.
        const flow = surface.signIn;
        if (!surface.calls.delete(call) && flow?.start !== call) return true;
        if (flow?.start === call || flow?.launch === call) flow.finish(false, flow.start !== call);
    } else return false;
    return push(surface, `${call}:${action}:${body}`, body.length);
}

function push(surface, entry, size = entry.length) {
    // The limit counts message bodies. The independently bounded queue holds
    // at most 64 short internal prefixes in addition to those bodies.
    if (surface.queue.length >= 64 || surface.queued + size > 1048576) return false;
    surface.queue.push({entry, size});
    surface.queued += size;
    surface.signal?.();
    return true;
}

function userRequest(surface) {
    return surface.interactive && !surface.blocked && !surface.frame.inert && !document.hidden &&
        document.activeElement === surface.frame && navigator.userActivation?.isActive;
}

function viewMessage(surface, {view, id, body, phase}) {
    if (view === "open") {
        if (surface.pending || typeof body !== "string" || body.length > 8192) return false;
        if (!userRequest(surface)) {
            surface.port.postMessage({view:"denied"});
            return true;
        }
        surface.pending = ++surface.requests;
        return push(surface, `view:${surface.pending}:open:${body}`);
    }
    if (view === "cancel") return !surface.pending || push(surface, `view:${surface.pending}:cancel:`);
    if (view !== "yes" && view !== "no") return false;
    if (!surface.delivery || id !== surface.delivery.id || !phase || phase !== surface.delivery.waiting) return true;
    surface.delivery.waiting = null;
    if (phase === "present" || view === "no") endDelivery(surface);
    return push(surface, `view:${id}:${view}:${phase}`);
}

function endDelivery(surface) {
    surface.delivery = null;
    if (surface.hidden) surface.frame.style.display = "none";
}

export function viewCommand(surface, id, action, body) {
    if (surface.closed || !surface.ready) return false;
    if (action === "opened" || action === "denied") {
        if (surface.pending !== id) return false;
        surface.pending = null;
    } else if (action === "prepare") {
        if (surface.delivery) return false;
        surface.delivery = {id, waiting:action};
        // A parked transcript may need layout to find the requested row.
        // Keep it invisible and inert until the shell grants placement.
        if (surface.hidden) surface.frame.style.display = "block";
    } else if (action === "present") {
        if (surface.delivery?.id !== id || surface.delivery.waiting || !surface.revealed || surface.blocked) return false;
        surface.delivery.waiting = action;
    } else if (action === "abort") {
        if (surface.delivery?.id !== id) return true;
        endDelivery(surface);
    } else return false;
    surface.port.postMessage({view:action, id, body});
    return true;
}

export function next(surface) {
    if (surface.closed) return "";
    const item = surface.queue.shift();
    if (item) surface.queued -= item.size;
    return item?.entry ?? null;
}

export async function wait(surface) {
    if (!surface.closed && !surface.queue.length) {
        await new Promise(resolve => { surface.signal = resolve; });
        surface.signal = null;
    }
    return next(surface);
}

export function reply(surface, call, kind, body) {
    if (surface.closed) throw new Error();
    const state = surface.calls.get(call);
    const flow = surface.signIn;
    if (flow?.launch === call) {
        if (state !== "launch") return;
        if (kind !== "launch") return flow.finish(false);
        surface.calls.set(call, "confirming");
        confirmLaunch(surface, flow, body);
        return;
    }
    if (state !== "waiting" && state !== "launch") return;
    if (flow?.start === call) {
        if (kind !== "value") return flow.finish(false, false);
        let result;
        try { result = JSON.parse(body); } catch { return flow.finish(false); }
        if (!/^[a-f0-9]{32}$/.test(result?.callbackSessionId) ||
            result.launchUri !== "sunder-callback:" + result.callbackSessionId ||
            result.state !== 0 || result.packageId !== surface.settingsPackage) return flow.finish(false);
        flow.ticket = result.launchUri;
    }
    if (kind === "launch" || state === "launch") {
        kind = "failed";
        body = "";
    }
    if (kind === "item") surface.calls.set(call, "item");
    else surface.calls.delete(call);
    surface.port.postMessage({call, kind, body});
}

// Remember the initiating gesture through asynchronous Worker startup. Parking
// or cancelling the view invalidates even a reply already in transit.
function startSignIn(surface, start) {
    if (!userRequest(surface) || !document.hasFocus() || window !== top || surface.signIn ||
        document.querySelector("dialog[open]")) return false;
    const events = new AbortController();
    const flow = surface.signIn = {start, finish};
    function finish(opened, cancelStart = !opened) {
        if (surface.signIn !== flow) return;
        surface.signIn = null;
        events.abort();
        clearTimeout(flow.timer);
        flow.dialog?.close();
        flow.dialog?.remove();
        if (surface.closed) return;
        if (cancelStart && !push(surface, `${start}:cancel:`, 0)) return close(surface);
        const call = flow.launch ?? start;
        if (surface.calls.delete(call))
            surface.port.postMessage({call, kind:opened ? "value" : "failed", body:opened ? "true" : ""});
    }
    const cancel = () => finish(false);
    const options = {signal:events.signal};
    window.addEventListener("pagehide", cancel, options);
    window.addEventListener("blur", () => { if (!flow.opening) cancel(); }, options);
    surface.frame.addEventListener("blur", () => { if (!flow.dialog) cancel(); }, options);
    flow.timer = setTimeout(cancel, 120000);
    return true;
}

// Only a Host launch reply can reach this dialog. Never send its destination
// to the document, put it in the DOM, or block the service loop awaiting input.
function confirmLaunch(surface, flow, body) {
    const cancel = () => flow.finish(false);
    const active = () => surface.signIn === flow && surface.interactive && !surface.blocked && !surface.closed &&
        !surface.frame.inert && surface.frame.isConnected && !document.hidden && document.hasFocus();
    const dialog = document.createElement("dialog");
    if (!active() || document.activeElement !== surface.frame ||
        !dialog.showModal || document.querySelector("dialog[open]")) return cancel();
    try {
        const {uri, expires} = JSON.parse(body);
        if (typeof uri !== "string" || uri.length > 4096 || /[\s\\#\x00-\x1f\x7f]/.test(uri) ||
            !/^https?:\/\/[^/?@]+(?:[/?]|$)/i.test(uri) ||
            !Number.isSafeInteger(expires) || expires <= Date.now()) return cancel();
        const url = new URL(uri);
        if (url.username || url.password || url.protocol !== "https:" &&
            !/^http:\/\/(?:localhost|127\.0\.0\.1|\[::1\])(?::\d+)?(?:[/?]|$)/i.test(uri)) return cancel();
        dialog.className = "shell-dialog sign-in";
        dialog.setAttribute("aria-labelledby", "sign-in-title");
        dialog.innerHTML = `<h2 id="sign-in-title">Continue sign-in?</h2>
            <p><strong></strong> wants to open this site in your browser:</p><p><bdi></bdi></p>
            <footer><button type="button" autofocus>Cancel</button><button type="button">Open site</button></footer>`;
        dialog.querySelector("strong").textContent = surface.settingsPackage;
        dialog.querySelector("bdi").textContent = url.origin;
        const [back, open] = dialog.querySelectorAll("button");
        back.onclick = cancel;
        dialog.oncancel = dialog.onclose = cancel;
        open.onclick = event => {
            if (!event.isTrusted || !navigator.userActivation?.isActive || !dialog.open || !active() ||
                Date.now() >= expires || flow.opening) return cancel();
            flow.opening = true;
            let site;
            try {
                // noopener on window.open returns null even on success. Open
                // an empty tab, detach it before navigation and inherit the
                // shell's no-referrer policy. A blocked tab must fail promptly.
                site = window.open("about:blank", "_blank");
                if (!site || site.closed) return cancel();
                site.opener = null;
                if (site.opener !== null) throw new Error();
                site.location.replace(url.href);
                flow.finish(true);
            } catch {
                site?.close();
                cancel();
            }
        };
        flow.dialog = dialog;
        clearTimeout(flow.timer);
        flow.timer = setTimeout(cancel, Math.min(60000, expires - Date.now()));
        document.body.append(dialog);
        dialog.showModal();
    } catch { cancel(); }
}

export function add(surface, name, bytes) {
    if (surface.closed || surface.port) throw new Error();
    // A cross-process frame can read large immutable assets from a Blob
    // without serializing every buffer into its startup message. Keep small
    // files and module source as bytes for direct transfer and decoding.
    const binary = bytes instanceof Uint8Array && bytes.byteLength >= 64 * 1024 &&
        (name.endsWith(".wasm") || name.endsWith(".dat"));
    const file = binary ? new Blob([bytes]) : bytes;
    surface.rows.push([name, file]);
    return binary ? file : null;
}

// A direct move into an opaque frame need not deliver a pointer exit to
// the shell. Request one dismissal per hover, never pointer coordinates.
const interactive = new Set();
let tipId = 0, watching = false, dismissTip;
export function onDismissTip(callback) { dismissTip = callback; }

function watchFrame(surface) {
    surface.tip = ++tipId;
    surface.port.postMessage({tip:surface.tip});
}

export function watchTip(active) {
    watching = active;
    if (active) for (const surface of interactive) watchFrame(surface);
}

function dismiss() {
    if (!watching) return;
    watching = false;
    dismissTip?.();
}

// The shell paints its own tooltip on the canvas below the package layers.
// Only its bounds leave Avalonia. A mask keeps hit testing and modal clips intact.
export function toolTipBounds(x, y, width, height) {
    const root = document.documentElement;
    if (width > 0 && height > 0) {
        root.style.setProperty("--tip-x", `${x}px`);
        root.style.setProperty("--tip-y", `${y}px`);
        root.style.setProperty("--tip-size", `${width}px ${height}px`);
    }
    root.classList.toggle("show-tip", width > 0 && height > 0);
}

function layerOrigin(element, {x, y}) {
    element.style.setProperty("--pane-x", `${x}px`);
    element.style.setProperty("--pane-y", `${y}px`);
}

export function place(surface, x, y, width, height, parked = false) {
    if (surface.closed) return;
    const {frame} = surface;
    Object.assign(frame.style, { left:`${x}px`, top:`${y}px`, width:`${width}px`, height:`${height}px` });
    surface.bounds = {x, y, width, height};
    layerOrigin(frame, surface.bounds);
    surface.placed = !parked && width > 0 && height > 0;
    if (surface.cover) clip(surface);
    updateInput(surface);
}

// An iframe is above the canvas even when the corresponding control is
// behind a modal. Cut out the exact overlay without resizing the document.
export function cover(surface, x, y, width, height, dim, blocked, hidden) {
    if (surface.closed) return;
    surface.cover = {x, y, width, height};
    surface.frame.style.borderRadius = "16px";
    surface.hidden = hidden;
    drawer(surface, false, dim ? .86 : 0, blocked || hidden);
    clip(surface);
}

function clip({frame, cover:box, bounds}) {
    if (!bounds || box.width <= 0 || box.height <= 0) {
        frame.style.clipPath = "";
        return;
    }
    const x = box.x - bounds.x, y = box.y - bounds.y;
    const right = x + box.width, bottom = y + box.height;
    const r = Math.min(18, box.width / 2, box.height / 2);
    const outer = `M0 0H${bounds.width}V${bounds.height}H0Z`;
    // Match Avalonia's circular corners, including when a pane boundary
    // passes through the corner of the dialog.
    const arc = `A${r} ${r} 0 0 1`;
    const hole = `M${x+r} ${y}H${right-r}${arc} ${right} ${y+r}V${bottom-r}` +
        `${arc} ${right-r} ${bottom}H${x+r}${arc} ${x} ${bottom-r}` +
        `V${y+r}${arc} ${x+r} ${y}Z`;
    frame.style.clipPath = `path(evenodd, "${outer}${hole}")`;
}

// The sandbox cannot receive or synthesize shell gestures. The same trusted
// edge owns capture through release on Browser and in the native WebView.
export function installDrawerEdge(drag) {
    const edge = document.createElement("div");
    edge.className = "drawer-edge";
    let start;
    edge.onpointerdown = e => {
        if (start || !e.isPrimary || e.button !== 0) return;
        e.preventDefault();
        edge.setPointerCapture(e.pointerId);
        start = e;
    };
    function finish(e, distance) {
        if (start?.pointerId !== e.pointerId) return;
        start = null;
        drag(distance, true);
    }
    edge.onpointermove = e => {
        if (start?.pointerId !== e.pointerId) return;
        const dx = e.screenX - start.screenX;
        if (Math.abs(start.screenY - e.screenY) > Math.max(8, dx)) finish(e, 0);
        else drag(dx > 8 ? dx : 0, false);
    };
    edge.onpointerup = e => {
        if (start?.pointerId !== e.pointerId) return;
        const dx = e.screenX - start.screenX;
        finish(e, Math.abs(start.screenY - e.screenY) > dx ? 0 : dx);
    };
    edge.onlostpointercapture = edge.onpointercancel = e => finish(e, 0);
    document.body.append(edge);
}

// The opaque document lives above the Avalonia canvas. It must not retain
// keyboard focus or receive a tap meant to dismiss the navigation drawer.
export function drawer(surface, compact, progress, blocked) {
    if (surface.closed) return;
    const frame = surface.frame;
    if (compact) {
        surface.cover = null;
        frame.style.clipPath = "";
        frame.style.borderRadius = "";
    }
    surface.blocked = blocked || !!surface.hidden;
    surface.compact = compact;
    // Initial and linked navigation can both await layout. A parked frame
    // can lay out while invisible, but stops painting when it is idle.
    frame.style.display = surface.hidden && surface.ready && !surface.delivery ? "none" : "block";
    frame.style.filter = progress > 0 ? `brightness(${1 - .55 * progress})` : "";
    updateInput(surface);
}

// Keep the iframe in normal hit testing during its first layout. Switching
// pointer-events back on at the end can lose the first touch in Chromium.
// The shell intercepts gestures until the child has an input target. Neither
// the child's layout acknowledgement nor its inert body grants any authority.
function updateInput(surface) {
    const { frame, guard } = surface;
    const visible = surface.placed && surface.revealed && !surface.hidden && !surface.closed;
    const blocked = !visible || surface.blocked || document.hidden;
    if (!surface.capturing) frame.style.visibility = visible ? "visible" : "hidden";
    frame.inert = !!blocked;
    frame.style.pointerEvents = blocked ? "none" : "";
    frame.classList.toggle("compact", !!surface.compact && !blocked);
    if (blocked) {
        surface.signIn?.finish(false);
        if (surface.closed || surface.blocked || document.hidden) surface.entered?.();
        if (document.activeElement === frame) frame.blur();
        frame.tabIndex = -1;
        if (guard || surface.interactive) {
            interactive.delete(surface);
            surface.interactive = false;
            clearGuard(surface);
            if (!surface.closed) surface.port.postMessage({input:"park", id:++surface.placement});
        }
        return;
    }
    if (surface.interactive) return;
    const box = frame.getBoundingClientRect();
    const active = guard ?? installGuard(surface);
    layerOrigin(active.element, surface.bounds);
    Object.assign(active.element.style, { left:`${box.left}px`, top:`${box.top}px`,
        width:`${box.width}px`, height:`${box.height}px`, borderRadius:frame.style.borderRadius });
    const width = frame.clientWidth, height = frame.clientHeight;
    if (active.width === width && active.height === height) return;
    Object.assign(active, { id:++surface.placement, width, height, phase:"layout" });
    surface.port.postMessage({input:"layout", id:active.id, width, height});
}

function installGuard(surface) {
    const element = document.createElement("div");
    element.className = "input-guard";
    element.onpointerenter = dismiss;
    element.tabIndex = -1;
    element.setAttribute("role", "status");
    element.setAttribute("aria-label", "Opening view");
    element.style.cssText = "position:fixed;z-index:3;touch-action:none;pointer-events:auto";
    element.style.background = surface.theme === "light" ? "#ededec" : "#19191c";
    const guard = surface.guard = { element, pointers:new Set(), keys:new Set(), events:new AbortController() };
    // Outside the Avalonia input root: its pointer capture must not intercept
    // a release or convert it into a drawer gesture.
    document.body.append(element);
    const swallow = event => { event.preventDefault(); event.stopPropagation(); };
    element.onpointerdown = event => {
        swallow(event);
        element.focus({preventScroll:true});
        element.setPointerCapture(event.pointerId);
        guard.pointers.add(event.pointerId);
    };
    // Focus or pointer capture can move outside the cover before release.
    // Only intercept the remainder of gestures that started on this cover.
    const options = {capture:true, signal:guard.events.signal};
    const release = event => {
        if (!guard.pointers.delete(event.pointerId)) return;
        swallow(event);
        // Consume any click generated in the same gesture before uncovering.
        cancelAnimationFrame(guard.releasing);
        guard.releasing = requestAnimationFrame(() => { guard.releasing = null; enter(surface, guard); });
    };
    window.addEventListener("pointerup", release, options);
    window.addEventListener("pointercancel", release, options);
    element.onlostpointercapture = event => { if (!event.buttons) release(event); };
    element.onclick = element.oncontextmenu = element.onwheel = swallow;
    const key = event => event.code || `${event.location}:${event.key}`;
    window.addEventListener("keydown", event => {
        if (event.target !== element && event.target !== surface.frame && !guard.keys.has(key(event))) return;
        swallow(event);
        guard.keys.add(key(event));
    }, options);
    window.addEventListener("keyup", event => {
        if (!guard.keys.delete(key(event))) return;
        swallow(event);
        enter(surface, guard);
    }, options);
    window.addEventListener("blur", () => {
        guard.keys.clear();
        guard.pointers.clear();
        enter(surface, guard);
    }, {signal:guard.events.signal});
    guard.timeout = setTimeout(() => {
        if (surface.guard === guard && !document.hidden) close(surface);
    }, 30000);
    return guard;
}

function clearGuard(surface) {
    const guard = surface.guard;
    if (!guard) return;
    surface.guard = null;
    guard.events.abort();
    clearTimeout(guard.timeout);
    cancelAnimationFrame(guard.releasing);
    cancelAnimationFrame(guard.retry);
    guard.element.remove();
}

function held(guard) {
    return guard.pointers.size > 0 || guard.keys.size > 0 || guard.releasing != null;
}

function enter(surface, guard) {
    if (surface.guard !== guard || guard.phase !== "waiting" || held(guard)) return;
    guard.phase = "enter";
    surface.port.postMessage({input:"enter", id:guard.id});
}

function inputReply(surface, {input, id}) {
    const {frame, guard} = surface;
    if (!guard || id !== guard.id) return;
    if (input === "resize" && guard.phase === "enter") {
        guard.width = null;
        updateInput(surface);
        return;
    }
    if (input !== guard.phase) return;
    if (input === "layout") {
        guard.phase = "waiting";
        enter(surface, guard);
        return;
    }
    if (input !== "enter") return;
    if (held(guard)) {
        // A gesture began while the child was acknowledging entry.
        guard.width = null;
        updateInput(surface);
        return;
    }
    const rect = frame.getBoundingClientRect();
    const x = rect.left + rect.width / 2, y = rect.top + rect.height / 2;
    // A shell overlay or a pending resize can temporarily cover the center.
    // Probe synchronously, with no chance to dispatch a gesture between the
    // hit test and restoring the cover. Never reveal through another control.
    guard.element.style.pointerEvents = "none";
    const hit = document.elementFromPoint(x, y);
    if (hit !== frame || frame.inert || document.hidden ||
        frame.clientWidth !== guard.width || frame.clientHeight !== guard.height) {
        guard.element.style.pointerEvents = "auto";
        guard.phase = "retry";
        guard.retry = requestAnimationFrame(() => {
            if (surface.guard !== guard || guard.phase !== "retry") return;
            guard.width = null;
            updateInput(surface);
        });
        return;
    }
    clearGuard(surface);
    frame.removeAttribute("tabindex");
    surface.interactive = true;
    interactive.add(surface);
    if (watching) watchFrame(surface);
    surface.entered?.();
}

// Only an authenticated replacement waits for its input cover to clear.
// The shell can discard the old image independently throughout this wait.
export async function waitForInput(surface) {
    if (surface.closed || surface.interactive || surface.blocked || document.hidden) return;
    try { await new Promise(resolve => { surface.entered = resolve; }); }
    finally { surface.entered = null; }
}

export function changeTheme(surface, light) {
    if (surface.closed) return;
    surface.theme = light ? "light" : "dark";
    if (surface.ready && surface.theme !== surface.sentTheme) {
        surface.port.postMessage("theme:" + surface.theme);
        surface.sentTheme = surface.theme;
    }
}

export async function show(surface, viewId, entry, theme, drafts = false, localDesktop = false) {
    if (surface.closed || surface.port) throw new Error();
    surface.theme = theme;
    if (localDesktop && viewId.endsWith(".settings")) surface.settingsPackage = viewId.slice(0, -9);
    const {frame, rows} = surface;
    if (typeof entry !== "string" || !/\.m?js$/.test(entry) || !rows.some(([name]) => name === entry)
        || new Set(rows.map(([name]) => name)).size !== rows.length) throw new Error("Invalid presentation entry.");
    const {port1, port2} = new MessageChannel();
    surface.port = port1;
    await new Promise((resolve, reject) => {
        const fail = () => reject(new Error("Presentation unavailable."));
        surface.cancel = fail;
        surface.timeout = setTimeout(fail, 30000);
        port1.onmessageerror = () => close(surface);
        port1.onmessage = ({data}) => {
            if (surface.closed) return;
            if (data === "ready" && !surface.ready) {
                surface.ready = true;
                if (surface.hidden) frame.style.display = "none";
                // A preference can change while the package is starting.
                changeTheme(surface, surface.theme === "light");
                resolve();
            } else if (drafts && data === "draft:enabled" && !surface.ready && !surface.drafts) surface.drafts = true;
            else if (data?.tip) {
                if (surface.interactive && !frame.inert && !document.hidden && data.tip === surface.tip) dismiss();
            } else if (data?.input) inputReply(surface, data);
            else if (!(data?.view ? viewMessage(surface, data) : enqueue(surface, data))) close(surface);
        };
        frame.onerror = fail;
        frame.onload = () => {
            if (surface.closed) return;
            if (surface.sent) {
                close(surface);
                return;
            }
            surface.sent = true;
            try {
                // A sandboxed, opaque origin has no targetOrigin string.
                surface.sentTheme = surface.theme;
                const transfers = new Set([port2]);
                for (const [, file] of rows) {
                    if (file instanceof Uint8Array) transfers.add(file.buffer);
                }
                // A new child viewport can still report zero before its first
                // layout. Supply the assigned size without forcing a reflow.
                const {width, height} = surface.bounds ?? {};
                frame.contentWindow.postMessage({protocol:"sunder.ui.v1", viewId, entry, theme:surface.theme,
                    width, height, rows, drafts, localDesktop}, "*", [...transfers]);
            } catch { fail(); }
            finally { rows.length = 0; }
        };
        frame.src = new URL("./presentation.html", import.meta.url).href;
        document.getElementById("sunder").append(frame);
    }).finally(() => {
        clearTimeout(surface.timeout);
        surface.cancel = null;
    });
}

export function reveal(surface) {
    if (surface.closed || !surface.ready) throw new Error();
    if (!surface.revealed) {
        surface.revealed = true;
        // A suspended tab cannot run the child's layout callback. Park it
        // without expiring the document and start a fresh placement on return.
        surface.visibility = () => updateInput(surface);
        document.addEventListener("visibilitychange", surface.visibility);
        surface.port.postMessage("present");
    }
    updateInput(surface);
}

// Only the managed shell can request a draft, bind it to a new admission
// and hand it back to the same view. The holder contains no port or frame.
export function holdDraft(surface) {
    if (surface.closed || !surface.drafts || surface.draft || !surface.interactive || surface.blocked ||
        surface.frame.inert || !surface.frame.isConnected || document.hidden) return null;
    const saved = {events:new AbortController(), deadline:performance.now() + 30000};
    const drop = () => dropDraft(saved);
    const options = {signal:saved.events.signal};
    document.addEventListener("visibilitychange", drop, options);
    window.addEventListener("pagehide", drop, options);
    saved.expiry = setTimeout(drop, 30000);
    surface.draft = saved;
    return saved;
}

export function dropDraft(saved) {
    saved.value = null;
    clearTimeout(saved.expiry);
    saved.events.abort();
}

export function restoreDraft(surface, saved) {
    const value = saved.value;
    dropDraft(saved);
    if (typeof value !== "string" || !value.length || value.length > 16384 ||
        performance.now() >= saved.deadline || document.hidden || !surface.drafts || !surface.ready ||
        surface.closed || surface.revealed || surface.restored) return;
    surface.restored = true;
    surface.port.postMessage({draft:value});
}

// A scoped transition can retain the compositor's image of an opaque frame
// without reading its pixels, keeping the document alive or freezing the shell.
// Browsers without both APIs use the pane title. Never transition the page.
export function hold(surface) {
    const {frame} = surface;
    if (surface.closed || !surface.interactive || surface.blocked || frame.inert ||
        !frame.isConnected || document.hidden) return null;
    surface.signIn?.finish(false);
    const scope = document.createElement("div");
    if (!scope.startViewTransition || !scope.moveBefore) return null;
    scope.className = "last-frame";
    layerOrigin(scope, surface.bounds);
    scope.inert = true;
    const {left, top, width, height, borderRadius} = frame.style;
    Object.assign(scope.style, {left, top, width, height, borderRadius});
    // Leave the compact status row accessible below the previous viewport.
    if (surface.compact) scope.style.clipPath = "inset(0 0 44px)";
    const image = {scope, events:new AbortController()};
    try {
        frame.inert = true;
        if (document.activeElement === frame) frame.blur();
        frame.after(scope);
        scope.moveBefore(frame, null);
        Object.assign(frame.style, {left:"0", top:"0", pointerEvents:"none"});
        const transition = image.transition = scope.startViewTransition(() => { frame.style.display = "none"; });
        const drop = () => release(image);
        const options = {signal:image.events.signal};
        document.addEventListener("visibilitychange", drop, options);
        window.addEventListener("resize", drop, options);
        window.addEventListener("pagehide", drop, options);
        // A suspended compositor must never delay retiring a caller or frame.
        surface.capturing = new Promise(resolve => {
            const timeout = setTimeout(() => { drop(); resolve(); }, 100);
            transition.updateCallbackDone.catch(drop).then(() => { clearTimeout(timeout); resolve(); });
        });
        transition.ready.catch(drop);
        transition.finished.then(drop, drop);
        image.expiry = setTimeout(drop, 10000);
        return image;
    } catch {
        release(image);
        return null;
    }
}

export function release(image) {
    if (image.events.signal.aborted) return;
    image.events.abort();
    clearTimeout(image.expiry);
    image.transition?.skipTransition();
    image.transition = null;
    image.scope.remove();
}

export async function close(surface) {
    if (surface.closed) return surface.closing;
    surface.closed = true;
    if (surface.visibility) document.removeEventListener("visibilitychange", surface.visibility);
    updateInput(surface);
    surface.cancel?.();
    surface.rows.length = 0;
    surface.queue.length = 0;
    surface.queued = 0;
    surface.calls.clear();
    surface.signal?.();
    const {port, frame} = surface;
    // Hide and revoke immediately. Give cooperative views a bounded opportunity
    // to dispose managed resources before destroying the browsing context.
    surface.closing = Promise.resolve(surface.capturing).then(() => new Promise(resolve => {
        if (!surface.sent) return resolve();
        const timeout = setTimeout(resolve, 500);
        const finish = () => { clearTimeout(timeout); resolve(); };
        const draft = surface.draft;
        surface.draft = null;
        port.onmessage = ({data}) => {
            if (data === "closed") finish();
            else if (draft && !draft.events.signal.aborted && draft.value === undefined &&
                !document.hidden && performance.now() < draft.deadline &&
                typeof data?.draft === "string" && data.draft.length <= 16384) draft.value = data.draft;
        };
        port.onmessageerror = frame.onload = finish;
        port.postMessage(draft && !draft.events.signal.aborted ? "close:draft" : "close");
    })).finally(() => {
        frame.onload = frame.onerror = null;
        port?.close();
        frame.remove();
    });
    return surface.closing;
}
