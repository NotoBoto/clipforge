"""An imitation of llama-server for FakeLlama.cs: fake_llama.py <folder> <arguments of llama-server>.

<folder>/rules.json says what to answer, <folder>/requests.jsonl gets every request.
"""

import json
import os
import re
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from itertools import pairwise
from pathlib import Path

folder, args = Path(sys.argv[1]), sys.argv[2:]
option = {a: b for a, b in pairwise(args) if a.startswith("-")}
rules = json.loads((folder / "rules.json").read_text(encoding="utf-8"))
gate = threading.Lock()
answered = 0
looks = 0


def kind(body: dict) -> str:
    fields = body["response_format"]["json_schema"]["schema"]["properties"]
    return next(k for k in ("clips", "same_topic", "caption", "score", "header", "profanity", "findings") if k in fields)


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *_):
        pass

    def reply(self, code: int, data: dict) -> None:
        text = json.dumps(data).encode()
        self.send_response(code)
        self.send_header("Content-Length", str(len(text)))
        self.end_headers()
        self.wfile.write(text)

    def do_GET(self):
        global looks
        looks += 1
        if self.path == "/health":  # the model is still loading at the first look
            self.reply(200 if looks > 1 and not rules.get("never_ready") else 503, {})
        else:
            self.reply(200, {"data": [{"id": rules.get("name", option["--alias"])}]})
        with gate, open(folder / "looks.txt", "a", encoding="utf-8") as file:
            file.write(self.path + "\n")

    def do_POST(self):
        global answered
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        what, user = kind(body), body["messages"][-1]["content"]
        if not isinstance(user, str):  # a question with a picture
            user = user[0]["text"] + user[1]["image_url"]["url"]
        row = {"path": self.path, "key": self.headers["Authorization"] == f"Bearer {os.environ['LLAMA_API_KEY']}", "kind": what, "body": body}
        with gate:
            with open(folder / "requests.jsonl", "a", encoding="utf-8") as file:
                file.write(json.dumps(row, ensure_ascii=False) + "\n")
            answered += 1
            if answered > rules.get("dies_after", 10**9):
                os._exit(7)
        rule = next(
            r for r in rules["rules"] if r["kind"] == what and re.search(r.get("has", ""), user) and r.get("seed", body["seed"]) == body["seed"]
        )
        print(f"srv operator(): got exception: {user}", file=sys.stderr, flush=True)  # LOG-2: the real one may quote the question
        time.sleep(rule.get("seconds", 0))
        self.reply(rule.get("code", 200), {"choices": [{"message": {"content": rule["reply"]}}], "error": user})


sys.stderr.reconfigure(encoding="utf-8")
(folder / "start.json").write_text(json.dumps({"id": os.getpid(), "arguments": args}), encoding="utf-8")
print("warning: a line of the server", file=sys.stderr, flush=True)
if rules.get("falls"):
    sys.exit(3)
ThreadingHTTPServer((option["--host"], int(option["--port"])), Handler).serve_forever()
