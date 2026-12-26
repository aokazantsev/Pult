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
from pult import Pult  # noqa: E402
from tools.pult_testclient import ClientError, Phone  # noqa: E402

PART_BYTES = 40000
PING_SECONDS = 10
OVER = ("done", "failed", "timeout", "stopped")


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


def free_port():
    with socket.create_server(("127.0.0.1", 0)) as probe:
        return probe.getsockname()[1]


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


def until(check, what, seconds=20):
    deadline = time.time() + seconds
    while time.time() < deadline:
        if value := check():
            return value
        time.sleep(0.02)
    raise TimeoutError(what)


class Link:
    def __init__(self, plugin, pult, host):
        self.plugin, self.pult, self.host = plugin, pult, host
        self.replies, self.own, self.hello, self.synced, self.closed = {}, set(), None, False, False
        self.writing = threading.Lock()
        threading.Thread(target=self.pump, args=(plugin, self.from_plugin), daemon=True).start()
        threading.Thread(target=self.pump, args=(pult, self.to_plugin), daemon=True).start()

    def pump(self, source, take):
        try:
            for line in source.makefile("rb"):
                take(line)
        except OSError:
            pass
        self.closed = True
        for end in (self.plugin, self.pult):
            try:
                end.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass

    def to_plugin(self, line):
        with self.writing:
            self.plugin.sendall(line)

    def from_plugin(self, line):
        message = json.loads(line)
        kind = message["type"]
        if kind == "reply" and message["id"] in self.own:
            self.replies[message["id"]] = message
            return
        self.pult.sendall(line)
        if kind == "hello":
            self.hello = message
        elif kind == "synced":
            self.synced = True
        elif kind not in ("connect", "reply"):
            self.host.on_agent(message, self)

    def ask(self, kind, seconds=30, **fields):
        name = secrets.token_hex(8)
        self.own.add(name)
        self.to_plugin((json.dumps({"type": kind, "id": name, **fields}, ensure_ascii=False) + "\n").encode())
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

    def wait(self, test, what, seconds=20):
        return until(lambda: next((body for kind, body in list(self.inbox) if kind == "message" and test(body)), None), what, seconds)


class Host:
    def __init__(self, bench, name, relay, folders):
        self.relay, self.folders = relay, folders
        self.links, self.threads, self.requests, self.log, self.seen = [], {}, {}, [], set()
        self.pult, self.port = Pult(bench, name), free_port()
        self.server = socket.create_server(("127.0.0.1", 0))
        self.pult.configure(hook_port=self.port, server=relay)
        self.pult.start()
        data = bench.home / ".pult"
        data.mkdir(parents=True, exist_ok=True)
        (data / "settings.txt").write_text(f"hook_port={self.server.getsockname()[1]}\n", "ascii")
        (data / "hook-secret.txt").write_bytes((self.pult.data / "hook-secret.txt").read_bytes())
        threading.Thread(target=self.accept, daemon=True).start()

    def accept(self):
        while True:
            try:
                plugin, _ = self.server.accept()
            except OSError:
                return
            try:
                pult = socket.create_connection(("127.0.0.1", self.port), 2)
            except OSError:
                plugin.close()
                continue
            pult.settimeout(None)
            self.links.append(Link(plugin, pult, self))

    def link(self, folder=None):
        ready = [link for link in reversed(self.links) if link.synced and not link.closed]
        return next((link for link in ready if link.hello.get("folder") == folder), ready[0] if ready else None)

    def waiting(self, thread):
        return next((request for _, request in list(self.requests.values()) if request["thread"] == thread), None)

    def decide(self, thread, decision):
        request = until(lambda: self.waiting(thread), "request")["request"]
        return self.requests[request][0].ask("answer", thread=thread, request=request, decision=decision)

    def on_agent(self, message, link):
        kind = message["type"]
        if kind == "thread":
            self.threads[message["thread"]] = message
        if kind == "request":
            self.requests[message["request"]] = (link, message)
        if kind == "request_closed":
            self.requests.pop(message["request"], None)
        if kind == "entry":
            key = (message["thread"], message["key"])
            if key in self.seen:
                return
            self.seen.add(key)
        self.log.append((time.time(), message))

    def move(self, relay):
        self.pult.configure(hook_port=self.port, server=relay)

    def phone(self):
        folders = [part for folder in self.folders for part in ("--folder", str(folder))]
        self.pult.command("pair", *folders)
        invitation = until(lambda: (self.pult.command("pairing").get("pairing") or {}).get("qr"), "QR")
        guest = Phone()
        guest.scan(invitation)
        guest.await_hello()
        guest.hello()
        return Remote(guest)

    def stop(self):
        self.pult.command("unpair")
        self.pult.leave()
        self.server.close()


