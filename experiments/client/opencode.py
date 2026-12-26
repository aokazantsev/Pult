import base64
import json
import os
import subprocess
import sys
import threading
import time
import urllib.request
from pathlib import Path

from host import Bench, Client, Host, ShortClient, is_open, copy_plugin, start_relay, until

MODEL, SERVER, RELAY, STRICT_RELAY = 47710, 47711, 47714, 47716
CLI = Path(os.environ["LOCALAPPDATA"]) / "Programs/@opencode-aidesktop/opencode-cli.exe"
ALPHABET = "абвгдежзиклмнопрст"
only = set(sys.argv[1:])

bench = Bench("client-opencode")
config = bench.home / ".config/opencode"
plugin = config / "plugins/pult"
copy_plugin(plugin / "files")
(plugin / "index.ts").write_text('export { default } from "./files/opencode.mjs"\n', encoding="utf-8")
(config / "opencode.json").write_text(json.dumps({
    "update": "disable", "snapshots": False, "model": "lab/lab",
    "permissions": [
        {"action": "shell", "resource": "*", "effect": "ask"},
        {"action": "shell", "resource": "echo forbidden*", "effect": "deny"}],
    "providers": {"lab": {
        "package": "@opencode/ai/providers/anthropic-compatible",
        "models": {name: {"limit": {"context": 900000, "output": 8000}} for name in ("lab", "second")},
        "settings": {"baseURL": f"http://127.0.0.1:{MODEL}/v1", "apiKey": "lab"}}}}), encoding="utf-8")
env = bench.environment(
    XDG_CONFIG_HOME=str(bench.home / ".config"), XDG_DATA_HOME=str(bench.home / ".local/share"),
    XDG_STATE_HOME=str(bench.home / ".local/state"), XDG_CACHE_HOME=str(bench.home / ".cache"),
    OPENCODE_PASSWORD="lab", OPENCODE_SERVER_PASSWORD="lab", OPENCODE_DISABLE_AUTOUPDATE="1")
other, locked, outside = bench.root / "other", bench.root / "locked", bench.root / "outside"
for folder in (other, locked, outside):
    folder.mkdir(exist_ok=True)
facts = []


def http(path, body=None):
    token = base64.b64encode(b"opencode:lab").decode()
    request = urllib.request.Request(f"http://127.0.0.1:{SERVER}{path}", data=body and json.dumps(body).encode(), headers={
        "Content-Type": "application/json", "Authorization": f"Basic {token}"})
    with urllib.request.urlopen(request, timeout=20) as reply:
        return json.load(reply)["data"]


def start_agent():
    process = bench.start([str(CLI), "serve", "--hostname", "127.0.0.1", "--port", str(SERVER)], env)
    until(lambda: is_open(SERVER), "opencode", 40)
    return process


def shell(command, **fields):
    return "LAB tool shell " + json.dumps({"command": command, **fields})


def subagent(prompt):
    return "LAB tool subagent " + json.dumps({"description": "дочерний", "prompt": prompt, "agent": "general"}, ensure_ascii=False)


def outputs(thread):
    return [one["output"].strip() for _, one in host.log if one["type"] == "entry" and one["thread"] == thread and one["kind"] == "tool_result"]


def asked(thread):
    return any(one["type"] == "request" and one["thread"] == thread for _, one in host.log)


def awake(pattern):
    script = f"@(Get-CimInstance Win32_Process -Filter \"Name='sleep.exe'\" | Where-Object {{ $_.CommandLine -match ' {pattern}' }}).Count"
    found = subprocess.run(["powershell", "-NoProfile", "-Command", script], capture_output=True, text=True, creationflags=0x08000000)
    return int(found.stdout.strip() or 0)


def check(name):
    def wrap(action):
        if only and action.__name__ not in only:
            return
        started = time.time()
        try:
            print(f"[ok] {name} ({action() or ''}) {time.time() - started:.1f}s", flush=True)
        except Exception as error:
            facts.append(name)
            print(f"[НЕТ] {name}: {type(error).__name__} {str(error)[:400]}", flush=True)
    return wrap


def expect(value, what):
    if not value:
        raise AssertionError(what)


