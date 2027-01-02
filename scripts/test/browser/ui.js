import * as shell from "/surface.js";

// These modules receive only the published mount context. Test observations
// deliberately use a separate channel that the real shell never listens on.
async function mount({root, layout, viewId, theme, localDesktop, asset, release, services, navigation, signal, draft}) {
    const report = value => parent.postMessage({viewId, value}, "*");
    const require = ok => { if (!ok) throw new Error(); };
    require(origin === "null" && !document.referrer && document.body.inert && Object.isFrozen(layout));
    require(layout.width === 300 && layout.height === 200 && layout.scale > 0 && theme === "dark");
    require(localDesktop === (viewId === "example.neighbor"));
    require(!("sunderPresentationRequest" in globalThis));
    require(await navigation.open({viewId:"example.other", parameters:{}}) === false);
    let storage = false;
    try { localStorage.getItem("test"); } catch { storage = true; }
    require(storage);
    const script = document.createElement("script");
    script.textContent = "globalThis.executed = true";
    document.head.append(script);
    require(!globalThis.executed);
    let blocked = false;
    try { await fetch("/forbidden"); } catch { blocked = true; }
    require(blocked);
    require(asset("note.json").type === "application/json" && await asset("note.json").text() === '"ok"');
    require(await asset("duplicate.json").text() === '"ok"');
    require(asset("empty.bin").size === 0 && asset("empty.bin").type === "application/octet-stream");
    require(asset("theme.css").type === "text/css" && asset("lib.wasm").type === "application/wasm");
    await WebAssembly.compileStreaming(new Response(asset("lib.wasm")));
    release("note.json");
    for (const name of ["note.json", "../lib.wasm", "/theme.css", "LIB.wasm", "https://example.invalid/"]) {
        let missing = false;
        try { asset(name); } catch { missing = true; }
        require(missing);
    }
    root.textContent = viewId;
    // The test observer and the shell use separate queues. Have the observer
    // acknowledge disposal while it can still identify the sending window.
    const dispose = () => new Promise(resolve => {
        const {port1, port2} = new MessageChannel();
        port1.onmessage = () => { port1.close(); resolve(); };
        parent.postMessage({viewId, value:signal.aborted ? "disposed" : "too early"}, "*", [port2]);
    });
    if (viewId === "example.cancel") {
        const reply = await services.open('{"operation":"rpc.profile"}').first;
        report(reply.kind);
        return {dispose};
    }
    if (viewId === "example.neighbor") {
        require(!draft);
        return {dispose, resume:() => report("neighbor")};
    }
    const events = [];
    draft(() => events.join("|"), text => events.push(text));
    let invalid = 0;
    for (const body of ["", "🙂".repeat(262145)]) {
        try { services.open(body); } catch { invalid++; }
    }
    require(invalid === 2);
    const stream = services.open('{"operation":"rpc.watch"}');
    const first = await stream.first;
    require(first.kind === "item" && first.body === '"one"');
    const second = await stream.advance();
    require(second.kind === "item" && second.body === '"two"');
    stream.cancel();
    const stop = new AbortController();
    const pending = services.open('{"operation":"rpc.provider"}', stop.signal);
    stop.abort();
    require((await pending.first).kind === "failed");
    const upload = services.open('{"operation":"rpc.content.write"}');
    require((await upload.first).kind === "item");
    require((await upload.supply("YQ==")).kind === "value");
    const maximum = services.open('"' + "x".repeat(1048574) + '"');
    require((await maximum.first).kind === "end");
    return {
        theme:name => events.push(name),
        async present() {
            await new Promise(resolve => setTimeout(resolve, 10));
            events.push("present");
        },
        resume:({width, height}) => {
            require(width === 300 && height === 200);
            events.push("resume");
        },
        suspend:() => events.push("suspend"),
        prepareLink({name}, cancel) {
            cancel.addEventListener("abort", () => events.push("abort:" + name), {once:true});
            return () => { events.push("accept:" + name); return true; };
        },
        dispose
    };
}