class Client:
    def __init__(self, host):
        self.host, self.peer, self.turn, self.logins, self.answers = host, None, threading.Lock(), 0, {}

    def enter(self):
        answer = self.host.pult.command("client-pair", *([self.peer.pair] if self.peer else []))
        if not answer["ok"]:
            raise ClientError(answer)
        if "offer" in answer:
            self.peer = Phone()
            self.peer.scan(json.dumps(answer["offer"]))
            self.peer.await_hello()
        else:
            self.peer.login()
        self.logins += 1

    def exchange(self, *bodies, seconds=20):
        with self.turn:
            self.enter()
            try:
                answer = None
                for body in bodies:
                    status, data, _ = self.peer.send(body, 0)
                    if status != 202 or data.get("delivered") is False:
                        raise ClientError(f"{status} {data}")
                    if body["type"] not in ("task_part", "permission_response"):
                        answer = self.receive(body["task"], seconds)
                return answer
            finally:
                self.peer.close()

    def receive(self, name, seconds):
        deadline = time.time() + seconds
        while time.time() < deadline:
            kind, body = self.peer.receive(deadline - time.time(), ack=False)
            if kind == "message" and body.get("task") == name:
                return body
            if kind == "eof":
                raise ClientError("the pair is closed")
        raise TimeoutError("answer")

    def ask(self, kind, name, **fields):
        return self.exchange({"type": kind, "task": name, **fields})

    def give(self, text, folder, mode, title="Задача из опыта", thread=None, **fields):
        name = secrets.token_urlsafe(16)
        parts = split(text)
        bodies = [{"type": "task_part", "task": name, "part": number, "text": part} for number, part in enumerate(parts, 1)]
        place = {"thread": thread} if thread else {"folder": str(folder), "mode": mode, "title": title, **fields}
        self.answers[name] = self.exchange(*bodies, {"type": "task", "task": name, "agent": self.host.link().hello["agent"], "parts": len(parts), "timeout": 600, **place})
        return name

    def outcome(self, name, seconds=30):
        def known():
            answer = self.ask("get_task", name)
            return answer if answer["type"] == "task_refused" or "thread" in answer or answer["state"] in OVER else None
        return until(known, "outcome", seconds)

    def start(self, *args, **fields):
        name = self.give(*args, **fields)
        answer = self.outcome(name)
        if answer["type"] == "task_refused":
            raise RuntimeError(answer)
        return name, answer["thread"]

    def ended(self, thread, seconds=30):
        return until(lambda: self.host.threads.get(thread, {}).get("status") in ("done", "error"), "end of the turn", seconds)

    def result(self, name):
        state = self.ask("get_task", name)
        if state.get("state") not in OVER:
            return state
        whole, part, parts = "", 1, 1
        while part <= parts:
            answer = self.ask("get_task_result", name, part=part)
            state = {**{key: value for key, value in answer.items() if key != "type"}, **state}
            whole, part, parts = whole + answer["text"], part + 1, answer["parts"]
        return {**state, "text": whole}

    def events(self, name):
        entries, more = [], True
        while more:
            answer = self.ask("get_task_events", name, after=len(entries))
            entries, more = entries + answer["entries"], answer["more"]
        return entries

    def finished(self, name, seconds=30, pause=0.3):
        deadline = time.time() + seconds
        while time.time() < deadline:
            if self.ask("get_task", name).get("state") not in ("working", "waiting"):
                return self.result(name)
            time.sleep(pause)
        raise TimeoutError("end of the task")

    def interrupt(self, name):
        self.ask("stop_task", name)
        return self.finished(name)["state"]

    def delete_pair(self):
        with self.turn:
            self.peer.login()
            self.peer.delete("user")
            self.peer.close()