try:
    bench.start_model(MODEL)
    start_relay(bench, RELAY, PULT_RATE_WRITES="1000")
    host = Host(f"http://127.0.0.1:{RELAY}", bench.home / ".pult", {bench.work: "full", other: "full", locked: "ask"})
    agent = start_agent()
    client, phone = Client(host.pair("client")), host.pair("phone")

    @check("папок не открыто: плагин не подключён")
    def no_folder():
        time.sleep(3)
        return f"связей {len(host.links)}"

    if not host.link():
        http("/api/session", {"location": {"directory": str(bench.work)}})
        first = http("/api/session", {"location": {"directory": str(bench.work)}})["id"]
        http(f"/api/session/{first}/prompt", {"text": "LAB say loaded"})
    until(host.link, "plugin", 20)

    @check("новый тред: папка, модель, заголовок, ответ")
    def basic():
        name, thread = client.start("LAB say готово 42", bench.work, "full", title="Проба", model="lab/second")
        result = client.finished(name)
        expect(result["text"] == "готово 42", result)
        info = http(f"/api/session/{thread}")
        return json.dumps({"model": result["model"], "state": result["state"], "tokens": result["tokens"], "title": info["title"], "folder": Path(info["location"]["directory"]).name}, ensure_ascii=False)

    @check("задание и ответ 150 000 символов кириллицы")
    def long():
        words = " ".join((ALPHABET[number % 18] * 2999) for number in range(50))
        name, thread = client.start("LAB say " + words, bench.work, "full")
        result = client.finished(name, 60)
        expect(result["text"] == words, f"{len(result['text'])} из {len(words)}")
        return f"частей ответа {result['parts']}, байт {len(words.encode())}"

    @check("повтор create: тот же тред, второго хода нет")
    def repeat():
        fields = {"task": f"repeat-{time.time_ns()}", "folder": str(bench.work), "mode": "full", "text": ["LAB say раз"]}
        one = host.link().ask("create", **fields)["thread"]
        two = host.link().ask("create", **fields)["thread"]
        time.sleep(1)
        three = host.link().ask("create", **fields)["thread"]
        time.sleep(1)
        said = [entry["text"] for _, entry in host.log if entry["type"] == "entry" and entry["thread"] == one and entry["kind"] == "user"]
        expect(one == two == three and said == ["LAB say раз"], (one, two, three, said))

    @check("полный доступ: команда из «спрашивать» идёт без вопроса")
    def auto():
        name, thread = client.start(shell("echo works") + "\nLAB say после", bench.work, "full")
        expect(client.finished(name)["text"] == "после", "answer")
        expect(thread not in [request["thread"] for _, request in host.requests.values()], "request")

    @check("явный запрет из настроек действует и при полном доступе")
    def deny():
        name, thread = client.start(shell("echo forbidden") + "\nLAB say после", bench.work, "full")
        expect(client.finished(name)["text"] == "после", "answer")
        expect(next(one for _, one in host.log if one["type"] == "entry" and one["thread"] == thread and one["kind"] == "tool_result")["error"], "the ban is gone")
        expect(not asked(thread), "request")

    @check("без вопросов работает и субагент со своей фоновой командой")
    def child():
        kid = shell("sleep 3; echo child", background=True) + "\nLAB say рано\nLAB say поздно"
        name, thread = client.start(subagent(kid) + "\nLAB say один\nLAB say два\nLAB say три", bench.work, "full")
        expect(client.finished(name)["text"] == "три", client.result(name))
        children = [one["thread"] for _, one in host.log if one["type"] == "thread" and one.get("parent") == thread]
        expect(children and not any(asked(one) for one in (thread, *children)), "request")

    @check("разрешение без телефона: ждёт, таймаут клиента останавливает")
    def waiting():
        name, thread = client.start(shell("echo one") + "\nLAB say после", bench.work, "ask")
        client.remote.wait(lambda body: body["type"] == "request" and body["thread"] == thread, "request")
        time.sleep(4)
        expect(host.threads[thread]["status"] == "working", "waits")
        expect(client.result(name)["state"] == "working", "state")
        expect(client.interrupt(name) == "answered", "stop")
        expect(client.result(name)["state"] == "stopped", client.result(name))

    @check("клиент не может разрешить, телефон может")
    def rights():
        name, thread = client.start(shell("echo two") + "\nLAB say после", bench.work, "ask")
        request = client.remote.wait(lambda body: body["type"] == "request" and body["thread"] == thread, "request")["request"]
        client.remote.send(type="permission_response", request_id=request, decision="allow")
        refusal = client.outcome(request)
        expect(refusal["outcome"] == "failed" and request in host.requests, refusal)
        phone.send(type="permission_response", request_id=request, decision="allow")
        expect(client.finished(name)["text"] == "после", "answer")
        return refusal["reason"]

    @check("потолок режима и папка не из списка")
    def ceiling():
        answers = [client.outcome(client.give("LAB say x", *where)) for where in ((locked, "full"), (outside, "ask"))]
        expect(all(answer["outcome"] == "failed" for answer in answers), answers)
        return ", ".join(answer["reason"] for answer in answers)

    @check("папка без экземпляра плагина: создаёт экземпляр другой папки")
    def foreign():
        name, thread = client.start(shell("echo foreign") + "\nLAB say другая папка", other, "full")
        expect(client.finished(name)["text"] == "другая папка", "answer")
        expect(not asked(thread) and outputs(thread) == ["foreign"], outputs(thread))
        return f"связей {len([link for link in host.links if not link.closed])}"

    @check("ошибка модели")
    def failure():
        name, thread = client.start("LAB fail 400", bench.work, "full")
        result = client.finished(name)
        expect(result["state"] == "error" and result["turn_message"], result)
        return result["turn_error"]

    @check("фоновая команда: первое «готово» — не конец")
    def background():
        name, thread = client.start(shell("sleep 3; echo late", background=True) + "\nLAB say первый\nLAB say второй", bench.work, "full")
        client.ended(thread)
        expect(client.result(name)["state"] == "working", "early end")
        expect(client.finished(name)["text"] == "второй", client.result(name))

    @check("две фоновые команды: вместе в идущий ход и порознь")
    def two():
        joined = client.start(shell("sleep 1; echo a", background=True) + "\n" + shell("sleep 1; echo b", background=True) + "\nLAB slow 4 раз\nLAB say два\nLAB say три\nLAB say четыре", bench.work, "full")[0]
        apart = client.start(shell("sleep 1; echo a", background=True) + "\n" + shell("sleep 3; echo b", background=True) + "\nLAB say раз\nLAB say два\nLAB say три", bench.work, "full")[0]
        texts = [client.finished(name)["text"] for name in (joined, apart)]
        expect(texts == ["два", "три"], texts)
        return texts

    @check("неизвестная модель: отказ до создания треда")
    def model():
        answer = client.outcome(client.give("LAB say x", bench.work, "full", model="lab/absent"))
        expect(answer["outcome"] == "failed" and answer["reason"].startswith("model"), answer)

    @check("вопрос пользователю при полном доступе: человека нет, агент продолжает")
    def question():
        ask = {"questions": [{"question": "Цвет?", "header": "Цвет", "options": [{"label": "Да", "description": "д"}, {"label": "Нет", "description": "н"}]}]}
        name, thread = client.start("LAB tool question " + json.dumps(ask, ensure_ascii=False) + "\nLAB say после", bench.work, "full")
        expect(client.finished(name)["text"] == "после" and not asked(thread), client.result(name))
        return outputs(thread)[0][-90:]

    @check("остановка: команда в ходе, фоновая команда и субагент; дальше решает человек")
    def stop():
        busy = client.start(shell("sleep 301"), bench.work, "full")[0]
        idle, thread = client.start(shell("sleep 302", background=True) + "\nLAB say раз\nLAB slow 3 два", bench.work, "full")
        parent = client.start(subagent(shell("sleep 303", background=True) + "\nLAB slow 60 долго") + "\nLAB say раз\nLAB say два", bench.work, "full")[0]
        client.ended(thread)
        until(lambda: awake("30[123]") >= 3, "commands are running")
        for name in (busy, idle, parent):
            expect(client.interrupt(name) == "answered", "stop")
            expect(client.result(name)["state"] == "stopped", client.result(name))
        until(lambda: not awake("30[123]"), "commands are dead", 10)
        time.sleep(1)
        expect("два" not in [one.get("text") for _, one in host.log if one["type"] == "entry" and one["thread"] == thread], "went on")
        http(f"/api/session/{thread}/prompt", {"text": shell("echo person") + "\nLAB say человеку"})
        host.decide(thread, "allow")
        until(lambda: "человеку" in [one.get("text") for _, one in host.log if one["type"] == "entry" and one["thread"] == thread], "the turn of a person goes on")
        expect(client.result(idle)["state"] == "stopped", client.result(idle))

    @check("прежний тред: ход человека — занят, после конца — новая задача, у каждой свой ответ")
    def old_thread():
        first, thread = client.start("LAB say первая", bench.work, "full")
        client.finished(first)
        http(f"/api/session/{thread}/prompt", {"text": "LAB slow 2 человеку"})
        until(lambda: host.threads[thread]["status"] == "working", "a person works")
        refusal = client.outcome(client.give("LAB say рано", bench.work, "full", thread=thread))
        expect(refusal["outcome"] == "failed" and refusal["reason"].startswith("busy"), refusal)
        client.ended(thread)
        second, same = client.start(shell("echo two") + "\nLAB say вторая", bench.work, "ask", thread=thread)
        host.decide(thread, "allow")
        expect(same == thread and client.finished(second)["text"] == "вторая", client.result(second))
        expect(client.result(first)["text"] == "первая", client.result(first))

    @check("две пары: разрыв телефона не трогает клиента, и наоборот")
    def pairs():
        seen = len(phone.inbox)
        name, thread = client.start("LAB slow 4 долгий ответ", bench.work, "full")
        phone.wait(lambda body: body["type"] == "thread" and body["thread"] == thread, "phone sees")
        phone.peer.delete("user")
        until(lambda: not host.sides["phone"].open, "phone pair is gone")
        expect(client.finished(name)["text"] == "долгий ответ", "answer")
        again = host.pair("phone")
        client.remote.peer.delete("user")
        until(lambda: not host.sides["client"].open, "client pair is gone")
        http(f"/api/session/{thread}/prompt", {"text": "LAB say телефону"})
        again.wait(lambda body: body["type"] == "entry" and body.get("kind") == "assistant", "phone lives")
        return f"телефон видел {len(phone.inbox) - seen}"

    @check("короткие подключения: три задачи разом при обычных лимитах сервера")
    def short():
        start_relay(bench, STRICT_RELAY)
        host.relay = f"http://127.0.0.1:{STRICT_RELAY}"
        one = host.pair("client")
        one.open = False
        one.peer.close()
        time.sleep(0.3)
        shared, answers = ShortClient(one.peer), {}
        words = " ".join((ALPHABET[number % 18] * 2999) for number in range(50))

        def work(number, text, script):
            answers[number] = (shared.run(script, bench.work, "full"), text)

        jobs = [threading.Thread(target=work, args=job) for job in ((1, "первая", "LAB slow 3 первая"), (2, "вторая", "LAB slow 2 вторая"), (3, words, "LAB say " + words))]
        [job.start() for job in jobs]
        [job.join(40) for job in jobs]
        expect(len(answers) == 3 and all(got == wanted for got, wanted in answers.values()), {number: got[:40] for number, (got, _) in answers.items()})
        return f"подключений {shared.logins}"
    @check("перезапуск агента посреди задачи: lost, полного доступа больше нет, готовая задача помнит ответ")
    def restart():
        link = host.link()
        fields = {"folder": str(bench.work), "mode": "full"}
        ready, broken = f"ready-{time.time_ns()}", f"broken-{time.time_ns()}"
        link.ask("create", task=ready, text=["LAB say готово"], **fields)
        thread = link.ask("create", task=broken, text=["LAB say рано\nLAB slow 60 долго"], **fields)["thread"]
        link.ask("send", thread=thread, text="LAB slow 60 ещё")
        time.sleep(1)
        subprocess.run(["taskkill", "/T", "/F", "/PID", str(agent.pid)], capture_output=True, creationflags=0x08000000)
        until(lambda: link.closed, "the agent is gone")
        start_agent()
        http(f"/api/session/{first}/prompt", {"text": "LAB say loaded"})
        until(host.link, "plugin", 20)
        results = [host.link().ask("result", task=task) for task in (ready, broken)]
        expect((results[0]["state"], results[0]["text"]) == ("done", ["готово"]), results[0])
        expect((results[1]["state"], results[1]["turn_error"]) == ("error", "lost"), results[1])
        expect(host.link().ask("create", task=broken, text=["LAB say снова"], **fields)["thread"] == thread, "repeat")
        http(f"/api/session/{thread}/prompt", {"text": shell("echo person")})
        until(lambda: host.waiting(thread), "a person is asked")
        expect(host.link().ask("stop", task=broken).get("error") is None, "stop")
        expect(host.link().ask("result", task="unknown")["error"] == "gone", "unknown")

finally:
    bench.stop()
print("не прошло:", facts or "ничего")
