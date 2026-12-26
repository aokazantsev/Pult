import json
import os
import re
import shutil
import subprocess
import time
from pathlib import Path

DESKTOP = Path(__file__).resolve().parent.parent.parent / "desktop"
CSC = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
REFERENCES = ("System.Windows.Forms", "System.Drawing", "System.Web.Extensions", "System.Numerics")
NO_WINDOW = 0x08000000


class Pult:
    def __init__(self, bench, name):
        self.bench, self.name, self.root = bench, name, bench.root / "pult"
        self.data, self.exe = self.root / "data", self.root / "PultLab.exe"
        shutil.rmtree(self.root, ignore_errors=True)
        self.data.mkdir(parents=True)
        self.build()

    def build(self):
        source = self.root / "src"
        shutil.copytree(DESKTOP / "src", source)
        home = "return {};".format
        self.change("AppIdentity.cs", r"return Path\.Combine\(Environment\.GetFolderPath[^;]+;", home(self.quoted(self.data)))
        self.change("AppIdentity.cs", r'"Pult\.SingleInstance"', f'"PultLab.{self.name}.SingleInstance"')
        self.change("ControlChannel.cs", r'"Pult\.Control\."', f'"PultLab.{self.name}.Control."')
        self.change("DshSetup.cs", r"return HomeFrom\(Environment\.[^;]+;", home(self.quoted(self.root / "dsh")))
        self.change("OpenCodeSetup.cs", r"return HomeFrom\(Environment\.[^;]+;", home(self.quoted(self.root / "opencode")))
        self.change("DesktopSessions.cs", r"return Path\.Combine\(Environment\.GetFolderPath[^;]+;", home(self.quoted(self.root / "sessions")))
        self.change("TrayApplication.cs", r"trayIcon\.Visible = true;", "")
        plugins = [f"/resource:{path},Pult.plugins.{path.name}" for path in sorted((DESKTOP / "plugins").glob("*.mjs"))]
        references = [f"/r:{name}.dll" for name in REFERENCES]
        built = subprocess.run(
            [str(CSC), "/nologo", "/codepage:65001", "/target:winexe", "/platform:x64", f"/out:{self.exe}", f"/win32manifest:{source / 'app.manifest'}", *plugins, *references, f"/recurse:{source}\\*.cs"],
            capture_output=True, creationflags=NO_WINDOW)
        if built.returncode:
            raise RuntimeError(built.stdout.decode("cp866", "replace")[:2000])
        shutil.copy(DESKTOP / "src/app.config", f"{self.exe}.config")

    @staticmethod
    def quoted(path):
        return f'@"{path}"'

    def change(self, file, pattern, text):
        path = self.root / "src" / file
        changed, count = re.subn(pattern, lambda _: text, path.read_text(encoding="utf-8"))
        if count != 1:
            raise RuntimeError(f"{file}: {pattern} found {count} times, the copy would not be isolated")
        path.write_text(changed, encoding="utf-8")

    def configure(self, **settings):
        (self.data / "settings.txt").write_text("".join(f"{key}={value}\n" for key, value in settings.items()), encoding="utf-8")

    def start(self):
        self.process = self.bench.start([str(self.exe)])
        deadline = time.time() + 20
        while not self.command("status").get("ok"):
            if time.time() > deadline:
                raise TimeoutError("Pult")
            time.sleep(0.2)

    def task(self, *args):
        return subprocess.Popen([str(self.exe), "task", *args], cwd=self.root, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.PIPE, creationflags=NO_WINDOW)

    def pair(self):
        path = self.data / "task-pair.json"
        return json.loads(path.read_text("utf-8"))["pair"] if path.is_file() else None

    def command(self, *args):
        done = subprocess.run([str(self.exe), *args], capture_output=True, timeout=95, creationflags=NO_WINDOW, stdin=subprocess.DEVNULL)
        return json.loads(done.stdout.decode("utf-8"))

    def kill(self):
        self.process.kill()
        self.process.wait()

    def leave(self):
        self.command("exit")
        self.process.wait(30)

    def log(self):
        return "\n".join(self.command("log", "--lines", "2000").get("lines", []))
