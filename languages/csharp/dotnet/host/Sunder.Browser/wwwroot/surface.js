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
    return { frame, rows: [], closed: false };
}

export function add(surface, name, bytes) {
    if (surface.closed || surface.port) throw new Error();
    surface.rows.push([name, bytes]);
}

export function place({frame}, x, y, width, height) {
    Object.assign(frame.style, { left:`${x}px`, top:`${y}px`, width:`${width}px`, height:`${height}px` });
}

export async function show(surface, viewId, theme) {
    if (surface.closed || surface.port) throw new Error();
    const {frame, rows} = surface;
    const {port1, port2} = new MessageChannel();
    surface.port = port1;
    await new Promise((resolve, reject) => {
        const fail = () => reject(new Error("Presentation unavailable."));
        surface.cancel = fail;
        surface.timeout = setTimeout(fail, 30000);
        port1.onmessageerror = fail;
        port1.onmessage = ({data}) => {
            if (!surface.closed && data === "ready") resolve();
            else fail();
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
                frame.contentWindow.postMessage({protocol:"browser-bridge.v1", viewId, theme, rows}, "*",
                    [port2, ...rows.map(([,bytes]) => bytes.buffer)]);
            } catch { fail(); }
            finally { rows.length = 0; }
        };
        frame.src = new URL("./presentation.html", import.meta.url).href;
        document.getElementById("sunder").append(frame);
    }).finally(() => {
        clearTimeout(surface.timeout);
        surface.cancel = null;
        if (!surface.closed) port1.onmessage = port1.onmessageerror = null;
    });
}

export function reveal(surface) {
    if (surface.closed) throw new Error();
    surface.frame.style.visibility = "visible";
}

export async function close(surface) {
    if (surface.closed) return surface.closing;
    surface.closed = true;
    surface.frame.style.visibility = "hidden";
    surface.cancel?.();
    surface.rows.length = 0;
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
