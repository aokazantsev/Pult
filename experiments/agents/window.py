import argparse
import json
import re
import shutil
import sys
import time
import uuid
from pathlib import Path

HERE = Path(__file__).resolve().parent
BEGIN = "# >>> Pult lab: temporary, removed by experiments/agents/window.py"
END = "# <<< Pult lab"


class Window:
    def __init__(self, agent, root, home):
        self.agent = agent
        self.root = root / agent
        self.work = self.root / "work"
        self.commands = self.root / "commands"
        self.events = self.root / "events.jsonl"
        self.plugin = home / ".config/opencode/plugins/pultlab" if agent == "opencode" else self.root / "plugin"
        self.patch = home / ".dsh/cordis.patch.yml"

    def block(self):
        return f'{BEGIN}\n- insert:\n    - id: pultlab\n      name: "{(self.plugin / "index.js").as_uri()}"\n{END}\n'

    def write_plugin(self, source, target):
        text = (HERE / source).read_text(encoding="utf-8")
        text = text.replace("process.env.PULT_LAB", json.dumps(self.root.as_posix()))
        self.plugin.mkdir(parents=True, exist_ok=True)
        (self.plugin / target).write_text(text, encoding="utf-8", newline="\n")

    def install(self):
        self.commands.mkdir(parents=True, exist_ok=True)
        self.work.mkdir(exist_ok=True)
        self.events.touch()
        if self.agent == "opencode":
            ask = {"permissions": [{"action": "shell", "resource": "*", "effect": "ask"}]}
            (self.work / "opencode.json").write_text(json.dumps(ask), encoding="utf-8")
            self.write_plugin("plugin-opencode.ts", "index.ts")
            return
        (self.root / "plugin").mkdir(exist_ok=True)
        (self.plugin / "package.json").write_text('{"type":"module"}', encoding="utf-8")
        self.write_plugin("plugin-dsh.js", "index.js")
        before = self.patch.read_bytes()
        if BEGIN.encode() in before:
            sys.exit(f"{self.patch}: the block is already there, run remove first")
        if b"[]" in [line.strip() for line in before.splitlines()]:
            sys.exit(f"{self.patch}: the list is empty ([]), delete that line first")
        (self.root / "cordis.patch.yml.before").write_bytes(before)
        gap = b"" if not before or before.endswith(b"\n") else b"\n"
        self.patch.write_bytes(before + gap + self.block().encode())

    def remove(self):
        if self.agent == "opencode":
            shutil.rmtree(self.plugin, ignore_errors=True)
            return
        text = self.patch.read_bytes()
        if BEGIN.encode() not in text:
            return
        cleaned, count = re.subn(re.escape(BEGIN).encode() + rb".*?" + re.escape(END).encode() + rb"(\r?\n)?", b"", text, flags=re.S)
        if not count:
            sys.exit(f"{self.patch}: the end mark is missing, delete the block by hand")
        self.patch.write_bytes(cleaned)

    def call(self, method, args):
        request = self.commands / f"{uuid.uuid4().hex}.json"
        draft = request.with_suffix(".tmp")
        draft.write_text(json.dumps({"call": method, "args": args}), encoding="utf-8")
        draft.rename(request)
        reply = Path(f"{request}.out")
        deadline = time.time() + 20
        while time.time() < deadline:
            if reply.is_file():
                return reply.read_text(encoding="utf-8")
            time.sleep(0.05)
        request.unlink(missing_ok=True)
        return '{"timeout": true}'


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("agent", choices=("opencode", "dsh"))
    parser.add_argument("action", choices=("install", "remove", "call", "log"))
    parser.add_argument("rest", nargs="*")
    parser.add_argument("--root", type=Path, required=True)
    parser.add_argument("--home", type=Path, default=Path.home())
    options = parser.parse_args()
    window = Window(options.agent, options.root.resolve(), options.home)
    if options.action == "call":
        print(window.call(options.rest[0], [json.loads(value) for value in options.rest[1:]]))
    elif options.action == "log":
        lines = window.events.read_text(encoding="utf-8").splitlines()
        print("\n".join(lines[int(options.rest[0]) if options.rest else 0:]))
    else:
        getattr(window, options.action)()


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main()
