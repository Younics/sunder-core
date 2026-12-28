// The companion bootstrap asks for limits even when the view uses no services.
const profile = JSON.stringify({
    effectiveProfileHash: "0".repeat(64), maximumRpcValueBytes: 65536, maximumValueDepth: 32,
    maximumValueNodes: 1000, maximumObjectMembers: 128, maximumInlineDecodedBytes: 0,
    maximumContentReferenceBytes: 0,
});
let step = "start";
async function exercise(view, theme, width, expected, rows) {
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
        frame.contentWindow.postMessage({ protocol: "browser-bridge.v1", viewId: `example.presentation.${view}`, theme, rows },
            "*", [port2]);
        if (rows) {
            const { call, action, body } = await next;
            if (action !== "submit" || JSON.parse(body).operation !== "rpc.profile") throw new Error();
            next = receive();
            port1.postMessage({ call, kind: "value", body: profile });
            if (expected === "ready") {
                for (const decision of ["cancel", "select"]) {
                    step = `picker ${decision} cleanup`;
                    if (await next !== "input removed") throw new Error();
                    next = receive();
                }
                step = "picker read";
            }
        }
        if (expected !== "closed") {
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
    await exercise("home", "dark", 360, "closed"); // Close while the runtime is loading.
    await exercise("home", "dark", 360, "ready");
    await exercise("other", "light", 1040, "ready");
    await exercise("settings", "dark", 360, "ready");
    await exercise("unknown", "dark", 360, "unavailable");
    step = "transfer picker assets";
    const paths = await (await fetch("/paths.json")).json();
    const rows = await Promise.all(paths.map(async path => [
        path.slice("/package/".length), new Uint8Array(await (await fetch(path)).arrayBuffer()),
    ]));
    await exercise("picker", "dark", 360, "ready", rows);
    const missing = rows.filter(([path]) => path !== "_content/Avalonia.Browser/storage.js");
    await exercise("picker", "dark", 360, "unavailable", missing);
    step = "pass";
} finally {
    await fetch(location.pathname, { method: "POST", headers: { "X-Check": step } });
}
