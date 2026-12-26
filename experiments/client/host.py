import base64
import hashlib
import hmac
import json
import secrets
import socket
import sys
import threading
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE.parent.parent / "server"), str(HERE.parent / "agents")]

from bench import Bench  # noqa: E402,F401
from tools.pult_testclient import ClientError, Pc, Phone  # noqa: E402

PART_BYTES = 40000
PING_SECONDS = 10
META = ("state", "tokens", "model", "turn_error", "turn_message", "truncated")


def copy_plugin(target):
    target.mkdir(parents=True, exist_ok=True)
    for source in (HERE.parent.parent / "desktop" / "plugins").glob("*.mjs"):
        text = source.read_text(encoding="utf-8")
        (target / source.name).write_text(text.replace('const PROFILE = "desktop"', 'const PROFILE = "web"'), encoding="utf-8")


def start_relay(bench, port, **limits):
    env = bench.environment(PULT_DATA=str(bench.root / "relay"), PULT_PORT=str(port), PYTHONPATH=str(HERE.parent.parent / "server"), **limits)
    bench.start([sys.executable, "-m", "pult_relay", "run"], env)
    until(lambda: is_open(port), "relay")


def is_open(port):
    try:
        socket.create_connection(("127.0.0.1", port), 0.5).close()
        return True
    except OSError:
        return False


def token():
    return base64.urlsafe_b64encode(secrets.token_bytes(32)).rstrip(b"=").decode()


def proof(secret, role, plugin_nonce, pult_nonce):
    text = "\n".join(["pult-agent/1", role, plugin_nonce, pult_nonce])
    return base64.urlsafe_b64encode(hmac.new(secret.encode(), text.encode(), hashlib.sha256).digest()).rstrip(b"=").decode()


def split(text, size=PART_BYTES):
    parts, part, used = [], [], 0
    for letter in text:
        cost = len(json.dumps(letter, ensure_ascii=False).encode()) - 2
        if used + cost > size:
            parts.append("".join(part))
            part, used = [], 0
        part.append(letter)
        used += cost
    return parts + ["".join(part)]


def channel_strings(text, size=16000):
    return [text[start:start + size] for start in range(0, len(text), size)]


def until(check, what, seconds=20):
    deadline = time.time() + seconds
    while time.time() < deadline:
        if value := check():
            return value
        time.sleep(0.02)
    raise TimeoutError(what)


class Link:
    def __init__(self, connection, host):
        self.connection, self.host = connection, host
        self.replies, self.hello, self.synced, self.closed = {}, None, False, False
        self.writing = threading.Lock()
        threading.Thread(target=self.read, daemon=True).start()

    def say(self, message):
        with self.writing:
            self.connection.sendall((json.dumps(message, ensure_ascii=False) + "\n").encode())

    def read(self):
        try:
            for line in self.connection.makefile("rb"):
                message = json.loads(line)
                kind = message["type"]
                if kind == "connect":
                    nonce = token()
                    self.say({"type": "challenge", "nonce": nonce, "mac": proof(self.host.secret, "pult", message["nonce"], nonce)})
                elif kind == "hello":
                    self.hello = message
                elif kind == "synced":
                    self.synced = True
                elif kind == "reply":
                    self.replies[message["id"]] = message
                else:
                    self.host.on_agent(message, self)
        except (OSError, ValueError):
            pass
        self.closed = True

    def ask(self, kind, seconds=30, **fields):
        name = secrets.token_hex(8)
        self.say({"type": kind, "id": name, **{key: value for key, value in fields.items() if value is not None}})
        return until(lambda: self.replies.pop(name, None), f"reply to {kind}", seconds)


class Remote:
    def __init__(self, peer):
        self.peer, self.inbox, self.open = peer, [], True
        threading.Thread(target=self.read, daemon=True).start()
        threading.Thread(target=self.ping, daemon=True).start()

    def ping(self):
        while self.open:
            time.sleep(PING_SECONDS)
            if self.open:
                self.peer.ping()

    def read(self):
        while self.open:
            try:
                kind, body = self.peer.receive(60)
            except Exception:
                continue
            if kind == "eof":
                self.open = False
            self.inbox.append((kind, body))

    def send(self, ttl=600, **body):
        status, data, _ = self.peer.send(body, ttl)
        if status != 202:
            raise ClientError(f"{status} {data}")

    def leave(self):
        self.open = False
        self.peer.close()

    def find(self, test):
        return next((body for kind, body in list(self.inbox) if kind == "message" and test(body)), None)

    def wait(self, test, what, seconds=20):
        return until(lambda: self.find(test), what, seconds)


