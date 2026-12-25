import json
import sys
import time
from pathlib import Path

from window import Window

PAUSE = 12
ENDS = {"opencode": ("session.execution.succeeded", "session.execution.interrupted", "session.execution.failed"), "dsh": ("turn/end",)}
SHELL = {
    "opencode": "Без чтения файлов и правил сразу вызови инструмент shell с командой: echo {}",
    "dsh": "Без чтения файлов и правил сразу вызови инструмент pwsh с командой echo {}, sandbox_permissions danger-full-access, justification «проверка Pult»",
}
QUESTION = ("Без чтения файлов и правил сразу задай мне вопрос инструментом {}: «Какой цвет?», "
            "варианты «Красный» и «Синий». После ответа напиши, что я выбрал.")
LONG = "Без инструментов и чтения файлов напиши рассказ о маяке на 700 слов."


class Check:
    def __init__(self, agent, root):
        self.agent = agent
        self.window = Window(agent, root, Path.home())
        self.position = 0
        self.thread = None

    def say(self, text):
        print(time.strftime("%H:%M:%S"), self.agent, text, flush=True)

    def call(self, method, *args):
        reply = json.loads(self.window.call(method, args))
        if "ok" not in reply and reply != {}:
            self.say(f"{method}: {reply}")
        return reply.get("ok")

    def wait(self, match, seconds):
        deadline = time.time() + seconds
        while time.time() < deadline:
            lines = self.window.events.read_text(encoding="utf-8").splitlines()
            while self.position < len(lines):
                event = json.loads(lines[self.position])
                self.position += 1
                if match(event):
                    return event
            time.sleep(0.2)
        return None

    def end(self, seconds=150):
        event = self.wait(lambda e: e.get("type") in ENDS[self.agent], seconds)
        self.say("ход закончен: " + (json.dumps({"type": event["type"], **event["data"]}, ensure_ascii=False)[:200] if event else "НЕТ СОБЫТИЯ"))

    def send(self, text, steer=False):
        if self.agent == "opencode":
            self.call("session.prompt", {"sessionID": self.thread, "text": text, "delivery": "steer" if steer else "queue"})
        else:
            self.call("steer" if steer else "queue", self.thread, text)

    def permission(self, word, decision):
        self.send(SHELL[self.agent].format(word))
        asked = self.wait(lambda e: e.get("type") == "permission.asked" or str(e.get("asked")).startswith("approval"), 120)
        self.say(f"карточка {word}: {'есть' if asked else 'НЕТ'}")
        if not asked:
            return
        if decision:
            time.sleep(PAUSE)
            if self.agent == "opencode":
                self.call("permission.reply", {"sessionID": self.thread, "requestID": asked["data"]["id"], "decision": decision})
            else:
                self.call("answer", asked["asked"], {"once": "allowed-once", "reject": "rejected"}[decision])
        closed = self.wait(lambda e: e.get("type") == "permission.replied" or e.get("closed"), 30 if decision else 600)
        self.say(f"закрыта {word}: {json.dumps(closed, ensure_ascii=False)}")
        self.end()

    def question(self):
        self.send(QUESTION.format("question" if self.agent == "opencode" else "ask_user_question"))
        asked = self.wait(lambda e: e.get("type") == "form.created" or e.get("type") == "tool/call" and e["data"]["name"] == "ask_user_question", 120)
        self.say(f"вопрос: {'есть' if asked else 'НЕТ'}")
        if not asked:
            return
        if self.agent == "opencode":
            time.sleep(PAUSE)
            self.call("session.form.reply", {"sessionID": self.thread, "formID": asked["data"]["form"]["id"], "answer": {"q0": "Синий"}})
        else:
            waiting = self.wait(lambda e: str(e.get("asked")).startswith("question"), 20)
            time.sleep(PAUSE)
            first = json.loads(asked["data"]["arguments"])["questions"][0]
            self.call("answer", waiting["asked"], {"answers": [{"id": first["id"], "selected": [], "custom": "Синий"}]})
        closed = self.wait(lambda e: e.get("type") == "form.replied" or e.get("closed"), 30)
        self.say(f"вопрос закрыт: {json.dumps(closed, ensure_ascii=False)}")
        self.end()

    def run(self, cards_only):
        first = self.wait(lambda e: e.get("type") in ENDS[self.agent], 1700)
        if not first:
            self.say("тред не открыт")
            return
        self.thread = first.get("sessionId") or first["data"]["sessionID"]
        self.say(f"тред виден: {self.thread}")
        time.sleep(3)
        steps = (
            lambda: self.permission("ne-nazhimai-1", "once"),
            lambda: self.permission("ne-nazhimai-2", "reject"),
            self.question,
            self.steer,
            self.interrupt,
            lambda: self.permission("nazhmi-razreshit", None),
        )
        for step in steps[:3] if cards_only else steps:
            try:
                step()
            except Exception as error:
                self.say(f"ОШИБКА шага: {error!r}")
            time.sleep(3)
        self.send("Без инструментов ответь одной фразой: проверка Pult закончена.")
        self.end()

    def steer(self):
        self.send(LONG)
        time.sleep(6)
        self.say("текст в работающий тред")
        self.send("Дополнение: последним словом ответа напиши ПУЛЬТ.", steer=True)
        self.end(240)

    def interrupt(self):
        self.send(LONG)
        time.sleep(8)
        self.say("остановка")
        if self.agent == "opencode":
            self.call("session.interrupt", {"sessionID": self.thread})
        else:
            self.call("interrupt", self.thread)
        self.end(20)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    check = Check(sys.argv[1], Path(sys.argv[2]))
    check.position = int(sys.argv[3]) if len(sys.argv) > 3 else 0
    check.run(sys.argv[4:] == ["cards"])
