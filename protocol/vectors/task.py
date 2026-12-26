class Task:
    def __init__(self, name, msg, text, now):
        self.name = name
        self.agent = msg["agent"]
        self.thread = msg.get("thread")
        self.is_continuation = "thread" in msg
        self.folder = msg.get("folder")
        self.mode = msg.get("mode")
        self.title = msg.get("title")
        self.model = msg.get("model")
        self.text = text
        self.accepted = now
        self.deadline = now + msg["timeout"]
        self.state = "running"
        self.reason = None
        self.error = None
        self.note = None
        self.ended = None
        self.cause = None
        self.closing = None
        self.confirmed = False
        self.creates = 0
        self.links = {}
        self.owes_stop = False
        self.asked_at = None
        self.is_asking = False
        self.asks_again = False
        self.history_at = None
        self.last_chance = None
        self.answer = ""
        self.extra = {}
        self.feed = []
        self.keys = set()
        self.held = []

    @property
    def is_over(self):
        return self.ended is not None

    @property
    def is_running(self):
        return self.confirmed and not self.is_over and self.cause is None and self.closing is None

    def create_fields(self):
        if self.is_continuation:
            return {"thread": self.thread, "mode": self.mode}
        given = {"folder": self.folder, "mode": self.mode, "title": self.title, "model": self.model}
        return {key: value for key, value in given.items() if value is not None}

    def refuse(self, reason, now, note=None):
        self.state, self.reason, self.note, self.ended = "refused", reason, note, now

    def finish(self, state, now, answer="", extra=None, error=None, note=None):
        self.state, self.ended, self.answer = state, now, answer
        self.extra, self.error, self.note = extra or {}, error, note
        self.closing = None

    def take_entry(self, msg):
        if "history" not in msg and self.history_at is not None:
            self.held.append(msg)
        elif "history" not in msg or self.history_at is not None:
            self.show(msg)

    def show(self, msg):
        if msg["key"] in self.keys or msg["at"] < self.accepted:
            return
        self.keys.add(msg["key"])
        hidden = ("link", "thread", "key", "history", "send")
        self.feed.append({"seq": len(self.feed) + 1, **{key: value for key, value in msg.items() if key not in hidden}})

    def show_held(self, is_lost, now):
        if is_lost:
            self.feed.append({"seq": len(self.feed) + 1, "at": now, "kind": "notice", "text": "часть ленты потеряна"})
        for msg in self.held:
            self.show(msg)
        self.held = []
