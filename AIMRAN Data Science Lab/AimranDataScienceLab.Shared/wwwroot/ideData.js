// File contents and handles stay in this browser profile or WebView2 data store.
// Only serializable view state and opaque document IDs cross the recovery boundary.
const previews = new Map();
export const getFile = doc => previews.get(doc.id) ?? null;
export function setFile(doc, file) {
    if (file instanceof Blob) previews.set(doc.id, file);
    else previews.delete(doc.id);
}
export function forgetFile(doc) { previews.delete(doc.id); }

function registry(scope, action, value) {
    if (!scope) return Promise.reject(new Error("Choose a workspace first."));
    return new Promise((resolve, reject) => {
        const request = indexedDB.open("aimran.local.datasets", 1);
        request.onupgradeneeded = () => {
            const store = request.result.createObjectStore("sources", { keyPath: ["scope", "id"] });
            store.createIndex("project", "scope");
        };
        request.onerror = () => reject(request.error);
        request.onsuccess = () => {
            const db = request.result;
            try {
                const tx = db.transaction("sources", action === "put" ? "readwrite" : "readonly");
                const store = tx.objectStore("sources");
                const op = action === "catalog" ? store.index("project").getAll(scope)
                    : action === "put" ? store.put({ ...value, scope }) : store.get([scope, value]);
                tx.oncomplete = () => resolve(op.result);
                tx.onabort = () => reject(tx.error || new Error("Dataset storage unavailable."));
            } catch (error) {
                reject(error);
            } finally { db.close(); }
        };
    });
}
const descriptor = ({ id, title, storage }) => ({ id, title, storage, kind: "data" });
export async function catalog(scope) {
    return (await registry(scope, "catalog")).map(descriptor);
}

async function choose(link) {
    if (link) {
        if (!window.showOpenFilePicker) throw new Error("This host cannot keep file links. Use Import to store a local copy.");
        const [handle] = await window.showOpenFilePicker({
            types: [{ description: "Delimited data", accept: { "text/csv": [".csv", ".tsv", ".txt"] } }]
        });
        return { handle, file: await handle.getFile() };
    }
    return new Promise(resolve => {
        const input = document.createElement("input");
        input.type = "file";
        input.accept = ".csv,.tsv,.txt";
        input.oncancel = () => resolve(null);
        input.onchange = () => resolve(input.files[0] ? { file: input.files[0] } : null);
        input.click();
    });
}

function element(tag, cls, text) {
    const el = document.createElement(tag);
    if (cls) el.className = "idg-" + cls;
    if (text != null) el.textContent = text;
    return el;
}
function button(label, run, title) {
    const el = element("button", "action", label);
    el.type = "button";
    el.title = title || label;
    el.onclick = run;
    return el;
}
async function commit(scope, doc, source) {
    const { file, handle } = source;
    const record = { ...descriptor(doc), ...(handle ? { handle } : { file }) };
    await registry(scope, "put", record);
}
async function validate(file) {
    const modal = element("dialog", "progress");
    const message = element("p", "", "Checking " + file.name);
    const bar = document.createElement("progress");
    const controller = new AbortController();
    modal.oncancel = () => controller.abort();
    modal.append(message, bar, button("Cancel", () => controller.abort()));
    document.body.append(modal);
    try {
        modal.showModal();
        await parse(file, (_, fraction) => bar.value = fraction, controller.signal);
    } finally { modal.remove(); }
}
export async function pick(mode, scope) {
    if (!["open", "import", "link"].includes(mode)) throw new Error("Unknown file command.");
    try {
        const source = await choose(mode === "link");
        if (!source) return null;
        const doc = descriptor({ id: crypto.randomUUID(), storage: mode, title: source.file.name });
        if (mode === "open") setFile(doc, source.file);
        else {
            await validate(source.file);
            await commit(scope, doc, source);
        }
        return doc;
    } catch (error) {
        if (error.name === "AbortError") return null;
        throw error;
    }
}

