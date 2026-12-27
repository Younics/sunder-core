import * as profiles from "/profiles.js";

let step = "fresh storage";
const expect = value => { if (!value) throw new Error(); };
const fails = async operation => {
    try { await operation(); } catch { return; }
    throw new Error();
};
const make = (name, digit) => JSON.stringify({
    name,
    profile: { host: { id: crypto.randomUUID(), route: digit.repeat(32), fingerprint: digit.repeat(64) },
        deviceId: crypto.randomUUID() },
    deviceFingerprint: digit.repeat(64),
});
const seed = () => crypto.getRandomValues(new Uint8Array(32));
const keyOf = metadata => JSON.parse(metadata).profile.host.id;

async function envelope(metadata, replacement) {
    const db = await new Promise((resolve, reject) => {
        const request = indexedDB.open("sunder.companions.v1");
        request.onsuccess = () => resolve(request.result);
        request.onerror = reject;
    });
    try {
        return await new Promise((resolve, reject) => {
            const tx = db.transaction("keys", replacement ? "readwrite" : "readonly");
            const store = tx.objectStore("keys");
            const request = replacement ? store.put(replacement, keyOf(metadata)) : store.get(keyOf(metadata));
            tx.oncomplete = () => resolve(request.result);
            tx.onabort = reject;
        });
    } finally { db.close(); }
}

try {
    expect(location.hostname === "127.0.0.1" && await profiles.list(2) === "[]");
    const first = make("Studio", "a");
    const second = make("Office", "b");
    const bytes = seed();
    const reference = bytes.slice();
    step = "readback";
    await profiles.stage(first, bytes, 2);
    expect(bytes.every(value => value === 0));
    const opened = await profiles.open(first);
    expect(reference.every((value, index) => value === opened.seed[index]));
    profiles.clear(opened);
    expect(opened.seed.every(value => value === 0));
    const a = await envelope(first);
    expect(a.key.extractable === false && a.iv.byteLength === 12 && a.sealed.byteLength === 48);
    await fails(() => crypto.subtle.exportKey("raw", a.key));

    step = "duplicate and concurrent claims";
    await fails(() => profiles.stage(first, seed(), 2));
    const duplicate = make("Duplicate", "a");
    const rejected = seed();
    await fails(() => profiles.stage(duplicate, rejected, 2));
    expect(rejected.every(value => value === 0) && await envelope(duplicate) === undefined);
    const results = await Promise.allSettled([second, make("Other", "c")].map(m => profiles.stage(m, seed(), 2)));
    expect(results.filter(r => r.status === "fulfilled").length === 1);
    await fails(() => profiles.list(1));
    const records = JSON.parse(await profiles.list(2));
    expect(records.length === 2);
    const other = JSON.stringify(records.find(row => row.name !== "Studio"));
    step = "profile binding";
    const b = await envelope(other);
    await envelope(first, b);
    await fails(() => profiles.open(first));
    const damaged = structuredClone(a);
    new Uint8Array(damaged.sealed)[3] ^= 1;
    await envelope(first, damaged);
    await fails(() => profiles.open(first));
    await envelope(first, a);
    step = "rollback after key collision";
    // Force the second write to fail, after the public record was added.
    const collision = make("Lab", "d");
    await envelope(collision, a);
    await fails(() => profiles.stage(collision, seed(), 3));
    expect(await profiles.list(3) === JSON.stringify(records));

    step = "compare and forget";
    await profiles.forget(first);
    expect(await envelope(first) === undefined);
    await fails(() => profiles.open(first));
    const replacement = JSON.parse(first);
    replacement.profile.deviceId = crypto.randomUUID();
    const current = JSON.stringify(replacement);
    await profiles.stage(current, seed(), 2);
    await fails(() => profiles.forget(first));
    await fails(() => profiles.open(first));
    profiles.clear(await profiles.open(current));
    profiles.clear(await profiles.open(other));
    await profiles.forget(current);
    await profiles.forget(other);
    expect(await profiles.list(2) === "[]");
    step = "pass";
} finally {
    await fetch(location.pathname, { method: "POST", headers: { "X-Check": step } });
}
