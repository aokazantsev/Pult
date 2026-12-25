import json
import os
import subprocess
import sys
import time
import uuid
from pathlib import Path

HERE = Path(__file__).resolve().parent
NO_WINDOW = 0x08000000
AGENT_VARIABLES = ("CLAUDE", "OPENCODE", "DSH", "ANTHROPIC", "DEEPSEEK", "XDG_", "AI_AGENT")


class Bench:
    def __init__(self, name):
        self.root = HERE / "lab" / name
        self.home = self.root / "home"
        self.work = self.root / "work"
        self.mailbox = self.root / "commands"
        self.events = self.root / "events.jsonl"
        for folder in (self.home, self.work, self.mailbox):
            folder.mkdir(parents=True, exist_ok=True)
        self.events.write_text("", encoding="utf-8")
        self.position = 0
        self.processes = []

    def environment(self, **extra):
        env = {k: v for k, v in os.environ.items() if not k.upper().startswith(AGENT_VARIABLES)}
        env.update(HOME=str(self.home), USERPROFILE=str(self.home), PULT_LAB=str(self.root), **extra)
        return env

    def start(self, command, env=None, **streams):
        log = open(self.root / f"process-{len(self.processes)}.log", "wb")
        options = dict(stdin=subprocess.DEVNULL, stdout=log, stderr=log) | streams
        process = subprocess.Popen(command, cwd=self.work, env=env, creationflags=NO_WINDOW, **options)
        self.processes.append(process)
        return process

    def start_model(self, port):
        self.start([sys.executable, str(HERE / "fake_model.py"), str(port), str(self.root / "model.log")])

    def stop(self):
        for process in reversed(self.processes):
            subprocess.run(["taskkill", "/T", "/F", "/PID", str(process.pid)], capture_output=True, creationflags=NO_WINDOW)

    def call(self, method, *args, wait=20):
        request = self.mailbox / f"{uuid.uuid4().hex}.json"
        draft = request.with_suffix(".tmp")
        draft.write_text(json.dumps({"call": method, "args": args}), encoding="utf-8")
        draft.rename(request)
        reply = Path(f"{request}.out")
        deadline = time.time() + wait
        while time.time() < deadline:
            if reply.is_file() and (text := reply.read_text(encoding="utf-8")):
                return json.loads(text)
            time.sleep(0.05)
        return {"timeout": True}

    def show(self, title, wait):
        time.sleep(wait)
        print("---", title)
        with self.events.open("rb") as stream:
            stream.seek(self.position)
            data = stream.read()
        self.position += len(data)
        for line in data.decode("utf-8").splitlines():
            print("  ", line[:300])
