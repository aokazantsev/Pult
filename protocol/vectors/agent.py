import base64
import hashlib
import hmac
import json
import ntpath
import re
import sys
from pathlib import Path

from messages import ID_RE, MAX_SAFE_INT, WHITE_SPACE, Rejected, strict_load

HERE = Path(__file__).resolve().parent
LINE_BYTES = 1024 * 1024
DEPTH = 32
STRING = 16000
KEY = 200
FOLDERS = 50
VERSION = 1
AGENT_RE = re.compile(r"[a-z0-9-]{1,32}")
NONCE_RE = re.compile(r"[A-Za-z0-9_-]{43}")
SURROGATE = re.compile("[\ud800-\udfff]")


class Closed(Exception):
    pass


class Unsupported(Exception):
    pass


def b64u(raw):
    return base64.urlsafe_b64encode(raw).rstrip(b"=").decode("ascii")


def mac_text(role, plugin_nonce, pult_nonce):
    return "\n".join(["pult-agent/1", role, plugin_nonce, pult_nonce])


def mac(secret, role, plugin_nonce, pult_nonce):
    return b64u(hmac.new(secret.encode("ascii"), mac_text(role, plugin_nonce, pult_nonce).encode("utf-8"), hashlib.sha256).digest())


def expand(value):
    if isinstance(value, dict):
        if set(value) == {"$repeat"}:
            return value["$repeat"][0] * value["$repeat"][1]
        if set(value) == {"$nest"}:
            nested = []
            for _ in range(value["$nest"] - 1):
                nested = [nested]
            return nested
        return {key: expand(item) for key, item in value.items()}
    if isinstance(value, list):
        return [expand(item) for item in value]
    return value


def line_of(case):
    line = case["line"] if "line" in case else json.dumps(expand(case["message"]), ensure_ascii=False, separators=(",", ":"))
    if "pad" in case:
        line = line[:-1] + " " * (case["pad"] - len(line.encode("utf-8")) - 1) + "}"
    return line


def depth(value):
    level = 0
    layer = [value]
    while layer:
        layer = [item for item in layer if isinstance(item, (dict, list))]
        if not layer:
            return level
        level += 1
        layer = [child for item in layer for child in (item.values() if isinstance(item, dict) else item)]
    return level


def parse(line):
    if len(line.encode("utf-8")) + 1 > LINE_BYTES:
        raise Closed("line too long")
    try:
        msg = strict_load(line)
    except (ValueError, Rejected, RecursionError):
        raise Closed("not json")
    if not isinstance(msg, dict) or not isinstance(msg.get("type"), str):
        raise Closed("no type")
    if depth(msg) > DEPTH:
        raise Closed("too deep")
    return msg


def field(obj, key, kind, required=True):
    if key not in obj:
        if required:
            raise Rejected("missing " + key)
        return None
    value = obj[key]
    if not isinstance(value, kind) or (kind is int and isinstance(value, bool)):
        raise Rejected("bad type of " + key)
    return value


def key_of(obj, key, required=True):
    value = field(obj, key, str, required)
    if value is not None and not 1 <= len(value) <= KEY:
        raise Rejected("bad key " + key)
    return value


def nonempty(obj, key):
    value = field(obj, key, str)
    if not value.strip(WHITE_SPACE):
        raise Rejected("empty " + key)
    return value


def matching(obj, key, pattern, required=True):
    value = field(obj, key, str, required)
    if value is not None and not pattern.fullmatch(value):
        raise Rejected("bad " + key)
    return value


def whole(obj, key):
    value = field(obj, key, int)
    if not 0 <= value <= MAX_SAFE_INT:
        raise Rejected("bad " + key)
    return value


def strings(obj, key, required=True):
    value = field(obj, key, list, required)
    if value is not None and not all(isinstance(item, str) for item in value):
        raise Rejected("bad item of " + key)
    return value


