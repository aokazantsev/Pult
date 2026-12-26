export const taggedError = (tag) => Object.assign(new Error(tag), { _tag: tag })

export class FakeOpenCode {
  sessions = new Map()
  subscribers = new Set()
  calls = []
  time = 1798193753500
  #events = 0
  #messages = 0

  add(id, { directory = "D:\\work\\demo", working = false, context = [], permissions = [], forms = [], ...session } = {}) {
    const time = { created: this.time, updated: this.time, ...(working ? { busy: Date.now() } : { busy: 1, idle: 2 }) }
    this.sessions.set(id, { session: { id, title: "New session", location: { directory }, time, ...session }, context, permissions, forms })
    return id
  }

  of(id) {
    const found = this.sessions.get(id)
    if (!found) throw taggedError("SessionNotFoundError")
    return found
  }

  emit(type, data, created = this.time, id = `evt_${++this.#events}`) {
    for (const { push, types } of this.subscribers) if (!types || types.includes(type)) push({ id, created, type, data })
    return id
  }

  message(sessionID, message) {
    const id = `msg_${++this.#messages}`
    this.of(sessionID).context.push({ id, time: { created: this.time }, ...message })
    return id
  }

  begin(sessionID, message) {
    this.of(sessionID).session.time.busy = Date.now()
    this.emit("session.execution.started", { sessionID })
    return this.deliver(sessionID, message)
  }

  deliver(sessionID, { id = `msg_${++this.#messages}`, ...message }) {
    this.of(sessionID).context.push({ id, time: { created: Date.now() }, ...message })
    this.emit("session.inbox.delivered", { sessionID, inboxID: id })
    return id
  }

  finish(sessionID, outcome = "succeeded", error) {
    const { session, context } = this.of(sessionID)
    session.time.idle = Date.now()
    context.push({ id: `msg_${++this.#messages}`, type: "idle", time: { created: Date.now() }, outcome, error })
    this.emit(`session.execution.${outcome}`, { sessionID, error })
  }

  runInBackground(sessionID, metadata) {
    const id = `toolu_${++this.#messages}`
    const time = { created: Date.now(), ran: Date.now(), completed: Date.now() }
    const state = { status: "completed", input: {}, content: [], metadata: { status: "running", ...metadata } }
    this.message(sessionID, { type: "assistant", time, content: [{ type: "tool", id, name: "shell", state, time }] })
    this.emit("session.tool.success", { sessionID, id, content: [] })
  }

  say(sessionID, text, extra) {
    const inboxID = this.message(sessionID, { type: "user", text, ...extra })
    this.emit("session.inbox.delivered", { sessionID, inboxID })
    return inboxID
  }

  answer(sessionID, text) {
    const assistantMessageID = this.message(sessionID, { type: "assistant", time: { created: this.time, completed: this.time }, content: [{ type: "text", text }] })
    this.emit("session.step.started", { sessionID, assistantMessageID, started: this.time })
    this.emit("session.text.ended", { sessionID, assistantMessageID, ordinal: 0, text })
    return `${assistantMessageID}:0`
  }

  call(sessionID, id, name, input) {
    this.emit("session.tool.input.started", { sessionID, id, name })
    this.emit("session.tool.called", { sessionID, id, input })
  }

  askPermission(sessionID, id, extra) {
    const request = { id, sessionID, action: "shell", resources: ["echo one"], ...extra }
    this.of(sessionID).permissions.push(request)
    this.emit("permission.asked", request)
  }

  replyPermission(sessionID, id, reply) {
    const { permissions } = this.of(sessionID)
    const index = permissions.findIndex((request) => request.id === id)
    if (index < 0) throw new Error(`Permission request not found: ${id}`)
    permissions.splice(index, 1)
    this.emit("permission.replied", { sessionID, requestID: id, reply })
  }

  askForm(sessionID, id, fields) {
    const form = { id, sessionID, fields }
    this.of(sessionID).forms.push(form)
    this.emit("form.created", { form })
  }

  replyForm(sessionID, id, answer) {
    const { forms } = this.of(sessionID)
    const index = forms.findIndex((form) => form.id === id)
    if (index < 0) throw taggedError("Form.AlreadySettledError")
    forms.splice(index, 1)
    this.emit("form.replied", { id, sessionID, answer })
  }

  breakStreams(error) {
    for (const { stop } of this.subscribers) stop(error)
  }

  context(directory = "D:\\work\\demo") {
    return {
      app: { name: "cli", version: "2.6.7" },
      location: { directory },
      event: { subscribe: (options) => this.#subscribe(options) },
      permission: {
        list: async ({ sessionID }) => [...this.of(sessionID).permissions],
        reply: async ({ sessionID, requestID, ...reply }) => {
          this.replyPermission(sessionID, requestID, reply.decision)
          this.calls.push(["permission", requestID, reply])
        },
      },
      model: { list: async () => ({ data: [{ providerID: "lab", id: "lab" }] }) },
      session: {
        create: async ({ id, title, location: { directory: folder }, model, ...rest }) => {
          this.calls.push(["create", id, { folder, title, model, ...rest }])
          return this.of(this.add(id, { directory: folder, title })).session
        },
        get: async ({ sessionID }) => structuredClone(this.of(sessionID).session),
        list: async ({ directory: only }) => ({ data: [...this.sessions.values()].map(({ session }) => session).filter((session) => !only || session.location.directory === only) }),
        context: async ({ sessionID }) => structuredClone(this.of(sessionID).context),
        prompt: async ({ sessionID, ...prompt }) => {
          this.of(sessionID)
          this.calls.push(["prompt", sessionID, prompt])
          if (prompt.id) return { id: prompt.id }
          return { id: this.say(sessionID, prompt.text) }
        },
        interrupt: async ({ sessionID }) => {
          this.calls.push(["interrupt", sessionID])
          const { busy, idle = 0 } = this.of(sessionID).session.time
          if (this.isLive && busy > idle) this.finish(sessionID, "interrupted")
          return { interrupted: false }
        },
        form: {
          cancel: async ({ formID }) => { this.calls.push(["cancel", formID]) },
          list: async ({ sessionID }) => [...this.of(sessionID).forms],
          reply: async ({ sessionID, formID, answer }) => {
            this.replyForm(sessionID, formID, answer)
            this.calls.push(["form", formID, answer])
          },
        },
      },
    }
  }

  async *#subscribe({ types, signal }) {
    const queue = []
    let wake = () => {}
    let ended = false
    let problem
    const subscriber = {
      types,
      push: (event) => { queue.push(event); wake() },
      stop: (error) => { ended = true; problem = error; wake() },
    }
    signal.addEventListener("abort", () => subscriber.stop())
    this.subscribers.add(subscriber)
    try {
      while (!ended) {
        if (queue.length) yield queue.shift()
        else await new Promise((resolve) => { wake = resolve })
      }
      if (problem) throw problem
    } finally {
      this.subscribers.delete(subscriber)
    }
  }
}
