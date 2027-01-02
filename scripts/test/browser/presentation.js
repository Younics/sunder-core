// Only the V2 fixture asks for limits on every view.
const profile = JSON.stringify({
    effectiveProfileHash: "0".repeat(64), maximumRpcValueBytes: 65536, maximumValueDepth: 32,
    maximumValueNodes: 1000, maximumObjectMembers: 128, maximumInlineDecodedBytes: 0,
    maximumContentReferenceBytes: 0,
});
let step = "start";
const paths = await (await fetch("/paths.json")).json();
const portable = paths.includes("/package/avalonia.mjs");
const entry = portable ? "avalonia.mjs" : "sunder-bridge-v2.mjs";

// Exercise the shell's real transfer list. Sending rows without it would
// silently clone the small files and miss a non-transferable Blob entry.
async function exerciseTransfer(rows) {
    step = "shell asset transfer";
    const shell = await import("/surface.js");
    const root = document.createElement("main");
    root.id = "sunder";
    document.body.append(root);
    const surface = shell.create();
    try {
        shell.place(surface, 0, 0, 360, 624);
        // Discard the first surface before it posts. A verified framework
        // Blob can still be sent on a fresh port; buffers transfer only once.
        const discarded = shell.create();
        const blobs = new Map();
        try {
            for (const [path, bytes] of rows) {
                const file = shell.add(discarded, path, bytes);
                const binary = bytes.length >= 65536 && /\.(wasm|dat)$/.test(path);
                if (binary) {
                    if (!(file instanceof Blob) || file.size !== bytes.length) throw new Error();
                    blobs.set(path, file);
                } else if (file !== null) throw new Error();
            }
        } finally {
            await shell.close(discarded);
        }
        if (discarded.rows.length || !blobs.size) throw new Error();
        for (const [path, bytes] of rows) {
            const file = blobs.get(path) ?? bytes;
            if (shell.add(surface, path, file) !== null || surface.rows.at(-1)[1] !== file) throw new Error();
        }
        const small = rows.find(([name]) => name === "_framework/dotnet.js")[1];
        if (!small.length || !surface.rows.some(([, file]) => file instanceof Blob)) throw new Error();
        await Promise.all([
            shell.show(surface, "example.presentation.home", entry, "dark", true),
            !portable && shell.wait(surface).then(message => {
                const [, call, body] = /^(\d+):submit:(.+)$/.exec(message);
                if (JSON.parse(body).operation !== "rpc.profile") throw new Error();
                shell.reply(surface, Number(call), "value", profile);
            }),
        ]);
        if (small.byteLength || surface.rows.length || surface.frame.contentDocument !== null) throw new Error();
        step = "one-use draft before placement";
        const restore = (value, deadline = performance.now() + 30000) => {
            const saved = {value, events:new AbortController(), deadline};
            shell.restoreDraft(surface, saved);
            if (saved.value !== null || !saved.events.signal.aborted) throw new Error();
        };
        if (!surface.drafts || shell.holdDraft(surface)) throw new Error();
        restore("expired", 0);
        restore("x".repeat(16385));
        restore("unsent\ntext");
        restore("repeated");
        // Even a duplicate delivery cannot invoke the editor a second time.
        surface.port.postMessage({draft:"duplicate"});
        step = "guarded placement";
        shell.reveal(surface);
        const { frame } = surface;
        const entered = async () => {
            for (let count = 0; count < 120 && !surface.closed && !surface.interactive; count++)
                await new Promise(requestAnimationFrame);
            if (!surface.interactive || surface.guard || frame.inert || frame.hasAttribute("tabindex") ||
                document.elementFromPoint(180, 300) !== frame) throw new Error();
        };
        if (surface.interactive || !surface.guard || frame.inert ||
            document.elementFromPoint(180, 300) !== surface.guard.element) throw new Error();
        await entered();
        step = "park and cancel placement";
        shell.cover(surface, 0, 0, 0, 0, false, false, true);
        if (!frame.inert || surface.interactive || frame.style.display !== "none" || shell.holdDraft(surface)) throw new Error();
        shell.cover(surface, 0, 0, 0, 0, false, false, false);
        const first = surface.guard;
        shell.place(surface, 0, 0, 324, 517);
        shell.drawer(surface, true, 1, true);
        await new Promise(requestAnimationFrame);
        if (surface.interactive || !frame.inert || first.element.isConnected) throw new Error();
        step = "zero-size and suspended placement";
        shell.place(surface, 0, 0, 0, 0);
        shell.drawer(surface, true, 0, false);
        if (surface.guard || !frame.inert) throw new Error();
        shell.place(surface, 0, 0, 340, 530);
        const suspended = surface.guard;
        Object.defineProperty(document, "hidden", {configurable:true, value:true});
        document.dispatchEvent(new Event("visibilitychange"));
        if (surface.guard || !frame.inert || suspended.element.isConnected) throw new Error();
        delete document.hidden;
        document.dispatchEvent(new Event("visibilitychange"));
        if (surface.interactive || !(surface.guard.id > suspended.id)) throw new Error();
        step = "temporary overlay during rotation";
        const overlay = document.createElement("div");
        overlay.style.cssText = "position:fixed;inset:0;z-index:2";
        document.body.append(overlay);
        shell.place(surface, 0, 0, 520, 325);
        for (let count = 0; count < 60 && surface.guard?.phase !== "retry"; count++)
            await new Promise(requestAnimationFrame);
        if (surface.guard?.phase !== "retry" || surface.interactive || surface.closed) throw new Error();
        overlay.remove();
        step = "held keys and focus transfer";
        const cover = surface.guard.element;
        const key = (node, type, code) => node.dispatchEvent(new KeyboardEvent(type, {code, bubbles:true, cancelable:true}));
        cover.focus();
        if (key(cover, "keydown", "KeyA") || key(cover, "keydown", "KeyB")) throw new Error();
        cover.blur();
        if (key(document, "keyup", "KeyA")) throw new Error();
        for (let count = 0; count < 60 && surface.guard?.phase !== "waiting"; count++)
            await new Promise(requestAnimationFrame);
        if (surface.guard?.phase !== "waiting" || surface.interactive || key(document, "keyup", "KeyB")) throw new Error();
        step = "resume and retire";
        await entered();
        const draft = shell.holdDraft(surface);
        if (!draft || shell.holdDraft(surface)) throw new Error();
        shell.drawer(surface, true, 1, true);
        shell.drawer(surface, true, 0, false);
        const final = surface.guard;
        await shell.close(surface);
        if (surface.interactive || frame.isConnected || final.element.isConnected) throw new Error();
        step = "bounded draft capture and visibility expiry";
        if (draft.value !== "unsent\ntext edited") throw new Error();
        document.dispatchEvent(new Event("visibilitychange"));
        if (draft.value !== null || !draft.events.signal.aborted) throw new Error();
    } finally {
        await shell.close(surface);
        root.remove();
    }
}