def check_strings(value, inside_input=False):
    if isinstance(value, str):
        if len(value) > STRING:
            raise Rejected("string too long")
        if SURROGATE.search(value):
            raise Rejected("lone surrogate")
    elif isinstance(value, dict):
        for name, item in value.items():
            check_strings(name)
            check_strings(item, inside_input or name == "input")
    elif isinstance(value, list):
        for item in value:
            check_strings(item, inside_input)
    elif value is None and not inside_input:
        raise Rejected("null")


def check_connect(msg):
    whole(msg, "v")
    matching(msg, "nonce", NONCE_RE)


def check_hello(msg):
    matching(msg, "mac", NONCE_RE)
    matching(msg, "agent", AGENT_RE)
    nonempty(msg, "name")
    field(msg, "agent_version", str)
    field(msg, "plugin_version", str)
    can = strings(msg, "can")
    if len(set(can)) != len(can):
        raise Rejected("repeated can")
    if "folder" in msg:
        nonempty(msg, "folder")


def check_thread(msg):
    key_of(msg, "thread")
    field(msg, "title", str, required=False)
    nonempty(msg, "folder")
    key_of(msg, "parent", required=False)
    status = field(msg, "status", str)
    if status not in ("working", "done", "error"):
        raise Rejected("bad status")
    if field(msg, "error", str, required=False) is not None and status != "error":
        raise Rejected("error without status error")


def check_entry(msg):
    key_of(msg, "thread")
    key_of(msg, "key")
    whole(msg, "at")
    matching(msg, "history", ID_RE, required=False)
    kind = field(msg, "kind", str)
    if kind in ("user", "assistant", "notice"):
        nonempty(msg, "text")
    if kind == "user":
        matching(msg, "send", ID_RE, required=False)
    if kind in ("tool_call", "tool_result"):
        key_of(msg, "call")
    if kind == "tool_call":
        check_tool(msg)
    if kind == "tool_result":
        field(msg, "output", str)
        field(msg, "error", bool)


def check_tool(msg):
    field(msg, "tool", str)
    field(msg, "summary", str)
    field(msg, "input", dict, required=False)


def check_questions(msg):
    questions = field(msg, "questions", list)
    if not 1 <= len(questions) <= 4:
        raise Rejected("bad number of questions")
    for question in questions:
        if not isinstance(question, dict):
            raise Rejected("question not an object")
        matching(question, "id", ID_RE)
        field(question, "header", str, required=False)
        field(question, "question", str)
        field(question, "multi", bool)
        field(question, "other", bool)
        options = field(question, "options", list)
        if not 1 <= len(options) <= 8:
            raise Rejected("bad number of options")
        for option in options:
            if not isinstance(option, dict):
                raise Rejected("option not an object")
            matching(option, "id", ID_RE)
            field(option, "label", str)
            field(option, "description", str, required=False)
        unique([option["id"] for option in options])
    unique([question["id"] for question in questions])


def unique(ids):
    if len(set(ids)) != len(ids):
        raise Rejected("repeated id")


def check_request(msg):
    key_of(msg, "thread")
    key_of(msg, "request")
    kind = field(msg, "kind", str)
    if kind == "permission":
        check_tool(msg)
        field(msg, "reason_allowed", bool, required=False)
    if kind == "choice":
        check_questions(msg)


def check_request_closed(msg):
    key_of(msg, "thread")
    key_of(msg, "request")


def check_reply(msg):
    matching(msg, "id", ID_RE)
    field(msg, "error", str, required=False)
    field(msg, "message", str, required=False)
    folders = strings(msg, "folders", required=False)
    if folders is not None and len(folders) > FOLDERS:
        raise Rejected("too many folders")


def check_challenge(msg):
    matching(msg, "nonce", NONCE_RE)
    matching(msg, "mac", NONCE_RE)


