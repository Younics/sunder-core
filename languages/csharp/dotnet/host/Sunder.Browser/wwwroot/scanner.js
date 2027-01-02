// Only the trusted shell can open the camera. A pending permission prompt
// can outlive its dialog; never attach that stream to a later scan.
let close, requesting = false;

export function stopScan() { close?.(); }

export async function scan(readFrame) {
    if (close || document.hidden || window !== top || !isSecureContext) return "cancel";
    const dialog = document.createElement("dialog");
    if (!dialog.showModal) throw new Error("Camera dialog unavailable.");
    dialog.className = "shell-dialog scanner";
    dialog.setAttribute("aria-labelledby", "scanner-title");
    dialog.innerHTML = `
        <h2 id="scanner-title">Scan QR code</h2>
        <p>On the other computer, open Devices → Remote access → Pair a device.</p>
        <video muted playsinline aria-label="Camera preview"></video>
        <p role="status">Allow camera access to scan on this device.</p>
        <footer><button type="button">Cancel</button><button type="button">Use pairing link</button></footer>`;
    const video = dialog.querySelector("video");
    const status = dialog.querySelector("[role=status]");
    const [cancel, paste] = dialog.querySelectorAll("button");
    const canvas = document.createElement("canvas");
    const side = canvas.width = canvas.height = 560;
    const context = canvas.getContext("2d", { willReadFrequently: true });
    const camera = new AbortController();
    const { signal } = camera;
    const lifetime = new AbortController();
    let timer, deadline, stream, turn = false;

    function release() {
        clearTimeout(timer);
        clearTimeout(deadline);
        camera.abort();
        stream?.getTracks().forEach(track => track.stop());
        video.srcObject = null;
        canvas.width = 0;
    }

    return new Promise(resolve => {
        function finish(action = "cancel") {
            if (close !== finish) return;
            close = undefined;
            lifetime.abort();
            release();
            dialog.close();
            dialog.remove();
            resolve(action);
        }
        function unavailable(message) {
            if (signal.aborted) return;
            release();
            video.hidden = true;
            status.textContent = message;
        }
        function frame() {
            if (signal.aborted) return;
            if (document.hidden) return finish();
            try {
                const w = video.videoWidth, h = video.videoHeight;
                const n = Math.min(w, h);
                if (n && video.readyState >= 2) {
                    // Some stationary codes confuse the finder pattern scan
                    // in one direction. Alternate axes without a second decode
                    // per frame or rotating the user's preview.
                    if (turn) context.setTransform(0, 1, -1, 0, side, 0);
                    else context.resetTransform();
                    turn = !turn;
                    context.drawImage(video, (w - n) / 2, (h - n) / 2, n, n, 0, 0, side, side);
                    const bytes = new Uint8Array(context.getImageData(0, 0, side, side).data.buffer);
                    let result;
                    try { result = readFrame(bytes); }
                    finally { bytes.fill(0); }
                    if (result === "review") return finish(result);
                    if (result === "saved") return unavailable("This Host is already saved. Choose it in Devices.");
                    if (result === "invalid") status.textContent = "Use a Sunder pairing code for this site.";
                }
                timer = setTimeout(frame, 200);
            } catch { unavailable("Couldn’t scan this code. Use a private pairing link instead."); }
        }
        async function start() {
            if (requesting || !navigator.mediaDevices?.getUserMedia || !context)
                return unavailable("Camera unavailable. Use a private pairing link instead.");
            requesting = true;
            try {
                stream = await navigator.mediaDevices.getUserMedia({
                    audio: false, video: { facingMode: { ideal: "environment" }, width: { ideal: 1280 } }
                });
            } catch {
                return unavailable("Check camera permissions or use a private pairing link.");
            } finally { requesting = false; }
            if (signal.aborted) return release();
            if (document.hidden) return finish();
            for (const track of stream.getTracks())
                track.addEventListener("ended", () => unavailable("Camera disconnected. Try again or use a pairing link."), { signal });
            video.muted = true;
            video.srcObject = stream;
            await video.play();
            if (signal.aborted) return;
            status.textContent = "Center the whole code in the camera preview.";
            frame();
        }
        close = finish;
        cancel.onclick = () => finish();
        paste.onclick = () => finish("paste");
        dialog.oncancel = event => { event.preventDefault(); finish(); };
        dialog.onclose = () => finish();
        document.body.append(dialog);
        dialog.showModal();
        document.addEventListener("visibilitychange", () => { if (document.hidden) finish(); }, { signal: lifetime.signal });
        window.addEventListener("pagehide", () => finish(), { signal: lifetime.signal });
        deadline = setTimeout(() => unavailable("Scan timed out. Request a fresh pairing code or link."), 90000);
        start().catch(() => unavailable("Camera unavailable. Use a private pairing link instead."));
    });
}
