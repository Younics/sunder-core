// Exercise the generated application without providing any Host services.
let step = "start";
async function exercise(view, theme, width, expected) {
    step = `${view} ${expected}`;
    const frame = document.createElement("iframe");
    frame.sandbox = "allow-scripts";
    frame.width = width;
    frame.height = 624;
    frame.src = "/package/index.html";
    const { port1, port2 } = new MessageChannel();
    try {
        const loaded = new Promise(resolve => { frame.onload = resolve; });
        document.body.appendChild(frame);
        await loaded;
        if (frame.contentDocument !== null) throw new Error("Expected an opaque origin");
        function receive() {
            return new Promise(resolve => { port1.onmessage = e => resolve(e.data.status); });
        }
        let next = receive();
        frame.contentWindow.postMessage({ protocol: "browser-bridge.v1", viewId: `example.presentation.${view}`, theme },
            "*", [port2]);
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
    step = "pass";
} finally {
    await fetch(location.pathname, { method: "POST", headers: { "X-Check": step } });
}
