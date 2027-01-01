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

    step = "asset connection and durability";
    const asset = new Uint8Array([3, 4, 5]);
    const digest = await profiles.hashAsset(asset);
    const read = metadata => profiles.readAsset(metadata, digest, asset.length);
    const save = metadata => profiles.saveAsset(metadata, digest, asset, 2, 6);
    const transactions = [];
    const start = IDBDatabase.prototype.transaction;
    IDBDatabase.prototype.transaction = function (stores, mode, options) {
        transactions.push({ db: this, stores, durability: options?.durability });
        return start.call(this, stores, mode, options);
    };
    try {
        await Promise.all([save(first), save(other)]);
        expect((await read(first)).bytes.join() === asset.join());
        expect(!(await profiles.readAsset(first, digest, asset.length + 1)).bytes);
        expect(transactions.length === 4 && transactions.every(t => t.db === transactions[0].db));
        expect(transactions.slice(0, 2).every(t => t.durability === "relaxed" && t.stores.includes("assets")));
        await profiles.setLocal(first, true);
        profiles.clear(await profiles.open(first));
        expect(transactions.length === 6);
        expect(transactions.slice(4).every(t => t.durability === "strict" && t.db !== transactions[0].db));

        step = "bounded asset groups";
        const module = new Uint8Array(65536);
        module[2] = 51;
        const moduleId = await profiles.hashAsset(module);
        await profiles.saveAsset(first, moduleId, module, 2, asset.length + module.length);
        const group = metadata => profiles.readAssets(metadata, [digest, moduleId, "f".repeat(64)],
            new Int32Array([asset.length, module.length, 20]));
        const count = transactions.length;
        const hits = await group(first);
        expect(transactions.length === count + 1 && transactions.at(-1).durability === "relaxed");
        expect(hits[digest].join() === asset.join() && !hits["f".repeat(64)] && !hits["blob:" + digest]);
        const blob = hits["blob:" + moduleId];
        expect(blob instanceof Blob && await profiles.hashAsset(hits[moduleId]) === moduleId);
        hits[moduleId].fill(0);
        expect(await profiles.hashAsset(await blob.arrayBuffer()) === moduleId);
        expect(!(await group(other))[moduleId]);
        expect(!(await profiles.readAssets(first, [moduleId], [module.length - 1]))[moduleId]);
        await fails(() => profiles.readAssets(first, [moduleId, digest], [8388608, 1]));
        await fails(() => profiles.readAssets(first, [digest], [33554433]));
        await fails(() => profiles.readAssets(first, Array(33).fill(digest), Array(33).fill(1)));
        await fails(() => profiles.readAssets(first, [digest], []));
        await fails(() => profiles.readAssets(first, ["__proto__"], [0]));
        expect(!(await profiles.readAssets(first, [digest], [33554432]))[digest]);

        step = "cancel while reading cached blobs";
        const stop = profiles.beginAssetRead();
        const arrayBuffer = Blob.prototype.arrayBuffer;
        let started = 0, finished = 0;
        try {
            Blob.prototype.arrayBuffer = async function () {
                ++started;
                const bytes = await arrayBuffer.call(this);
                profiles.cancelAssetRead(stop);
                ++finished;
                return bytes;
            };
            await fails(() => profiles.readAssets(first, [digest, moduleId], [asset.length, module.length], stop));
            expect(started === 2 && finished === started);
            await fails(() => profiles.readAssets(first, [digest], [asset.length], stop));
            expect(started === 2);
        } finally { Blob.prototype.arrayBuffer = arrayBuffer; }
        expect((await group(first))[moduleId][2] === 51);

        step = "asset handle retirement";
        window.dispatchEvent(new Event("pagehide"));
        expect((await read(first)).bytes.join() === asset.join());
        expect(transactions.at(-1).db !== transactions[0].db);
        step = "forget during a group of reads";
        const digests = [];
        for (let i = 0; i < 5; ++i) {
            const file = new Uint8Array([i]);
            digests.push(await profiles.hashAsset(file));
            await profiles.saveAsset(first, digests[i], file, 8, 131072);
        }
        const reading = profiles.beginAssetRead();
        const device = JSON.parse(first).profile.deviceId;
        let notify, release;
        const pending = new Promise(resolve => { notify = resolve; });
        const removed = new Promise(resolve => { release = resolve; });
        const unwatch = profiles.watch(id => {
            if (id !== device) return;
            profiles.cancelAssetRead(reading);
            release();
        });
        started = finished = 0;
        try {
            Blob.prototype.arrayBuffer = async function () {
                if (++started === 4) notify();
                await removed;
                const result = await arrayBuffer.call(this);
                ++finished;
                return result;
            };
            const group = profiles.readAssets(first, digests, digests.map(() => 1), reading);
            await pending;
            await profiles.forget(first);
            expect(transactions.at(-1).durability === "strict" && transactions.at(-1).stores.includes("keys"));
            await fails(() => group);
            expect(reading.signal.aborted && started === 4 && finished === 4);
        } finally {
            release();
            unwatch();
            Blob.prototype.arrayBuffer = arrayBuffer;
        }
    } finally { IDBDatabase.prototype.transaction = start; }

    step = "compare and forget";
    expect(await envelope(first) === undefined);
    await fails(() => profiles.open(first));
    const replacement = JSON.parse(first);
    replacement.profile.deviceId = crypto.randomUUID();
    const current = JSON.stringify(replacement);
    await profiles.stage(current, seed(), 2);
    await fails(() => profiles.forget(first));
    await fails(() => profiles.open(first));
    await fails(() => read(first));
    await fails(() => profiles.readAssets(first, [digest], [asset.length]));
    await fails(() => save(first));
    expect(!(await read(current)).bytes);
    expect((await read(other)).bytes.join() === asset.join());
    step = "asset eviction stays within the pairing";
    const large = new Uint8Array(5);
    const largeDigest = await profiles.hashAsset(large);
    await save(current);
    await profiles.saveAsset(current, largeDigest, large, 2, 6);
    expect(!(await read(current)).bytes);
    expect((await profiles.readAsset(current, largeDigest, 5)).bytes.length === 5);
    expect((await read(other)).bytes.join() === asset.join());
    profiles.clear(await profiles.open(current));
    profiles.clear(await profiles.open(other));
    await profiles.forget(current);
    await profiles.forget(other);
    expect(await profiles.list(2) === "[]");
    step = "storage deletion and reopen";
    await new Promise((resolve, reject) => {
        const request = indexedDB.deleteDatabase("sunder.companions.v1");
        request.onsuccess = resolve;
        request.onblocked = request.onerror = reject;
    });
    await profiles.stage(current, seed(), 2);
    expect(!(await read(current)).bytes);
    await save(current);
    expect((await read(current)).bytes.join() === asset.join());
    await profiles.forget(current);
    step = "local workspace is independent of device pairing";
    const workspace = JSON.parse(make("This device", "e"));
    workspace.profile.deviceId = "00000000-0000-0000-0000-000000000000";
    const local = JSON.stringify(workspace);
    const temporary = seed();
    const saved = temporary.slice();
    await profiles.saveWorkspace(local, temporary);
    expect(temporary.every(value => !value));
    const resume = await profiles.loadWorkspace();
    expect(resume.metadata === local && resume.seed.join() === saved.join());
    profiles.clear(resume);
    await fails(() => profiles.stage(local, seed(), 2));
    await save(local);
    expect(await profiles.list(2) === "[]");
    step = "separate direct and synced enrollments on the same Host";
    const direct = JSON.parse(make("Direct", "a"));
    direct.profile.direct = "192.168.10.2,100.64.10.2";
    const paired = JSON.stringify(direct);
    const synced = JSON.parse(make("Synced", "d"));
    synced.profile.host = direct.profile.host;
    synced.profile.linkId = crypto.randomUUID();
    const linked = JSON.stringify(synced);
    await profiles.stage(paired, seed(), 2);
    await profiles.stageSynced(await profiles.list(2), JSON.stringify([linked]), seed(), 2);
    expect(JSON.parse(await profiles.list(2)).length === 2);
    await save(paired);
    expect(!(await read(linked)).bytes);
    const pair = metadata => profiles.readAssets(metadata, [digest, largeDigest], [asset.length, large.length]);
    await profiles.saveAsset(linked, largeDigest, large, 2, 6);
    expect(!(await pair(paired))[largeDigest] && (await pair(linked))[largeDigest].length === large.length);
    await profiles.forget(linked);
    await fails(() => pair(linked));
    expect((await read(paired)).bytes.join() === asset.join());
    await profiles.forget(paired);
    expect(await profiles.list(2) === "[]");
    expect((await read(local)).bytes.join() === asset.join());
    const next = JSON.stringify({ ...workspace, deviceFingerprint: "f".repeat(64) });
    await profiles.saveWorkspace(next, seed());
    await fails(() => read(local));
    await fails(() => pair(local));
    expect(!Object.keys(await pair(next)).length);
    await fails(() => save(local));

    step = "Hub device exchange omits ambient credentials";
    const network = window.fetch;
    const exchanges = [];
    window.fetch = async (url, options) => {
        exchanges.push(new URL(url).pathname);
        expect(options.method === "POST" && options.credentials === "omit" && options.cache === "no-store" &&
            options.redirect === "error" && options.referrerPolicy === "no-referrer" && options.mode === "cors");
        const reply = Response.json({ hosts: [] });
        return { url, body: reply.body, headers: reply.headers, status: reply.status };
    };
    try {
        const body = new Uint8Array(8192).fill(1);
        await profiles.connectHub(body);
        expect(body.every(b => b === 0));
        await fails(() => profiles.connectHub(new Uint8Array(body.length + 1)));
        expect(exchanges.join() === "/api/v1/remote/connect");
    } finally { window.fetch = network; }
    step = "pass";
} finally {
    await fetch(location.pathname, { method: "POST", headers: { "X-Check": step } });
}