async function exercise(view, theme, width, expected, rows, localDesktop = false, holdPicker) {
    step = `${view} ${expected}`;
    const frame = document.createElement("iframe");
    frame.sandbox = "allow-scripts";
    frame.width = width;
    frame.height = 624;
    frame.src = rows ? "/presentation.html" : "/package/index.html";
    const { port1, port2 } = new MessageChannel();
    try {
        const loaded = new Promise(resolve => { frame.onload = resolve; });
        document.body.appendChild(frame);
        await loaded;
        if (frame.contentDocument !== null) throw new Error("Expected an opaque origin");
        function receive() {
            return new Promise(resolve => { port1.onmessage = e => resolve(rows ? e.data : e.data.status); });
        }
        let next = receive();
        frame.contentWindow.postMessage({ protocol: rows ? "sunder.ui.v1" : "browser-bridge.v1",
            viewId: `example.presentation.${view}`, theme, rows, entry, localDesktop, holdPicker },
            "*", [port2]);
        if (expected === "bootstrap rejection") {
            if (await next !== "unavailable") throw new Error();
            next = receive();
        } else if (rows) {
            const first = await next;
            if (expected === "close during profile" || expected === "reject profile") {
                if (first?.action !== "submit" || JSON.parse(first.body).operation !== "rpc.profile") throw new Error();
                next = receive();
                if (expected === "reject profile") {
                    port1.postMessage({ call:first.call, kind:"value", body:"null" });
                    if (await next !== "unavailable") throw new Error();
                    next = receive();
                }
                // A close can arrive before Avalonia has created Application.Current.
                // Neither a late reply nor a rejected profile may activate a view.
                port1.postMessage("close");
                port1.postMessage({ call:first.call, kind:"value", body:profile });
                if (await next !== "closed") throw new Error();
                return;
            }
            if (!portable || view === "other" || view === "settings" && localDesktop) {
                if (first?.action !== "submit" || JSON.parse(first.body).operation !== "rpc.profile") throw new Error();
                next = receive();
                port1.postMessage({ call: first.call, kind: "value", body: profile });
            } else if (first?.action === "submit") throw new Error("A view without RPC grants opened a service caller.");
            if (await next !== "ready") throw new Error();
            next = receive();
            if (view === "other") {
                async function command(id, view, sessionId, answer) {
                    step = `link ${id} ${view}`;
                    port1.postMessage({id, view, body:JSON.stringify({sessionId})});
                    const result = await next;
                    if (result.id !== id || result.view !== answer || result.phase !== view) throw new Error();
                    next = receive();
                }
                await command(1, "prepare", "discard", "yes");
                port1.postMessage({id:1, view:"abort"});
                await command(2, "prepare", "invalid", "no");
                await command(3, "prepare", "session:1", "yes");
                // The first reveal must wait for placement of the requested
                // session. The same document accepts a second selection.
                port1.postMessage("present");
                await command(3, "present", null, "yes");
                await command(4, "prepare", "session:2", "yes");
                await command(4, "present", null, "yes");
            } else {
                port1.postMessage("present");
            }
            if (view === "settings" && localDesktop) {
                // Exercise the generated managed adapter against the document
                // protocol. The provider URL never crosses this boundary.
                const callbackSessionId = "0123456789abcdef0123456789abcdef";
                const launchUri = "sunder-callback:" + callbackSessionId;
                const session = {packageId:"example.presentation", callbackHandlerId:"example.sign-in",
                    callbackSessionId, state:0, message:"", launchUri, expiresAtUtc:"2099-01-01T00:00:00Z"};
                const declined = "123456789abcdef0123456789abcdef0";
                const ticket = "sunder-callback:" + declined;
                for (const [action, args, value] of [
                    ["start", {callbackHandlerId:session.callbackHandlerId, parameters:null},
                        {...session, callbackSessionId:declined, launchUri:ticket}],
                    ["launch", {launchUri:ticket}, undefined],
                    ["cancel", {callbackSessionId:declined}, false],
                    ["start", {callbackHandlerId:session.callbackHandlerId, parameters:null}, session],
                    ["launch", {launchUri}, true],
                    ["status", {callbackSessionId}, session],
                    ["status", {callbackSessionId}, {...session, state:1, launchUri:null}],
                ]) {
                    step = `callback ${action}`;
                    const message = await next;
                    const request = JSON.parse(message.body);
                    if (message.action !== "submit" || request.scope !== null || request.operation !== "callbacks." + action ||
                        JSON.stringify(request.arguments) !== JSON.stringify(args)) throw new Error();
                    next = receive();
                    port1.postMessage(value === undefined ? {call:message.call, kind:"failed", body:""}
                        : {call:message.call, kind:"value", body:JSON.stringify(value)});
                }
                // One scope ends normally, the other belongs to the retiring
                // view. The latter must not call JS after service shutdown.
                for (const id of ["active", "transient", null]) {
                    step = `settings ${id ?? "release"}`;
                    const message = await next;
                    if (message.action !== "submit") throw new Error();
                    const {operation, scope} = JSON.parse(message.body);
                    if (operation !== (id ? "rpc.scope" : "rpc.close") || scope !== (id ? null : "transient"))
                        throw new Error();
                    next = receive();
                    port1.postMessage({call:message.call, kind:"value", body:JSON.stringify(id ?
                        {id, deadlineUtc:"2099-01-01T00:00:00Z"} : true)});
                }
            }
            if (view === "picker" && expected === "ready") {
                for (const decision of ["file cancel", "file select", "folder cancel", "folder empty", "folder select"]) {
                    step = `picker ${decision} cleanup`;
                    const kind = decision.split(" ")[0];
                    if (kind === holdPicker) {
                        step = `close during ${kind} selection`;
                        if (await next !== `${kind} pending`) throw new Error();
                        next = receive();
                        port1.postMessage("close");
                        if (await next !== `${kind} removed` || await receive() !== "closed") throw new Error();
                        return;
                    }
                    if (await next !== `${kind} removed`) throw new Error();
                    next = receive();
                }
                step = "picker read";
                // Preparation serializes behind the first navigation. Make
                // sure the asynchronous picker read completed before close.
                port1.postMessage({id:1, view:"prepare", body:"{}"});
                const result = await next;
                if (result.id !== 1 || result.view !== "yes") throw new Error();
                next = receive();
                port1.postMessage({id:1, view:"abort"});
            }
        }
        if ((!rows && expected !== "closed") || (rows && expected === "unavailable")) {
            if (await next !== expected) throw new Error();
            next = receive();
        }
        step = `close ${view}`;
        port1.postMessage("close");
        if (await next !== "closed") throw new Error();
    } finally {
        port1.close();
        frame.remove();
    }
}

