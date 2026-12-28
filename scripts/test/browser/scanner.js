import { scan, stopScan } from "/scanner.js";

// Synthetic video only. Never request a system camera or show a real invitation.
let step = "setup";
const expect = value => { if (!value) throw new Error(step); };
const canvas = document.createElement("canvas");
canvas.width = 960;
canvas.height = 720;
const context = canvas.getContext("2d");
const dialog = () => document.querySelector("dialog[open]");
const paste = () => dialog().querySelector("button:last-child").click();
const until = async condition => {
    while (!condition()) await new Promise(resolve => requestAnimationFrame(resolve));
};
let track;
function camera() {
    const stream = canvas.captureStream(10);
    const [current] = stream.getTracks();
    track = current;
    function paint() {
        if (current.readyState === "ended") return;
        context.fillStyle = "white";
        context.fillRect(120, 0, 720, 720);
        context.fillStyle = "black";
        context.fillRect(120, 0, 8, 720);
        requestAnimationFrame(paint);
    }
    paint();
    return stream;
}

try {
    step = "permission denied";
    navigator.mediaDevices.getUserMedia = async () => { throw new Error("sensitive-marker"); };
    const denied = scan(() => "review");
    await until(() => dialog()?.querySelector("video").hidden);
    expect(!dialog().textContent.includes("sensitive-marker"));
    paste();
    expect(await denied === "paste" && !dialog());

    step = "permission granted after cancellation";
    const permission = Promise.withResolvers();
    navigator.mediaDevices.getUserMedia = () => permission.promise;
    const pending = scan(() => "review");
    expect(await scan(() => "review") === "cancel");
    dialog().querySelector("button").click();
    expect(await pending === "cancel" && !dialog());
    permission.resolve(camera());
    await until(() => track.readyState === "ended");
    expect(!dialog());

    step = "invalid code followed by valid frame";
    let constraints, count = 0, last;
    navigator.mediaDevices.getUserMedia = async options => { constraints = options; return camera(); };
    const result = await scan(bytes => {
        expect(bytes.length === 560 * 560 * 4 && bytes.at(-4) > 240);
        const left = bytes[560 * 280 * 4], top = bytes[280 * 4];
        expect(count === 0 ? left < 16 && top > 240 : left > 240 && top < 16);
        last = bytes;
        return ++count === 1 ? "invalid" : "review";
    });
    expect(constraints.audio === false && constraints.video.facingMode.ideal === "environment");
    expect(result === "review" && count === 2 && !last.some(Boolean));
    expect(!dialog() && track.readyState === "ended");

    step = "saved Host";
    const saved = scan(() => "saved");
    await until(() => dialog()?.querySelector("video").hidden);
    expect(track.readyState === "ended" && dialog().textContent.includes("already saved"));
    stopScan();
    expect(await saved === "cancel" && !dialog());

    step = "page hidden while camera unavailable";
    navigator.mediaDevices.getUserMedia = async () => { throw new Error(); };
    const fallback = scan(() => "");
    await until(() => dialog()?.querySelector("video").hidden);
    window.dispatchEvent(new PageTransitionEvent("pagehide"));
    expect(await fallback === "cancel" && !dialog());

    step = "page hidden";
    navigator.mediaDevices.getUserMedia = async () => camera();
    const leaving = scan(() => "");
    await until(() => dialog()?.querySelector("video").readyState >= 2);
    window.dispatchEvent(new PageTransitionEvent("pagehide"));
    expect(await leaving === "cancel" && !dialog() && track.readyState === "ended");
    step = "pass";
} finally {
    stopScan();
    await fetch(location.pathname, { method: "POST", headers: { "X-Check": step } });
}