// RFC-style quoting, escaped double quotes and embedded line breaks. State
// carries over between decoder chunks, including CRLF and escaped quote pairs.
export async function parse(file, consume, signal) {
    const decoder = new TextDecoder("utf-8", { fatal: true });
    let field = "", row = [], quoted = false, afterQuote = false, skipLF = false;
    let separator = /\.tsv$/i.test(file.name) ? "\t" : null, width = 0, count = 0;
    let batch = [];
    function finish() {
        if (field === "" && !row.length && !afterQuote) return;
        row.push(field);
        width ||= row.length;
        if (row.length !== width) throw new Error("Record " + (count + 1) + " has " + row.length + " fields. Expected " + width + ".");
        batch.push(row);
        count++;
        row = []; field = ""; afterQuote = false;
    }
    const chunk = 256 * 1024;
    for (let offset = 0; offset < file.size; offset += chunk) {
        signal?.throwIfAborted();
        const end = Math.min(offset + chunk, file.size);
        const bytes = await file.slice(offset, end).arrayBuffer();
        signal?.throwIfAborted();
        let text;
        try { text = decoder.decode(bytes, { stream: end !== file.size }); }
        catch { throw new Error("Choose a UTF-8 encoded CSV or TSV file."); }
        for (let i = 0; i < text.length; i++) {
            const ch = text[i];
            if (skipLF) { skipLF = false; if (ch === "\n") continue; }
            if (quoted) {
                if (ch === '"') { quoted = false; afterQuote = true; }
                else field += ch;
                continue;
            }
            if (ch === '"') {
                if (afterQuote) field += '"';
                else if (field) throw new Error("Unexpected quote in record " + (count + 1) + ".");
                afterQuote = false; quoted = true;
            } else if (ch === "\r" || ch === "\n") {
                finish(); skipLF = ch === "\r";
            } else if (ch === separator || (!separator && (ch === "," || ch === "\t" || ch === ";"))) {
                separator ||= ch;
                row.push(field); field = ""; afterQuote = false;
            } else if (afterQuote) {
                throw new Error("Expected a delimiter after a quoted field in record " + (count + 1) + ".");
            } else field += ch;
        }
        if (end === file.size) {
            if (quoted) throw new Error("Unclosed quote in record " + (count + 1) + ".");
            finish();
        }
        consume(batch, end / file.size);
        batch = [];
    }
    if (!count) throw new Error("The selected file is empty.");
    signal?.throwIfAborted();
}

const numberValue = value => value?.trim() ? Number(value) : NaN;
const isNumber = value => Number.isFinite(numberValue(value));
const collator = new Intl.Collator(undefined, { numeric: true, sensitivity: "base" });

// Sort and filter the entire source, then transfer just one visible strip.
// The same engine runs cooperatively if the host blocks module workers.
export function engine(send, signal) {
    const rows = [];
    let order = [], headers, prior;
    function page(start, size) {
        const values = order.slice(start, start + size).map(i => [i, rows[i]]);
        send({ type: "page", start, values, total: order.length });
    }
    function query({ filter, sort, desc, column, start, size }) {
        const key = JSON.stringify([filter, sort, desc]);
        if (prior !== key) {
            prior = key;
            const needle = (filter || "").trim().toLowerCase();
            order = [];
            for (let i = 0; i < rows.length; i++) {
                if (!needle || rows[i].some(v => v.toLowerCase().includes(needle))) order.push(i);
            }
            if (sort >= 0 && sort < headers.length) {
                const sign = desc ? -1 : 1;
                const numeric = order.every(i => isNumber(rows[i][sort]));
                order.sort((a,b) => sign * (numeric ? Number(rows[a][sort]) - Number(rows[b][sort])
                    : collator.compare(rows[a][sort], rows[b][sort])));
            }
        }
        let sum = 0, count = 0, min = Infinity, max = -Infinity;
        const points = [];
        const step = Math.max(1, Math.ceil(order.length / 160));
        for (let i = 0; i < order.length; i++) {
            const value = numberValue(rows[order[i]][column]);
            if (!Number.isFinite(value)) continue;
            min = Math.min(min, value); max = Math.max(max, value);
            sum += value; count++;
            if (i % step === 0 || i === order.length - 1) points.push([i, value]);
        }
        send({ type: "summary", total: order.length, count, min, max, sum, points });
        page(start, size);
    }
    return async data => {
        try {
            if (data.type === "load") {
                let last = 0;
                await parse(data.file, (batch, progress) => {
                    if (!headers && batch.length) {
                        headers = batch.shift().map((v, i) => v || "Column " + (i + 1));
                        send({ type: "headers", headers });
                    }
                    for (const row of batch) rows.push(row);
                    if (!last && rows.length) {
                        order = Array.from({ length: Math.min(250, rows.length) }, (_, i) => i);
                        page(0, 250);
                    }
                    if (performance.now() - last > 120 || !last) {
                        send({ type: "progress", progress, rows: rows.length });
                        last = performance.now() || 1;
                    }
                }, signal);
                const sample = rows.slice(0, 64);
                const column = headers.findLastIndex((_, i) => sample.some(r => isNumber(r[i])));
                send({ type: "ready", rows: rows.length, column: Math.max(0, column) });
            } else if (data.type === "page") page(data.start, data.size);
            else query(data);
        } catch (error) {
            if (error.name !== "AbortError") send({ type: "error", message: error.message });
        }
    };
}
if (typeof WorkerGlobalScope !== "undefined" && self instanceof WorkerGlobalScope) {
    const process = engine(data => self.postMessage(data));
    self.onmessage = event => process(event.data);
}

