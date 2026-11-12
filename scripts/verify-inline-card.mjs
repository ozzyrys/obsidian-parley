import { readFileSync, existsSync, writeFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const REPO_ROOT = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const ROOT = process.argv[2] ?? resolve(REPO_ROOT, ".tmp/obsidian-smoke");
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function waitFor(fn, timeoutMs, label) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const value = await fn();
    if (value) return value;
    await sleep(250);
  }
  throw new Error(`TIMEOUT waiting for ${label}`);
}

const cdpPort = await waitFor(
  async () => {
    if (!existsSync(`${ROOT}/profile/DevToolsActivePort`)) return null;
    const port = readFileSync(`${ROOT}/profile/DevToolsActivePort`, "utf8").split("\n")[0];
    try {
      const res = await fetch(`http://127.0.0.1:${port}/json/version`, { signal: AbortSignal.timeout(1000) });
      if (res.ok) return port;
    } catch {}
    return null; // stale file or not listening yet
  },
  90_000,
  "CDP endpoint",
);
console.log("CDP port:", cdpPort);

const list = await (await fetch(`http://127.0.0.1:${cdpPort}/json/list`)).json();
const page = list.find((t) => t.type === "page" && t.url.startsWith("app://obsidian.md"));
if (!page) throw new Error("no obsidian page target: " + JSON.stringify(list.map((t) => t.url)));

const ws = new WebSocket(page.webSocketDebuggerUrl);
await new Promise((res, rej) => { ws.onopen = res; ws.onerror = () => rej(new Error("ws connect failed")); });

let nextId = 1;
const pending = new Map();
const logs = [];
ws.onmessage = (ev) => {
  const msg = JSON.parse(ev.data);
  if (msg.id && pending.has(msg.id)) { pending.get(msg.id)(msg); pending.delete(msg.id); }
  else if (msg.method === "Runtime.consoleAPICalled") logs.push(msg.params.args.map((a) => a.value ?? a.description ?? "").join(" "));
};
const send = (method, params = {}) => new Promise((resolve) => {
  const id = nextId++;
  pending.set(id, resolve);
  ws.send(JSON.stringify({ id, method, params }));
});
await send("Runtime.enable");
await send("Input.enable").catch(() => {});

async function evaluate(expression) {
  const res = await send("Runtime.evaluate", { expression, awaitPromise: true, returnByValue: true });
  if (res.result?.exceptionDetails) throw new Error("evaluate failed: " + JSON.stringify(res.result.exceptionDetails).slice(0, 400));
  return res.result?.result?.value;
}

// Real mouse click at element center (fires the CM6 domEventHandlers click).
async function clickSelector(selectorExpr) {
  const box = await evaluate(
    `(() => { const el = ${selectorExpr}; if (!el) return null; const r = el.getBoundingClientRect(); return { x: r.left + r.width / 2, y: r.top + r.height / 2 }; })()`,
  );
  if (!box) throw new Error("click target not found");
  await send("Input.dispatchMouseEvent", { type: "mousePressed", x: box.x, y: box.y, button: "left", clickCount: 1 });
  await send("Input.dispatchMouseEvent", { type: "mouseReleased", x: box.x, y: box.y, button: "left", clickCount: 1 });
}

// 0. Trust modal (fresh profile)
const trustState = await waitFor(
  async () => evaluate("(() => { const pluginLoaded = !!(window.app && app.plugins && app.plugins.plugins.parley); const modal = document.querySelector('.modal.mod-trust-folder'); if (!pluginLoaded && modal) return 'trust-modal'; return pluginLoaded ? 'plugin-loaded' : null; })()"),
  60_000,
  "plugin load or trust dialog",
);
if (trustState === "trust-modal") {
  const clicked = await evaluate("(() => { const buttons = [...document.querySelectorAll('.modal.mod-trust-folder .modal-button-container button')]; const trust = buttons.find((b) => /trust author and enable/i.test(b.textContent)); if (!trust) return false; trust.click(); return true; })()");
  if (!clicked) throw new Error("trust modal present but Trust button not found");
  console.log("OK clicked 'Trust author and enable plugins'");
  await sleep(1000);
  await evaluate("(() => { const m = document.querySelector('.modal.mod-settings'); if (!m) return 'no-settings-modal'; const btn = m.querySelector('button.mod-close, .setting-toggle-close'); if (btn) { btn.click(); return 'closed-settings'; } return 'settings-open-no-close-btn'; })()");
}

