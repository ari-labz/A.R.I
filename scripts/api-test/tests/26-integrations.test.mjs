import { test, status } from "../lib.mjs";
const { master } = globalThis.ari;

test("Discord and GitHub are plugins now, so their own admin routes are gone", async () => {
  for (const path of ["/admin/discord/config", "/admin/github/config", "/admin/github/connect/status",
      "/admin/integrations/discord", "/admin/integrations/github"])
    status(await master.get(path), 404, path);
  status(await master.post("/admin/github/disconnect", {}), 404);
});
