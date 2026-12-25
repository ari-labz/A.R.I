// Release smoke test: real chats against a running dev ARI (ARI_DEVMODE=1, laptop). Run before tagging a release.
//   ARI_TOKEN=ari_pat_… node scripts/smoke/smoke.mjs [filter]
// ARI_URL defaults to http://localhost:5074. Exits 1 when any case fails.
import { cases, alwaysBad } from "./cases.mjs";

const base  = (process.env.ARI_URL ?? "http://localhost:5074") + "/api/v1";
const token = process.env.ARI_TOKEN;
if (!token) { console.error("Set ARI_TOKEN to a personal token (control panel → your account → tokens)."); process.exit(2); }
const auth = { Authorization: `Bearer ${token}` };
const api  = (path, opts = {}) => fetch(base + path, { ...opts, headers: { ...auth, "Content-Type": "application/json", ...(opts.headers ?? {}) } });

// Drawing comes from a plugin when one is installed, whatever the built-in module says.
async function drawingWorks() {
  const list = await (await api("/admin/plugins")).json();
  const owner = (Array.isArray(list) ? list : list.plugins).find(p => p.enabled && p.tools?.some(t => t.name === "generate_image"));
  return owner ? owner.state === "running" : (await (await api("/admin/imageGen/status")).json()).ready === true;
}
const canDraw = await drawingWorks();

// Only some tools leave a card in the reply, so what was called is read from the turn's own record.
async function toolsUsed(key) {
  const thread = await (await api(`/admin/debug/threads/${key}`)).json();
  return thread.history.flatMap(i => i.trace ?? []).filter(t => t.kind === "tool_call" || t.kind === "tool_result").map(t => ({ name: t.name, args: t.args ?? "", result: t.kind === "tool_result" ? t.text ?? "" : null }));
}

// Nobody is there to approve anything, so every request is refused at once. That still shows the right tool was chosen and that it asked first.
async function refuseApprovals(key, signal) {
  const res = await api(`/threads/${key}/watch`, { signal });
  const dec = new TextDecoder(); let buf = "";
  for await (const chunk of res.body) {
    buf += dec.decode(chunk, { stream: true });
    let i; while ((i = buf.indexOf("\n\n")) >= 0) {
      const id = buf.slice(0, i).match(/"approval":\{"id":"([^"]+)"/)?.[1]; buf = buf.slice(i + 2);
      if (id) await api(`/threads/${key}/approvals/${id}`, { method: "POST", body: JSON.stringify({ decision: "deny" }) });
    }
  }
}

const reminderIds = async () => (await (await api("/admin/calendar?days=7")).json()).reminders.map(r => r.id);

async function run(c) {
  const key = (await (await api("/threads", { method: "POST", body: "{}" })).json()).key;
  const started = Date.now();
  const watching = new AbortController();
  refuseApprovals(key, watching.signal).catch(() => {});
  const res = await api(`/threads/${key}/messages`, { method: "POST", body: JSON.stringify({ prompt: c.prompt }) });
  let last = "";
  const reader = res.body.getReader(); const dec = new TextDecoder(); let buf = "";
  for (;;) {
    const { done, value } = await reader.read(); if (done) break;
    buf += dec.decode(value, { stream: true });
    let i; while ((i = buf.indexOf("\n\n")) >= 0) {
      // Lines starting with a colon only keep the connection open.
      const data = buf.slice(0, i).replace(/^:.*\n?/gm, "").replace(/^data: ?/gm, ""); buf = buf.slice(i + 2);
      if (data && !data.startsWith("[")) last = data.replace(/\\n/g, "\n");
    }
  }
  const seconds = (Date.now() - started) / 1000;
  watching.abort();
  const used = await toolsUsed(key), calls = used.filter(t => t.result === null), tools = calls.map(t => t.name);
  await api(`/threads/${key}`, { method: "DELETE" }).catch(() => {});

  const text  = last.replace(/<!--[\s\S]*?-->/g, "").trim();
  const fails = [];
  for (const b of alwaysBad) if (b.re.test(text)) fails.push(b.why);
  if (c.match && !c.match.test(text)) fails.push(`reply lacks ${c.match}`);
  if (c.avoid && c.avoid.test(text)) fails.push(`reply has ${c.avoid}`);
  if (c.tool && !tools.some(t => c.tool.test(t))) fails.push(`no ${c.tool} call (made: ${tools.join(", ") || "none"})`);
  if (c.args && !calls.some(t => c.tool.test(t.name) && c.args.test(t.args))) fails.push(`no ${c.tool} call with ${c.args}`);
  // What the tool really did, whatever she asked it for.
  if (c.result && !used.some(t => c.tool.test(t.name) && c.result.test(t.result ?? ""))) fails.push(`no ${c.tool} result with ${c.result}`);
  if (c.maxTools && tools.length > c.maxTools) fails.push(`${tools.length} tool calls, limit ${c.maxTools}`);
  if (c.maxSeconds && seconds > c.maxSeconds) fails.push(`took ${seconds.toFixed(0)} s, limit ${c.maxSeconds}`);
  return { fails, seconds, text };
}

const filter = process.argv[2];
const remindersBefore = new Set(await reminderIds());
let passed = 0, failed = 0, skipped = 0;
for (const c of cases) {
  if (filter && !c.name.includes(filter)) continue;
  if (c.needsImages && !canDraw) { skipped++; console.log(`  skip  ${c.name} (image generation is off)`); continue; }
  try {
    const r = await run(c);
    if (r.fails.length === 0) { passed++; console.log(`  ok    ${c.name}  (${r.seconds.toFixed(0)} s)`); }
    else { failed++; console.log(`  FAIL  ${c.name}  (${r.seconds.toFixed(0)} s): ${r.fails.join("; ")}\n        ${r.text.slice(0, 200).replace(/\n/g, " ")}`); }
  } catch (e) { failed++; console.log(`  FAIL  ${c.name}: ${e.message}`); }
}
for (const id of await reminderIds())
  if (!remindersBefore.has(id)) await api(`/admin/calendar/entries/${id}`, { method: "DELETE" });
console.log(`\n${passed} passed, ${failed} failed, ${skipped} skipped`);
process.exit(failed === 0 ? 0 : 1);
