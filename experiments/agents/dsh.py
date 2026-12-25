import json
import os
import time
from pathlib import Path

from bench import HERE, Bench

SERVER = 47713
MODEL = 47712
APP = Path(os.environ["LOCALAPPDATA"]) / "Programs/DeepSeek Harness"
CLI = APP / "resources/app.asar/dsh/node_modules/@deepseek-ai/dsh-desktop-host/lib/cli.js"
QUESTION = {"questions": [{"id": "color", "question": "Which color?", "header": "Color", "options": [
    {"label": "Red"}, {"label": "Blue"}]}]}
PROFILE = f"""- id: llm-pi-ai
  name: "@deepseek-ai/dsh-llm-pi-ai"
  config:
    providers:
      lab:
        displayName: Lab
        apiKeyEnv: PULT_LAB_KEY
        api: anthropic-messages
        baseURL: http://127.0.0.1:{MODEL}
        models:
          - id: lab
            contextWindow: 200000
            maxTokens: 8000
- id: agent-default-model
  name: "@deepseek-ai/dsh-agent-default-model"
  config:
    provider: lab
    model: lab
"""

bench = Bench("dsh")
settings = bench.root / "dsh-home"
profile = settings / "profiles/web/cordis.patch.yml"
settings.mkdir(exist_ok=True)
(bench.root / "plugin").mkdir(exist_ok=True)
(bench.root / "plugin/package.json").write_text('{"type":"module"}', encoding="utf-8")
installed = bench.root / "plugin/index.js"
installed.write_text((HERE / "plugin-dsh.js").read_text(encoding="utf-8"), encoding="utf-8")
(settings / "cordis.patch.yml").write_text(
    f'- insert:\n    - id: pultlab\n      name: "{installed.as_uri()}"\n', encoding="utf-8")
env = bench.environment(ELECTRON_RUN_AS_NODE="1", DSH_HOME=str(settings), DSH_TELEMETRY_DISABLED="1", PULT_LAB_KEY="lab")
command = [str(APP / "DeepSeek Harness.exe"), "--expose-internals", str(CLI), "web", "--no-open", "--port", str(SERVER)]


def shell(text):
    return "LAB tool pwsh " + json.dumps({
        "command": f"echo {text}", "description": "lab", "sandbox_permissions": "danger-full-access",
        "justification": "lab"}) + f"\nLAB say after {text}"


def answer(value):
    time.sleep(2)
    bench.call("answer", bench.call("waiting")["ok"][0], value)


try:
    if not profile.is_file():
        first = bench.start(command, env)
        time.sleep(10)
        bench.stop()
        bench.processes.clear()
    profile.write_text(PROFILE, encoding="utf-8")
    bench.start_model(MODEL)
    bench.start(command, env)
    bench.show("started", 9)
    created = bench.call("create", str(bench.work))["ok"]
    session = created.get("sessionId") or created["id"]
    bench.call("queue", session, shell("allow"))
    answer("allowed-once")
    bench.show("allowed", 2)
    bench.call("queue", session, shell("reject"))
    answer("rejected")
    bench.show("rejected", 2)
    bench.call("queue", session, "LAB tool ask_user_question " + json.dumps(QUESTION) + "\nLAB say after question")
    answer({"answers": [{"id": "color", "selected": [], "custom": "Green"}]})
    bench.show("question answered", 2)
    bench.call("queue", session, "LAB slow 3 slow text\nLAB say second")
    time.sleep(1)
    bench.call("steer", session, "LAB say steered")
    bench.call("queue", session, "LAB say queued")
    bench.show("text into a working thread", 5)
    bench.call("queue", session, "LAB slow 20 slow text")
    time.sleep(1)
    bench.call("interrupt", session)
    bench.show("interrupted", 1)
    bench.call("queue", session, "LAB fail 400")
    bench.show("model error", 2)
    print("history records:", len(bench.call("history", session)["ok"]["records"]))
finally:
    bench.stop()
