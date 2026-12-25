import { test, status, equal, assert } from "../lib.mjs";
const { master, guest } = globalThis.ari;

const newProject = async (client, name) => status(await client.post("/projects", { name }), 200).json;
const knowledge = async (client, id) => status(await client.get(`/projects/${id}/knowledge`), 200).json;
const save = (client, id, title, text) => client.put(`/projects/${id}/knowledge`, { title, text });

test("a project's notes can be written, replaced, listed and deleted", async () => {
  const p = await newProject(master, "Knowledge one");
  equal((await knowledge(master, p.id)).notes.length, 0, "starts empty");
  status(await save(master, p.id, "To do", "Paint the shed"), 200);
  status(await save(master, p.id, "Overview", "A garden planner"), 200);
  status(await save(master, p.id, "to do", "Paint the fence"), 200);
  const { notes } = await knowledge(master, p.id);
  equal(notes.map(n => n.title).join(","), "Overview,To do", "overview first, and the same title in other capitals is the same note");
  assert(notes[1].text.includes("fence") && !notes[1].text.includes("shed"), "saving replaces");
  status(await master.del(`/projects/${p.id}/knowledge?title=To%20do`), 200);
  equal((await master.del(`/projects/${p.id}/knowledge?title=To%20do`)).status, 404, "gone");
  equal((await knowledge(master, p.id)).notes.length, 1);
});

test("a note's title can't reach another folder, and an empty or huge note is refused", async () => {
  const p = await newProject(master, "Knowledge two");
  const made = status(await save(master, p.id, "../../../escape", "x"), 200).json;
  assert(!/[\/\\]|\.\./.test(made.title), "plain title: " + made.title);
  equal((await save(master, p.id, "///", "x")).status, 400, "nothing left of the title");
  equal((await save(master, p.id, "Empty", "  ")).status, 400, "no text");
  equal((await save(master, p.id, "Huge", "x".repeat(20001))).status, 400, "too long");
});

test("a guest reads and writes only their own projects' notes", async () => {
  const theirs = await newProject(master, "Knowledge private");
  equal((await guest.get(`/projects/${theirs.id}/knowledge`)).status, 403);
  equal((await save(guest, theirs.id, "Overview", "x")).status, 403);
  equal((await guest.del(`/projects/${theirs.id}/knowledge?title=Overview`)).status, 403);
  const own = await newProject(guest, "Knowledge guest");
  status(await save(guest, own.id, "Overview", "mine"), 200);
  equal((await guest.get(`/projects/none/knowledge`)).status, 404);
});

const told = async key => JSON.stringify(status(await master.get(`/admin/debug/threads/${key}`), 200).json);

test("a conversation in a project is given its notes, and moving it to another project swaps them", async () => {
  const a = await newProject(master, "Knowledge A"), b = await newProject(master, "Knowledge B");
  status(await save(master, a.id, "Overview", "The codeword is marigold."), 200);
  status(await save(master, b.id, "Overview", "The codeword is hollyhock."), 200);
  const { key } = status(await master.post("/threads", { projectId: a.id }), 200).json;
  status(await master.stream(`/threads/${key}/messages`, { prompt: "first" }), 200);
  assert((await told(key)).includes("marigold"), "knows project A");
  assert(!(await told(key)).includes("hollyhock"), "and not B");
  status(await master.put(`/threads/${key}/project`, { projectId: b.id }), 200);
  status(await master.stream(`/threads/${key}/messages`, { prompt: "second" }), 200);
  assert((await told(key)).includes("hollyhock"), "knows project B after the move");
});

test("deleting a project deletes its notes", async () => {
  const p = await newProject(master, "Knowledge gone");
  status(await save(master, p.id, "Overview", "x"), 200);
  status(await master.del(`/projects/${p.id}`), 200);
  equal((await master.get(`/projects/${p.id}/knowledge`)).status, 404);
});
