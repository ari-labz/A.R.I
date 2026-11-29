// Release smoke test: real chats against a running dev ARI (ARI_DEVMODE=1, laptop). Run before tagging a release.
//   ARI_TOKEN=ari_pat_… node scripts/smoke/smoke.mjs [filter]
// ARI_URL defaults to http://localhost:5074. Exits 1 when any case fails.
import { cases, alwaysBad } from "./cases.mjs";

const base  = (process.env.ARI_URL ?? "http://localhost:5074") + "/api/v1";
const token = process.env.ARI_TOKEN;
if (!token) { console.error("Set ARI_TOKEN to a personal token (control panel → your account → tokens)."); process.exit(2); }
const auth = { Authorization: `Bearer ${token}` };
const api  = (path, opts = {}) => fetch(base + path, { ...opts, headers: { ...auth, "Content-Type": "application/json", ...(opts.headers ?? {}) } });

async function toolNames() {
  const r = await api("/me/tools").catch(() => null);
  if (!r?.ok) return null;
  const j = await r.json().catch(() => null);
  return Array.isArray(j) ? new Set(j.map(t => t.name ?? t)) : null;
}

async function run(c) {
  const key = (await (await api("/threads", { method: "POST", body: "{}" })).json()).key;
  const started = Date.now();
  const res = await api(`/threads/${key}/messages`, { method: "POST", body: JSON.stringify({ prompt: c.prompt }) });
  let last = "";
  const reader = res.body.getReader(); const dec = new TextDecoder(); let buf = "";
  for (;;) {
    const { done, value } = await reader.read(); if (done) break;
    buf += dec.decode(value, { stream: true });
    let i; while ((i = buf.indexOf("\n\n")) >= 0) {
      const data = buf.slice(0, i).replace(/^data: ?/gm, ""); buf = buf.slice(i + 2);
      if (data && !data.startsWith("[")) last = data.replace(/\\n/g, "\n");
    }
  }
  const seconds = (Date.now() - started) / 1000;
  await api(`/threads/${key}`, { method: "DELETE" }).catch(() => {});

  const tools = [...last.matchAll(/<!--ari-tool-(?:done|start|error):([\w.-]+)/g)].map(m => m[1]);
  const text  = last.replace(/<!--[\s\S]*?-->/g, "").trim();
  const fails = [];
  for (const b of alwaysBad) if (b.re.test(text)) fails.push(b.why);
  if (c.match && !c.match.test(text)) fails.push(`reply lacks ${c.match}`);
  if (c.avoid && c.avoid.test(text)) fails.push(`reply has ${c.avoid}`);
  if (c.tool && !tools.some(t => c.tool.test(t))) fails.push(`no ${c.tool} call (made: ${tools.join(", ") || "none"})`);
  if (c.maxTools && tools.length > c.maxTools) fails.push(`${tools.length} tool calls, limit ${c.maxTools}`);
  if (c.maxSeconds && seconds > c.maxSeconds) fails.push(`took ${seconds.toFixed(0)} s, limit ${c.maxSeconds}`);
  return { fails, seconds, text };
}

const filter = process.argv[2];
const have = await toolNames();
let passed = 0, failed = 0, skipped = 0;
for (const c of cases) {
  if (filter && !c.name.includes(filter)) continue;
  if (c.needs && have && !have.has(c.needs)) { skipped++; console.log(`  skip  ${c.name} (no ${c.needs})`); continue; }
  try {
    const r = await run(c);
    if (r.fails.length === 0) { passed++; console.log(`  ok    ${c.name}  (${r.seconds.toFixed(0)} s)`); }
    else { failed++; console.log(`  FAIL  ${c.name}  (${r.seconds.toFixed(0)} s): ${r.fails.join("; ")}\n        ${r.text.slice(0, 200).replace(/\n/g, " ")}`); }
  } catch (e) { failed++; console.log(`  FAIL  ${c.name}: ${e.message}`); }
}
console.log(`\n${passed} passed, ${failed} failed, ${skipped} skipped`);
process.exit(failed === 0 ? 0 : 1);
