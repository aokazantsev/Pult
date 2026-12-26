import base64
import json
import os
import subprocess
import sys
import threading
import time
import urllib.request
from pathlib import Path

from host import Bench, Client, Host, is_open, copy_plugin, start_relay, until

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
other = bench.root / "other"
other.mkdir(exist_ok=True)
host = None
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
    start_relay(bench, RELAY, PULT_RATE_WRITES="1000", PULT_RATE_CHALLENGES="1000")
    host = Host(bench, "opencode", f"http://127.0.0.1:{RELAY}", [bench.work, other])
    agent = start_agent()
    client, phone = Client(host), host.phone()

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
        expect([(entry["seq"], entry["kind"], entry["text"]) for entry in client.events(name)] == [(1, "user", "LAB say готово 42"), (2, "assistant", "готово 42")], client.events(name))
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
        until(lambda: host.waiting(thread), "request")
        time.sleep(4)
        expect(host.threads[thread]["status"] == "working", "waits")
        expect(client.result(name)["state"] == "waiting", "state")
        expect(client.interrupt(name) == "stopped", client.result(name))

    @check("клиент не может разрешить, телефон может")
    def rights():
        name, thread = client.start(shell("echo two") + "\nLAB say после", bench.work, "ask")
        until(lambda: host.waiting(thread), "request")
        request = phone.wait(lambda body: body["type"] == "permission_request" and "echo two" in json.dumps(body), "phone is asked")["request_id"]
        client.exchange({"type": "permission_response", "request_id": request, "decision": "allow"}, {"type": "get_task", "task": name})
        phone.send(type="stop_task", task=name)
        time.sleep(2)
        expect(host.waiting(thread) and client.result(name)["state"] == "waiting", "a message of the other pair acts")
        phone.send(type="permission_response", request_id=request, decision="allow")
        expect(client.finished(name)["text"] == "после", "answer")

    @check("отказ: нет папки, путь не полный, чужой тред")
    def refusals():
        given = [client.give("LAB say x", folder, "full") for folder in (bench.root / "absent", "work")]
        given.append(client.give("LAB say x", None, None, thread=first))
        reasons = [client.outcome(name)["reason"] for name in given]
        expect(reasons == ["folder", "folder", "thread"], reasons)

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
        expect(result["state"] == "failed" and result["message"], result)
        return result["error"]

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
        expect(answer.get("reason") == "model", answer)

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
            expect(client.interrupt(name) == "stopped", client.result(name))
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
        expect(refusal.get("reason") == "busy", refusal)
        client.ended(thread)
        second, same = client.start(shell("echo two") + "\nLAB say вторая", bench.work, "full", thread=thread)
        expect(same == thread and client.finished(second)["text"] == "вторая", client.result(second))
        expect(client.result(first)["text"] == "первая", client.result(first))

    @check("две пары: разрыв телефона не трогает клиента, и наоборот")
    def pairs():
        seen = len(phone.inbox)
        name, thread = client.start("LAB slow 4 долгий ответ", bench.work, "full", title="Две пары")
        phone.wait(lambda body: "Две пары" in json.dumps(body, ensure_ascii=False), "phone sees")
        expect(not [body for kind, body in phone.inbox if kind == "message" and body["type"].startswith("task")], "messages of tasks came to the phone")
        phone.peer.delete("user")
        until(lambda: not phone.open, "phone pair is gone")
        expect(client.finished(name)["text"] == "долгий ответ", "answer")
        again, pair = host.phone(), client.peer.pair
        client.delete_pair()
        http(f"/api/session/{thread}/prompt", {"text": "LAB say телефону"})
        again.wait(lambda body: body["type"] == "feed" and "телефону" in json.dumps(body, ensure_ascii=False), "phone lives")
        expect(client.result(name)["text"] == "долгий ответ" and client.peer.pair != pair, "the task is known to the next pair")
        expect(again.open, "phone pair is gone")
        return f"телефон видел {len(phone.inbox) - seen}"

    @check("короткие подключения: три задачи разом при обычных лимитах сервера")
    def short():
        start_relay(bench, STRICT_RELAY)
        host.move(f"http://127.0.0.1:{STRICT_RELAY}")
        shared, answers = Client(host), {}
        words = " ".join((ALPHABET[number % 18] * 2999) for number in range(50))

        def work(number, text, script):
            answers[number] = (shared.finished(shared.give(script, bench.work, "full"), 40, 5)["text"], text)

        jobs = [threading.Thread(target=work, args=job) for job in ((1, "первая", "LAB slow 3 первая"), (2, "вторая", "LAB slow 2 вторая"), (3, words, "LAB say " + words))]
        [job.start() for job in jobs]
        [job.join(40) for job in jobs]
        expect(len(answers) == 3 and all(got == wanted for got, wanted in answers.values()), {number: got[:40] for number, (got, _) in answers.items()})
        return f"подключений {shared.logins}"

    @check("перезапуск Pult.exe посреди задачи: задача и её лента продолжаются")
    def pult_restart():
        name, thread = client.start("LAB slow 5 после перезапуска", bench.work, "full")
        pair = client.peer.pair
        host.pult.kill()
        time.sleep(1)
        host.pult.start()
        until(host.link, "plugin", 40)
        result = client.finished(name)
        expect((result["state"], result["text"]) == ("done", "после перезапуска"), result)
        expect(client.peer.pair != pair, "the previous pair is alive")
        expect("после перезапуска" in [entry.get("text") for entry in client.events(name)], client.events(name))

    @check("перезапуск агента посреди задачи: lost, полного доступа больше нет, готовая задача помнит ответ")
    def restart():
        link = host.link()
        fields = {"folder": str(bench.work), "mode": "full"}
        ready = client.give("LAB say готово", bench.work, "full")
        broken, thread = client.start("LAB slow 60 долго", bench.work, "full")
        client.finished(ready)
        link.ask("send", thread=thread, text="LAB slow 60 ещё")
        time.sleep(1)
        subprocess.run(["taskkill", "/T", "/F", "/PID", str(agent.pid)], capture_output=True, creationflags=0x08000000)
        until(lambda: link.closed, "the agent is gone")
        start_agent()
        http(f"/api/session/{first}/prompt", {"text": "LAB say loaded"})
        until(host.link, "plugin", 20)
        expect(host.link().ask("result", task=ready)["text"] == ["готово"], "the agent remembers the answer")
        lost = client.finished(broken)
        expect((lost["state"], lost.get("error")) == ("failed", "lost"), lost)
        expect(host.link().ask("create", task=broken, text=["LAB say снова"], **fields)["thread"] == thread, "repeat")
        http(f"/api/session/{thread}/prompt", {"text": shell("echo person")})
        until(lambda: host.waiting(thread), "a person is asked")
        expect(host.link().ask("stop", task=broken).get("error") is None, "stop")
        expect(host.link().ask("result", task="unknown")["error"] == "gone", "unknown")

finally:
    try:
        if host:
            host.stop()
    finally:
        bench.stop()
print("не прошло:", facts or "ничего")