const format = new Intl.NumberFormat(undefined, { maximumFractionDigits: 4 }).format;
function chart(plot, summary) {
    plot.replaceChildren();
    if (!summary.count) {
        plot.append(element("span", "", "Choose a numeric column to plot its values."));
        return;
    }
    const { min, max, total, points } = summary;
    const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
    svg.setAttribute("viewBox", "0 0 600 100");
    svg.setAttribute("preserveAspectRatio", "none");
    const line = document.createElementNS(svg.namespaceURI, "polyline");
    line.setAttribute("points", points.map(([i,v]) => [
        2 + i * 596 / Math.max(1, total - 1),
        max === min ? 50 : 95 - 90 * ((v - min) / (max - min))
    ].join(",")).join(" "));
    if (points.length === 1) line.setAttribute("points", "2,50 598,50");
    line.setAttribute("vector-effect", "non-scaling-stroke");
    svg.append(line);
    const labels = element("div", "scale");
    labels.append(element("span", "", format(max)), element("span", "", format(min)));
    plot.append(labels, svg);
    plot.title = "Values in current row order. " + format(points.length) + " plotted samples.";
}

const rowHeight = 29;
export async function mount(host, doc, scope, changed = () => {}) {
    let alive = true, terminate, launch, debounce, worker, total = 0, columns = [], ready = false;
    const root = element("div", "root");
    host.replaceChildren(root);
    function cleanup() {
        alive = false;
        terminate?.();
        clearTimeout(debounce);
        if (root.parentNode === host) root.remove();
    }
    function notice(message, actions = []) {
        if (!alive) return;
        const box = element("div", "notice");
        const text = element("span", "", message);
        text.setAttribute("role", "status");
        box.append(text, ...actions);
        root.replaceChildren(box);
    }
    const sourceText = { open: "Preview", import: "Local copy", link: "Linked" };
    const toolbar = element("div", "controls");
    const mode = element("span", "mode", sourceText[doc.storage] || "Preview");
    const filter = element("input", "find");
    filter.type = "search";
    filter.setAttribute("aria-label", "Filter all rows");
    filter.placeholder = "Filter all rows…";
    filter.value = doc.filter || "";
    const field = element("select", "select");
    field.setAttribute("aria-label", "Summary and chart column");
    const plot = element("div", "plot");
    const toggle = button("Plot", () => {
        doc.plot = !doc.plot;
        updatePlot();
        changed(doc);
        windowRows();
    }, "Show or hide line chart");
    function updatePlot() {
        toggle.setAttribute("aria-pressed", String(!!doc.plot));
        plot.hidden = !doc.plot;
    }
    updatePlot();
    const summary = element("div", "summary");
    const count = element("span", "count");
    const stats = element("span", "stats");
    count.setAttribute("role", "status");
    const viewport = element("div", "view");
    viewport.tabIndex = 0;
    viewport.setAttribute("role", "grid");
    viewport.setAttribute("aria-label", doc.title);
    viewport.setAttribute("aria-readonly", "true");
    viewport.title = "Use the up and down arrow keys to select rows.";
    const head = element("div", "head");
    head.setAttribute("role", "row");
    const spacer = element("div", "space");
    const body = element("div", "body");
    spacer.append(body);
    viewport.append(head, spacer);
    const inspect = rows => host.dispatchEvent(new CustomEvent("ide-inspect", {
        bubbles: true, detail: { columns, rows }
    }));
    function refreshCatalog() {
        mode.textContent = sourceText[doc.storage];
        host.dispatchEvent(new CustomEvent("ide-catalog", { bubbles: true }));
        changed(doc);
    }
    let start = 0, last = -1;
    function request(type) {
        if (!ready || !alive) return;
        const size = Math.ceil(viewport.clientHeight / rowHeight) + 40;
        launch({ type, filter: doc.filter, sort: doc.sort, desc: doc.desc, column: doc.column, start, size });
    }
    function windowRows() {
        if (!ready) return;
        start = Math.max(0, Math.floor(viewport.scrollTop / rowHeight) - 15);
        if (start !== last) {
            last = start;
            request("page");
        }
    }
    function requery(reset) {
        if (reset) {
            doc.scroll = start = 0;
            viewport.scrollTop = 0;
        }
        for (let i = 0; i < columns.length; i++) {
            const selected = doc.sort === i;
            head.children[i + 1].setAttribute("aria-sort", selected ? doc.desc ? "descending" : "ascending" : "none");
        }
        request("query");
    }
    filter.oninput = () => {
        doc.filter = filter.value;
        changed(doc);
        clearTimeout(debounce);
        debounce = setTimeout(() => requery(true), 140);
    };
    field.onchange = () => {
        doc.column = Number(field.value);
        changed(doc);
        requery(false);
    };
    viewport.onscroll = () => {
        if (!ready || !alive) return;
        doc.scroll = viewport.scrollTop;
        doc.xScroll = viewport.scrollLeft;
        windowRows();
        changed(doc);
    };
    viewport.onkeydown = event => {
        if (event.target !== viewport || !ready || !total || !["ArrowDown", "ArrowUp"].includes(event.key)) return;
        const visible = Array.from(body.children);
        const selected = visible.findIndex(el => el.getAttribute("aria-selected") === "true");
        const next = selected < 0 ? Math.max(0, Math.ceil(viewport.scrollTop / rowHeight) - Number(body.dataset.start))
            : selected + (event.key === "ArrowDown" ? 1 : -1);
        const row = visible[next];
        if (!row) return;
        event.preventDefault();
        row.click();
        const top = (Number(body.dataset.start) + next) * rowHeight;
        if (top < viewport.scrollTop) viewport.scrollTop = top;
        else if (top + 2 * rowHeight > viewport.scrollTop + viewport.clientHeight)
            viewport.scrollTop = top + 2 * rowHeight - viewport.clientHeight;
    };
    function headers(names) {
        columns = names;
        head.replaceChildren(element("span", "idx", "#"));
        field.replaceChildren();
        viewport.style.setProperty("--idg-cols", names.length);
        viewport.setAttribute("aria-colcount", String(names.length + 1));
        names.forEach((name, i) => {
            const th = button(name, () => {
                doc.desc = doc.sort === i && !doc.desc;
                doc.sort = i;
                changed(doc);
                requery(true);
            }, "Sort by " + name);
            th.setAttribute("role", "columnheader");
            head.append(th);
            field.add(new Option(name, String(i)));
        });
    }
    function displayPage(data) {
        total = data.total;
        viewport.setAttribute("aria-rowcount", String(total + 1));
        spacer.style.height = rowHeight * total + "px";
        body.style.top = rowHeight * data.start + "px";
        body.dataset.start = data.start;
        const fragment = document.createDocumentFragment();
        for (const [index, cells] of data.values) {
            const row = element("div", "row");
            row.setAttribute("role", "row");
            row.setAttribute("aria-rowindex", String(data.start + fragment.childElementCount + 2));
            row.setAttribute("aria-selected", String(index === doc.row));
            row.onclick = () => {
                viewport.focus({ preventScroll: true });
                doc.row = index;
                for (const child of body.children) child.setAttribute("aria-selected", String(child === row));
                changed(doc);
            };
            const number = element("span", "idx", index + 1);
            number.setAttribute("role", "rowheader");
            row.append(number);
            for (const value of cells) {
                const cell = element("span", isNumber(value) ? "num" : "value", value);
                cell.title = value;
                cell.setAttribute("role", "gridcell");
                row.append(cell);
            }
            fragment.append(row);
        }
        body.replaceChildren(fragment);
    }

    let file, source, observer;
    const retry = button("Retry", () => {
        if (!ready) resolveSource(true);
    });
    const replace = button(doc.storage === "link" ? "Relink" : "Choose file", async () => {
        try {
            const selection = await choose(doc.storage === "link");
            if (!selection || !alive) return;
            await validate(selection.file);
            if (!alive) return;
            const title = selection.file.name;
            if (selection.handle) await commit(scope, { ...doc, title }, selection);
            else setFile(doc, selection.file);
            Object.assign(doc, { title, row: null, filter: "", sort: -1, scroll: 0, xScroll: 0, column: null });
            source = null;
            filter.value = "";
            refreshCatalog();
            load(selection.file);
        } catch (error) {
            if (error.name !== "AbortError") failed(error.message);
        }
    });
    function failed(message) {
        ready = false;
        terminate?.();
        notice(message, doc.storage === "import" ? [retry] : [retry, replace]);
    }
    const cancel = button("Cancel", () => failed("Reading cancelled."));
    const copy = button("Import copy", async () => {
        copy.disabled = true;
        try {
            await commit(scope, { ...doc, storage: "import" }, { file });
            doc.storage = "import";
            forgetFile(doc);
            copy.remove();
            refreshCatalog();
        } catch (error) {
            count.textContent = "Import failed. " + error.message;
            copy.disabled = false;
        }
    }, "Keep a copy in this workspace on this device");
    function receive(data) {
        if (!alive) return;
        switch (data.type) {
            case "headers": headers(data.headers); break;
            case "page": displayPage(data); break;
            case "progress":
                count.textContent = "Reading " + Math.floor(100 * data.progress) + "% · " + format(data.rows) + " rows";
                break;
            case "ready":
                doc.column = doc.column >= 0 && doc.column != null && doc.column < columns.length ? doc.column : data.column;
                field.value = String(doc.column);
                start = Math.max(0, Math.floor((doc.scroll || 0) / rowHeight) - 15);
                ready = true;
                cancel.remove();
                if (doc.storage === "open") toolbar.append(copy);
                field.disabled = filter.disabled = toggle.disabled = false;
                requery(false);
                break;
            case "summary":
                count.textContent = format(data.total) + " rows · " + columns.length + " cols";
                stats.textContent = data.count ? "Σ " + format(data.sum) + "   Mean " + format(data.sum / data.count) : "No numeric values";
                chart(plot, data);
                spacer.style.height = rowHeight * data.total + "px";
                viewport.scrollTop = doc.scroll || 0;
                viewport.scrollLeft = doc.xScroll || 0;
                inspect(data.total);
                windowRows();
                break;
            case "error": failed(data.message); break;
        }
    }
    function load(blob) {
        if (!alive) return;
        file = blob;
        terminate?.();
        ready = false;
        last = -1;
        stats.textContent = "";
        plot.replaceChildren();
        head.replaceChildren();
        body.replaceChildren();
        field.disabled = filter.disabled = toggle.disabled = true;
        toolbar.replaceChildren(mode, filter, toggle, cancel);
        summary.replaceChildren(count, field, stats);
        count.textContent = "Reading file…";
        root.replaceChildren(toolbar, plot, viewport, summary);
        observer = new ResizeObserver(() => { last = -1; windowRows(); });
        observer.observe(viewport);
        let local, received = false;
        terminate = () => {
            worker?.terminate();
            local?.abort();
            observer?.disconnect();
        };
        function fallback() {
            worker?.terminate();
            if (!alive) return;
            local = new AbortController();
            launch = engine(receive, local.signal);
            launch({ type: "load", file });
        }
        try {
            worker = new Worker(import.meta.url, { type: "module" });
            worker.onmessage = event => { received = true; receive(event.data); };
            worker.onerror = event => {
                event.preventDefault();
                if (!received) fallback();
                else failed("This dataset could not be loaded. Try a smaller file.");
            };
            launch = data => worker.postMessage(data);
            launch({ type: "load", file });
        } catch { fallback(); }
    }
    async function resolveSource(authorize = false) {
        try {
            if (doc.storage === "import" || doc.storage === "link") {
                source ||= await registry(scope, "get", doc.id);
                if (!source) return failed("This source is unavailable in the current local workspace.");
                if (source.handle) {
                    const permission = authorize ? await source.handle.requestPermission() : await source.handle.queryPermission();
                    if (permission !== "granted") {
                        return notice("Allow access to read this linked file.", [button("Allow access", () => resolveSource(true)), replace]);
                    }
                    load(await source.handle.getFile());
                } else load(source.file);
            } else {
                const preview = getFile(doc);
                if (preview) load(preview);
                else failed("Preview files are temporary. Choose the file again to reopen it.");
            }
        } catch (error) {
            failed(error.name === "NotFoundError" ? "The linked file has moved or was removed." : error.message);
        }
    }
    notice("Locating dataset…");
    resolveSource();
    return cleanup;
}
