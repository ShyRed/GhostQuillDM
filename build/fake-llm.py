"""Minimal OpenAI-compatible streaming server for smoke tests and manual UI testing.

Usage: python build/fake-llm.py [port]   (default 5099)
A prompt containing "fail" returns an error inside the 200 stream, like llama.cpp does.
"""
import json
import sys
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


class Handler(BaseHTTPRequestHandler):
    def do_POST(self):
        length = int(self.headers.get("Content-Length") or 0)
        body = json.loads(self.rfile.read(length) or b"{}")
        prompt = body.get("messages", [{}])[-1].get("content", "")
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()

        def send(obj):
            self.wfile.write(f"data: {json.dumps(obj)}\n\n".encode())
            self.wfile.flush()
            time.sleep(0.05)

        if "fail" in prompt:
            send({"choices": [{"index": 0, "delta": {"content": "Partial "}}]})
            send({"error": {"code": 500, "message": "context size exceeded", "type": "server_error"}})
            return
        for word in "Willkommen, Reisende! Die Drachenhöhle wartet.".split(" "):
            send({"choices": [{"index": 0, "delta": {"content": word + " "}}]})
        send({"choices": [], "usage": {"prompt_tokens": 12, "completion_tokens": 6, "total_tokens": 18}})
        self.wfile.write(b"data: [DONE]\n\n")

    def log_message(self, *args):
        pass


port = int(sys.argv[1]) if len(sys.argv) > 1 else 5099
ThreadingHTTPServer(("127.0.0.1", port), Handler).serve_forever()
