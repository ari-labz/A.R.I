# Release smoke test

Real chats against dev ARI on the laptop (launched via ARI.Console with `ARI_DEVMODE=1`). Run before tagging a release; a failure blocks the tag.

```bash
ARI_TOKEN=<personal token> node scripts/smoke/smoke.mjs
```

Make the token in the control panel under your account. Add a case to `cases.mjs` whenever a bad reply reaches a release, and its pattern to `alwaysBad`.
