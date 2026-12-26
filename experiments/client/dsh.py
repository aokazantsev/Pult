import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path

from host import HERE, Bench, Checks, Client, Host, copy_plugin, start_relay, until

MODEL, SERVER, RELAY = 47712, 47713, 47715
APP = Path(os.environ["LOCALAPPDATA"]) / "Programs/DeepSeek Harness"
CLI = APP / "resources/app.asar/dsh/node_modules/@deepseek-ai/dsh-desktop-host/lib/cli.js"
checks = Checks(set(sys.argv[1:]))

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
host = None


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


try:
    bench.start_model(MODEL)
    start_relay(bench, RELAY)
    host = Host(bench, "dsh", f"http://127.0.0.1:{RELAY}", [bench.work, other])
    agent = start_agent()
    client = Client(host, "dsh")
    until(host.link, "plugin", 40)

    @checks.together("новый тред: папка, модель, полный доступ, ответ; модель по умолчанию не меняется")
    def basic():
        saved = {path: path.read_bytes() for path in settings.rglob("*.yml")}
        run, thread = client.start("LAB say готово 42", bench.work, "full", model="lab/second")
        result = run.end()
        expect(result["text"] == "готово 42", result)
        expect(all(path.read_bytes() == data for path, data in saved.items()), "default changed")
        run, thread = client.start("LAB say ещё", bench.work, "full")
        return json.dumps({"задана": result["model"], "следующий тред": run.end()["model"], "папка": Path(host.threads[thread]["folder"]).name}, ensure_ascii=False)

    @checks.together("задание и ответ 150 000 символов кириллицы")
    def long():
        words = " ".join(("абвгдежзиклмнопрст"[number % 18] * 2999) for number in range(50))
        result = client.give("LAB say " + words, bench.work, "full").end(90)
        expect(result["text"] == words, len(result["text"]))

    @checks.together("полный доступ: команда вне песочницы без вопроса")
    def auto():
        run, thread = client.start(shell("echo works") + "\nLAB say после", bench.work, "full")
        expect(run.end()["text"] == "после", "answer")
        expect("works" in outputs(thread)[0], outputs(thread))

    @checks.together("вопрос без телефона: команда ждёт, stop останавливает")
    def waiting():
        run, thread = client.start(beyond("echo two") + "\nLAB say после", other, "ask")
        until(lambda: host.waiting(thread), "request")
        time.sleep(6)
        expect(host.threads[thread]["status"] == "working" and run.goes_on, "waits")
        expect(client.stop(run) == "stopped", "state")

    @checks.together("режим возвращён: после конца задачи человека спрашивают снова")
    def mode_back():
        run, thread = client.start(beyond("echo full") + "\nLAB say после", bench.work, "full")
        expect(run.end()["text"] == "после" and not asked(thread), "request")
        host.link().ask("send", thread=thread, text=beyond("echo person") + "\nLAB say человеку")
        host.decide(thread, "deny")

    @checks.together("повтор create: тот же тред, второго хода нет")
    def repeat():
        fields = {"task": f"repeat-{time.time_ns()}", "folder": str(bench.work), "mode": "full", "text": ["LAB say раз"]}
        threads = []
        for _ in range(3):
            threads.append(host.link().ask("create", **fields)["thread"])
            time.sleep(0.5)
        expect(len(set(threads)) == 1 and said(threads[0]) == ["раз"], (threads, said(threads[0])))

    @checks.together("субагент: «готово» после его работы")
    def child():
        run, thread = client.start(subagent(shell("echo child") + "\nLAB slow 7 поздно") + "\nLAB say один\nLAB say два", bench.work, "full")
        client.ended(thread)
        time.sleep(5)
        expect(run.goes_on, "early end")
        result = run.end()
        expect(result["text"] == "два", result)
        children = [one["thread"] for _, one in host.log if one["type"] == "thread" and one.get("parent") == thread]
        expect(children and said(children[0]) == ["поздно"] and not asked(children[0]), children)

    @checks.together("фоновая команда: первое «готово» — не конец; влилась в идущий ход — конец с ним")
    def background():
        run, thread = client.start(shell("Start-Sleep 7; echo late", run_in_background=True) + "\nLAB say первый\nLAB say второй", bench.work, "full")
        joined = client.give(shell("Start-Sleep 1; echo a", run_in_background=True) + "\nLAB slow 4 раз\nLAB say два\nLAB say три", bench.work, "full")
        client.ended(thread)
        time.sleep(6)
        expect(run.goes_on, "early end")
        texts = [run.end()["text"], joined.end()["text"]]
        expect(texts == ["второй", "два"], texts)

    @checks.together("неизвестная модель: отказ до создания треда")
    def model():
        result = client.give("LAB say x", bench.work, "full", model="lab/absent").end()
        expect((result["status"], result["reason"]) == ("refused", "model"), result)

    @checks.together("ошибка модели")
    def failure():
        result = client.give("LAB fail 400", bench.work, "full").end()
        expect(result["status"] == "failed" and result["message"], result)
        return result["error"]

    @checks.together("вопрос пользователю при полном доступе: человека нет, агент продолжает")
    def question():
        ask = {"questions": [{"id": "color", "question": "Цвет?", "header": "Цвет", "options": [{"label": "Да"}, {"label": "Нет"}]}]}
        run, thread = client.start("LAB tool ask_user_question " + json.dumps(ask, ensure_ascii=False) + "\nLAB say после", bench.work, "full")
        result = run.end()
        expect(result["text"] == "после" and not asked(thread), result)
        return outputs(thread)[0][-90:]

    @checks.together("остановка: ход, фоновая команда и субагент; вернувшаяся работа дальше не идёт")
    def stop():
        paths = [bench.root / f"tick-{number}-{time.time_ns()}" for number in range(3)]
        busy = client.give(shell(ticking(paths[0])), bench.work, "full")
        idle, thread = client.start(shell(ticking(paths[1]), run_in_background=True) + "\nLAB say раз\nLAB say два", bench.work, "full")
        parent = client.give(subagent(shell(ticking(paths[2]), run_in_background=True) + "\nLAB slow 60 долго") + "\nLAB say раз\nLAB say два", bench.work, "full")
        until(lambda: all(path.is_file() for path in paths), "commands are running")
        for run in (busy, idle, parent):
            expect(client.stop(run) == "stopped", "state")
        time.sleep(1)
        expect(not any([alive(path) for path in paths]), "a command lives")
        expect(said(thread) == ["раз"], said(thread))
        host.link().ask("send", thread=thread, text="LAB say человеку")
        until(lambda: "человеку" in said(thread), "the turn of a person goes on")

    @checks.together("задание, снятое из очереди, не исполняется")
    def queued():
        run, thread = client.start("LAB say первая", bench.work, "full")
        run.end()
        fields = {"task": f"queued-{time.time_ns()}", "thread": thread, "mode": "full"}
        host.link().ask("create", text=["LAB slow 3 вторая"], **fields)
        host.link().ask("stop", task=fields["task"])
        time.sleep(4)
        expect(said(thread) == ["первая"], said(thread))
        expect(host.link().ask("result", task=fields["task"])["state"] == "stopped", "state")

    @checks.together("прежний тред: ход человека — занят, после конца — новая задача, у каждой свой ответ")
    def old_thread():
        before, thread = client.start("LAB say первая", bench.work, "full")
        expect(before.end()["text"] == "первая", "first")
        host.link().ask("send", thread=thread, text="LAB slow 15 человеку")
        until(lambda: host.threads[thread]["status"] == "working", "a person works")
        refusal = client.give("LAB say рано", None, None, thread=thread).end()
        expect(refusal["reason"] == "busy", refusal)
        client.ended(thread)
        second = client.give(beyond("echo two") + "\nLAB say вторая", None, None, thread=thread)
        result = second.end()
        expect(result["thread"] == thread and result["text"] == "вторая", result)
        expect(client.wait(before.name).end()["text"] == "первая", "the first answer")

    @checks.together("команда Pult.exe из песочницы DSH")
    def sandbox():
        command = f"$o = & '{host.pult.exe}' status | Out-String; 'code ' + $LASTEXITCODE + ' ok ' + $o.Contains('\"ok\":true') + $(if (-not $o.Contains('\"ok\":true')) {{ $o }})"
        found = {}
        for folder, mode in ((other, "ask"), (bench.work, "full")):
            run, thread = client.start(shell(command) + "\nLAB say после", folder, mode)
            run.end()
            found[mode] = outputs(thread)[0][:400]
        expect("ok True" in found["full"] and "ok False" in found["ask"], found)
        return json.dumps(found, ensure_ascii=False)

    @checks.together("агент сам даёт задачу командой task: из песочницы — отказ, при полном доступе — ответ")
    def from_agent():
        found = {}
        for folder, mode in ((other, "ask"), (bench.work, "full")):
            prompt = folder / f"вложенная-{time.time_ns()}.md"
            prompt.write_text("LAB say вложенный ответ", encoding="utf-8")
            command = f"& '{host.pult.exe}' task run --agent dsh --prompt-file '{prompt}' --cwd '{folder}' --out '{prompt}.out' | Out-String; 'code ' + $LASTEXITCODE; Get-Content -Raw -Encoding utf8 '{prompt}.out/answer.md'"
            run, thread = client.start(shell(command) + "\nLAB say после", folder, mode)
            run.end(90)
            found[mode] = outputs(thread)[0][:700]
        expect("code 0" in found["full"] and "вложенный ответ" in found["full"] and "code 0" not in found["ask"], found)
        return json.dumps(found, ensure_ascii=False)

    @checks.alone("перезапуск Pult.exe посреди задачи: задача и её лента продолжаются")
    def pult_restart():
        run, thread = client.start("LAB slow 8 после перезапуска", bench.work, "full")
        pair = host.pult.pair()
        host.pult.leave()
        time.sleep(1)
        host.pult.start()
        until(host.link, "plugin", 40)
        result = run.end(90)
        expect((result["status"], result["text"]) == ("done", "после перезапуска"), result)
        expect(host.pult.pair() != pair, "the previous pair is alive")
        expect("после перезапуска" in [entry.get("text") for entry in result["events"]], result["events"])

    @checks.alone("перезапуск агента посреди задачи: lost, режим возвращён, готовая задача помнит ответ")
    def restart():
        link = host.link()
        fields = {"folder": str(bench.work), "mode": "full"}
        ready = client.give("LAB say готово", bench.work, "full")
        broken, thread = client.start("LAB slow 60 долго", bench.work, "full")
        expect(ready.end()["text"] == "готово", "ready")
        time.sleep(1)
        subprocess.run(["taskkill", "/T", "/F", "/PID", str(agent.pid)], capture_output=True, creationflags=0x08000000)
        until(lambda: link.closed, "the agent is gone")
        start_agent()
        until(host.link, "plugin", 40)
        records = [json.loads(path.read_text("utf-8")) for path in (bench.home / ".pult/tasks/dsh").glob("*.json")]
        until(lambda: not any(json.loads(path.read_text("utf-8")).get("owes") for path in (bench.home / ".pult/tasks/dsh").glob("*.json")), "the mode is back without a command")
        expect(host.link().ask("result", task=ready.name)["text"] == ["готово"], "the agent remembers the answer")
        lost = broken.end()
        expect((lost["status"], lost.get("error")) == ("failed", "lost"), lost)
        expect(host.link().ask("create", task=broken.name, text=["LAB say снова"], **fields)["thread"] == thread, "repeat")
        host.link().ask("send", thread=thread, text=beyond("echo person"))
        until(lambda: host.waiting(thread), "a person is asked")
        return f"записей о задачах {len(records)}"

finally:
    try:
        if host:
            host.stop()
    finally:
        bench.stop()
        shutil.rmtree(other, ignore_errors=True)
print("не прошло:", checks.failed or "ничего")
