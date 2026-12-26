from task_forms import command_verdict


class PluginTask:
    def __init__(self, name, thread, mode):
        self.name = name
        self.thread = thread
        self.mode = mode
        self.end = None
        self.is_taken = False
        self.background = set()
        self.returning = set()
        self.is_turn_over = False
        self.text = ""
        self.error = {}

    def finish(self, end, **error):
        self.end = self.end or end
        self.error = self.error or error


class Plugin:
    def __init__(self, keeps_mode, prepared=()):
        self.keeps_mode = keeps_mode
        self.tasks = {}
        self.stopped = set()
        self.threads = set(prepared)
        self.full = set()
        self.turns = {}
        self.did = []

    def step(self, event):
        self.did = []
        name, value = next(iter(event.items()))
        reply = getattr(self, "on_" + name)(value)
        result = {"did": self.did}
        if reply is not None:
            result["reply"] = reply
        return result

    def on_command(self, msg):
        error = command_verdict({"id": "x", **msg})
        return {"error": error} if error else getattr(self, "run_" + msg["type"])(msg)

    def run_create(self, msg):
        name = msg["task"]
        if name in self.tasks:
            return {"thread": self.tasks[name].thread}
        thread = msg.get("thread", "ses_" + name)
        if "thread" in msg:
            if thread not in self.threads:
                return {"error": "gone"}
            waiting = [task for task in self.tasks.values() if task.thread == thread and not task.is_taken and not task.end]
            if thread in self.turns or waiting:
                return {"error": "busy"}
        elif thread not in self.threads:
            self.threads.add(thread)
            self.did.append("create thread")
        self.tasks[name] = PluginTask(name, thread, msg["mode"])
        if self.keeps_mode:
            self.did.append("set mode " + msg["mode"])
            (self.full.add if msg["mode"] == "full" else self.full.discard)(thread)
        self.did.append("prompt")
        return {"thread": thread}

    def run_result(self, msg):
        task = self.tasks.get(msg["task"])
        if not task:
            return {"error": "gone"}
        if not task.end:
            return {"state": "working"}
        self.restore(task)
        return {"state": task.end, "text": [task.text] if task.text else [], **task.error}

    def run_stop(self, msg):
        task = self.tasks.get(msg["task"])
        if not task:
            return {"error": "gone"}
        self.stopped.add(task.name)
        if self.turns.get(task.thread) == task.name:
            self.did.append("interrupt")
            del self.turns[task.thread]
        if task.background:
            self.did.append("stop background")
        task.finish("stopped")
        self.restore(task)
        return {}

    def restore(self, task):
        newer = [one for one in self.tasks.values() if one.thread == task.thread and not one.end]
        if task.thread in self.full and not newer:
            self.full.discard(task.thread)
            self.did.append("set mode ask")

    def on_turn(self, turn):
        thread, by = turn["thread"], turn["by"]
        task = self.tasks.get(turn.get("task"))
        if task and task.name in self.stopped:
            self.did.append("interrupt")
            return
        self.turns[thread] = task.name if task else by
        if task:
            task.is_taken = True
            task.is_turn_over = False
            task.returning.discard(turn.get("work"))

    def on_text(self, said):
        task = self.tasks.get(self.turns.get(said["thread"]))
        if task and not task.end:
            task.text = said["text"]

    def on_turn_end(self, turn):
        task = self.tasks.get(self.turns.pop(turn["thread"], None))
        if not task or task.end:
            return
        if turn["outcome"] == "error":
            task.finish("error", **{key: turn[key] for key in ("turn_error", "turn_message") if key in turn})
        elif turn["outcome"] == "aborted":
            task.finish("stopped")
        else:
            task.is_turn_over = True
        self.settle(task)

    def settle(self, task):
        if task.is_turn_over and not task.background and not task.returning:
            task.finish("done")
        if task.end:
            self.restore(task)

    def on_background(self, work):
        task = self.tasks[work["task"]]
        if work["state"] == "started":
            task.background.add(work["work"])
            return
        task.background.discard(work["work"])
        task.returning.discard(work["work"])
        if work["state"] == "returned":
            task.returning.add(work["work"])
        self.settle(task)

    def on_ask(self, ask):
        root = ask.get("parent", ask["thread"])
        active = any(task.thread == root and task.mode == "full" and not task.end for task in self.tasks.values())
        answers = {"permission": "allow once", "choice": "say nobody is here"}
        self.did.append(answers[ask["kind"]] if active else "request")

    def on_agent_restart(self, _):
        self.stopped = set()
        self.turns = {}
        for task in self.tasks.values():
            if not task.end:
                task.finish("error", turn_error="lost")
            task.background = set()
            self.restore(task)
