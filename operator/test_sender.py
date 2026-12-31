import importlib.util
import json
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock

spec = importlib.util.spec_from_file_location(
    "sender", Path(__file__).with_name("discord-indexer-send.py")
)
sender = importlib.util.module_from_spec(spec)
spec.loader.exec_module(sender)

BOT = "111111111111111111"
GUILD = "222222222222222222"
CHANNEL = "333333333333333333"
MESSAGE = "444444444444444444"
POLICY = {"enabled": True, "bot_id": BOT, "guild_id": GUILD, "channel_ids": [CHANNEL]}


class OptionalSenderTests(unittest.TestCase):
    def client(self, **channel_override):
        client = Mock()
        client.request.side_effect = [
            {"id": BOT, "bot": True},
            {"id": CHANNEL, "guild_id": GUILD, "type": 0, **channel_override},
            {"id": MESSAGE, "channel_id": CHANNEL, "author": {"id": BOT}},
        ]
        return client

    def test_policy_requires_explicit_enable_and_exact_scope(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "policy.json"
            for policy in ({}, {**POLICY, "enabled": False},
                           {**POLICY, "enabled": "true"}, {**POLICY, "channel_ids": []},
                           {**POLICY, "channel_ids": ["*"]}):
                path.write_text(json.dumps(policy))
                with self.assertRaises(sender.SendError):
                    sender.load_policy(path)
            path.write_text(json.dumps(POLICY))
            self.assertEqual(sender.load_policy(path), POLICY)

    def test_disabled_policy_never_requests(self):
        client = self.client()
        with self.assertRaises(sender.SendError):
            sender.send_text({**POLICY, "enabled": False}, CHANNEL, "Hello", client, lambda *_: True)
        client.request.assert_not_called()

    def test_wrong_destination_no_request(self):
        client = self.client()
        with self.assertRaises(sender.SendError):
            sender.send_text(POLICY, GUILD, "Hello", client, lambda *_: True)
        client.request.assert_not_called()

    def test_wrong_identity_no_channel_or_send(self):
        client = self.client()
        client.request.side_effect = [{"id": GUILD, "bot": True}]
        with self.assertRaises(sender.SendError):
            sender.send_text(POLICY, CHANNEL, "Hello", client, lambda *_: True)
        self.assertEqual(client.request.call_count, 1)

    def test_cross_guild_dm_and_thread_rejected_before_approval(self):
        for metadata in ({"guild_id": BOT}, {"type": 1}, {"type": 11}, {"id": BOT}):
            client = self.client(**metadata)
            approve = Mock(return_value=True)
            with self.assertRaises(sender.SendError):
                sender.send_text(POLICY, CHANNEL, "Hello", client, approve)
            self.assertEqual(client.request.call_count, 2)
            approve.assert_not_called()

    def test_cancelled_message_never_posts(self):
        client = self.client()
        with self.assertRaises(sender.SendError):
            sender.send_text(POLICY, CHANNEL, "Hello", client, lambda *_: False)
        self.assertEqual(client.request.call_count, 2)

    def test_valid_message_exact_payload_and_receipt(self):
        client = self.client()
        result = sender.send_text(POLICY, CHANNEL, "@everyone hello", client, lambda *_: True)
        self.assertEqual(result, MESSAGE)
        client.request.assert_called_with(
            "POST", "/channels/" + CHANNEL + "/messages",
            {"content": "@everyone hello",
             "allowed_mentions": {"parse": [], "users": [], "roles": [], "replied_user": False},
             "flags": 4},
        )
        self.assertEqual(client.request.call_count, 3)

    def test_blank_long_and_control_characters_rejected(self):
        for content in ("", " ", "x" * 2001, "😀" * 1001, "\x1b[31m"):
            client = self.client()
            with self.assertRaises(sender.SendError):
                sender.send_text(POLICY, CHANNEL, content, client, lambda *_: True)
            client.request.assert_not_called()

    def test_write_failure_never_retried(self):
        client = self.client()
        client.request.side_effect = [
            {"id": BOT, "bot": True}, {"id": CHANNEL, "guild_id": GUILD, "type": 0},
            sender.SendError("response unavailable"),
        ]
        with self.assertRaises(sender.SendError):
            sender.send_text(POLICY, CHANNEL, "Hello", client, lambda *_: True)
        self.assertEqual(client.request.call_count, 3)

    def test_invalid_receipt_never_retried(self):
        client = self.client()
        client.request.side_effect = [
            {"id": BOT, "bot": True}, {"id": CHANNEL, "guild_id": GUILD, "type": 0},
            {"id": MESSAGE, "channel_id": GUILD, "author": {"id": BOT}},
        ]
        with self.assertRaises(sender.SendError):
            sender.send_text(POLICY, CHANNEL, "Hello", client, lambda *_: True)
        self.assertEqual(client.request.call_count, 3)


if __name__ == "__main__":
    unittest.main()
