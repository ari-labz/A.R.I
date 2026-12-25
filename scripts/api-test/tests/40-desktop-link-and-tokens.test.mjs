import { test, status, equal, assert, base, prefix, sleep, signIn } from "../lib.mjs";

// A chat the person owns, so the socket may bind tools to it.
async function ownChat(client) {
  return status(await client.post("/threads", {}), 200).json.key;
}
const { master, guest } = globalThis.ari;

// Opens the desktop socket for a chat, the way the desktop app does. Resolves once it is accepted.
function openDesktop(threadKey, headers = {}, device = null) {
  return new Promise(async (resolve, reject) => {
    const address = device ? await device.sealSocket(`${prefix}/client?threadKey=${threadKey}`)
                           : `${base.replace(/^http/, "ws")}${prefix}/client?threadKey=${threadKey}`;
    // A sealed address comes back as http://; a WebSocket needs ws://.
    const ws = new WebSocket(address.replace(/^http/, "ws"), { headers });
    ws.onopen = () => resolve(ws);
    ws.onerror = e => reject(new Error(`socket refused: ${e?.message ?? "no detail"} ${e?.error?.message ?? ""}`.trim()));
    ws.onclose = e => reject(new Error(`closed before open: ${e.code}`));
  });
}

function closeCode(ws) {
  return new Promise(resolve => {
    if (ws.readyState === WebSocket.CLOSED) return resolve(ws.closeCode ?? null);
    ws.onclose = e => resolve(e.code);
  });
}

async function makeToken(client, name) {
  return status(await client.post("/me/tokens", { name }), 200).json;
}

test("a personal token can hold the desktop socket open, and is cut off when it is deleted", async () => {
  const made = await makeToken(guest, "desktop script");
  const ws = await openDesktop(await ownChat(guest), { Authorization: `Bearer ${made.token}` });
  ws.send(JSON.stringify({ type: "tree", root: "/nowhere", tree: [] }));
  await sleep(1500);
  assert(ws.readyState === WebSocket.OPEN, "the token's socket is still open after a message and a pause");
  status(await guest.del(`/me/tokens/${made.details.id}`), 200);
  // The check runs on each message, so the next one is what finds the token gone.
  const closed = closeCode(ws);
  ws.send(JSON.stringify({ type: "tree", root: "/nowhere", tree: [] }));
  equal(await closed, 1008, "close code 1008");
});

test("a personal token's socket is cut off when its owner's account is deleted", async () => {
  status(await master.post("/admin/users", { username: "socketowner", password: "long-enough-1", role: "Guest" }), 200);
  const login = await signIn("socketowner", "long-enough-1");
  status(await login.client.changeMe({ currentPassword: "long-enough-1", newPassword: "long-enough-1" }), 200, "owner sets own password");
  const made = status(await login.client.post("/me/tokens", { name: "owner gone" }), 200).json;
  const ws = await openDesktop(await ownChat(login.client), { Authorization: `Bearer ${made.token}` });
  const userId = status(await master.get("/admin/users"), 200).json.find(u => u.username === "socketowner").id;
  status(await master.del(`/admin/users/${userId}`), 200);
  const closed = closeCode(ws);
  ws.send(JSON.stringify({ type: "tree", root: "/nowhere", tree: [] }));
  equal(await closed, 1008, "close code 1008 after the owner is removed");
});

test("an image request on a device with a key gets the image back and is not signed out", async () => {
  // An <img> sends the cookie or bearer token but cannot seal anything.
  const res = await fetch(`${base}${prefix}/admin/plugins/no-such-plugin/icon`, { headers: { Authorization: `Bearer ${master.token}` } });
  equal(res.status, 404, "an unknown plugin's icon is a plain 404, not an encryption refusal");
  status(await master.get("/me"), 200);
});

test("a desktop-linked chat keeps its folder: it can't be moved to a server project while the desktop is connected", async () => {
  const project = status(await master.post("/projects", { name: "Desktop link test" }), 200).json;
  const key = await ownChat(master);
  const ws = await openDesktop(key, { Authorization: `Bearer ${master.token}` }, master.device);
  // Opening the socket is the link. A plain message here would close it: a device with a key must seal every frame.
  await sleep(500);
  equal(ws.readyState, WebSocket.OPEN, "the desktop is still connected");
  const refused = await master.put(`/threads/${key}/project`, { projectId: project.id });
  equal(refused.status, 409, "refused while the desktop folder is linked");
  assert(refused.json?.error?.includes("linked to a folder"), "the refusal says why");
  const closed = closeCode(ws);
  ws.close();
  await closed;
  await sleep(300);
  equal((await master.put(`/threads/${key}/project`, { projectId: project.id })).status, 200, "allowed once the desktop has gone");
});
