// The Brain page's pictures: served from the brain's Images folder only, to admins only.
import fs from "node:fs";
import { test, status, equal, dataDir } from "../lib.mjs";
const { master, guest, anon } = globalThis.ari;

// The suite runs in development mode, which works on a copy of the brain.
const brain = `${dataDir}/Server/Brain.devrun`;
const image = path => `/admin/brain/image?path=${encodeURIComponent(path)}`;

test("a brain picture is served by its path or its name", async () => {
  const folder = `${brain}/Images`;
  fs.mkdirSync(folder, { recursive: true });
  fs.writeFileSync(`${folder}/a picture.png`, Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==", "base64"));
  for (const path of ["Images/a picture.png", "a picture.png"]) {
    const r = await master.get(image(path));
    status(r, 200);
    equal(r.headers.get("content-type"), "image/png", "type");
  }
});

test("a brain picture can't be used to read anything else", async () => {
  fs.writeFileSync(`${brain}/outside.png`, "x");
  for (const path of ["missing.png", "Images/../outside.png", "../../AriConfig.json", "..\\..\\AriConfig.json", "/etc/passwd"])
    status(await master.get(image(path)), 404, path);
});

test("brain pictures are for admins", async () => {
  status(await guest.get(image("a picture.png")), 403);
  status(await anon.get(image("a picture.png")), 401);
});
