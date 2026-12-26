import re

from agent import AGENT_RE, KEY, Unsupported, check_strings, field, key_of, matching, nonempty, strings
from messages import ID_RE, MAX_SAFE_INT, MESSAGE_BYTES, WHITE_SPACE, Rejected, boolean, check_entry, check_hello, ident, integer, no_nulls, size, text

PARTS = 32
TIMEOUT = 86400
FOLDER = 1000
TITLE = 120
MODEL = 200
ERROR = 64
NOTE = 1000
MODES = ("full", "ask")
RESULT_STATES = ("working", "done", "error", "stopped")
SURROGATE = re.compile("[\ud800-\udfff]")


def well_formed(value):
    if isinstance(value, str) and SURROGATE.search(value):
        raise Rejected("lone surrogate")
    if isinstance(value, dict):
        for item in value.values():
            well_formed(item)
    if isinstance(value, list):
        for item in value:
            well_formed(item)


def check_part(msg):
    integer(msg, "part", minimum=1)
    if msg["part"] > PARTS:
        raise Rejected("bad part")
    if not text(msg, "text", MESSAGE_BYTES):
        raise Rejected("empty part")


def check_new_task(msg):
    if not AGENT_RE.fullmatch(text(msg, "agent", 32)):
        raise Rejected("bad agent")
    if integer(msg, "parts", minimum=1) > PARTS:
        raise Rejected("too many parts")
    if integer(msg, "timeout", minimum=1) > TIMEOUT:
        raise Rejected("bad timeout")
    fresh = [name for name in ("folder", "mode", "title", "model") if name in msg]
    if "thread" in msg:
        if fresh or not text(msg, "thread", KEY):
            raise Rejected("bad continuation")
        return
    text(msg, "folder", FOLDER, nonempty=True)
    if text(msg, "mode", ERROR) not in MODES:
        raise Rejected("bad mode")
    text(msg, "title", TITLE, required=False, nonempty=True)
    text(msg, "model", MODEL, required=False, nonempty=True)


def check_state(msg):
    state = text(msg, "state", ERROR)
    integer(msg, "elapsed", required=state != "unknown")
    if "thread" in msg and not text(msg, "thread", KEY):
        raise Rejected("empty thread")
    text(msg, "error", ERROR, required=state == "failed")
    text(msg, "message", NOTE, required=False)


def check_refused(msg):
    text(msg, "reason", ERROR)
    text(msg, "message", NOTE, required=False)


def check_tokens(msg):
    if "tokens" in msg:
        if not isinstance(msg["tokens"], dict):
            raise Rejected("tokens")
        integer(msg["tokens"], "input")
        integer(msg["tokens"], "output")


def check_answer_part(msg):
    if integer(msg, "part", minimum=1) > integer(msg, "parts", minimum=1):
        raise Rejected("part beyond parts")
    text(msg, "text", MESSAGE_BYTES)
    check_tokens(msg)
    text(msg, "model", MODEL, required=False)
    boolean(msg, "truncated", required=False)


def check_events(msg):
    after = integer(msg, "after")
    more = boolean(msg, "more")
    entries = msg.get("entries")
    if not isinstance(entries, list) or (more and not entries):
        raise Rejected("bad entries")
    for number, entry in enumerate(entries, after + 1):
        check_entry(entry)
        if entry["seq"] != number:
            raise Rejected("seq")


FROM_CLIENT = {
    "task_part": check_part,
    "task": check_new_task,
    "get_task": lambda msg: None,
    "get_task_result": lambda msg: integer(msg, "part", minimum=1),
    "get_task_events": lambda msg: integer(msg, "after"),
    "stop_task": lambda msg: None,
}
FROM_PC = {"task_state": check_state, "task_refused": check_refused, "task_result": check_answer_part, "task_events": check_events}


def check_pair_message(msg, to):
    if to == "client" and msg.get("type") == "hello":
        return check_hello(msg, "phone")
    known = FROM_CLIENT if to == "pc" else FROM_PC
    no_nulls(msg)
    well_formed(msg)
    if size(msg) > MESSAGE_BYTES:
        raise Rejected("message too large")
    if msg.get("type") not in known:
        raise Rejected("not allowed")
    ident(msg, "task")
    known[msg["type"]](msg)


def pair_verdict(msg, to):
    try:
        check_pair_message(msg, to)
    except Rejected:
        task = msg.get("task")
        named = to == "pc" and msg.get("type") in FROM_CLIENT and isinstance(task, str) and ID_RE.fullmatch(task)
        return {"accepted": False, "answer": "invalid" if named else None}
    return {"accepted": True}


def check_create(msg):
    pieces = strings(msg, "text")
    if not pieces or not all(pieces):
        raise Rejected("empty text")
    if field(msg, "mode", str) not in MODES:
        raise Rejected("bad mode")
    if "thread" in msg:
        key_of(msg, "thread")
        if any(name in msg for name in ("folder", "title", "model")):
            raise Rejected("bad continuation")
        return
    nonempty(msg, "folder")
    for name in ("title", "model"):
        if name in msg:
            nonempty(msg, name)


COMMANDS = {
    "create": check_create,
    "result": lambda msg: key_of(msg, "thread", required=False),
    "stop": lambda msg: key_of(msg, "thread", required=False),
}


def command_verdict(msg):
    try:
        if msg["type"] not in COMMANDS:
            raise Unsupported(msg["type"])
        check_strings(msg)
        matching(msg, "id", ID_RE)
        matching(msg, "task", ID_RE)
        COMMANDS[msg["type"]](msg)
    except Unsupported:
        return "unsupported"
    except Rejected:
        return "failed"
    return None


def check_result(msg):
    state = field(msg, "state", str)
    if state not in RESULT_STATES:
        raise Rejected("bad state")
    strings(msg, "text", required=state != "working")
    field(msg, "truncated", bool, required=False)
    check_tokens(msg)
    text(msg, "model", MODEL, required=False)
    for name in ("turn_error", "turn_message"):
        if field(msg, name, str, required=False) is not None and state != "error":
            raise Rejected("error of a turn without error")


def reply_accepted(msg, command):
    try:
        check_strings(msg)
        matching(msg, "id", ID_RE)
        if field(msg, "error", str, required=False) is not None:
            field(msg, "message", str, required=False)
        elif command == "create":
            key_of(msg, "thread")
        elif command == "result":
            check_result(msg)
    except Rejected:
        return False
    return True
