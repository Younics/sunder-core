// No cached documents or offline sessions. A disconnected launch can only
// offer a clean return to the chooser, never repeat an invitation or mutation.
self.addEventListener("fetch", event => {
    if (event.request.mode !== "navigate" || event.request.method !== "GET") return;
    event.respondWith(fetch(event.request).catch(() => new Response(
        `<!doctype html><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <title>Sunder</title><script>history.replaceState(null,"","/")</script>
        <body style="background:#19191c;color:white;font:16px system-ui;padding:8vw">
        <h1>Sunder is offline</h1><p>Reconnect to load the browser app, or open Sunder Desktop on this device.</p>
        <a style="color:#f9b354" href="/">Try again</a>`,
        { status: 503, headers: {
            "Content-Type": "text/html; charset=utf-8", "Cache-Control": "no-store", "Referrer-Policy": "no-referrer",
            "Content-Security-Policy": "default-src 'none'; base-uri 'none'; frame-ancestors 'none'; style-src 'unsafe-inline'; script-src 'sha256-4yQlCA6sut83myo/n+J0YG9sdFWm5qA32W2S+0f011U='"
        } }
    )));
});
