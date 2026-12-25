import fs from "node:fs";
import { test, status, equal, assert, dataDir, waitFor } from "../lib.mjs";
const { master } = globalThis.ari;

test("a saved chat that has left memory can still be inspected, trace and all", async () => {
  const before = status(await master.get("/admin/settings"), 200).json.persistedThreadsEnabled;
  status(await master.patch("/admin/settings", { persistedThreadsEnabled: true }), 200);
  try {
    const { key } = status(await master.post("/threads", {}), 200).json;
    status(await master.stream(`/threads/${key}/messages`, { prompt: "keep this one" }), 200);
    const file = k => `${dataDir}/Server/PersistedThreads.devrun/${k}.jsonl`;
    await waitFor(() => fs.existsSync(file(key)), "the chat to be saved");
    // The same file under a key nobody has open is a chat that has left memory.
    const saved = "web-" + "0123456789abcdef".repeat(2);
    fs.writeFileSync(file(saved), fs.readFileSync(file(key), "utf8").replaceAll(key, saved));

    const listed = status(await master.get("/admin/debug/threads"), 200).json.find(t => t.key === saved);
    equal(listed?.state, "expired", "listed as saved");
    const live = status(await master.get(`/admin/debug/threads/${key}`), 200).json;
    const opened = status(await master.get(`/admin/debug/threads/${saved}`), 200).json;
    equal(opened.history.length, live.history.length, "every item is there");
    const trace = t => t.history.flatMap(i => i.trace ?? []).length;
    assert(trace(opened) > 0 && trace(opened) === trace(live), `the trace is there (${trace(opened)} of ${trace(live)} steps)`);
    equal((await master.get("/admin/debug/threads/web-nobody")).status, 404, "a chat that doesn't exist is still a 404");
  } finally { status(await master.patch("/admin/settings", { persistedThreadsEnabled: before }), 200); }
});