def check_answer(msg):
    key_of(msg, "thread")
    key_of(msg, "request")
    if ("decision" in msg) == ("answers" in msg):
        raise Rejected("decision or answers")
    if "decision" in msg:
        if msg["decision"] not in ("allow", "deny"):
            raise Rejected("bad decision")
        field(msg, "reason", str, required=False)
        return
    answers = field(msg, "answers", list)
    if not 1 <= len(answers) <= 4:
        raise Rejected("bad number of answers")
    for answer in answers:
        if not isinstance(answer, dict):
            raise Rejected("answer not an object")
        matching(answer, "question", ID_RE)
        if not all(ID_RE.fullmatch(item) for item in strings(answer, "selected")):
            raise Rejected("bad selected")
        field(answer, "other", str, required=False)


def check_send(msg):
    key_of(msg, "thread")
    nonempty(msg, "text")


def check_interrupt(msg):
    key_of(msg, "thread")


def check_history(msg):
    key_of(msg, "thread")
    whole(msg, "since")


HANDSHAKE = {
    "pult": {"connect": check_connect, "hello": check_hello},
    "plugin": {"challenge": check_challenge, "refused": lambda msg: None},
}
STATE = {
    "thread": check_thread,
    "entry": check_entry,
    "request": check_request,
    "request_closed": check_request_closed,
    "synced": lambda msg: None,
    "reply": check_reply,
}
COMMANDS = {
    "answer": check_answer,
    "send": check_send,
    "interrupt": check_interrupt,
    "history": check_history,
    "folders": lambda msg: None,
}


def check_message(msg, to):
    kind = msg["type"]
    handshake = HANDSHAKE[to].get(kind)
    if handshake:
        try:
            check_strings(msg)
            handshake(msg)
        except Rejected as error:
            raise Closed(str(error))
        return
    known = STATE if to == "pult" else COMMANDS
    if kind not in known:
        raise Unsupported(kind)
    check_strings(msg)
    if to == "plugin":
        matching(msg, "id", ID_RE)
    known[kind](msg)


def verdict(line, to):
    try:
        msg = parse(line)
    except Closed:
        return {"closes": True}
    ident = msg.get("id")
    answerable = to == "plugin" and isinstance(ident, str) and ID_RE.fullmatch(ident)
    try:
        check_message(msg, to)
    except Closed:
        return {"closes": True}
    except Unsupported:
        return {"closes": False, "error": "unsupported"} if answerable else {"closes": False}
    except Rejected:
        return {"closes": False, "error": "failed"} if answerable else {"closes": False}
    return None


def run_handshake(case, secrets):
    def proven(role, given):
        return hmac.compare_digest(given, mac(secrets["secret"], role, secrets["plugin_nonce"], secrets["pult_nonce"]))

    expected = "connect" if case["to"] == "pult" else "challenge"
    for msg in case["messages"]:
        kind = msg["type"]
        if case["to"] == "plugin" and kind == "refused":
            return "refused"
        if kind != expected or verdict(line_of({"message": msg}), case["to"]):
            return "closed"
        if kind == "connect":
            if msg["v"] != VERSION:
                return "refused"
            expected = "hello"
        else:
            return "connected" if proven("plugin" if kind == "hello" else "pult", msg["mac"]) else "closed"
    return "closed"


class Thread:
    def __init__(self, paired):
        self.paired = paired
        self.synced = False
        self.named = False
        self.asking = False
        self.status = None
        self.in_session = False

    def enter(self):
        if self.paired and self.synced:
            self.in_session = True

    def enter_asking(self):
        if self.asking:
            self.enter()

    def name(self, status):
        started = status == "working" and self.status != "working"
        self.named = True
        self.status = status
        if started:
            self.enter()

    def on_working(self):
        self.name("working")

    def on_done(self):
        self.name("done")

    def on_error(self):
        self.name("error")

    def on_entry(self):
        self.enter()

    def on_request(self):
        self.asking = True
        self.enter()

    def on_request_closed(self):
        self.asking = False

    def on_synced(self):
        self.synced = True
        if not self.named and self.status in ("working", "unknown"):
            self.status = "done"
        self.enter_asking()

    def on_pair(self):
        self.paired = True
        self.enter_asking()

    def on_disconnect(self):
        self.synced = False
        self.named = False
        self.asking = False
        if self.status == "working":
            self.status = "unknown"