try {
    if (!portable) {
        await exercise("home", "dark", 360, "closed"); // Close while the runtime is loading.
        await exercise("home", "dark", 360, "ready");
        await exercise("other", "light", 1040, "ready");
        await exercise("settings", "dark", 360, "ready");
        await exercise("unknown", "dark", 360, "unavailable");
    }
    step = "transfer picker assets";
    const rows = await Promise.all(paths.map(async path => [
        path.slice("/package/".length), new Uint8Array(await (await fetch(path)).arrayBuffer()),
    ]));
    if (portable) {
        await exercise("settings", "dark", 360, "ready", rows);
        await exercise("settings", "light", 1040, "ready", rows, true);
        await exercise("unknown", "dark", 360, "bootstrap rejection", rows);
    }
    await exercise("other", "dark", 360, "close during profile", rows);
    await exercise("other", "dark", 360, "reject profile", rows);
    await exercise("other", "dark", 360, "ready", rows);
    await exercise("picker", "dark", 360, "ready", rows);
    if (portable) {
        for (const kind of ["file", "folder"])
            await exercise("picker", "dark", 360, "ready", rows, false, kind);
    }
    // Missing runtime bytes must fail inside the sandbox before any service call.
    const incomplete = rows.filter(([path]) => !/^_framework\/dotnet\.native(?:\.[\w-]+)?\.wasm$/.test(path));
    if (incomplete.length !== rows.length - 1) throw new Error();
    await exercise("home", "dark", 360, "bootstrap rejection", incomplete);
    const missing = rows.filter(([path]) => path !== "_content/Avalonia.Browser/storage.js");
    await exercise("picker", "dark", 360, "unavailable", missing);
    await exerciseTransfer(rows);
    step = "pass";
} finally {
    await fetch(location.pathname, { method: "POST", headers: { "X-Check": step } });
}
