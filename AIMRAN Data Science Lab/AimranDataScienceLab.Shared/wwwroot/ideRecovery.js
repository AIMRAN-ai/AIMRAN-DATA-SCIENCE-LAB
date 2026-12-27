// One writer per window. A save appends a revision rather than overwriting
// another tab's draft. Keep the two latest writes and five-minute milestones.
const DAY = 86400000;
const INTERVAL = 300000;
let session;

function uuid() {
    const bytes = crypto.getRandomValues(new Uint8Array(16));
    bytes[6] = bytes[6] & 15 | 64;
    bytes[8] = bytes[8] & 63 | 128;
    const hex = Array.from(bytes, b => b.toString(16).padStart(2, "0")).join("");
    return [hex.slice(0,8), hex.slice(8,12), hex.slice(12,16), hex.slice(16,20), hex.slice(20)].join("-");
}

function snapshot(state) {
    if (!state || !Array.isArray(state.docs)) throw Error("Invalid workspace");
    // Only document descriptors and view state belong here. A File or a
    // filesystem handle lives in the dataset store, never in recovery history.
    return JSON.stringify(state, (key, value) => {
        if (/^(password|passwordHash|accessToken|refreshToken|authorization|apiKey|token|secret|credentials|file|bytes|fileBytes|fileHandle|rawData|rawRows|datasetRows|csvText)$/i.test(key))
            return undefined;
        if (value instanceof Blob || value instanceof ArrayBuffer || ArrayBuffer.isView(value) ||
            (typeof FileSystemHandle !== "undefined" && value instanceof FileSystemHandle)) return undefined;
        return value;
    });
}

function openDb() {
    return new Promise((resolve, reject) => {
        const req = indexedDB.open("AIMRAN.workspace.recovery", 1);
        req.onupgradeneeded = () => {
            const versions = req.result.createObjectStore("versions", {keyPath:["scope","id"]});
            versions.createIndex("scope", "scope");
            req.result.createObjectStore("body");
        };
        req.onsuccess = () => {
            req.result.onversionchange = () => req.result.close();
            resolve(req.result);
        };
        req.onblocked = req.onerror = () => reject(Error("Local journal unavailable"));
    });
}

function transaction(s, write, action) {
    return new Promise((resolve, reject) => {
        const tx = s.db.transaction(["versions","body"], write ? "readwrite" : "readonly");
        let result;
        tx.oncomplete = () => resolve(result);
        tx.onabort = () => reject(tx.error ?? Error("Recovery write interrupted"));
        action(tx.objectStore("versions"), tx.objectStore("body"), value => result = value);
    });
}

function localVersions(s, entry, body) {
    return transaction(s, true, (versions, bodies, done) => {
        const list = versions.index("scope").getAll(s.scope);
        list.onsuccess = () => {
            const now = Date.now();
            const kept = [];
            for (const row of list.result) {
                // Only this window may coalesce its own recent saves. A
                // competing tab's draft remains available in History.
                if (row.expires <= now || entry && row.id === s.discard) {
                    bodies.delete([s.scope, row.id]);
                    versions.delete([s.scope, row.id]);
                } else kept.push(row);
            }
            if (entry) {
                versions.add(entry);
                bodies.add(body, [s.scope, entry.id]);
            }
            done(kept.sort((a,b) => b.saved - a.saved));
        };
    });
}

async function revisions(s) {
    const [local, remote] = await Promise.all([
        localVersions(s).catch(() => []),
        s.hybrid ? s.bridge.invokeMethodAsync("ListRevisions").catch(() => []) : []
    ]);
    const all = new Map(remote.map(r => [r.id, r]));
    for (const row of local) all.set(row.id, row);
    return Array.from(all.values()).filter(row => row.expires > Date.now()).sort((a,b) => b.saved - a.saved);
}

async function loadRevision(s, id) {
    let text = await transaction(s, false, (versions, bodies, done) => {
        const req = versions.get([s.scope,id]);
        req.onsuccess = () => {
            if (req.result?.expires > Date.now()) {
                const body = bodies.get([s.scope,id]);
                body.onsuccess = () => done(body.result);
            }
        };
    }).catch(() => null);
    if (!text && s.hybrid) {
        const source = await s.bridge.invokeMethodAsync("ReadRevision", id);
        if (source) text = new TextDecoder().decode(await source.arrayBuffer());
    }
    if (!text) return null;
    const state = JSON.parse(text);
    return Array.isArray(state?.docs) && state.version === 1 ? state : null;
}