def run_thread(case):
    thread = Thread(case["paired"])
    for event in case["events"]:
        getattr(thread, "on_" + event)()
    return {"status": thread.status, "in_session": thread.in_session}


class Request:
    def __init__(self, mode, answerable):
        self.mode = mode
        self.answerable = answerable
        self.connected = True
        self.standing = False
        self.card = None
        self.unconfirmed = False
        self.outcomes = []
        self.answers = 0

    def close(self, outcome):
        if self.card:
            self.outcomes.append(outcome)
        self.card = None

    def open(self):
        if self.answerable and self.standing and self.connected and self.mode == "phone" and not self.card and not self.unconfirmed:
            self.card = "open"

    def pass_answer(self):
        self.card = "passed"
        self.answers += 1

    def finish(self, outcome):
        self.close(outcome)
        self.standing = False
        self.unconfirmed = False

    def on_request(self):
        self.standing = True
        self.open()

    def on_answer(self):
        if self.card != "open":
            return
        if self.connected:
            self.pass_answer()
        else:
            self.card = "waiting"

    def on_reply_ok(self):
        self.finish("answered")

    def on_reply_gone(self):
        self.finish("resolved_on_pc")

    def on_reply_failed(self):
        self.close("expired")
        self.unconfirmed = False
        self.open()

    def on_request_closed(self):
        self.finish("resolved_on_pc")

    def on_no_reply(self):
        self.close("unknown")
        self.unconfirmed = True

    def on_mode_pc(self):
        self.mode = "pc"
        if self.card != "passed":
            self.close("resolved_on_pc")

    def on_mode_phone(self):
        self.mode = "phone"
        self.open()

    def on_disconnect(self):
        self.connected = False
        self.unconfirmed = False
        if self.card == "passed":
            self.close("unknown")

    def on_return_named(self):
        self.connected = True
        self.standing = True
        if self.card == "waiting":
            self.pass_answer()
        self.open()

    def on_return_unnamed(self):
        self.connected = True
        self.finish("expired")

    def on_absent_60s(self):
        self.finish("expired")

    def on_new_pairing(self):
        if self.card == "passed" or self.unconfirmed:
            self.standing = False
        self.card = None
        self.unconfirmed = False
        self.open()

    def on_restart(self):
        self.connected = False
        self.unconfirmed = False
        self.close("unknown" if self.card == "passed" else "expired")


def run_request(case):
    state = Request(case["mode"], case["kind"] != "other")
    for event in case["events"]:
        getattr(state, "on_" + event)()
    return {
        "outcomes": state.outcomes,
        "answers_sent": state.answers,
        "card_open": state.card is not None,
        "pc_dialog": state.standing,
    }


def run_command(case):
    state = "new"
    outcome = None
    sent = 0
    resolved = []
    need = "send" if case["type"] == "send_text" else "interrupt"
    allowed = case["connected"] and case["mode"] == "phone" and case["in_session"] and need in case["can"]
    for event in case["events"]:
        before = outcome
        if event == "received" and state != "new":
            if outcome:
                resolved.append(outcome)
        elif event == "received":
            state = "received"
            outcome = None if allowed else "failed"
        elif outcome:
            continue
        elif event == "passed":
            state = "passed"
            sent += 1
        elif event in ("restart", "disconnect"):
            outcome = "unknown" if state == "passed" else "failed"
        elif event == "no_reply":
            outcome = "unknown"
        elif event == "reply_ok":
            outcome = "answered"
        else:
            outcome = "failed"
        if outcome and not before:
            resolved.append(outcome)
    return {"resolved": resolved, "sent": sent}


