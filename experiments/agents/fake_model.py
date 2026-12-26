import json, sys, time, threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

LOG = open(sys.argv[2], "a", encoding="utf-8", buffering=1) if len(sys.argv) > 2 else sys.stderr

SUMMARY = "say ## Objective\n- lab\n\n## Requirements\n- (none)\n\n## Work State\n### Completed\n- (none)\n\n## Next Move\n1. (none)"

def texts(content):
    if isinstance(content, str):
        return [content]
    return [b.get("text", "") for b in content or [] if isinstance(b, dict) and b.get("type") == "text"]

def script(messages):
    steps, done = [], 0
    for m in messages:
        if m["role"] == "user":
            found = [l.strip()[4:] for t in texts(m["content"]) for l in t.splitlines() if l.strip().startswith("LAB ")]
            if found:
                steps, done = found, 0
        elif m["role"] == "assistant" and steps:
            done += 1
    return steps, done

class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    def log_message(self, *a): pass
    def do_GET(self):
        body = json.dumps({"data": [{"id": "lab", "type": "model"}]}).encode()
        self.send_response(200); self.send_header("Content-Type", "application/json"); self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length") or 0)) or b"{}")
        steps, done = script(body.get("messages", []))
        step = steps[done] if done < len(steps) else "say done"
        last = body.get("messages", [{}])[-1]
        if any(text.startswith("You MUST summarize") for text in texts(last.get("content"))):
            step = SUMMARY
        kind, _, rest = step.partition(" ")
        LOG.write(json.dumps({"t": round(time.time(), 3), "path": self.path, "step": step, "done": done, "n": len(body.get("messages", [])),
            "tools": [t.get("name") for t in body.get("tools", [])], "last": last}, ensure_ascii=False)[:6000] + "\n")
        if kind == "fail":
            data = json.dumps({"type": "error", "error": {"type": "invalid_request_error", "message": "lab failure"}}).encode()
            self.send_response(int(rest or 400)); self.send_header("Content-Type", "application/json"); self.send_header("Content-Length", str(len(data))); self.end_headers(); self.wfile.write(data); return
        if not body.get("tools"):
            kind, rest = "say", "lab title"
        delay = 0
        if kind == "slow":
            sec, _, rest = rest.partition(" "); delay = float(sec); kind = "say"
        self.send_response(200); self.send_header("Content-Type", "text/event-stream"); self.send_header("Connection", "close"); self.end_headers()
        def ev(name, data):
            self.wfile.write(("event: %s\ndata: %s\n\n" % (name, json.dumps(dict(data, type=name), ensure_ascii=False))).encode()); self.wfile.flush()
        try:
            ev("message_start", {"message": {"id": "msg_%d" % time.time_ns(), "type": "message", "role": "assistant", "model": body.get("model", "lab"), "content": [], "stop_reason": None, "stop_sequence": None, "usage": {"input_tokens": 10, "output_tokens": 1}}})
            if kind == "tool":
                name, _, args = rest.partition(" ")
                ev("content_block_start", {"index": 0, "content_block": {"type": "tool_use", "id": "toolu_%d" % time.time_ns(), "name": name, "input": {}}})
                ev("content_block_delta", {"index": 0, "delta": {"type": "input_json_delta", "partial_json": args or "{}"}})
            else:
                ev("content_block_start", {"index": 0, "content_block": {"type": "text", "text": ""}})
                parts = rest.split(" ")
                for i, w in enumerate(parts):
                    if delay: time.sleep(delay / len(parts))
                    ev("content_block_delta", {"index": 0, "delta": {"type": "text_delta", "text": w + (" " if i < len(parts) - 1 else "")}})
            ev("content_block_stop", {"index": 0})
            ev("message_delta", {"delta": {"stop_reason": "tool_use" if kind == "tool" else "end_turn", "stop_sequence": None}, "usage": {"output_tokens": 5}})
            ev("message_stop", {})
        except OSError:
            LOG.write(json.dumps({"t": round(time.time(), 3), "client_gone": True}) + "\n")
        self.close_connection = True

if __name__ == "__main__":
    ThreadingHTTPServer(("127.0.0.1", int(sys.argv[1])), Handler).serve_forever()
