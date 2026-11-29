#!/usr/bin/env node
// Run one task on ARI without opening the chat: makes a conversation (bound to a project if given), sends the task,
// waits until Ari has finished, prints her final reply, and exits 0 (or 1 if it failed). Needs Node 18+.
//
//   ARI_URL=https://ari.example ARI_TOKEN=ari_pat_… node ari-task.mjs "update the dependencies and run the build" [--project <id>] [--pipeline code] [--keep]
//
// The token is a personal token from the control panel; the task runs with that person's permissions.
// --keep leaves the conversation open in the app afterwards (it is closed by default).

const args = process.argv.slice(2);
const flag = (name) => { const i = args.indexOf(name); if (i < 0) return undefined; const v = args[i + 1]; args.splice(i, 2); return v; };
const keep = args.includes("--keep"); if (keep) args.splice(args.indexOf("--keep"), 1);
const projectId = flag("--project");
const pipeline  = flag("--pipeline");
const prompt    = args.join(" ").trim() || (await readStdin());
const base      = (process.env.ARI_URL ?? "http://localhost:5074").replace(/\/$/, "") + "/api/v1";
const token     = process.env.ARI_TOKEN;

if (!token)  fail("Set ARI_TOKEN to a personal token.");
if (!prompt) fail("Give the task as an argument or on stdin.");

const headers = { Authorization: `Bearer ${token}`, "Content-Type": "application/json" };
const made = await fetch(`${base}/threads`, { method: "POST", headers, body: JSON.stringify({ projectId, pipeline }) });
if (!made.ok) fail(`Couldn't start a conversation: ${made.status} ${await made.text()}`);
const { key } = await made.json();
console.error(`[ari-task] conversation ${key}`);

const res = await fetch(`${base}/threads/${key}/messages?format=v2`, { method: "POST", headers, body: JSON.stringify({ prompt }) });
if (!res.ok || !res.body) fail(`The task was refused: ${res.status} ${await res.text()}`);

let finished = null, buf = "";
const dec = new TextDecoder();
for await (const chunk of res.body) {
  buf += dec.decode(chunk, { stream: true });
  let i;
  while ((i = buf.indexOf("\n\n")) >= 0) {
    const block = buf.slice(0, i); buf = buf.slice(i + 2);
    const event = /^event: (.*)$/m.exec(block)?.[1];
    const data  = block.split("\n").filter(l => l.startsWith("data:")).map(l => l.slice(5).trimStart()).join("\n");
    if (event === "message.done") { try { finished = JSON.parse(data).message; } catch { } }
    if (event === "tool.start" && process.env.ARI_TASK_VERBOSE) console.error(`[ari-task] ${data}`);
  }
}

if (!keep) await fetch(`${base}/threads/${key}`, { method: "DELETE", headers }).catch(() => {});
const text = (finished?.content ?? "").replace(/<!--[\s\S]*?-->/g, "").trim();
if (!text) fail("Ari finished without a reply.");
console.log(text);
process.exit(0);

function fail(msg) { console.error(`[ari-task] ${msg}`); process.exit(1); }
async function readStdin() {
  if (process.stdin.isTTY) return "";
  let s = ""; for await (const c of process.stdin) s += c; return s.trim();
}