class Host:
    def __init__(self, relay, data, folders):
        self.relay, self.folders, self.secret = relay, folders, secrets.token_hex(32)
        self.links, self.sides, self.tasks, self.threads, self.requests, self.log = [], {}, {}, {}, {}, []
        self.sending = threading.Lock()
        self.server = socket.create_server(("127.0.0.1", 0))
        data.mkdir(parents=True, exist_ok=True)
        (data / "settings.txt").write_text(f"hook_port={self.server.getsockname()[1]}\n", "ascii")
        (data / "hook-secret.txt").write_text(self.secret, "ascii")
        threading.Thread(target=self.accept, daemon=True).start()

    def accept(self):
        while True:
            try:
                connection, _ = self.server.accept()
            except OSError:
                return
            self.links.append(Link(connection, self))

    def link(self, folder=None):
        ready = [link for link in reversed(self.links) if link.synced and not link.closed]
        return next((link for link in ready if link.hello.get("folder") == folder), ready[0] if ready else None)

    def waiting(self, thread):
        return next((request for _, request in list(self.requests.values()) if request["thread"] == thread), None)

    def decide(self, thread, decision):
        request = until(lambda: self.waiting(thread), "request")["request"]
        return self.requests[request][0].ask("answer", thread=thread, request=request, decision=decision)

    def pair(self, role):
        pc = Pc(self.relay)
        invitation = pc.claim()
        pc.login()
        guest = Phone()
        guest.scan(invitation)
        pc.await_phone()
        side = self.sides[role] = Remote(pc)
        threading.Thread(target=self.serve, args=(role, side), daemon=True).start()
        side.send(type="hello", protocol=[2], capabilities=[], role=role, ttl=120)
        guest.await_hello()
        return Remote(guest)

    def serve(self, role, side):
        position = 0
        while side.open or position < len(side.inbox):
            if position == len(side.inbox):
                time.sleep(0.01)
                continue
            kind, body = side.inbox[position]
            position += 1
            if kind == "message":
                threading.Thread(target=self.on_remote, args=(role, side, body), daemon=True).start()

    def tell(self, role, **body):
        side = self.sides.get(role)
        if side and side.open:
            with self.sending:
                side.send(0, **body)

    def on_agent(self, message, link):
        kind, thread = message["type"], message.get("thread")
        if kind == "thread":
            self.threads[thread] = message
        if kind == "request":
            self.requests[message["request"]] = (link, message)
        if kind == "request_closed":
            self.requests.pop(message["request"], None)
        self.log.append((time.time(), message))
        short = {name: value for name, value in message.items() if name in ("thread", "status", "error", "request", "kind", "summary", "title", "send")}
        self.tell("phone", type=kind, **short)
        if any(task["thread"] == thread for task in self.tasks.values()):
            self.tell("client", type=kind, **short)

    def on_remote(self, role, side, body):
        kind = body["type"]
        try:
            answer = getattr(self, f"{role}_{kind}", None)
            if answer is None:
                self.log.append((time.time(), {"type": "refused", "role": role, "what": kind}))
                return side.send(0, type="resolved", request_id=body.get("request_id", "-"), outcome="failed", reason="role")
            answer(side, body)
        except Exception as error:
            side.send(0, type="resolved", request_id=body.get("request_id", "-"), outcome="failed", reason=str(error)[:300])

    def client_task_part(self, side, body):
        task = self.tasks.setdefault(body["request_id"], {"parts": {}, "thread": None})
        task["parts"][body["part"]] = body["text"]

    def client_task(self, side, body):
        name = body["request_id"]
        task = self.tasks.setdefault(name, {"parts": {}, "thread": None})
        until(lambda: len(task["parts"]) == body["parts"], "all parts", 10)
        if not task.get("started"):
            task["started"] = True
            ceiling = next((mode for folder, mode in self.folders.items() if Path(body["folder"]).is_relative_to(folder)), None)
            if ceiling is None:
                raise PermissionError("folder is not allowed")
            if body["mode"] == "full" and ceiling != "full":
                raise PermissionError("mode is above the ceiling of the folder")
            text = "".join(task["parts"][part] for part in range(body["parts"]))
            place = {"thread": body["thread"]} if "thread" in body else {name: body.get(name) for name in ("folder", "title", "model")}
            reply = self.link(body["folder"]).ask("create", task=name, mode=body["mode"], text=channel_strings(text), **place)
            if "error" in reply:
                raise RuntimeError(f"{reply['error']} {reply.get('message')}")
            task.update(thread=reply["thread"])
        until(lambda: task["thread"], "thread")
        side.send(0, type="resolved", request_id=name, outcome="answered", thread=task["thread"])
        if state := self.threads.get(task["thread"]):
            self.tell("client", type="thread", thread=task["thread"], status=state["status"])

    def client_get_state(self, side, body):
        thread = self.tasks[body["request_id"]]["thread"]
        waiting = any(request["thread"] == thread for _, request in self.requests.values())
        side.send(0, type="state", request_id=body["request_id"], status=self.threads.get(thread, {}).get("status", "working"), waiting=waiting)

    def client_get_result(self, side, body):
        task = self.tasks[body["request_id"]]
        if body["part"] == 0:
            reply = self.link().ask("result", task=body["request_id"], thread=task["thread"])
            if "error" in reply:
                raise RuntimeError(reply["error"])
            task["result"] = {**{name: reply.get(name) for name in META}, "parts": split("".join(reply.get("text", [])))}
        whole = task["result"]
        meta = {name: whole[name] for name in META if whole[name] is not None} if body["part"] == 0 else {}
        side.send(0, type="result", request_id=body["request_id"], part=body["part"], parts=len(whole["parts"]), text=whole["parts"][body["part"]], **meta)

    def client_interrupt(self, side, body):
        task = self.tasks[body["task"]]
        reply = self.link().ask("stop", task=body["task"], thread=task["thread"])
        side.send(0, type="resolved", request_id=body["request_id"], outcome="failed" if "error" in reply else "answered")

    def phone_permission_response(self, side, body):
        link, request = self.requests[body["request_id"]]
        reply = link.ask("answer", thread=request["thread"], request=request["request"], decision=body["decision"])
        side.send(type="resolved", request_id=body["request_id"], outcome="failed" if "error" in reply else "answered")

    def stop(self):
        self.server.close()
        for side in self.sides.values():
            side.leave()