const entry = "app/start.mjs";
const root = document.createElement("main");
root.id = "sunder";
document.body.append(root);
const events = [];
const all = [];
function create(x = 0, source = "export " + mount.toString()) {
    const surface = shell.create();
    all.push(surface);
    const frame = surface.frame;
    addEventListener("message", event => {
        if (event.origin === "null" && event.source && event.source === frame.contentWindow) {
            events.push(event.data.viewId + ":" + event.data.value);
            event.ports[0]?.postMessage("observed");
            event.ports[0]?.close();
        }
    });
    shell.place(surface, x, 0, 300, 200);
    const bytes = text => new TextEncoder().encode(text);
    shell.add(surface, entry, bytes(source));
    const note = bytes('"ok"');
    shell.add(surface, "note.json", note);
    shell.add(surface, "duplicate.json", note);
    shell.add(surface, "empty.bin", bytes(""));
    shell.add(surface, "theme.css", bytes("body {}"));
    shell.add(surface, "lib.wasm", Uint8Array.of(0, 97, 115, 109, 1, 0, 0, 0));
    return surface;
}

let step = "initialization";
const check = ok => { if (!ok) throw new Error(step); };
const frame = () => new Promise(requestAnimationFrame);
async function until(test) {
    for (let count = 0; count < 120 && !test(); ++count) await frame();
    check(test());
}

// Only this fixture accepts test commands from the parent. The real document
// service port carries responses, so a leaked destination fails the check.
function settings({services, signal, viewId}) {
    let active;
    window.addEventListener("message", async ({source, data}) => {
        if (source !== parent) return;
        if (data === "stop") return active.cancel();
        const request = services.open(JSON.stringify(data));
        if (data.operation === "callbacks.launch") active = request;
        if (data.arguments?.parameters?.cancelImmediately) request.cancel();
        const reply = await request.first;
        parent.postMessage({viewId, value:[data.operation, reply.kind, reply.body].join(":")}, "*");
    }, {signal});
    return {dispose() {}};
}

async function checkSignIn() {
    const source = "export " + settings.toString().replace("function settings(", "function mount(");
    const callbackSessionId = "0123456789abcdef0123456789abcdef";
    const launchUri = "sunder-callback:" + callbackSessionId;
    const ticket = JSON.stringify({packageId:"example", state:0, callbackSessionId, launchUri});
    const uri = "https://login.example.test/account?state=private";
    const destination = (site = uri, expires = Date.now() + 30000) => JSON.stringify({uri:site, expires});
    const dialog = () => document.querySelector("dialog[open]");
    const open = async desktop => {
        const s = create(0, source);
        await shell.show(s, "example.settings", entry, "dark", false, desktop);
        shell.reveal(s);
        await until(() => s.interactive);
        return s;
    };
    async function submit(s, name, args, denied = false) {
        const request = {operation:"callbacks." + name, scope:null, arguments:args};
        const id = s.last + 1;
        s.frame.contentWindow.postMessage(request, "*");
        check(await shell.wait(s) === `${id}:submit:${denied ? "{}" : JSON.stringify(request)}`);
        return id;
    }
    step = "paired launch refusal";
    const paired = await open(false);
    shell.reply(paired, await submit(paired, "launch", {launchUri}), "launch", destination());
    await until(() => events.includes("example.settings:callbacks.launch:failed:"));
    check(!dialog());
    await shell.close(paired);
    step = "unsolicited sign-in";
    const s = await open(true);
    const args = {callbackHandlerId:"test", parameters:null};
    shell.reply(s, await submit(s, "start", args, true), "failed", "");
    shell.reply(s, await submit(s, "launch", {launchUri}, true), "launch", destination());
    check(!dialog());
    // Simulate transient activation at admission only. A programmatic click
    // still cannot approve a launch, even with this hint.
    Object.defineProperty(navigator, "userActivation", {configurable:true, value:{isActive:true}});
    async function begin() {
        s.frame.focus();
        const start = await submit(s, "start", args);
        shell.reply(s, start, "value", ticket);
        return {start, launch:await submit(s, "launch", {launchUri})};
    }
    try {
        step = "start cancelled with its ticket in transit";
        s.frame.focus();
        const abandoned = await submit(s, "start", {...args, parameters:{cancelImmediately:"yes"}});
        shell.reply(s, abandoned, "value", ticket);
        check(await shell.wait(s) === `${abandoned}:cancel:` && !s.signIn && !s.calls.size);
        step = "unsafe or expired destination";
        for (const body of [destination("http://insecure.example.test"), destination("file:///private"),
            destination("https://user@login.example.test"), destination(uri + "#fragment"),
            destination("http://127.1"), destination(uri, Date.now() - 1), "{}"]) {
            const {start, launch} = await begin();
            shell.reply(s, launch, "launch", body);
            check(!dialog() && shell.next(s) === `${start}:cancel:`);
        }
        step = "parked before launch reply";
        const pending = await begin();
        shell.drawer(s, true, 1, true);
        shell.drawer(s, true, 0, false);
        await until(() => s.interactive);
        s.frame.focus();
        shell.reply(s, pending.launch, "launch", destination());
        check(!dialog() && shell.next(s) === `${pending.start}:cancel:`);
        for (const action of ["cancel", "stop", "blur", "hidden", "synthetic", "close"]) {
            step = "sign-in confirmation: " + action;
            const {start, launch} = await begin();
            shell.reply(s, launch, "launch", destination());
            const modal = dialog();
            check(modal && modal.querySelector("bdi").textContent === "https://login.example.test" &&
                modal.querySelector("strong").textContent === "example" && !modal.outerHTML.includes("private") &&
                modal.querySelector("button") === document.activeElement);
            if (action === "close") {
                await shell.close(s);
                check(!dialog());
                break;
            }
            if (action === "cancel") {
                const cancel = await submit(s, "cancel", {callbackSessionId});
                shell.reply(s, cancel, "value", "true");
            } else {
                if (action === "stop") s.frame.contentWindow.postMessage("stop", "*");
                if (action === "blur") window.dispatchEvent(new Event("blur"));
                if (action === "hidden") {
                    shell.cover(s, 0, 0, 0, 0, false, false, true);
                    shell.cover(s, 0, 0, 0, 0, false, false, false);
                    await until(() => s.interactive);
                }
                if (action === "synthetic") modal.querySelector("button:last-child").click();
                await until(() => !dialog());
                check(shell.next(s) === `${start}:cancel:`);
                if (action === "stop") check(shell.next(s) === `${launch}:cancel:`);
            }
            shell.reply(s, launch, "launch", destination());
            check(!dialog() && !s.calls.size && !shell.next(s));
        }
        check(!events.some(value => value.includes("private") || value.includes("callbacks.launch:value")));
    } finally { delete navigator.userActivation; }
}

