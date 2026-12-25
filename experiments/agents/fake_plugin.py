import argparse
import base64
import hashlib
import hmac
import json
import os
import pathlib
import secrets
import socket
import threading
import time

HELP = "Поддельный плагин агента: держит один тред, просит разрешение, задаёт вопрос и повторяет присланный текст."


def b64u(raw):
    return base64.urlsafe_b64encode(raw).rstrip(b"=").decode("ascii")


def proof(secret, role, plugin_nonce, pult_nonce):
    text = "\n".join(["pult-agent/1", role, plugin_nonce, pult_nonce])
    return b64u(hmac.new(secret, text.encode("utf-8"), hashlib.sha256).digest())


class Refused(Exception):
    pass


class FakePlugin:
    def __init__(self, options):
        self.options = options
        self.secret = pathlib.Path(options.secret).read_text("ascii").strip().encode("ascii")
        self.run = secrets.token_hex(3)
        self.thread = "fake-" + self.run
        self.status = "done"
        self.entries = []
        self.requests = {}
        self.started = False
        self.socket = None
        self.lines = None
        self.turn = 0
        self.writing = threading.Lock()

    def log(self, text):
        print(time.strftime("%H:%M:%S"), text, flush=True)

    def say(self, **message):
        self.log("-> " + json.dumps(message, ensure_ascii=False)[:300])
        with self.writing:
            self.socket.sendall((json.dumps(message, ensure_ascii=False) + "\n").encode("utf-8"))

    def hear(self):
        line = self.lines.readline()
        if not line:
            raise ConnectionError("closed by Pult")
        return json.loads(line)

    def connect(self):
        self.socket = socket.create_connection(("127.0.0.1", self.options.port), 5)
        self.lines = self.socket.makefile("rb")
        nonce = b64u(secrets.token_bytes(32))
        self.say(type="connect", v=1, nonce=nonce)
        answer = self.hear()
        if answer["type"] != "challenge":
            raise Refused(answer["type"])
        if not hmac.compare_digest(answer["mac"], proof(self.secret, "pult", nonce, answer["nonce"])):
            raise Refused("Pult did not prove itself")
        self.socket.sendall((json.dumps({
            "type": "hello", "mac": proof(self.secret, "plugin", nonce, answer["nonce"]),
            "agent": "fake", "name": "Поддельный агент", "agent_version": "0.0.1", "plugin_version": "1",
            "can": ["send", "interrupt"]}, ensure_ascii=False) + "\n").encode("utf-8"))
        self.socket.settimeout(None)
        self.log("connected")
        self.describe()
        for request in self.requests.values():
            self.say(**request)
        self.say(type="synced")
        if not self.started:
            self.turn_to("working")

    def describe(self):
        self.say(type="thread", thread=self.thread, title="Поддельный плагин " + self.run, folder=self.options.folder,
                 status=self.status)

    def turn_to(self, status):
        self.status = status
        self.describe()

    def write(self, kind, **fields):
        entry = {"type": "entry", "thread": self.thread, "key": "%s-%d" % (self.run, len(self.entries)),
                 "at": int(time.time()), "kind": kind}
        entry.update(fields)
        self.entries.append(entry)
        self.say(**entry)

    def ask(self, kind, **fields):
        key = "%s-%s-%d" % (kind, self.run, len(self.entries))
        self.requests[key] = dict({"type": "request", "thread": self.thread, "request": key, "kind": kind}, **fields)
        self.say(**self.requests[key])

    def ask_permission(self):
        call = "call-%d" % len(self.entries)
        self.write("tool_call", call=call, tool="bash", summary="echo проверка", input={"command": "echo проверка"})
        self.ask("permission", tool="bash", summary="echo проверка", input={"command": "echo проверка"}, call=call,
                 reason_allowed=False)

    def ask_choice(self):
        self.ask("choice", questions=[{"id": "q1", "header": "Цвет", "question": "Какой цвет взять?", "multi": False,
                                       "other": True, "options": [{"id": "o1", "label": "Синий"},
                                                                  {"id": "o2", "label": "Зелёный"}]}])

    def begin(self):
        self.started = True
        self.write("user", text="Проверь канал агента")
        self.write("assistant", text="Первая запись поддельного плагина")
        self.ask_permission()

    def on_answer(self, message):
        request = self.requests.pop(message["request"], None)
        if request is None:
            self.say(type="reply", id=message["id"], error="gone")
            return
        self.say(type="reply", id=message["id"])
        if request["kind"] == "permission":
            self.write("tool_result", call=request["call"], output="решение с телефона: " + message["decision"],
                       error=False)
            self.ask_choice()
        else:
            self.write("assistant", text="Ответ с телефона: " + json.dumps(message["answers"], ensure_ascii=False))
            self.turn_to("done")

    def on_send(self, message):
        self.say(type="reply", id=message["id"])
        self.turn_to("working")
        self.write("user", text=message["text"], send=message["id"])
        self.turn += 1
        turn = self.turn
        threading.Timer(self.options.pause, self.finish, (turn, "Принято: " + message["text"])).start()

    def finish(self, turn, text):
        if turn != self.turn or self.status != "working":
            return
        self.write("assistant", text=text)
        self.turn_to("done")

    def on_interrupt(self, message):
        self.turn += 1
        self.say(type="reply", id=message["id"])
        for key in list(self.requests):
            self.requests.pop(key)
            self.say(type="request_closed", thread=self.thread, request=key)
        self.write("notice", text="Ход остановлен")
        self.turn_to("done")

    def on_history(self, message):
        if message["thread"] != self.thread:
            self.say(type="reply", id=message["id"], error="gone")
            return
        for entry in list(self.entries):
            self.say(**dict(entry, history=message["id"]))
        self.say(type="reply", id=message["id"])
        if not self.started:
            self.begin()

    def on_folders(self, message):
        self.say(type="reply", id=message["id"], folders=[self.options.folder])

    def serve(self):
        while True:
            message = self.hear()
            self.log("<- " + json.dumps(message, ensure_ascii=False)[:300])
            handler = getattr(self, "on_" + message["type"], None)
            if handler:
                handler(message)

    def live(self):
        until = time.monotonic() + self.options.seconds
        pause = 1
        while time.monotonic() < until:
            begun = time.monotonic()
            try:
                self.connect()
                self.serve()
            except (OSError, ValueError, Refused) as error:
                self.log("disconnected: %s" % error)
            pause = 1 if time.monotonic() - begun > 30 else min(pause * 2, 30)
            time.sleep(pause)


def main():
    parser = argparse.ArgumentParser(description=HELP)
    parser.add_argument("folder", help="папка треда: одна из отмеченных при сопряжении")
    parser.add_argument("--port", type=int, default=47652)
    parser.add_argument("--secret", default=os.path.expandvars(r"%LOCALAPPDATA%\Pult\hook-secret.txt"))
    parser.add_argument("--pause", type=float, default=5, help="сколько секунд идёт ход на присланный текст")
    parser.add_argument("--seconds", type=float, default=1500)
    options = parser.parse_args()
    options.folder = os.path.abspath(options.folder)
    stop = threading.Timer(options.seconds, os._exit, (0,))
    stop.daemon = True
    stop.start()
    FakePlugin(options).live()


if __name__ == "__main__":
    main()
