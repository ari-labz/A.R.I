import http from "node:http";
import { test, status, equal, assert, base, prefix, sleep } from "../lib.mjs";
const { master, guest } = globalThis.ari;

test("only someone allowed into a chat can say they have seen it", async () => {
  const key = status(await master.post("/threads", {}), 200).json.key;
  status(await master.post(`/threads/${key}/seen`, {}), 200);
  equal((await guest.post(`/threads/${key}/seen`, {})).status, 403, "someone else's chat");
});

test("a phone can report that a notification arrived without signing in", async () => {
  const res = await fetch(`${base}${prefix}/push/shown`, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ id: "unknown" }) });
  equal(res.status, 200, "an unknown id is quietly ignored");
});

// Stands in for the phone's push service: notes what it is sent, and can be told to be busy first.
function pushService() {
  const got = [];
  const service = { got, busy: 0 };
  const server = http.createServer((req, res) => {
    req.resume();
    req.on("end", () => {
      const refused = service.busy-- > 0;
      got.push({ at: Date.now(), urgency: req.headers.urgency, ttl: Number(req.headers.ttl), refused });
      res.writeHead(refused ? 503 : 201).end();
    });
  });
  service.start = () => new Promise(r => server.listen(8198, "127.0.0.1", r));
  service.stop = () => new Promise(r => { server.closeAllConnections(); server.close(r); });
  service.replies = () => got.filter(g => g.urgency === "high");
  return service;
}

async function reply(text) {
  const key = status(await master.post("/threads", {}), 200).json.key;
  status(await master.stream(`/threads/${key}/messages`, { prompt: text }), 200);
  return key;
}

test("a reply nobody has seen wakes the phone within seconds, and a seen one doesn't", async () => {
  await sleep(26000); // notifications still due from earlier tests, with their retries
  const phone = pushService();
  await phone.start();
  try {
    const seen = await reply("this one is read");
    status(await master.post(`/threads/${seen}/seen`, {}), 200);
    await sleep(12500);
    equal(phone.replies().length, 0, "nothing for a reply they watched arrive");

    // The connection of someone who has walked away stays open: it must not count as reading.
    const gone = new AbortController();
    const key = status(await master.post("/threads", {}), 200).json.key;
    phone.busy = 1;
    fetch(`${base}${prefix}/threads/${key}/watch`, { headers: { Authorization: `Bearer ${master.token}` }, signal: gone.signal }).catch(() => {});
    const asked = Date.now();
    status(await master.stream(`/threads/${key}/messages`, { prompt: "this one is not" }), 200);
    await sleep(15000);
    gone.abort();
    const sent = phone.replies();
    equal(sent.map(s => s.refused), [true, false], "sent again after the push service was busy");
    assert(sent[1].at - asked < 16000, `within seconds, took ${sent[1].at - asked} ms`);
    assert(sent[1].ttl >= 3600, "kept for a phone that is off");

    const before = phone.got.length;
    status(await master.post(`/threads/${key}/seen`, {}), 200);
    await sleep(500);
    equal(phone.got.slice(before).map(g => g.urgency), [undefined], "reading it takes the notification away, without waking anything");
  } finally { await phone.stop(); }
});