class Client:
    def __init__(self, remote):
        self.remote = remote

    def give(self, text, folder, mode, title="Задача из опыта", **fields):
        name = secrets.token_hex(8)
        parts = split(text)
        for number, part in enumerate(parts):
            self.remote.send(type="task_part", request_id=name, part=number, text=part)
        self.remote.send(type="task", request_id=name, parts=len(parts), folder=str(folder), mode=mode, title=title, **fields)
        return name

    def outcome(self, name, seconds=30):
        return self.remote.wait(lambda body: body["type"] == "resolved" and body["request_id"] == name, "outcome", seconds)

    def start(self, *args, **fields):
        name = self.give(*args, **fields)
        answer = self.outcome(name)
        if answer["outcome"] != "answered":
            raise RuntimeError(answer)
        return name, answer["thread"]

    def ended(self, thread, seconds=30):
        def last():
            states = [body for kind, body in list(self.remote.inbox) if kind == "message" and body["type"] == "thread" and body["thread"] == thread]
            return bool(states) and states[-1]["status"] in ("done", "error") and states[-1]
        return until(last, "end of the turn", seconds)

    def result(self, name):
        text, part, first = "", 0, None
        while first is None or part < first["parts"]:
            self.remote.inbox[:] = [item for item in self.remote.inbox if item[1] is None or item[1].get("type") != "result"]
            self.remote.send(0, type="get_result", request_id=name, part=part)
            answer = self.remote.wait(lambda body: body["type"] == "result" and body["part"] == part, f"part {part}")
            first = first or answer
            text += answer["text"]
            part += 1
        return {**first, "text": text}

    def finished(self, name, seconds=30):
        deadline = time.time() + seconds
        while time.time() < deadline:
            result = self.result(name)
            if result["state"] != "working":
                return result
            time.sleep(0.1)
        raise TimeoutError("end of the task")

    def interrupt(self, name):
        request = secrets.token_hex(8)
        self.remote.send(30, type="interrupt", request_id=request, task=name)
        return self.outcome(request)["outcome"]


class ShortClient:
    def __init__(self, peer):
        self.peer, self.turn, self.logins = peer, threading.Lock(), 0

    def exchange(self, bodies, test, seconds=20):
        with self.turn:
            self.logins += 1
            self.peer.login()
            try:
                for body in bodies:
                    status, data, _ = self.peer.send(body, 0)
                    if status != 202 or data.get("delivered") is False:
                        raise ClientError(f"{status} {data}")
                deadline = time.time() + seconds
                while time.time() < deadline:
                    kind, body = self.peer.receive(deadline - time.time())
                    if kind == "message" and test(body):
                        return body
                raise TimeoutError("answer")
            finally:
                self.peer.close()

    def run(self, text, folder, mode, pause=0.5):
        name = secrets.token_hex(8)
        parts = split(text)
        bodies = [{"type": "task_part", "request_id": name, "part": number, "text": part} for number, part in enumerate(parts)]
        task = {"type": "task", "request_id": name, "parts": len(parts), "folder": str(folder), "mode": mode, "title": "Короткие подключения"}
        self.exchange([*bodies, task], lambda body: body["type"] == "resolved" and body["request_id"] == name)
        while self.exchange([{"type": "get_state", "request_id": name}], lambda body: body["type"] == "state" and body["request_id"] == name)["status"] == "working":
            time.sleep(pause)
        text, part, parts = "", 0, 1
        while part < parts:
            answer = self.exchange([{"type": "get_result", "request_id": name, "part": part}], lambda body: body["type"] == "result" and body["request_id"] == name)
            text, part, parts = text + answer["text"], part + 1, answer["parts"]
        return text