// 1. Plugin + daemon
await waitFor(async () => evaluate("!!(window.app && app.plugins && app.plugins.plugins.parley)"), 60_000, "plugin load");
console.log("OK plugin loaded");
const conn = await (async () => {
  try {
    return await waitFor(async () => {
      const s = await evaluate("(() => { const p = app.plugins.plugins.parley; if (!p) return null; const st = p.store.getState(); return { connected: st.connected, vaultId: st.vaultId, error: st.connectionError }; })()");
      return s && s.connected ? s : null;
    }, 5_000, "daemon connection");
  } catch (err) {
    console.log("--- last log entries ---");
    for (const line of logs.slice(-20)) console.log(line);
    throw err;
  }
})();
console.log("OK daemon connected, vaultId:", conn.vaultId);

// 2. Open the note
await evaluate("(async () => { const f = app.vault.getAbstractFileByPath('notes/hello.md'); if (!f) throw new Error('note missing'); await app.workspace.getLeaf(false).openFile(f); })()");
await sleep(1500);
console.log("OK note opened");

// 3. Reset: delete all existing threads so only ours exists (deterministic demo state)
const runtime = JSON.parse(readFileSync(`${ROOT}/daemon-data/runtime.json`, "utf8"));
const restBase = `http://${runtime.host}:${runtime.port}`;
const restHeaders = { "Content-Type": "application/json", Authorization: `Bearer ${runtime.token}`, Origin: "app://obsidian.md" };
{
  const listRes = await fetch(`${restBase}/v1/vaults/${conn.vaultId}/threads`, { headers: restHeaders });
  if (listRes.ok) {
    const listBody = await listRes.json();
    for (const t of listBody.threads ?? []) {
      await fetch(`${restBase}/v1/vaults/${conn.vaultId}/threads/${t.thread?.id ?? t.id}`, { method: "DELETE", headers: restHeaders });
    }
  }
}
await sleep(500); // let WS events settle

// Create a thread via REST (distinctive body so the card content is verifiable)
const rawNote = readFileSync(`${ROOT}/vault/notes/hello.md`, "utf8");
const lf = rawNote.replace(/\r\n/g, "\n");
const target = "This is a smoke note.";
const so = lf.indexOf(target);
if (so < 0) throw new Error("target text not found in note");
const eo = so + target.length;
const lineOf = (off) => lf.slice(0, off).split("\n").length;
const anchor = {
  kind: "markdown_text", status: "attached", exact: target, current_text: target,
  prefix: lf.slice(Math.max(0, so - 48), so), suffix: lf.slice(eo, Math.min(lf.length, eo + 48)),
  start_offset: so, end_offset: eo, start_line: lineOf(so), end_line: lineOf(Math.max(so, eo - 1)),
};
const created = await fetch(`${restBase}/v1/vaults/${conn.vaultId}/threads`, {
  method: "POST",
  headers: restHeaders,
  body: JSON.stringify({ file_path: "notes/hello.md", anchor, body: "INLINE-CARD-PROOF comment body", pending_state: "draft" }),
});
if (!created.ok) throw new Error("create thread failed: " + created.status + " " + (await created.text()));
const createdBody = await created.json();
const threadId = createdBody.thread?.id;
if (!threadId) throw new Error("no thread id in create response: " + JSON.stringify(createdBody).slice(0, 200));
console.log("OK thread created:", threadId);

// 4. Thread reaches the plugin store via WS, anchor decoration renders (targeting OUR thread id)
await waitFor(async () => {
  const n = await evaluate(`(() => { const p = app.plugins.plugins.parley; return p ? p.store.getState().vaultThreadSummaries.some((t) => t.thread?.id === "${threadId}") : false; })()`);
  return n ? true : null;
}, 15_000, "our thread in plugin store");
console.log("OK thread in store");
await waitFor(async () => evaluate(`!!document.querySelector('.parley-cm-anchor-attached[data-parley-thread-id="${threadId}"]')`), 15_000, "anchor decoration");
console.log("OK anchor decoration rendered");

