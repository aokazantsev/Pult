import base64
import json
import os
import sys
import threading
import time
import urllib.request
from pathlib import Path

from host import Bench, Client, Host, ShortClient, is_open, patched_plugin, start_relay, until

MODEL, SERVER, RELAY, STRICT_RELAY = 47710, 47711, 47714, 47716
CLI = Path(os.environ["LOCALAPPDATA"]) / "Programs/@opencode-aidesktop/opencode-cli.exe"
ALPHABET = "абвгдежзиклмнопрст"
only = set(sys.argv[1:])

bench = Bench("client-opencode")
config = bench.home / ".config/opencode"
plugin = config / "plugins/pult"
patched_plugin(plugin / "files", ["opencode.mjs", "protocol.mjs", "channel.mjs", "link.mjs", "refusal.mjs", "opencode-task.mjs"])
(plugin / "index.ts").write_text('export { default } from "./files/opencode-task.mjs"\n', encoding="utf-8")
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


def shell(command):
    return "LAB tool shell " + json.dumps({"command": command})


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
    host = Host(f"http://127.0.0.1:{RELAY}", bench.home / ".pult", {bench.work: "auto", other: "auto", locked: "ask"})
    bench.start([str(CLI), "serve", "--hostname", "127.0.0.1", "--port", str(SERVER)], env)
    until(lambda: is_open(SERVER), "opencode", 40)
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
        name, thread = client.start("LAB say готово 42", bench.work, "auto", title="Проба", model="lab/second")
        client.ended(thread)
        result = client.result(name)
        expect(result["text"] == "готово 42", result)
        info = http(f"/api/session/{thread}")
        return json.dumps({"model": result["model"], "outcome": result["outcome"], "tokens": result["tokens"], "title": info["title"], "folder": Path(info["location"]["directory"]).name}, ensure_ascii=False)

    @check("задание и ответ 150 000 символов кириллицы")
    def long():
        words = " ".join((ALPHABET[number % 18] * 2999) for number in range(50))
        name, thread = client.start("LAB say " + words, bench.work, "auto")
        client.ended(thread, 60)
        result = client.result(name)
        expect(result["text"] == words, f"{len(result['text'])} из {len(words)}")
        return f"частей ответа {result['parts']}, байт {len(words.encode())}"

    @check("повтор создания с тем же id")
    def repeat():
        session = f"ses_{int(time.time() * 1000):x}repeat"
        one = client.start("LAB say раз", bench.work, "auto", session=session)[1]
        two = client.start("LAB say два", bench.work, "auto", session=session)[1]
        expect(one == two, (one, two))
        return "тот же тред"

    @check("полный доступ: команда из «спрашивать» идёт без вопроса")
    def auto():
        name, thread = client.start(shell("echo works") + "\nLAB say после", bench.work, "auto")
        client.ended(thread)
        expect(client.result(name)["text"] == "после", "answer")
        expect(thread not in [request["thread"] for _, request in host.requests.values()], "request")

    @check("явный запрет из настроек: правило «разрешить всё» и ответ за человека")
    def deny():
        def attempt(mode):
            name, thread = client.start(shell("echo forbidden") + "\nLAB say после", bench.work, mode)
            client.ended(thread)
            return ["снят", "действует"][next(one for _, one in host.log if one["type"] == "entry" and one["thread"] == thread and one["kind"] == "tool_result")["error"]]
        found = {mode: attempt(mode) for mode in ("rules", "auto")}
        expect(found == {"rules": "снят", "auto": "действует"}, found)
        return json.dumps(found, ensure_ascii=False)

    @check("без вопросов работает и субагент")
    def child():
        task = {"description": "дочерний", "prompt": shell("echo child") + "\nLAB say дочерний готов", "agent": "general"}
        name, thread = client.start("LAB tool subagent " + json.dumps(task, ensure_ascii=False) + "\nLAB say рано\nLAB say после", bench.work, "auto")
        expect(client.finished(name, thread)["text"] == "после", "answer")
        children = [one["thread"] for _, one in host.log if one["type"] == "thread" and one.get("parent") == thread]
        outputs = [one["output"].strip() for _, one in host.log if one["type"] == "entry" and one["thread"] in children and one["kind"] == "tool_result"]
        expect(outputs == ["child"], [one for _, one in host.log if one["thread"] in (thread, *children)])

    @check("разрешение без телефона: ждёт, таймаут клиента останавливает")
    def waiting():
        name, thread = client.start(shell("echo one") + "\nLAB say после", bench.work, "ask")
        client.remote.wait(lambda body: body["type"] == "request" and body["thread"] == thread, "request")
        time.sleep(4)
        expect(host.threads[thread]["status"] == "working", "waits")
        expect(client.interrupt(name) == "answered", "interrupt")
        client.ended(thread)
        return client.result(name)["outcome"]

    @check("клиент не может разрешить, телефон может")
    def rights():
        name, thread = client.start(shell("echo two") + "\nLAB say после", bench.work, "ask")
        request = client.remote.wait(lambda body: body["type"] == "request" and body["thread"] == thread, "request")["request"]
        client.remote.send(type="permission_response", request_id=request, decision="allow")
        refusal = client.outcome(request)
        expect(refusal["outcome"] == "failed" and request in host.requests, refusal)
        phone.send(type="permission_response", request_id=request, decision="allow")
        client.ended(thread)
        expect(client.result(name)["text"] == "после", "answer")
        return refusal["reason"]

    @check("потолок режима и папка не из списка")
    def ceiling():
        answers = [client.outcome(client.give("LAB say x", *where)) for where in ((locked, "auto"), (outside, "ask"))]
        expect(all(answer["outcome"] == "failed" for answer in answers), answers)
        return ", ".join(answer["reason"] for answer in answers)

    @check("папка без экземпляра плагина: создаёт экземпляр другой папки")
    def foreign():
        name, thread = client.start("LAB say другая папка", other, "auto")
        client.ended(thread)
        expect(client.result(name)["text"] == "другая папка", "answer")
        return f"связей {len([link for link in host.links if not link.closed])}"

    @check("ошибка модели")
    def failure():
        name, thread = client.start("LAB fail 400", bench.work, "auto")
        state = client.ended(thread)
        return json.dumps({"state": state, "outcome": client.result(name)["outcome"]}, ensure_ascii=False)

    @check("фоновая команда: первое «готово» — не конец")
    def background():
        text = "LAB tool shell " + json.dumps({"command": "sleep 3; echo late", "background": True}) + "\nLAB say первый\nLAB say второй"
        name, thread = client.start(text, bench.work, "auto")
        client.ended(thread)
        early = client.result(name)["text"]
        late = client.finished(name, thread)["text"]
        expect((early, late) == ("первый", "второй"), (early, late))
        states = [one["status"] for _, one in host.log if one["type"] == "thread" and one["thread"] == thread]
        return json.dumps({"сразу": early, "потом": late, "статусы": states}, ensure_ascii=False)

    @check("неизвестная модель")
    def model():
        name = client.give("LAB say x", bench.work, "auto", model="lab/absent")
        answer = client.outcome(name)
        if answer["outcome"] == "failed":
            return answer["reason"]
        state = client.ended(answer["thread"])
        return json.dumps({"статус": state["status"], "ошибка": state.get("error")}, ensure_ascii=False)

    @check("вопрос пользователю в режиме без человека")
    def question():
        ask = {"questions": [{"question": "Цвет?", "header": "Цвет", "options": [{"label": "Да", "description": "д"}, {"label": "Нет", "description": "н"}]}]}
        name, thread = client.start("LAB tool question " + json.dumps(ask, ensure_ascii=False) + "\nLAB say после", bench.work, "auto")
        time.sleep(2)
        waits = any(request["thread"] == thread for _, request in host.requests.values())
        client.interrupt(name)
        return "ждёт ответа" if waits else "не ждёт"

    @check("две пары: разрыв телефона не трогает клиента, и наоборот")
    def pairs():
        seen = len(phone.inbox)
        name, thread = client.start("LAB slow 4 долгий ответ", bench.work, "auto")
        phone.wait(lambda body: body["type"] == "thread" and body["thread"] == thread, "phone sees")
        phone.peer.delete("user")
        until(lambda: not host.sides["phone"].open, "phone pair is gone")
        client.ended(thread)
        expect(client.result(name)["text"] == "долгий ответ", "answer")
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
            answers[number] = (shared.run(script, bench.work, "auto"), text)

        jobs = [threading.Thread(target=work, args=job) for job in ((1, "первая", "LAB slow 3 первая"), (2, "вторая", "LAB slow 2 вторая"), (3, words, "LAB say " + words))]
        [job.start() for job in jobs]
        [job.join(40) for job in jobs]
        expect(len(answers) == 3 and all(got == wanted for got, wanted in answers.values()), {number: got[:40] for number, (got, _) in answers.items()})
        return f"подключений {shared.logins}"
finally:
    bench.stop()
print("не прошло:", facts or "ничего")
