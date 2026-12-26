import base64
import json
import os
import subprocess
import sys
import time
import urllib.request
from pathlib import Path

from host import Bench, Checks, Client, Host, Stranger, is_open, copy_plugin, start_relay, until

MODEL, SERVER, RELAY = 47710, 47711, 47714
CLI = Path(os.environ["LOCALAPPDATA"]) / "Programs/@opencode-aidesktop/opencode-cli.exe"
ALPHABET = "абвгдежзиклмнопрст"
checks = Checks(set(sys.argv[1:]))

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


def expect(value, what):
    if not value:
        raise AssertionError(what)


try:
    bench.start_model(MODEL)
    start_relay(bench, RELAY)
    host = Host(bench, "opencode", f"http://127.0.0.1:{RELAY}", [bench.work, other])
    agent = start_agent()
    client, stranger, phone = Client(host, "opencode"), Stranger(host), host.phone()

    @checks.alone("папок не открыто: плагин не подключён")
    def no_folder():
        time.sleep(3)
        return f"связей {len(host.links)}"

    if not host.link():
        http("/api/session", {"location": {"directory": str(bench.work)}})
        first = http("/api/session", {"location": {"directory": str(bench.work)}})["id"]
        http(f"/api/session/{first}/prompt", {"text": "LAB say loaded"})
    until(host.link, "plugin", 20)

    @checks.together("новый тред: папка, модель, заголовок, ответ, лента; повтор wait даёт то же")
    def basic():
        run, thread = client.start("LAB say готово 42", bench.work, "full", title="Проба", model="lab/second")
        result = run.end()
        expect(result["text"] == "готово 42" and result["thread"] == thread, result)
        expect([(entry["seq"], entry["kind"], entry["text"]) for entry in result["events"]] == [(1, "user", "LAB say готово 42"), (2, "assistant", "готово 42")], result["events"])
        again = [client.wait(run.name).end() for _ in range(2)]
        expect(all((one["text"], one["events"], one["status"]) == (result["text"], result["events"], "done") for one in again), again)
        info = http(f"/api/session/{thread}")
        return json.dumps({"model": result["model"], "status": result["status"], "tokens": result["tokens"], "title": info["title"], "folder": Path(info["location"]["directory"]).name}, ensure_ascii=False)

    @checks.together("задание и ответ 150 000 символов кириллицы")
    def long():
        words = " ".join((ALPHABET[number % 18] * 2999) for number in range(50))
        result = client.give("LAB say " + words, bench.work, "full").end(90)
        expect(result["text"] == words, f"{len(result['text'])} из {len(words)}")
        return f"байт {len(words.encode())}"

    @checks.together("повтор create: тот же тред, второго хода нет")
    def repeat():
        fields = {"task": f"repeat-{time.time_ns()}", "folder": str(bench.work), "mode": "full", "text": ["LAB say раз"]}
        one = host.link().ask("create", **fields)["thread"]
        two = host.link().ask("create", **fields)["thread"]
        time.sleep(1)
        three = host.link().ask("create", **fields)["thread"]
        time.sleep(1)
        said = [entry["text"] for _, entry in host.log if entry["type"] == "entry" and entry["thread"] == one and entry["kind"] == "user"]
        expect(one == two == three and said == ["LAB say раз"], (one, two, three, said))

    @checks.together("полный доступ: команда из «спрашивать» идёт без вопроса")
    def auto():
        run, thread = client.start(shell("echo works") + "\nLAB say после", bench.work, "full")
        expect(run.end()["text"] == "после" and not asked(thread), "answer")

    @checks.together("явный запрет из настроек действует и при полном доступе")
    def deny():
        run, thread = client.start(shell("echo forbidden") + "\nLAB say после", bench.work, "full")
        expect(run.end()["text"] == "после", "answer")
        expect(next(one for _, one in host.log if one["type"] == "entry" and one["thread"] == thread and one["kind"] == "tool_result")["error"], "the ban is gone")
        expect(not asked(thread), "request")

    @checks.together("без вопросов работает и субагент со своей фоновой командой")
    def child():
        kid = shell("sleep 3; echo child", background=True) + "\nLAB say рано\nLAB say поздно"
        run, thread = client.start(subagent(kid) + "\nLAB say один\nLAB say два\nLAB say три", bench.work, "full")
        result = run.end()
        expect(result["text"] == "три", result)
        children = [one["thread"] for _, one in host.log if one["type"] == "thread" and one.get("parent") == thread]
        expect(children and not any(asked(one) for one in (thread, *children)), "request")

    @checks.together("разрешение без телефона: команда ждёт, stop останавливает")
    def waiting():
        run, thread = client.start(shell("echo one") + "\nLAB say после", bench.work, "ask")
        until(lambda: host.waiting(thread), "request")
        time.sleep(6)
        expect(host.threads[thread]["status"] == "working" and run.goes_on, "waits")
        expect(client.stop(run) == "stopped", "state")

    @checks.alone("клиент не может разрешить, телефон может; пара команды удалена посреди задачи — команда заводит новую")
    def rights():
        run, thread = client.start(shell("echo two") + "\nLAB say после", bench.work, "ask")
        until(lambda: host.waiting(thread), "request")
        request = phone.wait(lambda body: body["type"] == "permission_request" and "echo two" in json.dumps(body), "phone is asked")["request_id"]
        pair = host.pult.pair()
        answer = stranger.exchange({"type": "permission_response", "request_id": request, "decision": "allow"}, {"type": "get_task", "task": run.name})
        expect(answer["state"] == "waiting", answer)
        phone.send(type="stop_task", task=run.name)
        time.sleep(2)
        expect(host.waiting(thread) and run.goes_on, "a message of the other pair acts")
        phone.send(type="permission_response", request_id=request, decision="allow")
        expect(run.end()["text"] == "после" and host.pult.pair() != pair, "answer")

    @checks.together("отказ: нет папки, чужой тред, незнакомый номер у wait")
    def refusals():
        runs = [client.give("LAB say x", folder, "full") for folder in (bench.root / "absent", bench.root / "absent" / "нет")]
        runs.append(client.give("LAB say x", None, None, thread=first))
        ends = [run.end() for run in runs]
        expect([(end["status"], end["reason"]) for end in ends] == [("refused", "folder"), ("refused", "folder"), ("refused", "thread")], ends)
        unknown = client.wait("A" * 22).end()
        expect((unknown["status"], unknown["reason"]) == ("refused", "unknown"), unknown)

    @checks.together("папка без экземпляра плагина: создаёт экземпляр другой папки")
    def foreign():
        run, thread = client.start(shell("echo foreign") + "\nLAB say другая папка", other, "full")
        expect(run.end()["text"] == "другая папка", "answer")
        expect(not asked(thread) and outputs(thread) == ["foreign"], outputs(thread))
        return f"связей {len([link for link in host.links if not link.closed])}"

    @checks.together("ошибка модели")
    def failure():
        result = client.give("LAB fail 400", bench.work, "full").end()
        expect(result["status"] == "failed" and result["message"], result)
        return result["error"]

    @checks.together("фоновая команда: первое «готово» — не конец")
    def background():
        run, thread = client.start(shell("sleep 7; echo late", background=True) + "\nLAB say первый\nLAB say второй", bench.work, "full")
        client.ended(thread)
        time.sleep(6)
        expect(run.goes_on, "early end")
        result = run.end()
        expect(result["text"] == "второй", result)

    @checks.together("две фоновые команды: вместе в идущий ход и порознь")
    def two():
        joined = client.give(shell("sleep 1; echo a", background=True) + "\n" + shell("sleep 1; echo b", background=True) + "\nLAB slow 4 раз\nLAB say два\nLAB say три\nLAB say четыре", bench.work, "full")
        apart = client.give(shell("sleep 1; echo a", background=True) + "\n" + shell("sleep 3; echo b", background=True) + "\nLAB say раз\nLAB say два\nLAB say три", bench.work, "full")
        texts = [run.end()["text"] for run in (joined, apart)]
        expect(texts == ["два", "три"], texts)
        return texts

    @checks.together("неизвестная модель: отказ до создания треда")
    def model():
        result = client.give("LAB say x", bench.work, "full", model="lab/absent").end()
        expect((result["status"], result["reason"]) == ("refused", "model"), result)

    @checks.together("вопрос пользователю при полном доступе: человека нет, агент продолжает")
    def question():
        ask = {"questions": [{"question": "Цвет?", "header": "Цвет", "options": [{"label": "Да", "description": "д"}, {"label": "Нет", "description": "н"}]}]}
        run, thread = client.start("LAB tool question " + json.dumps(ask, ensure_ascii=False) + "\nLAB say после", bench.work, "full")
        result = run.end()
        expect(result["text"] == "после" and not asked(thread), result)
        return outputs(thread)[0][-90:]

    @checks.together("остановка: команда в ходе, фоновая команда и субагент; дальше решает человек")
    def stop():
        busy = client.give(shell("sleep 301"), bench.work, "full")
        idle, thread = client.start(shell("sleep 302", background=True) + "\nLAB say раз\nLAB slow 3 два", bench.work, "full")
        parent = client.give(subagent(shell("sleep 303", background=True) + "\nLAB slow 60 долго") + "\nLAB say раз\nLAB say два", bench.work, "full")
        client.ended(thread)
        until(lambda: awake("30[123]") >= 3, "commands are running")
        for run in (busy, idle, parent):
            expect(client.stop(run) == "stopped", "state")
        until(lambda: not awake("30[123]"), "commands are dead", 10)
        time.sleep(1)
        expect("два" not in [one.get("text") for _, one in host.log if one["type"] == "entry" and one["thread"] == thread], "went on")
        http(f"/api/session/{thread}/prompt", {"text": shell("echo person") + "\nLAB say человеку"})
        host.decide(thread, "allow")
        until(lambda: "человеку" in [one.get("text") for _, one in host.log if one["type"] == "entry" and one["thread"] == thread], "the turn of a person goes on")
        expect(client.wait(idle.name).end()["status"] == "stopped", "state after the turn of a person")

    @checks.together("прежний тред: ход человека — занят, после конца — новая задача, у каждой свой ответ")
    def old_thread():
        before, thread = client.start("LAB say первая", bench.work, "full")
        expect(before.end()["text"] == "первая", "first")
        http(f"/api/session/{thread}/prompt", {"text": "LAB slow 15 человеку"})
        until(lambda: host.threads[thread]["status"] == "working", "a person works")
        refusal = client.give("LAB say рано", None, None, thread=thread).end()
        expect(refusal["reason"] == "busy", refusal)
        client.ended(thread)
        second = client.give(shell("echo two") + "\nLAB say вторая", None, None, thread=thread)
        result = second.end()
        expect(result["thread"] == thread and result["text"] == "вторая", result)
        expect(client.wait(before.name).end()["text"] == "первая", "the first answer")

    @checks.alone("две пары: разрыв телефона не трогает клиента, и наоборот")
    def pairs():
        seen = len(phone.inbox)
        run, thread = client.start("LAB slow 4 долгий ответ", bench.work, "full", title="Две пары")
        phone.wait(lambda body: "Две пары" in json.dumps(body, ensure_ascii=False), "phone sees")
        expect(not [body for kind, body in phone.inbox if kind == "message" and body["type"].startswith("task")], "messages of tasks came to the phone")
        pair = host.pult.pair()
        phone.peer.delete("user")
        until(lambda: not phone.open, "phone pair is gone")
        expect(run.end()["text"] == "долгий ответ" and host.pult.pair() == pair, "answer")
        again = host.phone()
        (host.pult.data / "task-pair.json").unlink()
        expect(client.wait(run.name).end()["text"] == "долгий ответ" and host.pult.pair() != pair, "the task is known to the next pair")
        http(f"/api/session/{thread}/prompt", {"text": "LAB say телефону"})
        again.wait(lambda body: body["type"] == "feed" and "телефону" in json.dumps(body, ensure_ascii=False), "phone lives")
        expect(again.open, "phone pair is gone")
        return f"телефон видел {len(phone.inbox) - seen}"

    @checks.alone("три команды сразу: одна пара, у каждой свой ответ")
    def short():
        words = " ".join((ALPHABET[number % 18] * 2999) for number in range(50))
        pair = host.pult.pair()
        jobs = [("первая", "LAB slow 3 первая"), ("вторая", "LAB slow 2 вторая"), (words, "LAB say " + words)]
        runs = [(client.give(script, bench.work, "full"), text) for text, script in jobs]
        expect([run.end(90)["text"] == text for run, text in runs] == [True] * 3 and host.pult.pair() == pair, "answers")

    @checks.alone("команда убита посреди задачи: задача идёт дальше, wait забирает ответ")
    def killed():
        run, thread = client.start("LAB slow 6 после команды", bench.work, "full")
        run.process.kill()
        run.process.wait()
        expect(json.loads((run.out / "result.json").read_text("utf-8"))["status"] == "running", "result.json")
        result = client.wait(run.name).end()
        expect((result["text"], result["thread"]) == ("после команды", thread), result)

    @checks.alone("Pult.exe не запущен: код 3 сразу, запасной путь разрешён")
    def absent():
        host.pult.leave()
        started = time.time()
        result = client.give("LAB say x", bench.work, "full").end()
        expect((result["status"], result["reason"]) == ("not_started", "path") and time.time() - started < 10, result)
        host.pult.start()
        until(host.link, "plugin", 40)
        return result["message"]

    @checks.alone("перезапуск Pult.exe посреди задачи: задача и её лента продолжаются")
    def pult_restart():
        run, thread = client.start("LAB slow 8 после перезапуска", bench.work, "full")
        pair = host.pult.pair()
        host.pult.kill()
        time.sleep(1)
        host.pult.start()
        until(host.link, "plugin", 40)
        result = run.end(90)
        expect((result["status"], result["text"]) == ("done", "после перезапуска"), result)
        expect(host.pult.pair() != pair, "the previous pair is alive")
        expect("после перезапуска" in [entry.get("text") for entry in result["events"]], result["events"])

    @checks.alone("перезапуск агента посреди задачи: lost, полного доступа больше нет, готовая задача помнит ответ")
    def restart():
        link = host.link()
        fields = {"folder": str(bench.work), "mode": "full"}
        ready = client.give("LAB say готово", bench.work, "full")
        broken, thread = client.start("LAB slow 60 долго", bench.work, "full")
        expect(ready.end()["text"] == "готово", "ready")
        link.ask("send", thread=thread, text="LAB slow 60 ещё")
        time.sleep(1)
        subprocess.run(["taskkill", "/T", "/F", "/PID", str(agent.pid)], capture_output=True, creationflags=0x08000000)
        until(lambda: link.closed, "the agent is gone")
        start_agent()
        http(f"/api/session/{first}/prompt", {"text": "LAB say loaded"})
        until(host.link, "plugin", 20)
        expect(host.link().ask("result", task=ready.name)["text"] == ["готово"], "the agent remembers the answer")
        lost = broken.end()
        expect((lost["status"], lost.get("error")) == ("failed", "lost"), lost)
        expect(host.link().ask("create", task=broken.name, text=["LAB say снова"], **fields)["thread"] == thread, "repeat")
        http(f"/api/session/{thread}/prompt", {"text": shell("echo person")})
        until(lambda: host.waiting(thread), "a person is asked")
        expect(host.link().ask("stop", task=broken.name).get("error") is None, "stop")
        expect(host.link().ask("result", task="unknown")["error"] == "gone", "unknown")

finally:
    try:
        if host:
            host.stop()
    finally:
        bench.stop()
print("не прошло:", checks.failed or "ничего")
