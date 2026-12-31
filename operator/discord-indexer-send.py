#!/usr/bin/env python3
"""Optional operator-only sender. Never imported or invoked by the indexer."""
import argparse
import getpass
import json
import re
import sys
import urllib.error
import urllib.request
import warnings
from pathlib import Path

API = "https://discord.com/api/v10"
SNOWFLAKE = re.compile(r"[1-9][0-9]{16,19}\Z")


class SendError(Exception):
    pass


def snowflake(value):
    return isinstance(value, str) and SNOWFLAKE.fullmatch(value) is not None


def load_policy(path):
    try:
        policy = json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, ValueError):
        raise SendError("Cannot read the operator policy.") from None
    return validate_policy(policy)


def validate_policy(policy):
    if (
        not isinstance(policy, dict)
        or set(policy) != {"enabled", "bot_id", "guild_id", "channel_ids"}
        or policy["enabled"] is not True
        or not snowflake(policy["bot_id"])
        or not snowflake(policy["guild_id"])
        or not isinstance(policy["channel_ids"], list)
        or not policy["channel_ids"]
        or not all(snowflake(cid) for cid in policy["channel_ids"])
    ):
        raise SendError("Sending is disabled or operator policy is invalid.")
    return policy


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


class Discord:
    def __init__(self, token):
        self._token = token
        # No proxies or redirects: the bot credential is for Discord only.
        self._opener = urllib.request.build_opener(
            urllib.request.ProxyHandler({}), NoRedirect()
        )

    def request(self, method, path, payload=None):
        request = urllib.request.Request(
            API + path,
            data=None if payload is None else json.dumps(payload).encode("utf-8"),
            method=method,
            headers={
                "Authorization": "Bot " + self._token,
                "Content-Type": "application/json",
                "User-Agent": "DiscordBot (https://github.com/slimelab-ai/discord-indexer-dotnet, 1.0)",
            },
        )
        try:
            with self._opener.open(request, timeout=15) as response:
                result = json.load(response)
        except urllib.error.HTTPError as exc:
            raise SendError(
                f"Discord returned HTTP {exc.code}; do not automatically retry."
            ) from None
        except (OSError, ValueError):
            raise SendError(
                "Discord response unavailable or invalid; delivery may be uncertain. "
                "Check Discord before retrying."
            ) from None
        if not isinstance(result, dict):
            raise SendError("Unexpected Discord response; check before retrying.")
        return result


def send_text(policy, channel_id, content, client, approve):
    validate_policy(policy)
    if not snowflake(channel_id) or channel_id not in policy["channel_ids"]:
        raise SendError("Channel is not authorized by the operator policy.")
    if (
        not isinstance(content, str)
        or not content.strip()
        or len(content.encode("utf-16-le")) // 2 > 2000
        or any(ord(c) < 32 and c not in "\n\t" for c in content)
        or "\x7f" in content
    ):
        raise SendError("Message must contain 1–2000 characters of plain text.")
    bot = client.request("GET", "/users/@me")
    if bot.get("id") != policy["bot_id"] or bot.get("bot") is not True:
        raise SendError("Token does not match the configured bot identity.")
    channel = client.request("GET", "/channels/" + channel_id)
    if (
        channel.get("id") != channel_id
        or channel.get("guild_id") != policy["guild_id"]
        or channel.get("type") != 0
    ):
        raise SendError("Destination is not the configured ordinary guild text channel.")
    if not approve(policy, channel, content):
        raise SendError("Operator did not approve the message.")
    result = client.request(
        "POST",
        "/channels/" + channel_id + "/messages",
        {
            "content": content,
            "allowed_mentions": {"parse": [], "users": [], "roles": [], "replied_user": False},
            "flags": 4,  # SUPPRESS_EMBEDS
        },
    )
    if (
        result.get("channel_id") != channel_id
        or not snowflake(result.get("id"))
        or not isinstance(result.get("author"), dict)
        or result["author"].get("id") != policy["bot_id"]
    ):
        raise SendError("Delivery receipt mismatch; check Discord before retrying.")
    return result["id"]


def confirm(policy, channel, content):
    # JSON quoting avoids terminal escapes, bidi controls, and misleading newlines.
    print("Bot:", policy["bot_id"])
    print("Guild:", policy["guild_id"])
    print("Channel:", channel["id"], json.dumps(channel.get("name"), ensure_ascii=True))
    print("Exact text:", json.dumps(content, ensure_ascii=True))
    return input('Type SEND to approve this one message: ') == "SEND"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--policy", required=True, help="Explicit operator-owned JSON policy")
    parser.add_argument("--channel", required=True, help="Exact authorized channel ID")
    parser.add_argument("--message-file", required=True, help="UTF-8 plain-text message")
    args = parser.parse_args()
    try:
        policy = load_policy(args.policy)
        if not snowflake(args.channel) or args.channel not in policy["channel_ids"]:
            raise SendError("Channel is not authorized by the operator policy.")
        if not sys.stdin.isatty() or not sys.stderr.isatty():
            raise SendError("An interactive operator terminal is required.")
        try:
            content = Path(args.message_file).read_text(encoding="utf-8")
        except (OSError, ValueError):
            raise SendError("Cannot read message file.") from None
        # Never read indexer/OpenClaw configuration or token environment variables.
        with warnings.catch_warnings():
            warnings.simplefilter("error", getpass.GetPassWarning)
            token = getpass.getpass("Operator-provisioned sender bot token: ")
        if not token or any(c.isspace() for c in token):
            raise SendError("Invalid sender credential.")
        message_id = send_text(policy, args.channel, content, Discord(token), confirm)
        print("Sent:", message_id)
        return 0
    except (SendError, EOFError, KeyboardInterrupt, getpass.GetPassWarning) as exc:
        print(str(exc) or "Cancelled.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
