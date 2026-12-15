# discord-indexer-dotnet

Discord → MongoDB indexer with backfill + rate limit coordination.

## One-line install (Linux)

Installs the **latest GitHub Release** (`discord-indexer`, `discord-indexer-search`, and `discord-indexer-delta`) to `/usr/local/bin`.

```bash
curl -fsSL https://raw.githubusercontent.com/patrick-slimelab/discord-indexer-dotnet/master/install.sh | sudo bash
```

## OpenClaw skill install / replace

Safely installs or replaces the `discord-indexer` OpenClaw skill from this repo into `~/.openclaw/skills`:

```bash
bash -c 'set -euo pipefail; repo="patrick-slimelab/discord-indexer-dotnet"; skill="discord-indexer"; dest="$HOME/.openclaw/skills/$skill"; tmp="$(mktemp -d)"; backup=""; cleanup(){ rc=$?; rm -rf "$tmp"; if [[ $rc -eq 0 ]]; then [[ -n "$backup" && -d "$backup" ]] && rm -rf "$backup"; elif [[ -n "$backup" && -d "$backup" && ! -e "$dest" ]]; then mv "$backup" "$dest"; fi; exit $rc; }; trap cleanup EXIT; curl -fsSL "https://github.com/$repo/archive/refs/heads/master.tar.gz" | tar -xz -C "$tmp" --strip-components=2 "discord-indexer-dotnet-master/skill/$skill"; mkdir -p "$(dirname "$dest")"; if [[ -e "$dest" ]]; then backup="$dest.backup.$(date +%s)"; mv "$dest" "$backup"; fi; mv "$tmp/$skill" "$dest"'
```

### OpenClaw auto-token

If the installer detects an OpenClaw state dir at one of:

- `~/.openclaw`
- `~/.moltbot`
- `~/.clawdbot`

…it will parse the JSON config and, if present, use:

- `channels.discord.token`

…and write `/etc/discord-indexer/indexer.env` (mode `0600`).

## Releases

Releases include:
- `discord-indexer-linux-x64.tar.gz`
- `discord-indexer-linux-x64.sha256`

## Helpers

- `discord-indexer-search <text> [--guild ...] [--channel ...] [--limit N]`
- `discord-indexer-delta --since <timestamp|epoch_ms> [--guild ...] [--channel ...] [--limit N] [--format tsv|jsonl]`
- `discord-indexer-migrate-attachments`

`discord-indexer-delta` is the server-wide delta retrieval helper: by default it returns indexed messages across all readable channels since the requested timestamp, optionally narrowed to one guild or one channel.

Messages store Discord file attachments in a top-level `attachments` array in MongoDB, alongside `attachment_count` and `has_attachments`. Search and delta helpers return the attachment array with message content so callers do not need to parse `raw.attachments`.

For existing databases created before attachment metadata was promoted, run:

```bash
discord-indexer-migrate-attachments
```

## Development Mongo

To avoid touching the live indexer database during development:

```bash
docker compose -f docker-compose.dev.yml up -d
export MONGODB_URI=mongodb://127.0.0.1:27019
export MONGODB_DB=discord_index_dev
```

## Opt-in DM history backfill

Set `DISCORD_DM_CHANNEL_IDS` to comma-separated **channel IDs** for existing
one-to-one DMs with this bot, for example `DISCORD_DM_CHANNEL_IDS=123456789012345678`.
Obtain consent to archive the conversation before enabling it. This is off by
default. The indexer verifies each channel with Discord using the bot's token;
it skips inaccessible channels, guild channels and group DMs. It does not discover
DMs, create conversations or send messages.

History uses the existing paginated, resumable backfill queue. Removing an ID
and restarting stops further backfill for that channel but does not delete
previously indexed messages or change live DM ingestion. Upgrade all workers
sharing a database before opting in, and configure them with the same DM allowlist. DM history is stored with no guild ID:
use `--channel <DM channel ID>` for intentional lookups, and always scope server
lookups with `--guild <server ID>` so unrelated messages do not appear.

## Streaming message updates

Live `MESSAGE_UPDATE` events are coalesced per message and written only after the
message has been quiet for 10 seconds. The settled message is fetched once from
Discord before MongoDB is updated. `MESSAGE_DELETE` removes the indexed message,
including abandoned streaming previews.

At startup, one bounded recovery pass refreshes up to 100 bot messages from the
last 15 minutes. These limits can be tuned with:

- `INDEXER_MESSAGE_UPDATE_DEBOUNCE_MS`
- `INDEXER_STARTUP_RECONCILE_LIMIT` (set to `0` to disable)
- `INDEXER_STARTUP_RECONCILE_WINDOW_MINUTES`

## Notes

- The installer does **not** print tokens.
- MongoDB connection is controlled by env vars (`MONGODB_URI`, `MONGODB_DB`).
- "All channels" means channels the bot was actually able to enumerate/read/index. Private or forbidden channels will not appear.