// 5. Click the anchored text -> inline card widget appears in document flow
await clickSelector(`document.querySelector('.parley-cm-anchor-attached[data-parley-thread-id="${threadId}"]')`);
const cardOk = await waitFor(async () => {
  const s = await evaluate("(() => { const c = document.querySelector('.parley-inline-thread-card'); if (!c) return null; const r = c.getBoundingClientRect(); const a = document.querySelector('[data-parley-thread-id]'); const ar = a ? a.getBoundingClientRect() : null; return { hasProof: c.textContent.includes('INLINE-CARD-PROOF'), w: Math.round(r.width), h: Math.round(r.height), belowAnchor: ar ? r.top >= ar.bottom - 1 : null, rightAligned: (() => { const col = document.querySelector('.markdown-preview-view, .cm-content'); if (!col) return null; const cr = col.getBoundingClientRect(); return Math.round(cr.right - r.right); })() }; })()");
  return s && s.hasProof ? s : null;
}, 15_000, "inline card with thread content");
console.log("OK inline card open:", JSON.stringify(cardOk));
if (cardOk.belowAnchor === false) throw new Error("card is not below the anchored line");

// 5b. The reply textarea inside the card must be focusable (CM6 must not steal focus)
const taBox = await evaluate("(() => { const el = document.querySelector('.parley-inline-thread-card .parley-textarea'); if (!el) return null; const r = el.getBoundingClientRect(); return { x: r.left + r.width / 2, y: r.top + r.height / 2 }; })()");
if (!taBox) throw new Error("reply textarea not found in card");
await send("Input.dispatchMouseEvent", { type: "mousePressed", x: taBox.x, y: taBox.y, button: "left", clickCount: 1 });
await send("Input.dispatchMouseEvent", { type: "mouseReleased", x: taBox.x, y: taBox.y, button: "left", clickCount: 1 });
await sleep(300);
const focused = await evaluate("(() => { const a = document.activeElement; return a?.classList?.contains('parley-textarea') ? (a.getAttribute('placeholder') ?? 'reply textarea') : null; })()");
if (!focused) throw new Error("reply textarea did not receive focus: activeElement=" + String(await evaluate("document.activeElement?.tagName")));
console.log("OK reply textarea focused:", focused);

// Icon glyphs must actually render (Obsidian's global button padding once collapsed them to 0 width).
const iconW = await evaluate("(() => { const s = document.querySelector('.parley-inline-thread-card-header svg'); return s ? Math.round(s.getBoundingClientRect().width) : -1; })()");
if (!iconW || iconW < 12) throw new Error("header icon collapsed: width=" + iconW);
console.log("OK header icons rendered:", iconW, "px wide");

// 6. Screenshot with the card open
const shot = await send("Page.captureScreenshot", { format: "png" });
writeFileSync(`${ROOT}/inline-card-demo.png`, Buffer.from(shot.result.data, "base64"));
console.log("OK screenshot ->", `${ROOT}/inline-card-demo.png`);

// 7. Close via the card's x button -> widget removed
await clickSelector("document.querySelector('.parley-inline-thread-card-close')");
const closed = await waitFor(async () => !await evaluate("!!document.querySelector('.parley-inline-thread-card')"), 10_000, "card removed after close");
console.log("OK card closed via x button");

// 8. Re-open by clicking the anchor again (toggle works)
await clickSelector("document.querySelector('.parley-cm-anchor-attached[data-parley-thread-id]')");
await waitFor(async () => await evaluate("!!document.querySelector('.parley-inline-thread-card')"), 10_000, "card re-opened");
console.log("OK card re-opened by anchor click");

const shot2 = await send("Page.captureScreenshot", { format: "png" });
writeFileSync(`${ROOT}/inline-card-demo-reopen.png`, Buffer.from(shot2.result.data, "base64"));
console.log("ALL CHECKS PASSED");
ws.close();
process.exit(0);
