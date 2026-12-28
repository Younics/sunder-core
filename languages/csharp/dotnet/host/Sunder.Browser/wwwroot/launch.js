import { dotnet } from "/_framework/dotnet.js";
import * as profiles from "/profiles.js";
import * as surface from "/surface.js";

export async function start(origin, takeInvitation) {
    if (!isSecureContext || !crypto.subtle || !indexedDB || !window.BroadcastChannel) throw new Error();
    const runtime = await dotnet.withEnvironmentVariable("SUNDER_COMPANION_ORIGIN", origin).create();
    runtime.setModuleImports("profiles", profiles);
    runtime.setModuleImports("surface", surface);
    runtime.setModuleImports("launch", {
        takeInvitation,
        origin: () => origin,
        ready() {
            document.getElementById("status").remove();
            // Keep the edge outside the Avalonia input root. Its parent takes
            // pointer capture from descendants, including non-canvas controls.
            surface.installDrawerEdge((dx, released) => shell.DragDrawer(dx, released));
            const motion = matchMedia("(prefers-reduced-motion: reduce)");
            const applyMotion = () => shell.ReduceMotion(motion.matches);
            applyMotion();
            motion.addEventListener("change", applyMotion);
            navigator.serviceWorker?.register("/worker.js", { scope: "/", updateViaCache: "none" })
                .catch(() => { /* The connected shell can run without installation support. */ });
        }
    });
    const config = runtime.getConfig();
    const exports = await runtime.getAssemblyExports(config.mainAssemblyName);
    const shell = exports.Sunder.Browser.BrowserApp;
    const stopWatching = profiles.watch(id => shell.ProfileRemoved(id));
    addEventListener("offline", () => void shell.Suspend());
    document.addEventListener("freeze", () => void shell.Suspend());
    addEventListener("pagehide", () => { stopWatching(); void shell.Suspend(); }, { once: true });
    addEventListener("pageshow", event => { if (event.persisted) location.reload(); });
    await runtime.runMain(config.mainAssemblyName, []);
}
