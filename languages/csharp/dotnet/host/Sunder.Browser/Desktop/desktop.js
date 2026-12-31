// Shipped inside the Supervisor only. A reload has no authority of its own.
(() => {
    const origin = location.origin;
    const valid = isSecureContext && top === window && !opener && location.port &&
        origin === `http://127.0.0.1:${location.port}` &&
        location.href === origin + "/" + location.hash &&
        /^#desktop-v1\.[0-9a-f]{32}\.[0-9a-f]{32}\.[0-9a-f]{64}\.[0-9a-f]{64}$/.test(location.hash);
    let launch = valid ? location.href : "";
    const strip = () => history.replaceState(null, "", "/");
    strip();
    const clear = () => { launch = ""; };
    const expiry = setTimeout(clear, 120000);
    addEventListener("hashchange", strip);
    addEventListener("pagehide", clear);
    addEventListener("DOMContentLoaded", async () => {
        try {
            if (!launch || navigator.serviceWorker?.controller) throw new Error();
            const { start } = await import("/launch.js");
            await start(origin, () => {
                if (!launch || navigator.serviceWorker?.controller) throw new Error();
                const value = launch;
                clear();
                clearTimeout(expiry);
                return value;
            }, true);
        } catch {
            clear();
            document.querySelector("#status p").textContent = "Open this workspace again from Sunder Desktop.";
        }
    }, { once: true });
})();
