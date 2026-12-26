import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path

from host import HERE, Bench, Client, Host, copy_plugin, start_relay, until

MODEL, SERVER, RELAY = 47712, 47713, 47715
APP = Path(os.environ["LOCALAPPDATA"]) / "Programs/DeepSeek Harness"
CLI = APP / "resources/app.asar/dsh/node_modules/@deepseek-ai/dsh-desktop-host/lib/cli.js"
PULT = Path(os.environ.get("PULT_EXE", HERE.parent.parent / "desktop" / "Pult.exe"))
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
copy_plugin(plugin)
(settings / "cordis.patch.yml").write_text(f'- insert:\n    - id: pult\n      name: "{(plugin / "dsh.mjs").as_uri()}"\n', encoding="utf-8")
env = bench.environment(ELECTRON_RUN_AS_NODE="1", DSH_HOME=str(settings), DSH_TELEMETRY_DISABLED="1", PULT_LAB_KEY="lab")
other = Path(tempfile.gettempdir()) / "pult-client-lab"
other.mkdir(exist_ok=True)
failed, skipped = [], []


class Skip(Exception):
    pass


def start_agent():
    return bench.start([str(APP / "DeepSeek Harness.exe"), "--expose-internals", str(CLI), "web", "--no-open", "--port", str(SERVER)], env)


def subagent(prompt):
    return "LAB tool subagent " + json.dumps({"description": "дочерний", "prompt": prompt}, ensure_ascii=False)


def beyond(command):
    return shell(command, sandbox_permissions="danger-full-access", justification="lab")


def asked(thread):
    return any(one["type"] == "request" and one["thread"] == thread for _, one in host.log)


def said(thread):
    return [one["text"] for _, one in host.log if one["type"] == "entry" and one["thread"] == thread and one["kind"] == "assistant"]


def is_running(program):
    found = subprocess.run(["tasklist", "/NH", "/FO", "CSV", "/FI", f"IMAGENAME eq {program}"], capture_output=True, creationflags=0x08000000).stdout
    return program.lower().encode() in found.lower()


def alive(path):
    before = path.stat().st_size if path.is_file() else 0
    time.sleep(1)
    return path.is_file() and path.stat().st_size > before


def ticking(path):
    return f"while ($true) {{ Add-Content -LiteralPath '{path}' x; Start-Sleep -Milliseconds 200 }}"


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
        except Skip as reason:
            skipped.append(name)
            print(f"[пропущено] {name}: {reason}", flush=True)
        except Exception as error:
            failed.append(name)
            print(f"[НЕТ] {name}: {type(error).__name__} {str(error)[:700]}", flush=True)
    return wrap


