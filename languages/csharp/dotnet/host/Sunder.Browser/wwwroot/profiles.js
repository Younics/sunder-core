// Only the trusted Browser shell runs at this origin. A non-extractable key
// protects stored bytes; code executing as this origin could still use the key.
const database = "sunder.companions.v1";
const invalid = () => new Error("Device storage unavailable.");

// Only local display preferences. Never copy an invitation, saved profile,
// credential, endpoint or package content into this store.
export function readLayout(device) {
    const text = localStorage.getItem(`sunder.layout.v1.${device}`);
    return text?.length <= 65536 ? text : null;
}

export function writeLayout(device, text) {
    const key = `sunder.layout.v1.${device}`;
    if (text === null) localStorage.removeItem(key);
    else localStorage.setItem(key, text);
}

function connect() {
    return new Promise((resolve, reject) => {
        const request = indexedDB.open(database, 2);
        let blocked = false;
        request.onblocked = () => { blocked = true; reject(invalid()); };
        request.onerror = () => reject(invalid());
        request.onupgradeneeded = event => {
            if (!event.oldVersion) {
                const hosts = request.result.createObjectStore("hosts", { keyPath: "id" });
                hosts.createIndex("device", "device", { unique: true });
                request.result.createObjectStore("keys");
            }
            request.result.createObjectStore("assets");
            request.result.createObjectStore("sizes");
        };
        request.onsuccess = () => {
            const db = request.result;
            db.onversionchange = () => db.close();
            if (blocked) db.close();
            else resolve(db);
        };
    });
}

// Hundreds of files can arrive during a single connection. Share only the
// database handle; every operation still looks up its exact enrollment.
let assetConnection;
function connectAssets() {
    if (assetConnection) return assetConnection;
    const pending = connect();
    assetConnection = pending;
    const release = () => {
        if (assetConnection === pending) assetConnection = undefined;
    };
    pending.then(db => {
        db.onclose = release;
        db.onversionchange = () => { release(); db.close(); };
    }, release);
    return pending;
}

window.addEventListener("pagehide", () => {
    const pending = assetConnection;
    assetConnection = undefined;
    pending?.then(db => db.close(), () => {});
});

// Keep related requests inside the same transaction, including count/add and
// compare/delete. Resolve only on commit, never on an individual request.
async function transaction(mode, stores, run, { cache = false } = {}) {
    const db = await (cache ? connectAssets() : connect());
    try {
        return await new Promise((resolve, reject) => {
            // Only replaceable presentation files can be lost on power loss.
            // Profile, key, route and forget operations keep strict commits.
            const tx = db.transaction(stores, mode, { durability: cache ? "relaxed" : "strict" });
            let value;
            tx.oncomplete = () => resolve(value);
            tx.onabort = () => reject(invalid());
            const on = (request, accept) => {
                request.onsuccess = () => {
                    try { value = accept(request.result); }
                    catch { tx.abort(); }
                };
            };
            try { run(tx.objectStore("hosts"), stores.includes("keys") && tx.objectStore("keys"), on, tx); }
            catch { tx.abort(); }
        });
    } finally { if (!cache) db.close(); }
}

const workspace = "workspace";
function identity(metadata) {
    if (typeof metadata !== "string" || metadata.length > 1024) throw invalid();
    const { profile, deviceFingerprint } = JSON.parse(metadata);
    // Keep an independent sealed key and view library for a direct pairing.
    // Existing synced/legacy records retain their original storage keys.
    const id = profile.deviceId === "00000000-0000-0000-0000-000000000000" ? workspace :
        profile.direct === undefined ? profile.host.id : "direct:" + profile.host.id;
    return { id, device: deviceFingerprint, metadata };
}

function check(row, expected) {
    if (!row || row.id !== expected.id || row.metadata !== expected.metadata || row.device !== expected.device)
        throw invalid();
}

// Keep the route hint beside its exact enrollment, outside the sealed
// metadata. A list refresh replaces the hints, including after a tab change.
let localProfiles = new Set();
export async function list(limit) {
    const rows = await transaction("readonly", ["hosts"], (hosts, _, on) => {
        on(hosts.getAll(undefined, limit + 1), rows => {
            if (rows.length > limit) throw invalid();
            for (const row of rows) check(row, identity(row.metadata));
            return rows;
        });
    });
    localProfiles = new Set(rows.filter(row => row.local === true).map(row => row.metadata));
    return "[" + rows.map(row => row.metadata).join(",") + "]";
}

export function isLocal(metadata) {
    return localProfiles.has(metadata);
}

export async function setLocal(metadata, local) {
    const expected = identity(metadata);
    await transaction("readwrite", ["hosts"], (hosts, _, on) => {
        on(hosts.get(expected.id), row => {
            check(row, expected);
            hosts.put({ ...row, local: local === true });
        });
    });
    if (local) localProfiles.add(metadata);
    else localProfiles.delete(metadata);
}

function parameters(metadata, iv) {
    const additionalData = new TextEncoder().encode("sunder/browser/device/v1\0" + metadata);
    return { name: "AES-GCM", iv, additionalData, tagLength: 128 };
}

