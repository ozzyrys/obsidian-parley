import { readFileSync, existsSync, writeFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

// Root of the isolated smoke env (profile/, vault/, daemon-data/). Override with a CLI arg or PARLEY_SMOKE_ROOT.
const REPO_ROOT = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const ROOT = process.argv[2] ?? process.env.PARLEY_SMOKE_ROOT ?? resolve(REPO_ROOT, ".tmp/obsidian-smoke");
const portFile = `${ROOT}/profile/DevToolsActivePort`;

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function waitFor(fn, timeoutMs, label) {
  const deadline = Date.now() + timeoutMs;
  while (Date.now() < deadline) {
    const value = await fn();
    if (value) {
      return value;
    }
    await sleep(250);
  }
  throw new Error(`TIMEOUT waiting for ${label}`);
}

const cdpPort = await waitFor(
  async () => (existsSync(portFile) ? readFileSync(portFile, "utf8").split("\n")[0] : null),
  60_000,
  "DevToolsActivePort",
);
console.log("CDP port:", cdpPort);

const list = await (await fetch(`http://127.0.0.1:${cdpPort}/json/list`)).json();
console.log("targets:", JSON.stringify(list.map((t) => `${t.type}:${t.url}`)));
const page = list.find((t) => t.type === "page" && t.url.startsWith("app://obsidian.md"));
if (!page) {
  throw new Error("no obsidian page target: " + JSON.stringify(list.map((t) => t.url)));
}

const ws = new WebSocket(page.webSocketDebuggerUrl);
await new Promise((resolve, reject) => {
  ws.onopen = resolve;
  ws.onerror = () => reject(new Error("ws connect failed"));
});

let nextId = 1;
const pending = new Map();
const logs = [];
ws.onmessage = (ev) => {
  const msg = JSON.parse(ev.data);
  if (msg.id && pending.has(msg.id)) {
    pending.get(msg.id)(msg);
    pending.delete(msg.id);
  } else if (msg.method === "Runtime.consoleAPICalled") {
    logs.push(msg.params.args.map((a) => a.value ?? a.description ?? "").join(" "));
  } else if (msg.method === "Log.entryAdded") {
    logs.push(`[log:${msg.params.entry.level}] ${msg.params.entry.text}`);
  }
};

const send = (method, params = {}) =>
  new Promise((resolve) => {
    const id = nextId++;
    pending.set(id, resolve);
    ws.send(JSON.stringify({ id, method, params }));
  });

await send("Runtime.enable");
await send("Log.enable");
await send("Page.enable");

async function evaluate(expression) {
  const res = await send("Runtime.evaluate", { expression, awaitPromise: true, returnByValue: true });
  if (res.result?.exceptionDetails) {
    throw new Error("evaluate failed: " + JSON.stringify(res.result.exceptionDetails).slice(0, 500));
  }
  return res.result?.result?.value;
}

// 0. If Obsidian shows the "Do you trust the author of this vault?" modal,
//    click "Trust author and enable plugins" (mirrors the manual click).
const trustState = await waitFor(
  async () => {
    const s = await evaluate(
      "(() => { const pluginLoaded = !!(window.app && app.plugins && app.plugins.plugins.parley); const modal = document.querySelector('.modal.mod-trust-folder'); if (!pluginLoaded && modal) return 'trust-modal'; return pluginLoaded ? 'plugin-loaded' : null; })()",
    );
    return s;
  },
  60_000,
  "plugin load or trust dialog",
);
if (trustState === "trust-modal") {
  const clicked = await evaluate(
    "(() => { const buttons = [...document.querySelectorAll('.modal.mod-trust-folder .modal-button-container button')]; const trust = buttons.find((b) => /trust author and enable/i.test(b.textContent)); if (!trust) return false; trust.click(); return true; })()",
  );
  if (!clicked) {
    throw new Error("trust modal present but Trust button not found");
  }
  console.log("OK clicked 'Trust author and enable plugins'");
  // The trust click also opens Settings (community-plugins tab); close it so it
  // doesn't cover the editor for the rest of the run.
  await sleep(1000);
  const closed = await evaluate(
    "(() => { const m = document.querySelector('.modal.mod-settings'); if (!m) return 'no-settings-modal'; const btn = m.querySelector('button.mod-close, .setting-toggle-close, [aria-label*=\"lose\" i]'); if (btn) { btn.click(); return 'closed-settings'; } return 'settings-open-no-close-btn'; })()",
  );
  console.log("settings:", closed);
}

// 1. Plugin loaded
await waitFor(
  async () => evaluate("!!(window.app && app.plugins && app.plugins.plugins.parley)"),
  60_000,
  "plugin load",
);
console.log("OK plugin loaded");

// 2. Daemon connection (local loopback: >5 s means it is broken)
const conn = await waitFor(
  async () => {
    const s = await evaluate(
      "(() => { const p = app.plugins.plugins.parley; if (!p) return null; const st = p.store.getState(); return { connected: st.connected, vaultId: st.vaultId, error: st.connectionError }; })()",
    );
    return s && s.connected ? s : null;
  },
  5_000,
  "daemon connection",
).catch(async (err) => {
  const state = await evaluate(
    "(() => { const p = app.plugins.plugins.parley; if (!p) return 'plugin missing'; const st = p.store.getState(); return JSON.stringify({ connected: st.connected, vaultId: st.vaultId, error: st.connectionError }); })()",
  ).catch(() => "state read failed");
  console.log("store state at failure:", state);
  console.log("--- last console/log entries ---");
  for (const line of logs.slice(-20)) console.log(line);
  throw err;
});
console.log("OK connected:", JSON.stringify(conn));

// 3. Open the note
await evaluate(
  "(async () => { const f = app.vault.getAbstractFileByPath('notes/hello.md'); if (!f) throw new Error('note missing'); await app.workspace.getLeaf(false).openFile(f); })()",
);
await sleep(1500);
console.log("OK note opened");

// 4. Create a thread straight through the daemon REST API
const runtime = JSON.parse(readFileSync(`${ROOT}/daemon-data/runtime.json`, "utf8"));
console.log("daemon:", runtime.host, runtime.port, "pid", runtime.pid);

const rawNote = readFileSync(`${ROOT}/vault/notes/hello.md`, "utf8");
const lf = rawNote.replace(/\r\n/g, "\n");
const target = "This is a smoke note.";
const so = lf.indexOf(target);
if (so < 0) throw new Error("target text not found in note");
const eo = so + target.length;
const lineOf = (off) => lf.slice(0, off).split("\n").length; // 1-based inclusive
const anchor = {
  kind: "markdown_text",
  status: "attached",
  exact: target,
  current_text: target,
  prefix: lf.slice(Math.max(0, so - 48), so),
  suffix: lf.slice(eo, Math.min(lf.length, eo + 48)),
  start_offset: so,
  end_offset: eo,
  start_line: lineOf(so),
  end_line: lineOf(Math.max(so, eo - 1)),
};

const restBase = `http://${runtime.host}:${runtime.port}`;
const headers = {
  "Content-Type": "application/json",
  Authorization: `Bearer ${runtime.token}`,
  Origin: "app://obsidian.md",
};

const created = await fetch(`${restBase}/v1/vaults/${conn.vaultId}/threads`, {
  method: "POST",
  headers,
  body: JSON.stringify({ file_path: "notes/hello.md", anchor, body: "smoke thread", pending_state: "draft" }),
});
if (!created.ok) throw new Error("create thread failed: " + created.status + " " + (await created.text()));
const createdBody = await created.json();
console.log("OK thread created:", createdBody.thread?.id ?? JSON.stringify(createdBody).slice(0, 120));

// 5. Plugin store picks it up via WS event
const seen = await waitFor(
  async () => {
    const n = await evaluate(
      "(() => { const p = app.plugins.plugins.parley; return p ? p.store.getState().vaultThreadSummaries.length : -1; })()",
    );
    return n >= 1 ? n : null;
  },
  30_000,
  "thread in plugin store",
);
console.log("OK thread in store:", seen);

const regAtEvent = await evaluate(
  "(() => { const p = app.plugins.plugins.parley; if (!p || !p.cm6Views) return 'no map'; return JSON.stringify({ keys: [...p.cm6Views.keys()], sizes: [...p.cm6Views.values()].map((a) => a.length) }); })()",
);
console.log("registry at event time:", regAtEvent);

// 6. Probe the CM6 EditorView surface, then expect the anchor decoration
const probe = await evaluate(
  "(() => { const leaf = app.workspace.getLeavesOfType('markdown')[0]; const v = leaf?.view; if (!v) return 'no markdown leaf'; const found = []; let obj = v; while (obj && obj !== Object.prototype) { for (const k of Object.getOwnPropertyNames(obj)) { try { const val = v[k]; if (val && val.state && typeof val.dispatch === 'function' && val.state.doc) found.push(k); } catch {} } obj = Object.getPrototypeOf(obj); } return JSON.stringify({ ownKeys: Object.keys(v), cm6Props: found }); })()",
);
console.log("cm6 probe:", probe);

const regProbe = await evaluate(
  "(() => { const p = app.plugins.plugins.parley; if (!p || !p.cm6Views) return 'no cm6Views map'; return JSON.stringify({ keys: [...p.cm6Views.keys()], sizes: [...p.cm6Views.values()].map((a) => a.length) }); })()",
);
console.log("registry probe:", regProbe);

const deco = await waitFor(
  async () => evaluate("document.querySelectorAll('.parley-cm-anchor-attached').length"),
  5_000,
  "CM6 anchor decoration",
).catch(async (err) => {
  const extra = await evaluate(
    "(() => { const p = app.plugins.plugins.parley; const s = p?.store?.getState?.(); const t = s?.vaultThreadSummaries?.[0]?.thread; if (!t) return 'no thread in store'; return JSON.stringify({ id: t.id, status: t.status, anchor: t.anchor }); })()",
  ).catch(() => "probe failed");
  console.log("store thread dump:", extra);
  const diag = await evaluate(
    "(async () => { const sleep = (ms) => new Promise((r) => setTimeout(r, ms)); const p = app.plugins.plugins.parley; const views = [...(p?.cm6Views?.values() ?? [])].flat(); if (!views.length) return 'no registered views'; const v = views[0]; const out = { destroyed: v.destroyed, updateState: v.updateState }; try { const docBefore = v.state.doc.length; v.dispatch({ changes: { from: 0, to: 0, insert: 'X' } }); await sleep(400); out.docChangeRendered = v.state.doc.length === docBefore + 1 && v.contentDOM.textContent.startsWith('X'); v.dispatch({ changes: { from: 0, to: 1 } }); await sleep(200); const s = p.store.getState(); const thread = s.vaultThreadSummaries[0]?.thread; if (thread && p._debugEffect) { const tr = v.state.update({ effects: [p._debugEffect.of({ filePath: 'notes/hello.md', threads: [thread], selectedThreadId: null })] }); v.update([tr]); await sleep(400); } out.marksAfterDirectUpdate = v.contentDOM.querySelectorAll('.parley-cm-anchor-attached').length; out.docLenNow = v.state.doc.length; } catch (e) { out.err = String(e && e.stack || e); } return JSON.stringify(out); })()",
  ).catch(() => "probe failed");
  console.log("diag probe:", diag);
  console.log("--- last console/log entries ---");
  for (const line of logs.slice(-30)) console.log(line);
  throw err;
});
console.log("OK CM6 decorations:", deco);

// 7. Threads sidebar view
await evaluate(
  "(async () => { const ok = await app.commands.executeCommandById('parley:open-threads-panel'); if (!ok) { const leaf = app.workspace.getLeaf('tab'); await leaf.setViewState({ type: 'parley-threads-view' }); } })()",
);
const cards = await waitFor(
  async () => evaluate("document.querySelectorAll('.parley-thread-card').length"),
  10_000,
  "sidebar thread card",
).catch(async (err) => {
  const extra = await evaluate(
    "(() => { const p = app.plugins.plugins.parley; const s = p?.store?.getState?.(); return JSON.stringify({ sidebarInDom: !!document.querySelector('.parley-threads-sidebar'), emptyMsg: document.querySelector('.parley-threads-empty')?.textContent ?? null, activeFilePath: s?.activeFilePath ?? null, scope: s?.sidebarScope ?? null, filter: s?.statusFilter ?? null, summaries: (s?.vaultThreadSummaries ?? []).length }); })()",
  ).catch(() => "probe failed");
  console.log("sidebar failure extra:", extra);
  throw err;
});
console.log("OK sidebar cards:", cards);

// 8. Skills status (vault-scoped auto-install on vault register)
const skillsRes = await fetch(`${restBase}/v1/vaults/${conn.vaultId}/skills/status`, { headers });
const skills = await skillsRes.json();
console.log("skills status:", JSON.stringify(skills).slice(0, 300));
if (!Array.isArray(skills.targets) || skills.targets.length !== 1 || !skills.targets[0].installed || !skills.targets[0].up_to_date) {
  throw new Error("unexpected skill targets");
}

// 9. Screenshot for the record
const shot = await send("Page.captureScreenshot", { format: "png" });
writeFileSync(`${ROOT}/smoke.png`, Buffer.from(shot.result.data, "base64"));
console.log("OK screenshot saved");

console.log("--- last console/log entries ---");
for (const line of logs.slice(-20)) console.log(line);
console.log("SMOKE PASS");
process.exit(0);
