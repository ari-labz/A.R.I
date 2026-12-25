// Runs every test in ./tests against a running ARI. Start it with run.sh.
import fs from "node:fs";
import { fileURLToPath } from "node:url";
import path from "node:path";
import { Client, signIn, readSetupToken, runAll, assert, status } from "./lib.mjs";

const here = path.dirname(fileURLToPath(import.meta.url));

// ── shared setup: create the first (Master) account, a guest, and sign both in ─────
const anon = new Client();
const setup = await anon.get("/setup/status");
status(setup, 200, "setup status");
assert(setup.json.needsAccount === true, "a fresh install should need an account");
const created = await anon.post("/setup/account", { token: readSetupToken(), username: "master", password: "master-password-1" });
status(created, 200, "create master");
const masterLogin = await signIn("master", "master-password-1");
status(masterLogin, 200, "master sign-in");
export const master = masterLogin.client;
const guestMade = await master.post("/admin/users", { username: "guest", password: "guest-password-1", role: "Guest" });
status(guestMade, 200, "create guest");
const guestLogin = await signIn("guest", "guest-password-1");
status(guestLogin, 200, "guest login");
export const guest = guestLogin.client;
// A person an admin creates has a temporary password and can do nothing else until they set their own.
status(await guest.changeMe({ currentPassword: "guest-password-1", newPassword: "guest-password-1" }), 200, "guest sets own password");

globalThis.ari = { anon, master, guest };

// ARI_TEST_ONLY=40- runs only the test files whose names start with that text.
const only = process.env.ARI_TEST_ONLY ?? "";
for (const f of fs.readdirSync(path.join(here, "tests")).filter(f => f.endsWith(".test.mjs") && f.startsWith(only)).sort())
  await import(path.join(here, "tests", f));

const ok = await runAll();
process.exit(ok ? 0 : 1);
