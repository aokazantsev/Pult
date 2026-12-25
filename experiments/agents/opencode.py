import base64
import json
import os
import shutil
import time
import urllib.request
from pathlib import Path

from bench import HERE, Bench

SERVER = 47711
MODEL = 47710
CLI = Path(os.environ["LOCALAPPDATA"]) / "Programs/@opencode-aidesktop/opencode-cli.exe"
SHELL = 'LAB tool shell {"command":"echo %s"}\nLAB say after %s'
QUESTION = {"questions": [{"question": "Which color?", "header": "Color", "options": [
    {"label": "Red", "description": "r"}, {"label": "Blue", "description": "b"}]}]}

bench = Bench("opencode")
config = bench.home / ".config/opencode"
plugin = config / "plugins/pultlab"
plugin.mkdir(parents=True, exist_ok=True)
shutil.copy(HERE / "plugin-opencode.ts", plugin / "index.ts")
(config / "opencode.json").write_text(json.dumps({
    "update": "disable", "snapshots": False, "model": "lab/lab",
    "permissions": [{"action": "shell", "resource": "*", "effect": "ask"}],
    "providers": {"lab": {
        "package": "@opencode/ai/providers/anthropic-compatible",
        "models": {"lab": {"limit": {"context": 200000, "output": 8000}}},
        "settings": {"baseURL": f"http://127.0.0.1:{MODEL}/v1", "apiKey": "lab"}}}}), encoding="utf-8")
env = bench.environment(
    XDG_CONFIG_HOME=str(bench.home / ".config"), XDG_DATA_HOME=str(bench.home / ".local/share"),
    XDG_STATE_HOME=str(bench.home / ".local/state"), XDG_CACHE_HOME=str(bench.home / ".cache"),
    OPENCODE_PASSWORD="lab", OPENCODE_SERVER_PASSWORD="lab", OPENCODE_DISABLE_AUTOUPDATE="1")


def http(path, body):
    token = base64.b64encode(b"opencode:lab").decode()
    request = urllib.request.Request(f"http://127.0.0.1:{SERVER}{path}", data=json.dumps(body).encode(), headers={
        "Content-Type": "application/json", "Authorization": f"Basic {token}"})
    with urllib.request.urlopen(request, timeout=20) as reply:
        return json.load(reply)["data"]


def send(text, delivery="queue"):
    bench.call("session.prompt", {"sessionID": session, "text": text, "delivery": delivery})


def permission():
    return bench.call("permission.list", {"sessionID": session})["ok"][0]["id"]


try:
    bench.start_model(MODEL)
    bench.start([str(CLI), "serve", "--hostname", "127.0.0.1", "--port", str(SERVER)], env)
    time.sleep(4)
    session = http("/api/session", {"location": {"directory": str(bench.work)}})["id"]
    http(f"/api/session/{session}/prompt", {"text": "LAB say loaded"})
    bench.show("started", 3)
    send(SHELL % ("one", "allow"))
    time.sleep(2)
    bench.call("permission.reply", {"sessionID": session, "requestID": permission(), "decision": "once"})
    bench.show("allowed", 2)
    send(SHELL % ("two", "reject"))
    time.sleep(2)
    bench.call("permission.reply", {"sessionID": session, "requestID": permission(), "decision": "reject", "message": "do it otherwise"})
    bench.show("rejected with text", 2)
    send("LAB tool question " + json.dumps(QUESTION) + "\nLAB say after question")
    time.sleep(2)
    form = bench.call("session.form.list", {"sessionID": session})["ok"][0]["id"]
    bench.call("session.form.reply", {"sessionID": session, "formID": form, "answer": {"q0": "Green"}})
    bench.show("question answered", 2)
    send("LAB slow 3 slow text\nLAB say second")
    time.sleep(1)
    send("LAB say steered", "steer")
    send("LAB say queued")
    bench.show("text into a working thread", 5)
    send("LAB slow 20 slow text")
    time.sleep(1)
    bench.call("session.interrupt", {"sessionID": session})
    bench.show("interrupted", 1)
    send("LAB fail 400")
    bench.show("model error", 2)
finally:
    bench.stop()
