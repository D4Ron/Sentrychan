"""python3 -m unittest discover tools/discord — against a pretend Discord on this computer."""
import contextlib
import io
import json
import tempfile
import threading
import unittest
import urllib.parse
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path

import feedback


def ident(days_ago, n=0):
    return str(feedback.id_at(datetime.now(timezone.utc) - timedelta(days=days_ago)) + n)


class Server:
    def __init__(self):
        self.forum, self.chat, self.general = "100", "200", "300"
        self.post, self.old = ident(3), ident(200)
        self.rooms = {
            self.post: [self.message(self.post, "Mio", "Downloads stop at 40%\n## not a heading"), self.message(ident(2), "Ron", "Which version?")],
            self.old: [self.message(self.old, "Aki", "ancient")],
            self.chat: [self.message(ident(1, i), "Yui", f"line {i}") for i in range(120)] + [self.message(ident(0.5), "helper", "beep", bot=True)],
            self.general: [self.message(ident(1), "Nobody", "off topic")],
        }
        self.said, self.slow_down, self.refuse_reactions = [], 1, False

    @staticmethod
    def message(i, who, text, bot=False):
        return {"id": i, "content": text, "author": {"username": who, "bot": bot}, "attachments": [], "reactions": []}

    def thread(self, i, name):
        return {"id": i, "name": name, "parent_id": self.forum, "last_message_id": self.rooms[i][-1]["id"], "applied_tags": ["7"],
                "thread_metadata": {"archive_timestamp": "2020-01-01T00:00:00+00:00"}}

    def answer(self, method, path, query, body):
        p = path.strip("/").split("/")
        if self.slow_down:
            self.slow_down -= 1
            return 429, {"retry_after": 0.01}
        if path == "/users/@me/guilds":
            return 200, [{"id": "1", "name": "Server"}]
        if path == "/guilds/1/channels":
            return 200, [{"id": self.forum, "name": "bug-reports", "type": 15, "available_tags": [{"id": "7", "name": "Mac"}]},
                         {"id": self.chat, "name": "feedback", "type": 0}, {"id": self.general, "name": "general", "type": 0}]
        if path == "/guilds/1/threads/active":
            return 200, {"threads": [self.thread(self.post, "Stalled")]}
        if path.endswith("/threads/archived/public"):
            return 200, {"threads": [self.thread(self.old, "Old one")] if p[1] == self.forum else [], "has_more": False}
        if method == "GET" and p[2] == "messages":
            later = sorted((m for m in self.rooms[p[1]] if int(m["id"]) > int(query["after"][0])), key=lambda m: int(m["id"]))
            return 200, later[:100][::-1]  # Discord gives the newest first
        if method == "PUT":
            if self.refuse_reactions:
                return 403, {}
            m = next(m for m in self.rooms[p[1]] if m["id"] == p[3])
            m["reactions"].append({"me": True, "emoji": {"name": urllib.parse.unquote(p[5])}})
            return 204, None
        self.said.append((p[1], body))
        return 200, {}


class FeedbackTests(unittest.TestCase):
    def setUp(self):
        self.discord = discord = Server()

        class Handler(BaseHTTPRequestHandler):
            def reply(self):
                url = urllib.parse.urlsplit(self.path)
                size = int(self.headers.get("Content-Length") or 0)
                body = json.loads(self.rfile.read(size)) if size else None
                code, value = discord.answer(self.command, url.path, urllib.parse.parse_qs(url.query), body)
                data = b"" if value is None else json.dumps(value).encode()
                self.send_response(code)
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)
            do_GET = do_PUT = do_POST = reply

            def log_message(self, *_):
                pass

        http = HTTPServer(("127.0.0.1", 0), Handler)
        threading.Thread(target=http.serve_forever, kwargs={"poll_interval": 0.01}, daemon=True).start()
        self.addCleanup(http.server_close)
        self.addCleanup(http.shutdown)
        feedback.API = f"http://127.0.0.1:{http.server_port}"
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.out = Path(folder.name)

    def run_it(self, *args):
        out, err = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            code = feedback.main(["--out", str(self.out), *args])
        return code, out.getvalue(), err.getvalue()

    def test_takes_what_is_new_and_only_once(self):
        code, text, _ = self.run_it()
        self.assertEqual(0, code)
        self.assertIn("## Stalled", text)
        self.assertIn("#bug-reports · Mac · https://discord.com/channels/1/" + self.discord.post, text)
        self.assertIn("> ## not a heading", text)
        self.assertIn("line 0", text)
        self.assertIn("line 119", text)
        for left_out in ("beep", "off topic", "ancient"):
            self.assertNotIn(left_out, text)
        self.assertEqual(1, len(list(self.out.iterdir())))
        self.assertEqual("Nothing new.\n", self.run_it()[1])

    def test_an_answer_later_brings_the_conversation_along(self):
        self.run_it()
        self.discord.rooms[self.discord.post].append(self.discord.message(ident(0), "Mio", "The newest one"))
        text = self.run_it()[1]
        self.assertIn("(already seen)\n\n> Downloads stop at 40%", text)
        self.assertIn("> The newest one", text)
        self.assertNotIn("line 3", text)

    def test_peeking_or_failing_to_mark_loses_nothing(self):
        self.run_it("--peek")
        self.discord.refuse_reactions = True
        self.assertIn("comes back next time", self.run_it()[2])
        self.assertIn("## Stalled", self.run_it()[1])

    def test_ticking_off(self):
        link = f"https://discord.com/channels/1/{self.discord.post}"
        self.assertEqual(0, self.run_it("done", link, "--say", "Fixed in the next version.")[0])
        self.assertEqual("✅", self.discord.rooms[self.discord.post][0]["reactions"][0]["emoji"]["name"])
        room, said = self.discord.said[0]
        self.assertEqual((self.discord.post, "Fixed in the next version.", []), (room, said["content"], said["allowed_mentions"]["parse"]))
        self.assertEqual(1, self.run_it("done", "nonsense")[0])

    def test_lists_and_picks_channels(self):
        self.assertIn("       Server #general", self.run_it("--list")[1])
        self.assertIn("off topic", self.run_it("--channels", "^general$")[1])
        self.assertEqual(1, self.run_it("--channels", "nowhere")[0])


if __name__ == "__main__":
    unittest.main()
