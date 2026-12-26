import json
import os
import shutil
import sys
import tempfile
import time
from pathlib import Path

from host import HERE, Bench, Client, Host, is_open, patched_plugin, start_relay, until

MODEL, SERVER, RELAY = 47712, 47713, 47715
APP = Path(os.environ["LOCALAPPDATA"]) / "Programs/DeepSeek Harness"
CLI = APP / "resources/app.asar/dsh/node_modules/@deepseek-ai/dsh-desktop-host/lib/cli.js"
PULT = HERE.parent.parent / "desktop" / "Pult.exe"
only = set(sys.argv[1:])

bench = Bench("client-dsh")
settings = bench.root / "dsh-home"
if not settings.is_dir():
    shutil.copytree(HERE.parent / "agents/lab/dsh/dsh-home/profiles", settings / "profiles")
profile = settings / "profiles/web/cordis.patch.yml"
profile.write_text(f"""- id: llm-pi-ai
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
            contextWindow: 900000
            maxTokens: 8000
          - id: second
            contextWindow: 900000
            maxTokens: 8000
- id: agent-default-model
  name: "@deepseek-ai/dsh-agent-default-model"
  config:
    provider: lab
    model: lab
""", encoding="utf-8")
plugin = bench.root / "plugin"
patched_plugin(plugin, ["dsh.mjs", "protocol.mjs", "channel.mjs", "link.mjs", "refusal.mjs", "dsh-task.mjs"])
(settings / "cordis.patch.yml").write_text(f'- insert:\n    - id: pult\n      name: "{(plugin / "dsh-task.mjs").as_uri()}"\n', encoding="utf-8")
env = bench.environment(ELECTRON_RUN_AS_NODE="1", DSH_HOME=str(settings), DSH_TELEMETRY_DISABLED="1", PULT_LAB_KEY="lab")
other = Path(tempfile.gettempdir()) / "pult-client-lab"
other.mkdir(exist_ok=True)
failed = []


def shell(command, **fields):
    return "LAB tool pwsh " + json.dumps({"command": command, "description": "lab", **fields})


def outputs(thread):
    return [one["output"] for _, one in host.log if one["type"] == "entry" and one["thread"] == thread and one["kind"] == "tool_result"]


def expect(value, what):
    if not value:
        raise AssertionError(what)


def check(name):
    def wrap(action):
        if only and action.__name__ not in only:
            return
        started = time.time()
        try:
            print(f"[ok] {name} ({action() or ''}) {time.time() - started:.1f}s", flush=True)
        except Exception as error:
            failed.append(name)
            print(f"[НЕТ] {name}: {type(error).__name__} {str(error)[:700]}", flush=True)
    return wrap


try:
    bench.start_model(MODEL)
    start_relay(bench, RELAY, PULT_RATE_WRITES="1000")
    host = Host(f"http://127.0.0.1:{RELAY}", bench.home / ".pult", {bench.work: "auto", other: "ask"})
    bench.start([str(APP / "DeepSeek Harness.exe"), "--expose-internals", str(CLI), "web", "--no-open", "--port", str(SERVER)], env)
    client = Client(host.pair("client"))
    until(host.link, "plugin", 40)

    @check("новый тред: папка, модель, полный доступ, ответ; модель по умолчанию не меняется")
    def basic():
        before = profile.read_text("utf-8")
        saved = {path: path.read_bytes() for path in settings.rglob("*.yml")}
        name, thread = client.start("LAB say готово 42", bench.work, "auto", model="lab/second")
        result = client.finished(name, thread)
        expect(result["text"] == "готово 42", result)
        time.sleep(1)
        expect(all(path.read_bytes() == data for path, data in saved.items()) and before, "default changed")
        name, thread = client.start("LAB say ещё", bench.work, "auto")
        return json.dumps({"задана": result, "следующий тред": client.finished(name, thread)["model"], "папка": Path(host.threads[thread]["folder"]).name}, ensure_ascii=False)

    @check("задание и ответ 150 000 символов кириллицы")
    def long():
        words = " ".join(("абвгдежзиклмнопрст"[number % 18] * 2999) for number in range(50))
        name, thread = client.start("LAB say " + words, bench.work, "auto")
        result = client.finished(name, thread, 60)
        expect(result["text"] == words, len(result["text"]))
        return f"частей {result['parts']}"

    @check("полный доступ: команда вне песочницы без вопроса")
    def auto():
        name, thread = client.start(shell("echo works") + "\nLAB say после", bench.work, "auto")
        expect(client.finished(name, thread)["text"] == "после", "answer")
        expect("works" in outputs(thread)[0], outputs(thread))

    @check("вопрос без телефона ждёт, клиент останавливает")
    def waiting():
        asked = shell("echo two", sandbox_permissions="danger-full-access", justification="lab")
        name, thread = client.start(asked + "\nLAB say после", other, "ask")
        client.remote.wait(lambda body: body["type"] == "request" and body["thread"] == thread, "request")
        time.sleep(3)
        expect(host.threads[thread]["status"] == "working", "waits")
        expect(client.interrupt(name) == "answered", "interrupt")
        client.ended(thread)
        return client.result(name)["outcome"]

    @check("субагент: «готово» после его работы")
    def child():
        task = {"description": "дочерний", "prompt": "LAB slow 2 дочерний готов"}
        name, thread = client.start("LAB tool subagent " + json.dumps(task, ensure_ascii=False) + "\nLAB say рано\nLAB say после", bench.work, "auto")
        states = client.finished(name, thread)
        return json.dumps({"ответ": states["text"], "статусы": [one["status"] for _, one in host.log if one["type"] == "thread" and one["thread"] == thread]}, ensure_ascii=False)

    @check("неизвестная модель")
    def model():
        name = client.give("LAB say x", bench.work, "auto", model="lab/absent")
        answer = client.outcome(name)
        return answer.get("reason") or client.ended(answer["thread"])["status"]

    @check("вопрос пользователю в режиме без человека")
    def question():
        ask = {"questions": [{"id": "color", "question": "Цвет?", "header": "Цвет", "options": [{"label": "Да"}, {"label": "Нет"}]}]}
        name, thread = client.start("LAB tool ask_user_question " + json.dumps(ask, ensure_ascii=False) + "\nLAB say после", bench.work, "auto")
        time.sleep(2)
        waits = any(request["thread"] == thread for _, request in host.requests.values())
        client.interrupt(name)
        return "ждёт ответа" if waits else "не ждёт: " + str(outputs(thread))[:200]

    @check("команда Pult.exe из песочницы DSH")
    def sandbox():
        command = f"$o = & '{PULT}' status | Out-String; 'code ' + $LASTEXITCODE + ' ok ' + $o.Contains('\"ok\":true') + $(if (-not $o.Contains('\"ok\":true')) {{ $o }})"
        found = {}
        for folder, mode in ((other, "ask"), (bench.work, "auto")):
            name, thread = client.start(shell(command) + "\nLAB say после", folder, mode)
            client.finished(name, thread)
            found[mode] = outputs(thread)[0][:400]
        return json.dumps(found, ensure_ascii=False)
finally:
    bench.stop()
    shutil.rmtree(other, ignore_errors=True)
print("не прошло:", failed or "ничего")