async function protect(metadata, seed) {
    if (!(seed instanceof Uint8Array) || seed.length !== 32) throw invalid();
    const row = identity(metadata);
    const key = await crypto.subtle.generateKey({ name: "AES-GCM", length: 256 }, false, ["encrypt", "decrypt"]);
    const iv = crypto.getRandomValues(new Uint8Array(12));
    const sealed = await crypto.subtle.encrypt(parameters(metadata, iv), key, seed);
    return { row, envelope: { key, iv, sealed } };
}

export async function stage(metadata, seed, limit, local = false) {
    try {
        const { row, envelope } = await protect(metadata, seed);
        if (row.id === workspace) throw invalid();
        await transaction("readwrite", ["hosts", "keys"], (hosts, keys, on) => {
            on(hosts.count(), count => {
                if (count >= limit) throw invalid();
                hosts.add({ ...row, local: local === true });
                keys.add(envelope, row.id);
            });
        });
    } finally { seed.fill(0); }
}

// Compare the exact list seen before sign-in. A forget or pairing in a
// different tab wins over a late directory response.
export async function stageSynced(expected, additions, seeds, limit) {
    try {
        const metadata = JSON.parse(additions);
        if (!Array.isArray(metadata) || metadata.length > limit || !(seeds instanceof Uint8Array) ||
            seeds.length !== 32 * metadata.length) throw invalid();
        const items = await Promise.all(metadata.map((text, i) => protect(text, seeds.subarray(32 * i, 32 * (i + 1)))));
        await transaction("readwrite", ["hosts", "keys"], (hosts, keys, on) => {
            on(hosts.getAll(undefined, limit + 1), rows => {
                if (rows.length + items.length > limit ||
                    "[" + rows.map(r => r.metadata).join(",") + "]" !== expected) throw invalid();
                for (const row of rows) check(row, identity(row.metadata));
                for (const { row, envelope } of items) {
                    if (row.id === workspace) throw invalid();
                    hosts.add(row);
                    keys.add(envelope, row.id);
                }
            });
        });
    } finally { seeds.fill(0); }
}

// No credentials from the Hub tab accompany this single-use exchange.
export async function connectHub(request) {
    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 12000);
    try {
        const url = "https://hub.sunderapp.io/api/v1/remote/connect";
        if (!(request instanceof Uint8Array) || request.length > 8192) throw invalid();
        const response = await fetch(url, {
            method: "POST", body: request, headers: { "Content-Type": "application/json" },
            cache: "no-store", credentials: "omit", mode: "cors", redirect: "error",
            referrerPolicy: "no-referrer", signal: controller.signal
        });
        if (response.url !== url || response.status !== 200 || !response.body ||
            response.headers.get("Content-Type")?.split(";")[0] !== "application/json") throw invalid();
        const reader = response.body.getReader();
        const bytes = new Uint8Array(32768);
        let size = 0;
        for (;;) {
            const { done, value } = await reader.read();
            if (done) return { bytes: bytes.slice(0, size) };
            if (size + value.length > bytes.length) throw invalid();
            bytes.set(value, size);
            size += value.length;
        }
    } finally {
        clearTimeout(timeout);
        controller.abort();
        request.fill(0);
    }
}

export async function open(metadata) {
    const row = identity(metadata);
    const { key, iv, sealed } = await transaction("readonly", ["hosts", "keys"], (hosts, keys, on) => {
        on(hosts.get(row.id), current => {
            check(current, row);
            on(keys.get(row.id), envelope => envelope);
        });
    });
    return decrypt(metadata, { key, iv, sealed });
}

async function decrypt(metadata, { key, iv, sealed }) {
    if (!(key instanceof CryptoKey) || key.extractable || key.type !== "secret" ||
        key.algorithm.name !== "AES-GCM" || key.algorithm.length !== 256 ||
        !(iv instanceof Uint8Array) || iv.length !== 12 ||
        !(sealed instanceof ArrayBuffer) || sealed.byteLength !== 48) throw invalid();
    return { seed: new Uint8Array(await crypto.subtle.decrypt(parameters(metadata, iv), key, sealed)) };
}

// A local launch is separate from the paired Host index. Only the running
// Supervisor can resume it. Never retain the single-use launch ticket.
export async function saveWorkspace(metadata, seed) {
    try {
        const { row, envelope } = await protect(metadata, seed);
        if (row.id !== workspace) throw invalid();
        await transaction("readwrite", ["hosts", "keys", "assets", "sizes"], (_, keys, on, tx) => {
            keys.put({ ...row, ...envelope }, workspace);
            tx.objectStore("assets").delete(library(workspace));
            tx.objectStore("sizes").delete(library(workspace));
        });
    } finally { seed.fill(0); }
}

export async function loadWorkspace() {
    const row = await transaction("readonly", ["hosts", "keys"], (_, keys, on) => {
        on(keys.get(workspace), value => value);
    });
    if (!row) return {};
    check(row, identity(row.metadata));
    return { metadata: row.metadata, ...await decrypt(row.metadata, row) };
}

