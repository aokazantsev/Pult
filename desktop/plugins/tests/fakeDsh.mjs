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
  inboxes = new Map()
  jobsOf = new Map()
  presets = new Map()
  profile = { name: "desktop", installAnchor: "missing" }
  time = 1798193753500
  sessions = { get: (id) => this.live.get(id), list: () => [...this.live.values()] }
  logger = { warn: (text) => this.warnings.push(text) }
  subagents = {
    interruptByUser: (id) => this.calls.push(["interruptByUser", id]),
    prompt: async (request) => { this.calls.push(["subagentPrompt", request]) },
  }
  agents = {
    get: (id) => (this.live.has(id) ? this.#agent(id) : undefined),
    list: () => [...this.live.keys()].map((id) => this.#agent(id)),
  }
  jobs = {
    list: (id) => this.jobsOf.get(id) ?? [],
    kill: (job, id) => {
      this.calls.push(["kill", job, id])
      this.jobs.list(id).find((one) => one.id === job).status = "killed"
    },
  }
  permissionPresets = {
    current: (session) => this.presets.get(session.id) ?? "workspace-write",
    setPreset: ({ sessionId, preset }) => {
      if (!this.live.has(sessionId)) throw new RemoteError("gateway/bad-request")
      this.presets.set(sessionId, preset)
      this.calls.push(["preset", sessionId, preset])
    },
  }
  llm = { resolveCallConfig: async ({ provider, model }) => { if (`${provider}/${model}` !== "lab/lab") throw new Error("no model") } }
  sessionController = {
    prompt: async (request) => {
      if ((this.live.get(request.sessionId) ?? this.cold.get(request.sessionId))?.header.origin === "subagent") throw new RemoteError("session/agent-busy")
      this.calls.push(["prompt", request])
      if (this.isLive) this.inboxOf(request.sessionId).nextTurn.push({ id: randomUUID(), source: { kind: "user", rpcId: request.requestId }, content: request.content })
    },
    cancel: ({ sessionId }) => {
      if (!this.live.has(sessionId)) throw new RemoteError("session/not-found")
      this.calls.push(["cancel", sessionId])
      if (this.isLive && this.running.has(sessionId)) this.emit(this.live.get(sessionId), "turn/end", { turn: 1, reason: { kind: "aborted" } })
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
    return { profileContext: this.profile, subagents: this.subagents, agents: this.agents, jobs: this.jobs, permissionPresets: this.permissionPresets, llm: this.llm }[name]
  }

  lead() {
    this.isLive = true
    this.sessionController.create = async ({ cwd, sessionId }) => {
      this.calls.push(["create", sessionId, cwd])
      this.session(sessionId, { cwd })
      return { sessionId }
    }
    this.sessionController.resolveAgent = async (id) => {
      const session = this.cold.get(id) ?? this.live.get(id)
      if (!session) throw new RemoteError("session/not-found")
      this.cold.delete(id)
      this.live.set(id, session)
      return {}
    }
    return this
  }

  unload() {
    for (const [id, session] of this.live) this.cold.set(id, session)
    for (const state of [this.live, this.inboxes, this.jobsOf, this.running, this.listeners]) state.clear()
  }

  inboxOf(id) {
    if (!this.inboxes.has(id)) {
      const inbox = { nextTurn: [], nextStep: [], remove: (message) => { inbox.nextTurn = inbox.nextTurn.filter((one) => one.id !== message) } }
      this.inboxes.set(id, inbox)
    }
    return this.inboxes.get(id)
  }

  begin(session, message) {
    const inbox = this.inboxOf(session.id)
    inbox.nextTurn = inbox.nextTurn.filter((one) => one.id !== message.id && (!message.source.rpcId || one.source.rpcId !== message.source.rpcId))
    this.emit(session, "turn/start", { turn: 1 })
    this.emit(session, "user/message", message)
  }

  #agent(id) {
    return {
      id, status: this.running.has(id) ? "running" : "idle", session: this.live.get(id), inbox: this.inboxOf(id),
      model: { select: (model) => this.calls.push(["model", id, model]) },
    }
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
