import json
import ntpath

from agent import LINE_BYTES, STRING, same_folder
from messages import MESSAGE_BYTES, size
from task import Task
from task_forms import pair_verdict, reply_accepted

ABSENCE = 60
RESULT_WAIT = 10
HISTORY_WAIT = 30
PARTS_KEEP = 600
PART_SETS = 8
BOARD_KEEP = 7 * 24 * 3600
REFUSALS = {"gone": "thread", "busy": "busy", "unsupported": "unsupported", "model": "model"}


def pieces(value, limit=STRING):
    return [value[start:start + limit] for start in range(0, len(value), limit)]


def answer_parts(value):
    parts, start = [], 0
    while start < len(value) or not parts:
        length = len(value) - start
        while size(value[start:start + length]) > MESSAGE_BYTES - 1000:
            length = length * 9 // 10
        parts.append(value[start:start + length])
        start += max(length, 1)
    return parts


class Board:
    def __init__(self, folders, now=1000):
        self.now = now
        self.folders = folders
        self.tasks = {}
        self.parts = {}
        self.links = {}
        self.threads = {}
        self.requests = {}
        self.absent_since = {}
        self.named = set()
        self.to_client = []
        self.to_agent = []

    def step(self, event):
        self.to_client, self.to_agent = [], []
        name, value = next(iter(event.items()))
        getattr(self, "on_" + name)(value)
        return {"client": self.to_client, "agent": self.to_agent}

    def say(self, kind, task, **fields):
        self.to_client.append({"type": kind, "task": task, **{key: value for key, value in fields.items() if value is not None}})

    def order(self, task, kind, link=None, **fields):
        link = link or self.link_for(task)
        task.links[kind] = link
        named = {"task": task.name} if kind != "history" else {}
        self.to_agent.append({"to": link, "type": kind, **named, **{key: value for key, value in fields.items() if value is not None}})

    def able(self, agent):
        return [name for name, link in self.links.items() if link["agent"] == agent and "create" in link["can"]]

    def link_for(self, task):
        able = self.able(task.agent)
        holder = self.threads.get((task.agent, task.thread), {}).get("link")
        if holder in able:
            return holder
        own = [name for name in able if same_folder(self.links[name].get("folder", ""), task.folder or "")]
        return (own or able)[0]

    def on_from_client(self, msg):
        verdict = pair_verdict(msg, "pc")
        if not verdict["accepted"]:
            if verdict["answer"]:
                self.say("task_refused", msg["task"], reason="invalid")
            return
        name, kind = msg["task"], msg["type"]
        if kind == "task_part":
            self.take_part(msg)
        elif kind == "task" and name not in self.tasks:
            self.take_task(msg)
        elif name not in self.tasks:
            self.say("task_state", name, state="unknown")
        else:
            self.answer(self.tasks[name], msg)

    def take_part(self, msg):
        if msg["task"] in self.tasks:
            return
        kept = self.parts.pop(msg["task"], {"texts": {}})
        kept["texts"][msg["part"]] = msg["text"]
        kept["at"] = self.now
        self.parts[msg["task"]] = kept
        while len(self.parts) > PART_SETS:
            del self.parts[next(iter(self.parts))]

    def take_task(self, msg):
        name = msg["task"]
        texts = self.parts.get(name, {"texts": {}})["texts"]
        if any(number not in texts for number in range(1, msg["parts"] + 1)):
            self.say("task_refused", name, reason="parts")
            return
        self.parts.pop(name)
        task = Task(name, msg, "".join(texts[number] for number in range(1, msg["parts"] + 1)), self.now)
        reason = self.problem(task)
        self.tasks[name] = task
        if reason:
            task.refuse(reason, self.now)
        else:
            self.create(task)
        self.report(task)

    def problem(self, task):
        if task.thread:
            earlier = [one for one in self.tasks.values() if one.agent == task.agent and one.thread == task.thread and one.state != "refused"]
            if not earlier:
                return "thread"
            last = earlier[-1]
            task.folder, task.mode = last.folder, last.mode
            if not last.is_over or last.owes_stop or self.threads.get((task.agent, task.thread), {}).get("status") == "working":
                return "busy"
        if not (ntpath.splitdrive(task.folder)[0] and ntpath.isabs(task.folder)) or not any(same_folder(task.folder, one) for one in self.folders):
            return "folder"
        line = {"type": "create", "id": "x" * 22, "task": task.name, **task.create_fields(), "text": pieces(task.text)}
        if len(json.dumps(line, ensure_ascii=False, separators=(",", ":")).encode("utf-8")) + 1 > LINE_BYTES:
            return "too_large"
        if not self.able(task.agent):
            return "unsupported" if any(link["agent"] == task.agent for link in self.links.values()) else "no_agent"
        return None

    def create(self, task):
        task.creates += 1
        self.order(task, "create", **task.create_fields(), text=pieces(task.text))

    def answer(self, task, msg):
        kind = msg["type"]
        if kind == "stop_task" and not task.is_over:
            self.end_by(task, "stopped")
        if task.state not in ("done", "failed", "timeout", "stopped") or kind not in ("get_task_result", "get_task_events"):
            self.report(task)
        elif kind == "get_task_events":
            self.say_events(task, msg["after"])
        else:
            self.say_result(task, msg["part"])

    def say_result(self, task, number):
        parts = answer_parts(task.answer)
        if number > len(parts):
            self.say("task_refused", task.name, reason="invalid")
        else:
            self.say("task_result", task.name, part=number, parts=len(parts), text=parts[number - 1], **(task.extra if number == 1 else {}))

    def say_events(self, task, after):
        entries, rest = [], task.feed[after:]
        while rest and size(entries + rest[:1]) < MESSAGE_BYTES - 1000:
            entries.append(rest.pop(0))
        self.say("task_events", task.name, after=after, entries=entries, more=bool(rest))

    def report(self, task):
        if task.state == "refused":
            self.say("task_refused", task.name, reason=task.reason, message=task.note)
            return
        waiting = task.cause is None and not task.is_over and any(self.is_under(task, thread) for thread in self.requests.values())
        state = task.state if task.is_over else "waiting" if waiting else "working"
        self.say("task_state", task.name, state=state, elapsed=(task.ended if task.is_over else self.now) - task.accepted, thread=task.thread, error=task.error, message=task.note)

    def is_under(self, task, key):
        while key in self.threads:
            if key == (task.agent, task.thread):
                return True
            key = (key[0], self.threads[key].get("parent"))
        return False

    def end_by(self, task, cause):
        if task.cause is None and task.closing is None:
            task.cause = cause
            if self.able(task.agent):
                self.stop(task)
                self.ask_result(task)
                task.last_chance = self.now + RESULT_WAIT
            else:
                task.owes_stop = True
                self.finish(task, cause)

    def stop(self, task, link=None):
        task.owes_stop = True
        self.order(task, "stop", link, thread=task.thread)

    def ask_result(self, task):
        task.asked_at = self.now
        task.is_asking = True
        task.asks_again = False
        self.order(task, "result", thread=task.thread)

    def ask_history(self, task):
        task.history_at = self.now
        self.order(task, "history", thread=task.thread, since=task.accepted)

    def finish(self, task, state, **fields):
        task.finish(state, self.now, **fields)

    def close(self, task, state, **fields):
        if task.history_at is None:
            self.finish(task, state, **fields)
        else:
            task.closing = (state, fields)

    def on_reply(self, reply):
        kind = reply["to"]
        task = self.tasks[reply["task"]]
        body = {key: value for key, value in reply.items() if key not in ("to", "task")}
        if reply_accepted({"id": "x", **body}, kind):
            getattr(self, "reply_" + kind)(task, body)

    def reply_create(self, task, body):
        error = body.get("error")
        if task.is_over or task.confirmed:
            if error and task.creates == 1:
                task.owes_stop = False
            return
        if error and task.creates == 1:
            task.owes_stop = False
            if task.cause:
                self.finish(task, task.cause)
            else:
                task.refuse(REFUSALS.get(error, "create_failed"), self.now, (body.get("message") or "")[:1000] or None)
        elif error:
            self.finish(task, task.cause or "failed", error=None if task.cause else "agent_lost", note=None if task.cause else (body.get("message") or "")[:1000] or None)
            self.stop(task)
        else:
            task.confirmed = True
            task.thread = body["thread"]
            self.ask_history(task)
            if not task.cause:
                self.ask_result(task)

    def reply_result(self, task, body):
        if task.is_over or task.closing:
            return
        error, state = body.get("error"), body.get("state")
        task.asked_at = self.now
        task.is_asking = False
        if error == "gone" or (error and task.cause):
            self.close(task, task.cause or "failed", error=None if task.cause else "gone")
        elif error or state == "working":
            if not task.cause and task.asks_again:
                self.ask_result(task)
        else:
            extra = {key: body[key] for key in ("tokens", "model", "truncated") if key in body}
            own = {"done": "done", "error": "failed", "stopped": "stopped"}[state]
            failed = own == "failed" and not task.cause
            self.close(task, task.cause or own, answer="".join(body["text"]), extra=extra,
                       error=(body.get("turn_error") or "error")[:64] if failed else None, note=(body.get("turn_message") or "")[:1000] or None if failed else None)
            if own != "done" and not task.cause:
                self.stop(task)

    def reply_stop(self, task, body):
        if body.get("error") in (None, "gone"):
            task.owes_stop = False

    def reply_history(self, task, body):
        self.history_over(task, "error" in body and body["error"] != "gone")

    def history_over(self, task, is_lost):
        if task.history_at is None:
            return
        task.history_at = None
        task.show_held(is_lost, self.now)
        if task.closing:
            state, fields = task.closing
            self.finish(task, state, **fields)

    def on_connect(self, link):
        name, agent = link["link"], link["agent"]
        was_absent = not self.able(agent)
        self.links[name] = link
        if "create" not in link["can"]:
            return
        for task in self.tasks.values():
            if task.agent == agent and task.owes_stop and task.is_over:
                self.stop(task, name)
        if was_absent:
            self.absent_since.pop(agent, None)
            self.resume(agent, lambda task: True)

    def resume(self, agent, test):
        for task in self.tasks.values():
            if task.agent != agent or task.is_over or not test(task):
                continue
            if task.cause:
                self.stop(task)
                self.ask_result(task)
            elif not task.confirmed:
                self.create(task)
            else:
                self.ask_history(task)
                if not task.closing:
                    self.ask_result(task)

    def on_disconnect(self, name):
        agent = self.links.pop(name)["agent"]
        for thread in self.threads.values():
            if thread["link"] == name and thread["status"] == "working":
                thread["status"] = "unknown"
        self.requests = {key: thread for key, thread in self.requests.items() if self.threads[thread]["link"] != name}
        if self.able(agent):
            self.resume(agent, lambda task: name in task.links.values())
            return
        self.absent_since.setdefault(agent, self.now)
        for task in self.tasks.values():
            if task.agent == agent and not task.is_over:
                self.drop_link(task)

    def drop_link(self, task):
        task.history_at = None
        task.held = []
        if task.closing:
            state, fields = task.closing
            self.finish(task, state, **fields)
        elif task.cause:
            self.finish(task, task.cause)

    def on_restart(self, _):
        self.parts = {}
        self.threads = {}
        self.requests = {}
        self.links = {}
        self.absent_since = {}
        for task in self.tasks.values():
            if not task.is_over:
                self.absent_since[task.agent] = self.now
                self.drop_link(task)

    def on_new_pair(self, _):
        pass

    def on_thread(self, msg):
        key = (self.links[msg["link"]]["agent"], msg["thread"])
        self.threads[key] = {"link": msg["link"], "status": msg["status"], "parent": msg.get("parent")}
        self.named.add((msg["link"], msg["thread"]))
        if msg["status"] == "working":
            return
        for task in self.tasks.values():
            if (task.agent, task.thread) == key and task.is_running:
                if task.is_asking and self.now < task.asked_at + RESULT_WAIT:
                    task.asks_again = True
                else:
                    self.ask_result(task)

    def on_request(self, msg):
        if (msg["link"], msg["thread"]) not in self.named:
            return
        self.requests[msg["request"]] = (self.links[msg["link"]]["agent"], msg["thread"])

    def on_request_closed(self, msg):
        self.requests.pop(msg["request"], None)

    def on_entry(self, msg):
        if (msg["link"], msg["thread"]) not in self.named:
            return
        agent = self.links[msg["link"]]["agent"]
        for task in self.tasks.values():
            if (task.agent, task.thread) == (agent, msg["thread"]) and task.confirmed and not task.is_over:
                task.take_entry(msg)

    def on_seconds(self, count):
        for _ in range(count):
            self.now += 1
            self.tick()

    def tick(self):
        self.parts = {name: kept for name, kept in self.parts.items() if self.now < kept["at"] + PARTS_KEEP}
        self.tasks = {name: task for name, task in self.tasks.items() if not task.is_over or self.now < task.ended + BOARD_KEEP}
        for task in self.tasks.values():
            if not task.is_over:
                self.tick_task(task)

    def tick_task(self, task):
        if task.history_at is not None and self.now >= task.history_at + HISTORY_WAIT:
            self.history_over(task, True)
            if task.is_over:
                return
        if task.closing:
            return
        absent = self.absent_since.get(task.agent)
        if task.cause:
            if self.now >= task.last_chance:
                self.close(task, task.cause)
        elif self.now >= task.deadline:
            self.end_by(task, "timeout")
        elif absent is not None:
            if self.now >= absent + ABSENCE:
                task.owes_stop = True
                self.finish(task, "failed", error="agent_lost")
        elif task.is_running and self.now >= task.asked_at + RESULT_WAIT:
            self.ask_result(task)
