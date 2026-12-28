// The shell owns the iframe, all file transfers and both lifetime transitions.
// A package can report its own startup state. It cannot select another package,
// navigate the shell, see pairing data or acquire a general-purpose RPC channel.
export function create() {
    const frame = document.createElement("iframe");
    frame.title = "Package view";
    frame.setAttribute("sandbox", "allow-scripts");
    frame.referrerPolicy = "no-referrer";
    frame.allow = "camera 'none'; microphone 'none'; geolocation 'none'; clipboard-read 'none'; clipboard-write 'none'";
    frame.style.cssText = "position:absolute;visibility:hidden;border:none;display:block;z-index:1";
    frame.inert = true;
    return { frame, rows: [], closed: false, queue: [], queued: 0, last: 0, calls: new Map() };
}

// The untrusted child supplies only the operation body and local call number.
// The managed companion attaches the selected inventory, view and surface.
function enqueue(surface, message) {
    const { call, action, body } = message ?? {};
    if (!Number.isInteger(call) || call < 1 || call > 2147483647 || typeof body !== "string" ||
        surface.queue.length >= 64 || surface.queued + body.length > 1048576) return false;
    if (action === "submit") {
        if (surface.calls.size >= 32 || call !== surface.last + 1 || body.length === 0) return false;
        surface.last = call;
        surface.calls.set(call, "waiting");
    } else if (surface.calls.get(call) === "item" &&
        ((action === "advance" && !body) || (action === "supply" && body.length <= 27308))) {
        // One base64-encoded 20 KiB fragment at most. Empty supply means EOF.
        surface.calls.set(call, "waiting");
    } else if (action === "cancel" && call <= surface.last && !body) {
        // A terminal reply may already be in transit to the frame.
        if (!surface.calls.has(call)) return true;
        surface.calls.delete(call);
    } else return false;
    const entry = `${call}:${action}:${body}`;
    surface.queue.push(entry);
    surface.queued += entry.length;
    surface.signal?.();
    return true;
}

export function next(surface) {
    if (surface.closed) return "";
    const entry = surface.queue.shift();
    if (entry) surface.queued -= entry.length;
    return entry ?? null;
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
    if (surface.calls.get(call) !== "waiting") return;
    if (kind === "item") surface.calls.set(call, "item");
    else surface.calls.delete(call);
    surface.port.postMessage({call, kind, body});
}

export function add(surface, name, bytes) {
    if (surface.closed || surface.port) throw new Error();
    surface.rows.push([name, bytes]);
}

export function place(surface, x, y, width, height) {
    const {frame} = surface;
    Object.assign(frame.style, { left:`${x}px`, top:`${y}px`, width:`${width}px`, height:`${height}px` });
    surface.bounds = {x, y, width, height};
    if (surface.cover) clip(surface);
}

// An iframe is above the canvas even when the corresponding control is
// behind a modal. Cut out the exact overlay without resizing the document.
export function cover(surface, x, y, width, height, dim, blocked, hidden) {
    if (surface.closed) return;
    surface.cover = {x, y, width, height};
    surface.frame.style.borderRadius = "16px";
    surface.hidden = hidden;
    // Initial layout can be part of PrepareAsync. Allow that layout while
    // invisible, then stop painting the parked document until it is selected.
    surface.frame.style.display = hidden && surface.ready ? "none" : "block";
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
    const hole = `M${x+r} ${y}H${right-r}Q${right} ${y} ${right} ${y+r}V${bottom-r}` +
        `Q${right} ${bottom} ${right-r} ${bottom}H${x+r}Q${x} ${bottom} ${x} ${bottom-r}` +
        `V${y+r}Q${x} ${y} ${x+r} ${y}Z`;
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
    blocked = surface.blocked || !surface.revealed;
    frame.inert = blocked;
    frame.style.pointerEvents = blocked ? "none" : "";
    frame.style.filter = progress > 0 ? `brightness(${1 - .55 * progress})` : "";
    frame.classList.toggle("compact", compact && !blocked);
    if (blocked && document.activeElement === frame) frame.blur();
}

export function changeTheme(surface, light) {
    if (surface.closed) return;
    surface.theme = light ? "light" : "dark";
    if (surface.ready && surface.theme !== surface.sentTheme) {
        surface.port.postMessage("theme:" + surface.theme);
        surface.sentTheme = surface.theme;
    }
}

export async function show(surface, viewId, theme) {
    if (surface.closed || surface.port) throw new Error();
    surface.theme = theme;
    const {frame, rows} = surface;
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
            } else if (!enqueue(surface, data)) close(surface);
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
                frame.contentWindow.postMessage({protocol:"browser-bridge.v1", viewId, theme:surface.theme, rows}, "*",
                    [port2, ...rows.map(([,bytes]) => bytes.buffer)]);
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
        surface.port.postMessage("present");
        if (!surface.blocked) {
            surface.frame.inert = false;
            surface.frame.style.pointerEvents = "";
        }
    }
    surface.frame.style.visibility = "visible";
}

export async function close(surface) {
    if (surface.closed) return surface.closing;
    surface.closed = true;
    surface.frame.style.visibility = "hidden";
    surface.cancel?.();
    surface.rows.length = 0;
    surface.queue.length = 0;
    surface.calls.clear();
    surface.signal?.();
    const {port, frame} = surface;
    // Hide and revoke immediately. Give cooperative views a bounded opportunity
    // to dispose managed resources before destroying the browsing context.
    surface.closing = new Promise(resolve => {
        if (!surface.sent) return resolve();
        const timeout = setTimeout(resolve, 500);
        const finish = () => { clearTimeout(timeout); resolve(); };
        port.onmessage = ({data}) => { if (data === "closed") finish(); };
        port.onmessageerror = frame.onload = finish;
        port.postMessage("close");
    }).finally(() => {
        frame.onload = frame.onerror = null;
        port?.close();
        frame.remove();
    });
    return surface.closing;
}