def run_history(case):
    issued = list(case["issued"])
    shown = []
    held = []
    waiting = True

    def show(entry):
        if entry["key"] not in issued and entry["at"] >= case["paired_at"]:
            issued.append(entry["key"])
            shown.append(entry["key"])

    for event in case["events"]:
        if event["event"] == "history_entry":
            if waiting:
                show(event)
        elif event["event"] == "entry":
            if waiting:
                held.append(event)
            else:
                show(event)
        elif event["event"] == "disconnect":
            held = []
            waiting = False
        elif waiting:
            if event["event"] in ("reply_failed", "no_reply"):
                shown.append("notice")
            waiting = False
            for entry in held:
                show(entry)
            held = []
    return shown


def same_folder(one, other):
    return ntpath.normcase(ntpath.normpath(one)) == ntpath.normcase(ntpath.normpath(other))


def in_area(connection, case):
    return connection["agent"] == case["agent"] and same_folder(connection.get("folder", case["folder"]), case["folder"])


def run_connections(case):
    alive = {}
    owner = None
    owner_can = []
    expired = False
    synced = []
    for event in case["events"]:
        if event["event"] == "open":
            alive[event["connection"]] = event
        elif event["event"] == "thread":
            owner = event["connection"]
            owner_can = alive[owner]["can"]
            expired = False
        elif event["event"] == "synced":
            synced.append(event["connection"])
        elif event["event"] == "close":
            del alive[event["connection"]]
        elif event["event"] == "after_60s":
            expired = owner not in alive
        if owner not in alive:
            for name in synced:
                if name in alive and in_area(alive[name], case):
                    owner = name
                    owner_can = alive[name]["can"]
                    expired = False
                    break
    senders = [name for name, item in alive.items() if item["agent"] == case["agent"] and "send" in item["can"]]
    if owner in alive:
        return {"can": owner_can, "holder": [owner], "send": [owner]}
    can = (["send"] if senders else []) if expired else owner_can
    return {"can": can, "holder": [], "send": senders}


def run(data):
    failures = []

    def expect(got, wanted, label):
        if got != wanted:
            failures.append(label + ": got " + json.dumps(got, ensure_ascii=False))

    for case in data["mac"]:
        for role in ("pult", "plugin"):
            expect(mac_text(role, case["plugin_nonce"], case["pult_nonce"]), case[role]["text"], "mac text " + role)
            expect(mac(case["secret"], role, case["plugin_nonce"], case["pult_nonce"]), case[role]["mac"], "mac " + role)
            for wrong in case[role]["wrong"]:
                if hmac.compare_digest(wrong["mac"], case[role]["mac"]):
                    failures.append("wrong mac accepted: " + wrong["name"])
    for case in data["lines"]:
        got = verdict(line_of(case), case["to"])
        expect(bool(got and got["closes"]), case["closes"], "line " + case["name"])
    for case in data["valid"]:
        expect(verdict(line_of(case), case["to"]), None, "valid " + case["name"])
    for case in data["reject"]:
        wanted = {"closes": case.get("closes", False)}
        if "error" in case:
            wanted["error"] = case["error"]
        expect(verdict(line_of(case), case["to"]), wanted, "reject " + case["name"])
    for case in data["handshake"]:
        expect(run_handshake(case, data["mac"][0]), case["expected"], "handshake " + case["name"])
    for section, model in (("threads", run_thread), ("requests", run_request), ("commands", run_command), ("history", run_history), ("connections", run_connections)):
        for case in data[section]:
            expect(model(case), case["expected"], section + " " + case["name"])
    return failures


def main():
    data = strict_load((HERE / "agent.json").read_text(encoding="utf-8"))
    failures = run(data)
    for failure in failures:
        print("FAIL", failure)
    print("ok" if not failures else str(len(failures)) + " failures")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
