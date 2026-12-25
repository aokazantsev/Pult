import json
import os
import subprocess
import sys
import threading
from pathlib import Path

from bench import HERE, Bench

MODEL = 47712
EVENTS = ("SessionStart", "UserPromptSubmit", "PreToolUse", "PermissionRequest", "PermissionDenied", "PostToolUse",
          "Stop", "StopFailure", "Interrupt", "SessionEnd")
CLI = max((Path(os.environ["APPDATA"]) / "Claude/claude-code").rglob("claude.exe"), key=lambda path: path.stat().st_mtime)

bench = Bench("claude-code")
hook = f'"{Path(sys.executable).as_posix()}" "{(HERE / "claude_hook.py").as_posix()}" "{bench.root.as_posix()}"'
settings = bench.root / "settings.json"
settings.write_text(json.dumps({"hooks": {
    event: [{"hooks": [{"type": "command", "command": hook, "timeout": 20}]}] for event in EVENTS}}), encoding="utf-8")
env = bench.environment(
    CLAUDE_CONFIG_DIR=str(bench.home), ANTHROPIC_BASE_URL=f"http://127.0.0.1:{MODEL}", ANTHROPIC_API_KEY="lab",
    DISABLE_AUTOUPDATER="1", CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC="1", DISABLE_TELEMETRY="1")
denial = {"behavior": "deny", "message": "lab"}


def write(message):
    agent.stdin.write((json.dumps(message) + "\n").encode())
    agent.stdin.flush()


def user(text):
    write({"type": "user", "message": {"role": "user", "content": text}})


def shell(port):
    command = json.dumps({"command": f"curl http://127.0.0.1:{port}", "description": "lab"})
    return f"LAB tool Bash {command}\nLAB say done"


def deny_requests():
    for line in agent.stdout:
        message = json.loads(line)
        if message.get("type") == "control_request":
            write({"type": "control_response", "response": {
                "subtype": "success", "request_id": message["request_id"], "response": denial}})


try:
    bench.start_model(MODEL)
    agent = bench.start(
        [str(CLI), "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
         "--permission-prompt-tool", "stdio", "--model", "claude-lab", "--settings", str(settings), "--setting-sources", ""],
        env, stdin=subprocess.PIPE, stdout=subprocess.PIPE)
    threading.Thread(target=deny_requests, daemon=True).start()
    user(shell(1))
    bench.show("denied", 6)
    denial["interrupt"] = True
    user(shell(2))
    bench.show("denied with stop", 5)
    user("LAB slow 20 slow text")
    threading.Event().wait(2)
    write({"type": "control_request", "request_id": "stop", "request": {"subtype": "interrupt"}})
    bench.show("stopped", 3)
finally:
    bench.stop()