export function clear(result) { result.seed.fill(0); }

export async function hashAsset(bytes) {
    const digest = await crypto.subtle.digest("SHA-256", bytes);
    return Array.from(new Uint8Array(digest), byte => byte.toString(16).padStart(2, "0")).join("");
}

// Only immutable UI files belong here. Look up the exact enrollment in the
// same transaction so a late download cannot recreate a forgotten library.
const library = id => IDBKeyRange.bound([id], [id, []]);
export async function readAsset(metadata, digest, size) {
    const group = await readAssets(metadata, [digest], [size]);
    return group[digest] ? { bytes: group[digest] } : {};
}

export function beginAssetRead() { return new AbortController(); }
export function cancelAssetRead(read) { read.abort(); }

// Keep the enrollment check and all lookups in one transaction. Reading a
// Blob is asynchronous, so do that after commit, once we know the group fits.
export async function readAssets(metadata, digests, sizes, control) {
    const signal = control?.signal;
    signal?.throwIfAborted();
    if (!digests.length || digests.length > 32 || digests.length !== sizes.length) throw invalid();
    let total = 0;
    for (let i = 0; i < sizes.length; ++i) {
        if (!/^[0-9a-f]{64}$/.test(digests[i]) || !Number.isInteger(sizes[i]) ||
            sizes[i] < 0 || sizes[i] > 32 * 1024 * 1024) throw invalid();
        total += sizes[i];
    }
    if (sizes.length > 1 && total > 8 * 1024 * 1024) throw invalid();
    const row = identity(metadata);
    const local = row.id === workspace;
    const files = [];
    await transaction("readonly", local ? ["hosts", "keys", "assets"] : ["hosts", "assets"], (hosts, keys, on, tx) => {
        signal?.throwIfAborted();
        on((local ? keys : hosts).get(row.id), current => {
            signal?.throwIfAborted();
            check(current, row);
            const assets = tx.objectStore("assets");
            for (let i = 0; i < digests.length; ++i) {
                const digest = digests[i];
                on(assets.get([row.id, digest]), file => {
                    if (file instanceof Blob && file.size === sizes[i]) files.push([digest, file]);
                });
            }
        });
    }, { cache: true });
    const result = {};
    async function read() {
        // A Blob read cannot be cancelled. Drain only the already started
        // reads before the next selected view takes over the transfer gate.
        while (files.length && !signal?.aborted) {
            const [digest, file] = files.pop();
            try {
                result[digest] = new Uint8Array(await file.arrayBuffer());
                if (file.size >= 64 * 1024) result["blob:" + digest] = file;
            } catch { /* Repair just this file from the authenticated Host. */ }
        }
    }
    await Promise.all(Array.from({ length: Math.min(files.length, 4) }, read));
    signal?.throwIfAborted();
    return result;
}

export function saveAsset(metadata, digest, bytes, maxFiles, maxBytes) {
    const row = identity(metadata);
    const file = new Blob([bytes]);
    const local = row.id === workspace;
    const stores = local ? ["hosts", "keys", "assets", "sizes"] : ["hosts", "assets", "sizes"];
    return transaction("readwrite", stores, (hosts, keys, on, tx) => {
        on((local ? keys : hosts).get(row.id), current => {
            check(current, row);
            const assets = tx.objectStore("assets"), sizes = tx.objectStore("sizes");
            on(sizes.getAll(library(row.id), maxFiles + 1), entries => {
                if (entries.length > maxFiles || file.size > maxBytes) throw invalid();
                entries = entries.filter(e => e.digest !== digest);
                let total = file.size;
                for (const entry of entries) {
                    if (!Number.isSafeInteger(entry.size) || entry.size < 0 || entry.size > maxBytes) throw invalid();
                    total += entry.size;
                }
                if (entries.length >= maxFiles || total > maxBytes) entries.sort((a, b) => a.time - b.time);
                while (entries.length >= maxFiles || total > maxBytes) {
                    const oldest = entries.shift();
                    total -= oldest.size;
                    assets.delete([row.id, oldest.digest]);
                    sizes.delete([row.id, oldest.digest]);
                }
                assets.put(file, [row.id, digest]);
                sizes.put({ digest, size: file.size, time: Date.now() }, [row.id, digest]);
            });
        });
    }, { cache: true });
}

export async function forget(metadata) {
    const row = identity(metadata);
    await transaction("readwrite", ["hosts", "keys", "assets", "sizes"], (hosts, keys, on, tx) => {
        on(hosts.get(row.id), current => {
            check(current, row);
            hosts.delete(row.id);
            keys.delete(row.id);
            tx.objectStore("assets").delete(library(row.id));
            tx.objectStore("sizes").delete(library(row.id));
        });
    });
    localProfiles.delete(metadata);
    const channel = new BroadcastChannel(database);
    channel.postMessage(JSON.parse(metadata).profile.deviceId);
    channel.close();
}

export function watch(callback) {
    const channel = new BroadcastChannel(database);
    channel.onmessage = event => {
        if (typeof event.data === "string" && event.data.length === 36) callback(event.data);
    };
    return () => channel.close();
}
