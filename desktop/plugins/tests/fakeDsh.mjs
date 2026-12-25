import { randomUUID } from "node:crypto"
import { FakeSession } from "./fakeSession.mjs"
import { RemoteError } from "./remoteError.mjs"

export class FakeDsh {
  live = new Map()
  cold = new Map()
  running = new Set()
  listeners = new Map()
  cleanups = []
  warnings = []
  calls = []
  profile = { name: "desktop", installAnchor: "missing" }
  time = 1798193753500
  sessions = { get: (id) => this.live.get(id), list: () => [...this.live.values()] }
  logger = { warn: (text) => this.warnings.push(text) }
  subagents = {
    interruptByUser: (id) => this.calls.push(["interruptByUser", id]),
    prompt: async (request) => { this.calls.push(["subagentPrompt", request]) },
  }
  sessionController = {
    prompt: async (request) => {
      if ((this.live.get(request.sessionId) ?? this.cold.get(request.sessionId))?.header.origin === "subagent") throw new RemoteError("session/agent-busy")
      this.calls.push(["prompt", request])
    },
    cancel: ({ sessionId }) => {
      if (!this.live.has(sessionId)) throw new RemoteError("session/not-found")
      this.calls.push(["cancel", sessionId])
    },
    list: async () => ({ items: [...this.live.values(), ...this.cold.values()].map(({ id, header, title }) => ({
      sessionId: id, cwd: header.cwd, origin: header.origin, parentSessionId: header.parentSession,
      projections: title === undefined ? undefined : { values: { title } },
    })) }),
    page: async ({ address, maxMessages, beforeSeq }) => {
      this.calls.push(["page", address, beforeSeq])
      const session = this.live.get(address.sessionId ?? address.childSessionId) ?? this.cold.get(address.sessionId ?? address.childSessionId)
      const end = beforeSeq ?? session.seq
      const start = Math.max(0, end - (this.pageSize ?? maxMessages))
      return { records: session.events.slice(start, end).map((event) => ({ type: "event", event })), hasMore: start > 0 }
    },
  }

  get(name) {
    return { profileContext: this.profile, subagents: this.subagents, agents: { get: (id) => (this.running.has(id) ? { status: "running" } : undefined) } }[name]
  }

  on(name, listener) {
    this.listeners.set(name, listener)
  }

  effect(start) {
    this.cleanups.push(start())
  }

  dispose() {
    this.listeners.clear()
    for (const cleanup of this.cleanups) cleanup()
  }

  session(id = "session-1", header) {
    const session = new FakeSession(id, header)
    this.live.set(id, session)
    return session
  }

  put(session, type, data, time = this.time) {
    const event = { type, seq: session.seq, time, data }
    session.events.push(event)
    return event
  }

  emit(session, type, data, time) {
    if (type === "turn/start") this.running.add(session.id)
    const event = this.put(session, type, data, time)
    this.listeners.get("session/event")?.(session, event)
    if (type === "turn/end") this.running.delete(session.id)
    return event
  }

  say(session, text, source = { kind: "user", rpcId: randomUUID() }) {
    const id = randomUUID()
    this.emit(session, "user/message", { role: "user", id, source, content: [{ type: "text", text }] })
    return id
  }

  request(name, request) {
    const window = Promise.withResolvers()
    window.promise.catch(() => {})
    const shown = { request, settled: false, dismissed: false, answer: window.resolve, fail: window.reject }
    const next = () => {
      shown.shown = true
      request.signal?.addEventListener("abort", () => {
        shown.dismissed = true
        window.reject(request.signal.reason)
      })
      return window.promise
    }
    const listener = this.listeners.get(name)
    shown.result = listener ? listener(request, next) : next()
    shown.result.then(() => { shown.settled = true }, () => { shown.settled = true })
    return shown
  }
}
