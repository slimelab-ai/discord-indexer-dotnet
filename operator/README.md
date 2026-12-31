# Optional operator-controlled Discord sender

The indexer, its service, read helpers and OpenClaw skill remain read-only.
This optional program is **not** installed by any existing install script,
included in the normal release package, or called by the indexer. It uses
Python 3's standard library on Windows and Linux. There is no HTTP listening
endpoint, automatic outbox worker, or configuration flag on the indexer itself.

## Explicit opt-in

An administrator must deliberately copy this reviewed helper into an
operator-owned installation, NOT the agent's workspace. Run it as a separate
trusted OS user that agents cannot impersonate, with its directory and policy
writable only by the operator. If agents have the operator's account, sudo or
administrator privileges, local policy or a CLI prompt is not a security
boundary; do not grant them that access. Discord bot permissions remain the
actual server-side boundary.

Manually provision an official dedicated sender bot limited to the intended
guild and channels, and keep its credential outside the indexer and OpenClaw.
Do not enable administrator privileges or additional channel access. The helper
never imports an existing indexer token or reads any OpenClaw state. Configure
the exact sender bot user ID, one guild ID and approved ordinary channel IDs in
an operator-owned JSON file. No default or sample policy enabling real sends
is installed.

Example (placeholder snowflakes, intentionally disabled):

```json
{
  "enabled": false,
  "bot_id": "111111111111111111",
  "guild_id": "222222222222222222",
  "channel_ids": ["333333333333333333"]
}
```

After verifying the actual IDs and permissions, an operator may change
`enabled` to `true` in that file, then run:

```sh
python3 discord-indexer-send.py --policy /operator/path/policy.json --channel CHANNEL_ID --message-file message.txt
```

On Windows, use `python` instead if that is your executable. The command
requires an interactive terminal, prompts for the separately provisioned
sender credential without echo, verifies identity and channel metadata, and
shows the exact destination and message for one-time confirmation. Tokens
aren't saved by the tool or accepted through the environment or command line.

The sender accepts only text (maximum 2,000 UTF-16 code units) to an exact
allowlisted ordinary guild channel. DMs, threads, attachments, native replies,
cross-guild destinations, automatic mention notifications and link previews
are not supported. Failures are not retried automatically. If a response is
lost or a receipt is unexpected, inspect Discord for the original message
before attempting another send.

This is a deliberate optional operator utility, not a means of granting an
agent new permissions or allowing it to enable its own sends.
