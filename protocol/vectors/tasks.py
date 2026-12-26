import json
import sys
from pathlib import Path

from agent import expand
from messages import strict_load
from task_board import Board, pieces
from task_forms import FROM_CLIENT, command_verdict, pair_verdict, reply_accepted
from task_plugin import Plugin

HERE = Path(__file__).resolve().parent
ENDS = {"done": 0, "failed": 1, "timeout": 1, "stopped": 1}
PATH_REFUSALS = ("no_agent", "unsupported", "create_failed")


def run_exit(case):
    command, end = case["command"], case["end"]
    stops = command == "stop"
    if end == "usage":
        return {"status": "usage", "exit_code": 2}
    if end in ("path", "no_answer"):
        began = command != "run" or case.get("task_sent", False)
        return {"status": "lost", "exit_code": 4} if began else {"status": "not_started", "exit_code": 3, "reason": "path"}
    if end["type"] == "task_refused":
        away = end["reason"] in PATH_REFUSALS
        return {"status": "not_started" if away else "refused", "exit_code": 0 if stops else 3 if away else 2, "reason": end["reason"]}
    state = end["state"]
    if state == "unknown":
        if command == "run":
            began = case["accepted"]
            return {"status": "lost", "exit_code": 4} if began else {"status": "not_started", "exit_code": 3, "reason": "unknown"}
        return {"status": "refused", "exit_code": 2, "reason": "unknown"}
    if state in ENDS:
        return {"status": state, "exit_code": 0 if stops else ENDS[state]}
    return {"status": "running", "exit_code": 1} if stops else None


def run_steps(world, steps, label, failures):
    for number, step in enumerate(steps, 1):
        wanted = {key: value for key, value in step.items() if key != "on"}
        got = {key: value for key, value in world.step(expand(step["on"])).items() if value or key == "reply"}
        if got != {key: value for key, value in expand(wanted).items() if value or key == "reply"}:
            failures.append(f"{label}, step {number}: got " + json.dumps(got, ensure_ascii=False)[:600])
            return


def run_long(case, folders):
    board = Board(folders)
    text = expand(case["answer"])
    ask = lambda **msg: board.step({"from_client": {"task": "k1", **msg}})["client"][-1:]
    board.step({"connect": {"link": "a", "agent": "dsh", "can": ["create"]}})
    ask(type="task_part", part=1, text="x")
    ask(type="task", agent="dsh", parts=1, timeout=60, folder=folders[0], mode="full")
    board.step({"reply": {"to": "create", "task": "k1", "thread": "s1"}})
    board.step({"reply": {"to": "history", "task": "k1"}})
    board.step({"thread": {"link": "a", "thread": "s1", "status": "working"}})
    for number in range(case["entries"]):
        board.step({"entry": {"link": "a", "thread": "s1", "key": str(number), "at": 1000, "kind": "assistant", "text": expand(case["entry"])}})
    board.step({"reply": {"to": "result", "task": "k1", "state": "done", "text": pieces(text)}})
    parts, events = ask(type="get_task_result", part=1), ask(type="get_task_events", after=0)
    while parts[-1]["part"] < parts[-1]["parts"]:
        parts += ask(type="get_task_result", part=len(parts) + 1)
    while events[-1]["more"]:
        events += ask(type="get_task_events", after=events[-1]["entries"][-1]["seq"])
    whole = "".join(part["text"] for part in parts) == text and sum(len(one["entries"]) for one in events) == case["entries"]
    return whole and all(pair_verdict(msg, "client")["accepted"] for msg in parts + events)


def run(data):
    failures = []

    def expect(got, wanted, label):
        if got != wanted:
            failures.append(label + ": got " + json.dumps(got, ensure_ascii=False))

    for case in data["valid"]:
        expect(pair_verdict(expand(case["message"]), case["to"]), {"accepted": True}, "valid " + case["name"])
    for case in data["reject"]:
        expect(pair_verdict(expand(case["message"]), case["to"]), {"accepted": False, "answer": case["answer"]}, "reject " + case["name"])
    for case in data["agent_valid"]:
        message = expand(case["message"])
        got = command_verdict(message) is None if case["to"] == "plugin" else reply_accepted(message, case["reply_to"])
        expect(got, True, "agent_valid " + case["name"])
    for case in data["agent_reject"]:
        message = expand(case["message"])
        if case["to"] == "plugin":
            expect(command_verdict(message), case["error"], "agent_reject " + case["name"])
        else:
            expect(reply_accepted(message, case["reply_to"]), False, "agent_reject " + case["name"])
    for case in data["long"]:
        expect(run_long(case, data["folders"]), True, "long " + case["name"])
    for case in data["board"]:
        run_steps(Board(data["folders"]), case["steps"], "board " + case["name"], failures)
    for case in data["plugin"]:
        run_steps(Plugin(case.get("keeps_mode", False), case.get("threads", [])), case["steps"], "plugin " + case["name"], failures)
    for case in data["exits"]:
        expect(run_exit(case), case["expected"], "exits " + case["name"])
    expect({case["message"]["type"] for case in data["valid"] if case["to"] == "pc"}, set(FROM_CLIENT), "every client message has an example")
    return failures


def main():
    failures = run(strict_load((HERE / "tasks.json").read_text(encoding="utf-8")))
    for failure in failures:
        print("FAIL", failure)
    print("ok" if not failures else str(len(failures)) + " failures")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