try:
    bench.start_model(MODEL)
    start_relay(bench, RELAY, PULT_RATE_WRITES="1000")
    host = Host(f"http://127.0.0.1:{RELAY}", bench.home / ".pult", {bench.work: "full", other: "ask"})
    agent = start_agent()
    client = Client(host.pair("client"))
    until(host.link, "plugin", 40)

    @check("новый тред: папка, модель, полный доступ, ответ; модель по умолчанию не меняется")
    def basic():
        before = profile.read_text("utf-8")
        saved = {path: path.read_bytes() for path in settings.rglob("*.yml")}
        name, thread = client.start("LAB say готово 42", bench.work, "full", model="lab/second")
        result = client.finished(name)
        expect(result["text"] == "готово 42", result)
        time.sleep(1)
        expect(all(path.read_bytes() == data for path, data in saved.items()) and before, "default changed")
        name, thread = client.start("LAB say ещё", bench.work, "full")
        return json.dumps({"задана": result, "следующий тред": client.finished(name)["model"], "папка": Path(host.threads[thread]["folder"]).name}, ensure_ascii=False)

    @check("задание и ответ 150 000 символов кириллицы")
    def long():
        words = " ".join(("абвгдежзиклмнопрст"[number % 18] * 2999) for number in range(50))
        name, thread = client.start("LAB say " + words, bench.work, "full")
        result = client.finished(name, 60)
        expect(result["text"] == words, len(result["text"]))
        return f"частей {result['parts']}"

    @check("полный доступ: команда вне песочницы без вопроса")
    def auto():
        name, thread = client.start(shell("echo works") + "\nLAB say после", bench.work, "full")
        expect(client.finished(name)["text"] == "после", "answer")
        expect("works" in outputs(thread)[0], outputs(thread))

    @check("вопрос без телефона ждёт, клиент останавливает")
    def waiting():
        asked = shell("echo two", sandbox_permissions="danger-full-access", justification="lab")
        name, thread = client.start(asked + "\nLAB say после", other, "ask")
        client.remote.wait(lambda body: body["type"] == "request" and body["thread"] == thread, "request")
        time.sleep(3)
        expect(host.threads[thread]["status"] == "working", "waits")
        expect(client.interrupt(name) == "answered", "stop")
        expect(client.result(name)["state"] == "stopped", client.result(name))

    @check("режим возвращён: после конца задачи человека спрашивают снова")
    def mode_back():
        name, thread = client.start(beyond("echo full") + "\nLAB say после", bench.work, "full")
        expect(client.finished(name)["text"] == "после" and not asked(thread), "request")
        host.link().ask("send", thread=thread, text=beyond("echo person") + "\nLAB say человеку")
        host.decide(thread, "deny")

    @check("повтор create: тот же тред, второго хода нет")
    def repeat():
        fields = {"task": f"repeat-{time.time_ns()}", "folder": str(bench.work), "mode": "full", "text": ["LAB say раз"]}
        threads = []
        for _ in range(3):
            threads.append(host.link().ask("create", **fields)["thread"])
            time.sleep(0.5)
        expect(len(set(threads)) == 1 and said(threads[0]) == ["раз"], (threads, said(threads[0])))

    @check("субагент: «готово» после его работы")
    def child():
        name, thread = client.start(subagent(shell("echo child") + "\nLAB slow 3 поздно") + "\nLAB say один\nLAB say два", bench.work, "full")
        client.ended(thread)
        expect(client.result(name)["state"] == "working", client.result(name))
        expect(client.finished(name)["text"] == "два", client.result(name))
        children = [one["thread"] for _, one in host.log if one["type"] == "thread" and one.get("parent") == thread]
        expect(children and said(children[0]) == ["поздно"] and not asked(children[0]), children)

    @check("фоновая команда: первое «готово» — не конец; влилась в идущий ход — конец с ним")
    def background():
        name, thread = client.start(shell("Start-Sleep 3; echo late", run_in_background=True) + "\nLAB say первый\nLAB say второй", bench.work, "full")
        joined = client.start(shell("Start-Sleep 1; echo a", run_in_background=True) + "\nLAB slow 4 раз\nLAB say два\nLAB say три", bench.work, "full")[0]
        client.ended(thread)
        expect(client.result(name)["state"] == "working", "early end")
        expect(client.finished(name)["text"] == "второй", client.result(name))
        expect(client.finished(joined)["text"] == "два", client.result(joined))

    @check("неизвестная модель: отказ до создания треда")
    def model():
        answer = client.outcome(client.give("LAB say x", bench.work, "full", model="lab/absent"))
        expect(answer["outcome"] == "failed" and answer["reason"].startswith("model"), answer)

    @check("ошибка модели")
    def failure():
        result = client.finished(client.start("LAB fail 400", bench.work, "full")[0])
        expect(result["state"] == "error" and result["turn_message"], result)
        return result["turn_error"]

    @check("вопрос пользователю при полном доступе: человека нет, агент продолжает")
    def question():
        ask = {"questions": [{"id": "color", "question": "Цвет?", "header": "Цвет", "options": [{"label": "Да"}, {"label": "Нет"}]}]}
        name, thread = client.start("LAB tool ask_user_question " + json.dumps(ask, ensure_ascii=False) + "\nLAB say после", bench.work, "full")
        expect(client.finished(name)["text"] == "после" and not asked(thread), client.result(name))
        return outputs(thread)[0][-90:]

    @check("остановка: ход, фоновая команда и субагент; вернувшаяся работа дальше не идёт")
    def stop():
        paths = [bench.root / f"tick-{number}-{time.time_ns()}" for number in range(3)]
        busy = client.start(shell(ticking(paths[0])), bench.work, "full")[0]
        idle, thread = client.start(shell(ticking(paths[1]), run_in_background=True) + "\nLAB say раз\nLAB say два", bench.work, "full")
        parent = client.start(subagent(shell(ticking(paths[2]), run_in_background=True) + "\nLAB slow 60 долго") + "\nLAB say раз\nLAB say два", bench.work, "full")[0]
        until(lambda: all(path.is_file() for path in paths), "commands are running")
        for name in (busy, idle, parent):
            expect(client.interrupt(name) == "answered", "stop")
            expect(client.result(name)["state"] == "stopped", client.result(name))
        time.sleep(1)
        expect(not any([alive(path) for path in paths]), "a command lives")
        expect(said(thread) == ["раз"], said(thread))
        host.link().ask("send", thread=thread, text="LAB say человеку")
        until(lambda: "человеку" in said(thread), "the turn of a person goes on")

    @check("задание, снятое из очереди, не исполняется")
    def queued():
        first, thread = client.start("LAB say первая", bench.work, "full")
        client.finished(first)
        fields = {"task": f"queued-{time.time_ns()}", "thread": thread, "mode": "full"}
        host.link().ask("create", text=["LAB slow 3 вторая"], **fields)
        host.link().ask("stop", task=fields["task"])
        time.sleep(4)
        expect(said(thread) == ["первая"], said(thread))
        expect(host.link().ask("result", task=fields["task"])["state"] == "stopped", "state")

    @check("прежний тред: ход человека — занят, после конца — новая задача, у каждой свой ответ")
    def old_thread():
        first, thread = client.start("LAB say первая", bench.work, "full")
        client.finished(first)
        host.link().ask("send", thread=thread, text="LAB slow 2 человеку")
        until(lambda: host.threads[thread]["status"] == "working", "a person works")
        refusal = client.outcome(client.give("LAB say рано", bench.work, "full", thread=thread))
        expect(refusal["outcome"] == "failed" and refusal["reason"].startswith("busy"), refusal)
        client.ended(thread)
        second, same = client.start(beyond("echo two") + "\nLAB say вторая", bench.work, "ask", thread=thread)
        host.decide(thread, "allow")
        expect(same == thread and client.finished(second)["text"] == "вторая", client.result(second))
        expect(client.result(first)["text"] == "первая", client.result(first))

    @check("команда Pult.exe из песочницы DSH")
    def sandbox():
        if not PULT.is_file():
            raise Skip(f"нет {PULT.name}: собрать или указать PULT_EXE")
        if not is_running(PULT.name):
            raise Skip(f"{PULT.name} не запущен")
        command = f"$o = & '{PULT}' status | Out-String; 'code ' + $LASTEXITCODE + ' ok ' + $o.Contains('\"ok\":true') + $(if (-not $o.Contains('\"ok\":true')) {{ $o }})"
        found = {}
        for folder, mode in ((other, "ask"), (bench.work, "full")):
            name, thread = client.start(shell(command) + "\nLAB say после", folder, mode)
            client.finished(name)
            found[mode] = outputs(thread)[0][:400]
        expect("ok True" in found["full"] and "ok False" in found["ask"], found)
        return json.dumps(found, ensure_ascii=False)

    @check("перезапуск агента посреди задачи: lost, режим возвращён, готовая задача помнит ответ")
    def restart():
        link = host.link()
        fields = {"folder": str(bench.work), "mode": "full"}
        ready, broken = f"ready-{time.time_ns()}", f"broken-{time.time_ns()}"
        link.ask("create", task=ready, text=["LAB say готово"], **fields)
        thread = link.ask("create", task=broken, text=["LAB slow 60 долго"], **fields)["thread"]
        time.sleep(1)
        subprocess.run(["taskkill", "/T", "/F", "/PID", str(agent.pid)], capture_output=True, creationflags=0x08000000)
        until(lambda: link.closed, "the agent is gone")
        start_agent()
        until(host.link, "plugin", 40)
        records = [json.loads(path.read_text("utf-8")) for path in (bench.home / ".pult/tasks/dsh").glob("*.json")]
        until(lambda: not any(json.loads(path.read_text("utf-8")).get("owes") for path in (bench.home / ".pult/tasks/dsh").glob("*.json")), "the mode is back without a command")
        results = [host.link().ask("result", task=task) for task in (ready, broken)]
        expect((results[0]["state"], results[0]["text"]) == ("done", ["готово"]), results[0])
        expect((results[1]["state"], results[1]["turn_error"]) == ("error", "lost"), results[1])
        expect(host.link().ask("create", task=broken, text=["LAB say снова"], **fields)["thread"] == thread, "repeat")
        host.link().ask("send", thread=thread, text=beyond("echo person"))
        until(lambda: host.waiting(thread), "a person is asked")
        return f"записей о задачах {len(records)}"

finally:
    bench.stop()
    shutil.rmtree(other, ignore_errors=True)
print("пропущено:", skipped or "ничего")
print("не прошло:", failed or "ничего")
