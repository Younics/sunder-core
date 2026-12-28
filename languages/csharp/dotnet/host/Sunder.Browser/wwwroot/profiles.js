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
        const request = indexedDB.open(database, 1);
        let blocked = false;
        request.onblocked = () => { blocked = true; reject(invalid()); };
        request.onerror = () => reject(invalid());
        request.onupgradeneeded = () => {
            const hosts = request.result.createObjectStore("hosts", { keyPath: "id" });
            hosts.createIndex("device", "device", { unique: true });
            request.result.createObjectStore("keys");
        };
        request.onsuccess = () => {
            const db = request.result;
            db.onversionchange = () => db.close();
            if (blocked) db.close();
            else resolve(db);
        };
    });
}

// Keep related requests inside the same transaction, including count/add and
// compare/delete. Resolve only on commit, never on an individual request.
async function transaction(mode, stores, run) {
    const db = await connect();
    try {
        return await new Promise((resolve, reject) => {
            const tx = db.transaction(stores, mode, { durability: "strict" });
            let value;
            tx.oncomplete = () => resolve(value);
            tx.onabort = () => reject(invalid());
            const on = (request, accept) => {
                request.onsuccess = () => {
                    try { value = accept(request.result); }
                    catch { tx.abort(); }
                };
            };
            try { run(tx.objectStore("hosts"), stores.includes("keys") && tx.objectStore("keys"), on); }
            catch { tx.abort(); }
        });
    } finally { db.close(); }
}

function identity(metadata) {
    if (typeof metadata !== "string" || metadata.length > 1024) throw invalid();
    const { profile, deviceFingerprint } = JSON.parse(metadata);
    return { id: profile.host.id, device: deviceFingerprint, metadata };
}

function check(row, expected) {
    if (!row || row.id !== expected.id || row.metadata !== expected.metadata || row.device !== expected.device)
        throw invalid();
}

export function list(limit) {
    return transaction("readonly", ["hosts"], (hosts, _, on) => {
        on(hosts.getAll(undefined, limit + 1), rows => {
            if (rows.length > limit) throw invalid();
            for (const row of rows) check(row, identity(row.metadata));
            return "[" + rows.map(row => row.metadata).join(",") + "]";
        });
    });
}

function parameters(metadata, iv) {
    const additionalData = new TextEncoder().encode("sunder/browser/device/v1\0" + metadata);
    return { name: "AES-GCM", iv, additionalData, tagLength: 128 };
}

export async function stage(metadata, seed, limit) {
    try {
        if (!(seed instanceof Uint8Array) || seed.length !== 32) throw invalid();
        const row = identity(metadata);
        const key = await crypto.subtle.generateKey({ name: "AES-GCM", length: 256 }, false, ["encrypt", "decrypt"]);
        const iv = crypto.getRandomValues(new Uint8Array(12));
        const sealed = await crypto.subtle.encrypt(parameters(metadata, iv), key, seed);
        await transaction("readwrite", ["hosts", "keys"], (hosts, keys, on) => {
            on(hosts.count(), count => {
                if (count >= limit) throw invalid();
                hosts.add(row);
                keys.add({ key, iv, sealed }, row.id);
            });
        });
    } finally { seed.fill(0); }
}

export async function open(metadata) {
    const row = identity(metadata);
    const { key, iv, sealed } = await transaction("readonly", ["hosts", "keys"], (hosts, keys, on) => {
        on(hosts.get(row.id), current => {
            check(current, row);
            on(keys.get(row.id), envelope => envelope);
        });
    });
    if (!(key instanceof CryptoKey) || key.extractable || key.type !== "secret" ||
        key.algorithm.name !== "AES-GCM" || key.algorithm.length !== 256 ||
        !(iv instanceof Uint8Array) || iv.length !== 12 ||
        !(sealed instanceof ArrayBuffer) || sealed.byteLength !== 48) throw invalid();
    return { seed: new Uint8Array(await crypto.subtle.decrypt(parameters(metadata, iv), key, sealed)) };
}

export function clear(result) { result.seed.fill(0); }

export async function forget(metadata) {
    const row = identity(metadata);
    await transaction("readwrite", ["hosts", "keys"], (hosts, keys, on) => {
        on(hosts.get(row.id), current => {
            check(current, row);
            hosts.delete(row.id);
            keys.delete(row.id);
        });
    });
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
