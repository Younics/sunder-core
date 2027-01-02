import { dotnet } from "/_framework/dotnet.js";
import * as profiles from "/profiles.js";
import * as surface from "/surface.js";
import { scan, stopScan } from "/scanner.js";

export async function start(origin, takeInvitation, desktop = false) {
    if (!isSecureContext || !crypto.subtle || (!desktop && (!indexedDB || !window.BroadcastChannel))) throw new Error();
    const runtime = await (desktop ? dotnet : dotnet.withEnvironmentVariable("SUNDER_COMPANION_ORIGIN", origin)).create();
    runtime.setModuleImports("profiles", profiles);
    runtime.setModuleImports("surface", surface);
    const chooserActive = () => !document.hidden;
    const online = () => navigator.onLine;
    let pending;
    runtime.setModuleImports("launch", {
        takeInvitation,
        chooserActive,
        online,
        requestWorkspace() {
            if (navigator.userActivation?.isActive) location.assign("sunder://workspace/open");
        },
        setLightTheme(light) {
            document.documentElement.classList.toggle("light", light);
            document.querySelector('meta[name="theme-color"]').content = light ? "#ededec" : "#19191c";
        },
        scan: () => scan(bytes => shell.ReadFrame(bytes)),
        stopScan,
        origin: () => origin,
        desktopPort: () => desktop ? Number(location.port) : 0,
        workspaceOpened: connected => performance.mark(connected ? "sunder.workspace.connected" : "sunder.workspace.unavailable"),
        openHub(url) {
            if (!/^https:\/\/hub\.sunderapp\.io\/remote(?:\?purpose=device&challenge=[a-f0-9]{64})?$/.test(url))
                throw new Error("Invalid Hub address.");
            window.open(url, "_blank", "noopener,noreferrer");
        },
        waitForHub(digest) {
            if (pending || !/^[a-f0-9]{64}$/.test(digest)) throw new Error("Invalid sign-in.");
            const channel = new BroadcastChannel("sunder-hub:" + digest);
            const prefix = "#hub-v1." + digest + ".";
            return new Promise(resolve => {
                pending = { digest, channel, resolve };
                channel.onmessage = event => {
                    if (pending?.channel !== channel || event.origin !== origin || typeof event.data !== "string" ||
                        !event.data.startsWith(prefix) || !/^[a-f0-9]{64}$/.test(event.data.slice(prefix.length))) return;
                    channel.postMessage("received");
                    channel.close();
                    pending = undefined;
                    resolve(event.data);
                };
                window.open("https://hub.sunderapp.io/remote?purpose=device&challenge=" + digest, "_blank", "noopener,noreferrer");
            });
        },
        stopHub(digest) {
            if (pending?.digest !== digest) return;
            pending.channel.close();
            pending.resolve("");
            pending = undefined;
        },
        ready() {
            document.getElementById("status").remove();
            // Keep the edge outside the Avalonia input root. Its parent takes
            // pointer capture from descendants, including non-canvas controls.
            surface.installDrawerEdge((dx, released) => shell.DragDrawer(dx, released));
            surface.onDismissTip(() => shell.DismissTip());
            const motion = matchMedia("(prefers-reduced-motion: reduce)");
            const applyMotion = () => shell.ReduceMotion(motion.matches);
            applyMotion();
            motion.addEventListener("change", applyMotion);
            if (!desktop) navigator.serviceWorker?.register("/worker.js", { scope: "/", updateViaCache: "none" })
                .catch(() => { /* The connected shell can run without installation support. */ });
        }
    });
    const config = runtime.getConfig();
    const exports = await runtime.getAssemblyExports(config.mainAssemblyName);
    const shell = exports.Sunder.Browser.BrowserApp;
    const stopWatching = desktop ? () => {} : profiles.watch(id => shell.ProfileRemoved(id));
    const refreshChooser = () => shell.SetChooserActive(chooserActive());
    document.addEventListener("visibilitychange", refreshChooser);
    document.addEventListener("resume", refreshChooser);
    const networkChanged = () => void shell.NetworkChanged(online());
    addEventListener("online", networkChanged);
    addEventListener("offline", networkChanged);
    document.addEventListener("freeze", () => void shell.Suspend());
    addEventListener("pagehide", () => { stopWatching(); void shell.Suspend(); }, { once: true });
    addEventListener("pageshow", event => { if (event.persisted) location.reload(); });
    await runtime.runMain(config.mainAssemblyName, []);
}