async function mirror(s, row, body) {
    if (!s.hybrid || !navigator.onLine || !body || session !== s) return false;
    try {
        const upload = DotNet.createJSStreamReference(new Blob([body], {type:"application/json"}));
        return await s.bridge.invokeMethodAsync("StoreRevision", row.id, row.saved, row.days, upload);
    } catch {
        return false;
    }
}

async function sync(s) {
    if (s.busy || !s.hybrid || session !== s || !navigator.onLine) return;
    s.busy = true;
    try {
        const local = await localVersions(s);
        const remote = new Set((await s.bridge.invokeMethodAsync("ListRevisions")).map(r => r.id));
        // Retry the newest checkpoint first, including on the next visit.
        for (const row of local.slice(0, 32)) {
            if (remote.has(row.id)) continue;
            const body = await transaction(s, false, (_, bodies, done) => {
                const req = bodies.get([s.scope,row.id]);
                req.onsuccess = () => done(req.result);
            });
            if (!await mirror(s, row, body)) break;
        }
    } catch {
        // A reconnect or a later save will retry. No local revision is removed.
    } finally { s.busy = false; }
}

export async function init(bridge, scope) {
    dispose();
    if (!scope) throw Error("A workspace scope is required");
    const s = session = {bridge, scope, hybrid: scope.startsWith("hybrid-"), queue: Promise.resolve()};
    s.db = await openDb().catch(() => null);
    if (session !== s) { s.db?.close(); return null; }
    if (s.hybrid) {
        s.online = () => sync(s);
        window.addEventListener("online", s.online);
        s.retry = setInterval(s.online, 60000);
    }
    const records = await revisions(s);
    if (s.hybrid && records.length) void sync(s);
    for (const row of records) {
        const restored = await loadRevision(s, row.id).catch(() => null);
        if (restored && session === s) {
            s.seen = row.id;
            return restored;
        }
    }
    return null;
}

async function commit(s, body, days) {
    const saved = Math.max(Date.now(), (s.last?.saved ?? 0) + 1);
    const entry = {id:uuid(), scope:s.scope, saved, days, expires:saved + days*DAY};
    let local = false, concurrent = false;
    try {
        const prior = await localVersions(s, entry, body);
        local = true;
        concurrent = !!prior.length && prior[0].id !== s.seen;
        s.discard = s.last && s.last.saved - s.milestone < INTERVAL ? s.last.id : null;
        if (!s.discard) s.milestone = saved;
        s.last = entry;
        s.seen = entry.id;
    } catch {
        // A failed transaction retains the last intact version.
    }
    const server = await mirror(s, entry, body);
    if (!local && !server) return "Recovery failed · export your work";
    if (concurrent) return "Both drafts kept · see History";
    if (server) return local ? "Recovery · local + server" : "Recovery · server only";
    return s.hybrid ? "Recovery · local, sync pending" : "Recovery · this device";
}

export async function save(state, days = 30) {
    const s = session;
    if (!s) return "Recovery unavailable";
    let body;
    try { body = snapshot(state); }
    catch { return "Recovery failed · export your work"; }
    const retention = Number.isInteger(+days) && +days > 0 && +days <= 3650 ? +days : 30;
    s.queue = s.queue.then(() => commit(s, body, retention)).catch(() => "Recovery failed · export your work");
    return s.queue;
}

export async function history() {
    const s = session;
    if (!s) return [];
    await s.queue;
    return (await revisions(s)).map(row => ({
        id:row.id, time:new Date(row.saved).toISOString(), expires:new Date(row.expires).toISOString()
    }));
}

export async function restore(id) {
    const s = session;
    if (!s || !id) return null;
    await s.queue;
    return loadRevision(s, id).catch(() => null);
}

export function dispose() {
    const s = session;
    session = null;
    if (!s) return;
    if (s.online) window.removeEventListener("online", s.online);
    clearInterval(s.retry);
    s.queue.finally(() => s.db?.close());
}
