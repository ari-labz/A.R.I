# Run a task without the chat

`ari-task.mjs` gives ARI one task and prints her final reply. It uses the normal API (`POST /threads`, then `POST /threads/{id}/messages?format=v2` until `message.done`), so the task runs exactly as a chat would, with the token owner's permissions and approvals.

```bash
ARI_URL=http://localhost:5074 ARI_TOKEN=<personal token> node scripts/ari-task/ari-task.mjs "summarise what changed in the project this week" --project <id>
```

- A cron job or a phone shortcut can call it the same way.
- Commands that need approval still ask in the app. With nobody there, the task waits until the approval times out.
- `action.yml` wraps it as a GitHub Action for a self-hosted runner that can reach your ARI. Example workflow:

```yaml
on: { issues: { types: [labeled] } }
jobs:
  ari:
    if: github.event.label.name == 'ari'
    runs-on: self-hosted
    steps:
      - uses: ari-labz/A.R.I/scripts/ari-task@main
        with:
          ari-url: ${{ secrets.ARI_URL }}
          ari-token: ${{ secrets.ARI_TOKEN }}
          project-id: ${{ vars.ARI_PROJECT }}
          pipeline: code
          task: "Look at issue #${{ github.event.issue.number }}: ${{ github.event.issue.title }}. Try a fix on a new branch and say what you did."
```