try {
    step = "shell styles";
    const sheet = document.createElement("link");
    sheet.rel = "stylesheet";
    sheet.href = "/shell.css";
    document.head.append(sheet);
    await until(() => sheet.sheet);
    step = "service credit";
    const a = create();
    const started = shell.show(a, "example.main", entry, "dark", true);
    check(await shell.wait(a) === '1:submit:{"operation":"rpc.watch"}');
    shell.reply(a, 1, "item", '"one"');
    check(await shell.wait(a) === "1:advance:");
    shell.reply(a, 1, "item", '"two"');
    check(await shell.wait(a) === "1:cancel:");
    step = "call cancellation and upload";
    check(await shell.wait(a) === '2:submit:{"operation":"rpc.provider"}');
    check(await shell.wait(a) === "2:cancel:");
    shell.reply(a, 2, "value", '"late"');
    check(await shell.wait(a) === '3:submit:{"operation":"rpc.content.write"}');
    shell.reply(a, 3, "item", "1");
    check(await shell.wait(a) === "3:supply:YQ==");
    shell.reply(a, 3, "value", "true");
    step = "maximum service body";
    check(await shell.wait(a) === '4:submit:"' + "x".repeat(1048574) + '"');
    shell.reply(a, 4, "end", "");
    await started;
    check(!a.calls.size && !a.queued && !a.interactive && a.drafts && !a.frame.contentDocument);
    step = "independent surfaces";
    const b = create(310);
    await shell.show(b, "example.neighbor", entry, "dark", false, true);
    step = "independent channels";
    check(!b.drafts && b.last === 0 && !b.frame.contentDocument);
    shell.restoreDraft(a, {value:"draft", deadline:performance.now() + 10000, events:new AbortController()});
    shell.changeTheme(a, true);
    shell.reveal(a);
    shell.reveal(b);
    step = "tooltip overlapping adjacent panes during input admission";
    let dismissals = 0;
    shell.onDismissTip(() => ++dismissals);
    shell.watchTip(true);
    shell.toolTipBounds(270, 20, 100, 30);
    check(getComputedStyle(a.guard.element).maskPosition.endsWith("270px 20px"));
    check(getComputedStyle(b.guard.element).maskPosition.endsWith("-40px 20px"));
    check(document.elementFromPoint(330, 25) === b.guard.element);
    step = "main input";
    await until(() => a.interactive);
    step = "neighbor input";
    await until(() => b.interactive);
    step = "neighbor resume";
    await until(() => events.includes("example.neighbor:neighbor"));
    step = "tooltip leaves the live frame interactive";
    check(getComputedStyle(b.frame).maskComposite.startsWith("exclude"));
    check(getComputedStyle(b.frame).maskPosition.endsWith("-40px 20px"));
    check(document.elementFromPoint(330, 25) === b.frame);
    step = "only the current hover can be dismissed once";
    const previous = a.tip;
    const notify = (surface, tip) => surface.port.onmessage({data:{tip}});
    shell.watchTip(true);
    notify(a, previous);
    notify(a, b.tip);
    check(!dismissals);
    notify(a, a.tip);
    notify(b, b.tip);
    check(dismissals === 1);
    shell.toolTipBounds(0, 0, 0, 0);
    check(getComputedStyle(b.frame).maskImage === "none" && a.interactive && b.interactive);
    step = "suspension and navigation";
    shell.watchTip(true);
    const suspended = a.tip;
    shell.cover(a, 0, 0, 0, 0, false, false, true);
    check(!a.interactive && b.interactive && !shell.holdDraft(a));
    notify(a, suspended);
    check(dismissals === 1);
    check(shell.viewCommand(a, 1, "prepare", '{"name":"first"}'));
    check(await shell.wait(a) === "view:1:yes:prepare");
    check(shell.viewCommand(a, 1, "abort", ""));
    check(shell.viewCommand(a, 2, "prepare", '{"name":"second"}'));
    check(await shell.wait(a) === "view:2:yes:prepare");
    shell.cover(a, 0, 0, 0, 0, false, false, false);
    await until(() => a.interactive);
    notify(a, suspended);
    check(a.tip !== suspended && dismissals === 1);
    shell.watchTip(false);
    notify(a, a.tip);
    check(dismissals === 1);
    check(shell.viewCommand(a, 2, "present", ""));
    check(await shell.wait(a) === "view:2:yes:present");
    const handoff = shell.holdDraft(a);
    await shell.close(a);
    check(handoff.value === "draft|light|present|resume|suspend|abort:first|resume|accept:second");
    shell.dropDraft(handoff);
    check(!a.frame.isConnected && b.interactive);
    step = "retirement before delivery";
    const early = create();
    const pending = shell.show(early, "example.early", entry, "dark").then(() => true, () => false);
    await shell.close(early);
    check(!await pending && !early.sent && !early.rows.length && !early.frame.isConnected);
    step = "retirement during mount";
    const c = create();
    const opening = shell.show(c, "example.cancel", entry, "dark").then(() => true, () => false);
    check(await shell.wait(c) === '1:submit:{"operation":"rpc.profile"}');
    await shell.close(c);
    check(!await opening && !c.ready && !c.calls.size && !c.frame.isConnected);
    await until(() => events.includes("example.cancel:failed") && events.includes("example.cancel:disposed"));
    step = "bounded disposal";
    for (const method of ["throw new Error('private')", "return new Promise(() => {})"]) {
        const retiring = create(0, `export function mount(){return {async dispose(){${method}}}}`);
        await shell.show(retiring, "example.retiring", entry, "dark");
        await shell.close(retiring);
        check(!retiring.frame.isConnected && !retiring.interactive && b.interactive);
    }
    step = "rejected entries";
    for (const [file, code] of [
        ["missing.mjs", ""], ["note.json", ""], [entry, ""], [entry, "export const x = 1"],
        [entry, "export function mount(){return {}}"], [entry, "export function mount(){throw new Error('private')}"]
    ]) {
        const bad = create(0, code);
        check(!await shell.show(bad, "example.bad", file, "dark").then(() => true, () => false));
        await shell.close(bad);
        check(!bad.frame.isConnected && !bad.ready);
    }
    step = "unexpected document navigation";
    b.frame.src = "/presentation.html";
    await until(() => b.closed && !b.frame.isConnected);
    step = "single retirement";
    check(events.filter(item => item === "example.main:disposed").length === 1);
    await checkSignIn();
    step = "pass";
} finally {
    await Promise.all(all.map(shell.close));
    await fetch(location.pathname, {method:"POST", headers:{"X-Check":step}});
}
