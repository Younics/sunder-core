import { create, add, place, show, reveal, close, next, reply, drawer, installDrawerEdge, changeTheme, viewCommand } from "./surface.js";

const surface = create();
const arrange = () => place(surface, 0, 0, innerWidth, innerHeight);
addEventListener("resize", arrange);
addEventListener("pagehide", () => close(surface), {once:true});
arrange();

// Only the native shell writes into this document. The generated application
// runs in the opaque child and has no native messaging or script bindings.
let pending, offset = 0, status = 0, buffer = "";
let dismiss = false;
let gesture;
installDrawerEdge((distance, released) => {
    const dx = Math.round(Math.max(0, Math.min(1000, distance)));
    gesture = (released ? "release:" : "drag:") + dx;
});
addEventListener("pointerdown", () => { if (surface.frame.inert) dismiss = true; });
globalThis.companion = Object.freeze({
    drawer(compact, blocked, covered) {
        // Keep native placement and the child document's input state in
        // sync. A previously selected editor can be parked and reused.
        surface.hidden = covered;
        drawer(surface, compact, blocked ? 1 : 0, blocked);
        if (!compact) gesture = null;
        if (!blocked) dismiss = false;
        return true;
    },
    append(name, size, encoded) {
        if (status !== 0) return false;
        pending ??= new Uint8Array(size);
        if (pending.length !== size) return false;
        if (typeof pending.setFromBase64 === "function") {
            const { read, written } = pending.subarray(offset).setFromBase64(encoded);
            if (read !== encoded.length) return false;
            offset += written;
        } else {
            const data = atob(encoded);
            if (data.length > size - offset) return false;
            for (let i = 0; i < data.length; i++) pending[offset++] = data.charCodeAt(i);
        }
        if (offset === size) {
            add(surface, name, pending);
            pending = null;
            offset = 0;
        }
        return true;
    },
    open(view, entry, theme) {
        if (status !== 0 || pending) return false;
        status = 1;
        show(surface, view, entry, theme).then(() => status = 2, () => status = -1);
        return true;
    },
    get status() { return surface.closed ? -1 : status; },
    changeTheme(light) {
        if (surface.closed) return false;
        changeTheme(surface, light);
        return true;
    },
    next() {
        if (dismiss) { dismiss = false; return "dismiss"; }
        if (gesture) {
            const value = gesture;
            gesture = null;
            return value;
        }
        // Report an empty queue separately while the destination owes a
        // reply. Queued service calls and view acknowledgements come first.
        return next(surface) ?? (surface.delivery?.waiting ? "link" : null);
    },
    viewCommand(id, action, body) {
        return viewCommand(surface, id, action, body);
    },
    reply(call, kind, text, last) {
        if (surface.closed || buffer.length + text.length > 1048576) return false;
        buffer += text;
        if (last) {
            reply(surface, call, kind, buffer);
            buffer = "";
        }
        return true;
    },
    shutdown() {
        void close(surface);
        return !surface.frame.isConnected;
    },
    reveal() {
        if (status !== 2) return false;
        reveal(surface);
        return true;
    }
});
