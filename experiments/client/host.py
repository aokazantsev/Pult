import json
import secrets
import socket
import sys
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE.parent.parent / "server"), str(HERE.parent / "agents")]

from bench import Bench  # noqa: E402,F401
from pult import Pult  # noqa: E402
from tools.pult_testclient import ClientError, Phone  # noqa: E402

PING_SECONDS = 10
WORKERS = 4
CODES = {"done": 0, "failed": 1, "timeout": 1, "stopped": 1, "refused": 2, "not_started": 3, "lost": 4}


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
        self.creates, self.replies, self.own, self.hello, self.synced, self.closed = {}, {}, set(), None, False, False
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
        command = json.loads(line)
        if command["type"] == "create":
            self.creates[command["id"]] = command["task"]
        with self.writing:
            self.plugin.sendall(line)

    def from_plugin(self, line):
        message = json.loads(line)
        kind = message["type"]
        if kind == "reply" and message["id"] in self.creates and "thread" in message:
            self.host.tasks[self.creates[message["id"]]] = message["thread"]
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
        self.links, self.tasks, self.threads, self.requests, self.log, self.seen = [], {}, {}, {}, [], set()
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


class Stranger:
    def __init__(self, host):
        self.host = host

    def exchange(self, message, question):
        peer = Phone()
        peer.scan(json.dumps(self.host.pult.command("client-pair")["offer"]))
        peer.await_hello()
        try:
            for body in (message, question):
                status, data, _ = peer.send(body, 0)
                if status != 202 or data.get("delivered") is False:
                    raise ClientError(f"{status} {data}")
            return until(lambda: next((body for kind, body in [peer.receive(20, ack=False)] if kind == "message" and body.get("task") == question["task"]), None), "answer")
        finally:
            peer.close()


class Run:
    def __init__(self, process, name, out):
        self.process, self.name, self.out = process, name, out

    @property
    def goes_on(self):
        return self.process.poll() is None

    def end(self, seconds=60):
        printed, _ = self.process.communicate(timeout=seconds)
        result = json.loads(printed.decode("utf-8"))
        if self.process.returncode != result["exit_code"] or CODES[result["status"]] != result["exit_code"]:
            raise AssertionError(f"code {self.process.returncode}: {result}")
        if json.loads((self.out / "result.json").read_text("utf-8")) != result:
            raise AssertionError(f"result.json is not what is printed: {result}")
        if (self.out / "answer.md").is_file() != (result["exit_code"] < 2):
            raise AssertionError(f"answer.md: {result}")
        if result["exit_code"] < 2:
            result["text"] = (self.out / "answer.md").read_bytes().decode("utf-8")
            result["events"] = [json.loads(line) for line in (self.out / "events.jsonl").read_text("utf-8").splitlines()]
        return result


class Client:
    def __init__(self, host, agent):
        self.host, self.agent, self.root = host, agent, host.pult.root / "итоги команд"

    def give(self, text, folder, mode, thread=None, model=None, title="Задача из опыта"):
        out = self.root / secrets.token_hex(4)
        out.mkdir(parents=True)
        (out / "задание.txt").write_text(text, encoding="utf-8", newline="")
        place = ["--thread", thread] if thread else ["--cwd", str(folder), "--mode", mode, "--title", title]
        process = self.host.pult.task("run", "--agent", self.agent, "--prompt-file", str(out / "задание.txt"),
                                      "--timeout", "600", "--out", str(out), *place, *(["--model", model] if model else []))
        first = process.stderr.readline().decode("utf-8")
        if not first:
            raise RuntimeError(process.stdout.read().decode("utf-8"))
        return Run(process, json.loads(first)["task"], out)

    def start(self, *args, **fields):
        run = self.give(*args, **fields)
        return run, until(lambda: self.host.tasks.get(run.name), "thread", 30)

    def wait(self, name):
        out = self.root / secrets.token_hex(4)
        return Run(self.host.pult.task("wait", name, "--out", str(out)), name, out)

    def stop(self, run):
        printed, _ = self.host.pult.task("stop", run.name).communicate(timeout=70)
        result = json.loads(printed.decode("utf-8"))
        if (result["exit_code"], result["status"]) != (0, "stopped"):
            raise AssertionError(result)
        return run.end()["status"]

    def ended(self, thread, seconds=30):
        return until(lambda: self.host.threads.get(thread, {}).get("status") in ("done", "error"), "end of the turn", seconds)


class Checks:
    def __init__(self, only):
        self.only, self.failed, self.pool, self.waiting = only, [], ThreadPoolExecutor(WORKERS), []

    def together(self, name):
        return lambda action: self.waiting.append(self.pool.submit(self.run, name, action))

    def alone(self, name):
        def wrap(action):
            self.gather()
            self.run(name, action)
        return wrap

    def gather(self):
        while self.waiting:
            self.waiting.pop(0).result()

    def run(self, name, action):
        if self.only and action.__name__ not in self.only:
            return
        started = time.time()
        try:
            print(f"[ok] {name} ({action() or ''}) {time.time() - started:.1f}s", flush=True)
        except Exception as error:
            self.failed.append(name)
            print(f"[НЕТ] {action.__name__}: {name}: {type(error).__name__} {str(error)[:700]}", flush=True)
