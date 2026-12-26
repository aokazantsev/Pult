import { appendFileSync, renameSync, statSync } from "node:fs"
import { basename, dirname, join } from "node:path"
import { setTimeout as pause } from "node:timers/promises"
import { fileURLToPath } from "node:url"
import { Channel, dataFolder } from "./channel.mjs"
import { cut, describe, isBlank, keyOf } from "./protocol.mjs"
import { Refusal } from "./refusal.mjs"

const LOG_FILE = "opencode-log.txt"
const LOG_BYTES = 256 * 1024
const LIST_LIMIT = 1000
const SEEN_EVENTS = 1000
const FOLDERS = 50
const MAX_QUESTIONS = 4
const MAX_OPTIONS = 8
const QUESTION_LENGTH = 4000
const OPTION_LENGTH = 1000
const SUMMARY_LENGTH = 1000
const ATTACHMENT = "вложение не показано"
const COMPACTED = "Контекст сжат"
const CHILD_TASK = "You are a subagent spawned by another session."
const PERMISSION_GONE = "Permission request not found"
const SUMMARY_FIELDS = ["description", "command", "filePath", "path", "pattern", "query", "url"]
const GONE = ["SessionNotFoundError", "Form.NotFoundError", "Form.AlreadySettledError"]
const REFUSED = ["SchemaError", "Form.InvalidAnswerError"]
const NEEDED = ["list", "get", "context"]

export const TIMES = { commandMs: 1000, restartMs: 5000 }

const shared = globalThis[Symbol.for("pult.opencode/1")] ??= { sent: new Map(), running: new Set() }

const oneLine = (text) => cut(text.replace(/\s+/g, " ").trim(), SUMMARY_LENGTH)

const summaryOf = (tool, input) => {
  const field = SUMMARY_FIELDS.find((key) => typeof input?.[key] === "string" && !isBlank(input[key]))
  return field ? oneLine(input[field]) : tool
}

const entry = (key, time, fields) => ({ key: keyOf(key), at: Math.floor(time / 1000), ...fields })

const textEntries = (message, ordinal, text, time) => (isBlank(text) ? [] : [entry(`${message}:${ordinal}`, time, { kind: "assistant", text })])

const callEntry = (id, tool, input, time) => entry(`call:${id}`, time, { kind: "tool_call", call: keyOf(id), tool, summary: summaryOf(tool, input), input })

const resultEntry = (id, { content = [], error }, time) => entry(`result:${id}`, time, {
  kind: "tool_result", call: keyOf(id), error: Boolean(error),
  output: error ? String(error.message ?? error.type) : content.map((part) => (part.type === "text" ? part.text : ATTACHMENT)).join("\n"),
})

const errorEntries = (error, time) => (isBlank(error?.message ?? "") ? [] : [entry(`error:${time}`, time, { kind: "notice", text: error.message })])

const userEntries = ({ id, text = "", files = [], time }, isChild) => {
  const own = isChild && text.startsWith(CHILD_TASK) ? { kind: "notice", text: text.slice(CHILD_TASK.length).trim() } : { kind: "user", text, send: shared.sent.get(id) }
  return [
    ...(isBlank(own.text) ? [] : [entry(id, time.created, own)]),
    ...files.map((_, index) => entry(`${id}:file:${index}`, time.created, { kind: "notice", text: ATTACHMENT })),
  ]
}

const partEntries = ({ id, name, state, time }) => [
  ...(time.ran ? [callEntry(id, name, state.input, time.ran)] : []),
  ...(time.completed ? [resultEntry(id, state, time.completed)] : []),
]

const assistantEntries = ({ id, content, time }, ended) => {
  let ordinal = 0
  return content.flatMap((part, index) => {
    if (part.type === "tool") return partEntries(part)
    if (part.type !== "text") return []
    const number = ordinal++
    const isEnded = time.completed || index < content.length - 1 || number < ended
    return isEnded ? textEntries(id, number, part.text, time.created) : []
  })
}

const entriesOf = (message, thread) => {
  if (message.type === "user") return userEntries(message, Boolean(thread.parent))
  if (message.type === "assistant") return assistantEntries(message, thread.step?.id === message.id ? thread.step.ended : 0)
  if (message.type === "compaction") return message.status === "completed" ? [entry(message.id, message.time.created, { kind: "notice", text: COMPACTED })] : []
  return message.type === "idle" && message.outcome === "failed" ? errorEntries(message.error, message.time.created) : []
}

const isChoice = ({ fields = [] }) => fields.length >= 1 && fields.length <= MAX_QUESTIONS && fields.every(({ type, options, when }) =>
  ["string", "multiselect"].includes(type) && options?.length >= 1 && options.length <= MAX_OPTIONS && !when)

const questionOf = ({ key, title, description, type, options, custom }, index) => ({
  id: `q${index}`,
  header: description && title ? cut(title, OPTION_LENGTH) : undefined,
  question: cut(description || title || key, QUESTION_LENGTH),
  multi: type === "multiselect",
  other: custom === true,
  options: options.map(({ label, value, description: note }, number) => ({
    id: `o${number}`, label: cut(label || value, OPTION_LENGTH), description: note ? cut(note, OPTION_LENGTH) : undefined,
  })),
})

const answerTo = (field, index, answers) => {
  const own = answers.filter((answer) => answer.question === `q${index}`)
  const { multi, other, options } = questionOf(field, index)
  if (own.length !== 1) throw new Refusal("failed", "answer every question once")
  const { selected, other: text } = own[0]
  const values = options.flatMap(({ id }, number) => (selected.includes(id) ? [field.options[number].value] : []))
  if (values.length !== selected.length) throw new Refusal("failed", "unknown or repeated option")
  if (text !== undefined && (!other || isBlank(text))) throw new Refusal("failed", "own text is not accepted")
  const all = text === undefined ? values : [...values, text]
  if (all.length === 0 || (all.length > 1 && !multi)) throw new Refusal("failed", "wrong number of options")
  return [field.key, multi ? all : all[0]]
}

const refusalOf = (error) => {
  if (GONE.includes(error?._tag) || (error instanceof Error && error.message.startsWith(PERMISSION_GONE))) return new Refusal("gone")
  return REFUSED.includes(error?._tag) ? new Refusal("failed", error._tag) : error
}

const refused = async (action) => {
  try {
    return await action()
  } catch (error) {
    throw refusalOf(error)
  }
}

const tracked = (action) => (command, link) => {
  const running = action(command, link)
  const settled = running.then(() => {}, () => {})
  shared.running.add(settled)
  void settled.then(() => shared.running.delete(settled))
  return running
}

export class OpenCodeAgent {
  id = "opencode"
  name = "OpenCode"
  pluginVersion = basename(dirname(fileURLToPath(import.meta.url)))
  #ctx
  #log
  #data
  #limits
  #times
  #born
  #channel = null
  #stop = new AbortController()
  #loads = new Map()
  #threads = new Map()
  #named = new Map()
  #asks = new Map()
  #seen = new Set()

  constructor(ctx, log, data, limits, times = TIMES, born = Date.now() - process.uptime() * 1000) {
    this.#ctx = ctx
    this.#log = log
    this.#data = data
    this.#limits = limits
    this.#times = times
    this.#born = born
    const missing = NEEDED.filter((method) => typeof ctx.session?.[method] !== "function")
    if (typeof ctx.event?.subscribe !== "function") missing.push("subscribe")
    if (missing.length) throw new Refusal("unsupported", missing.join())
    this.version = String(ctx.app?.version ?? "unknown")
    this.folder = ctx.location.directory
    const has = (method) => typeof ctx.session[method] === "function"
    this.can = [...(has("prompt") ? ["send"] : []), ...(has("interrupt") ? ["interrupt"] : [])]
    this.commands = {
      answer: tracked((command) => this.#answer(command)),
      ...(has("prompt") && { send: tracked((command) => this.#send(command)) }),
      ...(has("interrupt") && { interrupt: tracked((command) => this.#interrupt(command)) }),
      history: (command, link) => this.#history(command, link),
      folders: () => this.#folders(),
    }
  }

  async run() {
    const { signal } = this.#stop
    while (!signal.aborted) {
      try {
        await this.#follow(signal)
        if (!signal.aborted) this.#log("events are over")
      } catch (error) {
        if (!signal.aborted) this.#log(`events are lost, ${describe(error)}`)
      }
      this.#channel?.close()
      for (const state of [this.#loads, this.#threads, this.#named, this.#asks]) state.clear()
      await pause(this.#times.restartMs, undefined, { signal, ref: false }).catch(() => {})
    }
  }

  close() {
    this.#stop.abort()
    this.#channel?.close()
  }

  snapshot() {
    this.#named.clear()
    const asking = new Set([...this.#asks.values()].map((ask) => ask.thread))
    for (const thread of this.#threads.values()) if (thread.status === "working" || asking.has(thread)) this.#name(thread)
    for (const [request, { thread, fields }] of this.#asks) this.#channel.send({ type: "request", thread: thread.id, request, ...fields })
  }

  async #follow(stop) {
    const own = new AbortController()
    try {
      await this.#read(AbortSignal.any([stop, own.signal]))
    } finally {
      own.abort()
    }
  }

  async #read(signal) {
    const events = this.#ctx.event.subscribe({ types: Object.keys(this.#handlers), signal })[Symbol.asyncIterator]()
    const ahead = () => {
      const next = events.next()
      next.catch(() => {})
      return next
    }
    let next = ahead()
    await this.#seed()
    if (signal.aborted) return
    this.#channel = new Channel(this, this.#log, this.#data, this.#limits)
    this.#channel.open()
    for (let event = await next; !event.done && !signal.aborted; event = await next) {
      next = ahead()
      if (this.#isRepeated(event.value)) continue
      await this.#commandsSettled()
      try {
        await this.#onEvent(event.value)
      } catch (error) {
        this.#log(`${event.value.type} is skipped, ${describe(error)}`)
      }
    }
  }

  #isRepeated({ id }) {
    if (this.#seen.has(id)) return true
    this.#seen.add(id)
    if (this.#seen.size > SEEN_EVENTS) this.#seen.delete(this.#seen.values().next().value)
    return false
  }

  async #commandsSettled() {
    const running = [...shared.running]
    if (!running.length) return
    const timer = new AbortController()
    await Promise.race([Promise.all(running), pause(this.#times.commandMs, undefined, { signal: timer.signal, ref: false }).catch(() => {})])
    timer.abort()
    for (const command of running) shared.running.delete(command)
    await pause(0)
  }

  async #seed() {
    const { data } = await this.#ctx.session.list({ directory: this.folder, limit: LIST_LIMIT })
    for (const session of data) {
      if (!this.#isWorking(session)) continue
      const thread = await this.#load(session.id)
      if (!thread) continue
      for (const request of await this.#ctx.permission?.list?.({ sessionID: thread.id }) ?? []) await this.#permission(thread, request)
      for (const form of await this.#ctx.session.form?.list?.({ sessionID: thread.id }) ?? []) this.#form(thread, form)
    }
  }

  #isWorking({ time: { busy = 0, idle = 0 } }) {
    return busy > idle && busy >= this.#born
  }

  #load(id) {
    if (!this.#loads.has(id)) {
      const loading = this.#describe(id)
      this.#loads.set(id, loading)
      loading.catch(() => this.#loads.delete(id))
    }
    return this.#loads.get(id)
  }

  async #describe(id) {
    const session = await this.#ctx.session.get({ sessionID: id })
    if (session.location.directory !== this.folder) return null
    const thread = { id, title: session.title, parent: session.parentID, status: this.#isWorking(session) ? "working" : "done", tools: new Map() }
    if (thread.parent) await this.#load(thread.parent).catch(() => {})
    this.#threads.set(id, thread)
    return thread
  }

  #name(thread) {
    if (!this.#channel?.ready) return
    const parent = this.#threads.get(thread.parent)
    if (parent && !this.#named.has(parent.id)) this.#name(parent)
    const fields = { title: thread.title || undefined, folder: this.folder, parent: thread.parent, status: thread.status, error: thread.error }
    const text = JSON.stringify(fields)
    if (this.#named.get(thread.id) === text) return
    this.#named.set(thread.id, text)
    this.#channel.send({ type: "thread", thread: thread.id, ...fields })
  }

  #tell(thread, entries) {
    if (!this.#channel?.ready || !entries.length) return
    this.#name(thread)
    for (const one of entries) this.#channel.send({ type: "entry", thread: thread.id, ...one })
  }

  #turn(thread, status, error) {
    if (status !== "working") this.#closeAll(thread)
    Object.assign(thread, { status, error })
    this.#name(thread)
  }

  #handlers = {
    "session.execution.started": (thread) => this.#turn(thread, "working"),
    "session.execution.succeeded": (thread) => this.#turn(thread, "done"),
    "session.execution.interrupted": (thread) => this.#turn(thread, "done"),
    "session.execution.failed": (thread, { error }, time) => {
      this.#closeAll(thread)
      this.#tell(thread, errorEntries(error, time))
      this.#turn(thread, "error", error?.type)
    },
    "session.renamed": (thread, { title }) => {
      thread.title = title
      if (this.#named.has(thread.id)) this.#name(thread)
    },
    "session.moved": (thread) => this.#move(thread),
    "session.deleted": (thread) => {
      if (this.#named.has(thread.id)) this.#turn(thread, "done")
      this.#forget(thread)
    },
    "session.inbox.delivered": async (thread, { inboxID }) => this.#tellMessage(thread, (message) => message.id === inboxID),
    "session.compaction.ended": async (thread) => this.#tellMessage(thread, (message) => message.type === "compaction"),
    "session.step.started": (thread, { assistantMessageID, started }) => { thread.step = { id: assistantMessageID, started, ended: 0 } },
    "session.text.ended": (thread, { assistantMessageID, ordinal, text }, time) => {
      const step = thread.step?.id === assistantMessageID ? thread.step : undefined
      if (step) step.ended = ordinal + 1
      this.#tell(thread, textEntries(assistantMessageID, ordinal, text, step?.started ?? time))
    },
    "session.tool.input.started": (thread, { id, name }) => { thread.tools.set(id, { name }) },
    "session.tool.called": async (thread, { id, input }, time) => {
      const name = (await this.#toolOf(thread, id)).name
      thread.tools.set(id, { name, input })
      this.#tell(thread, [callEntry(id, name, input, time)])
    },
    "session.tool.success": (thread, { id, content }, time) => this.#toolEnded(thread, id, { content }, time),
    "session.tool.failed": (thread, { id, error }, time) => this.#toolEnded(thread, id, { error }, time),
    "permission.asked": (thread, request) => this.#permission(thread, request),
    "permission.replied": (thread, { requestID }) => this.#close(requestID),
    "form.created": (thread, { form }) => this.#form(thread, form),
    "form.replied": (thread, { id }) => this.#close(id),
    "form.cancelled": (thread, { id }) => this.#close(id),
  }

  async #onEvent({ type, data, created }) {
    const id = data?.sessionID ?? data?.form?.sessionID
    if (typeof id !== "string" || !Object.hasOwn(this.#handlers, type)) return
    const thread = this.#threads.get(id) ?? (type === "session.deleted" ? null : await this.#load(id).catch((error) => {
      if (refusalOf(error) instanceof Refusal) return null
      throw error
    }))
    if (thread) await this.#handlers[type](thread, data, created)
    else if (type === "session.moved") this.#loads.delete(id)
  }

  async #move(thread) {
    this.#loads.delete(thread.id)
    const moved = await this.#load(thread.id)
    if (!moved) return this.#forget(thread, true)
    this.#threads.set(thread.id, Object.assign(thread, { title: moved.title }))
    this.#loads.set(thread.id, Promise.resolve(thread))
  }

  #forget(thread, isMoved = false) {
    this.#closeAll(thread)
    this.#threads.delete(thread.id)
    this.#named.delete(thread.id)
    if (!isMoved) this.#loads.delete(thread.id)
  }

  async #context(thread) {
    return this.#ctx.session.context({ sessionID: thread.id })
  }

  async #tellMessage(thread, test) {
    if (!this.#channel?.ready) return
    const message = (await this.#context(thread)).findLast(test)
    if (message) this.#tell(thread, entriesOf(message, thread))
  }

  async #toolOf(thread, id) {
    const known = thread.tools.get(id)
    if (known) return known
    const part = (await this.#context(thread)).flatMap((message) => message.content ?? []).findLast((one) => one.type === "tool" && one.id === id)
    return { name: part?.name ?? "tool", input: part?.state.input }
  }

  #toolEnded(thread, id, outcome, time) {
    thread.tools.delete(id)
    this.#tell(thread, [resultEntry(id, outcome, time)])
  }

  #closeAll(thread) {
    for (const [request, ask] of this.#asks) if (ask.thread === thread) this.#close(request)
  }

  #close(request) {
    const ask = this.#asks.get(request)
    if (this.#asks.delete(request)) this.#channel?.send({ type: "request_closed", thread: ask.thread.id, request })
  }

  #ask(thread, request, fields, prepare) {
    if (this.#asks.has(request)) return
    this.#name(thread)
    this.#asks.set(request, { thread, fields, prepare })
    this.#channel?.send({ type: "request", thread: thread.id, request, ...fields })
  }

  #askInWindow(thread, request) {
    this.#ask(thread, request, { kind: "other" }, () => { throw new Refusal("failed", "answer in the window") })
  }

  async #permission(thread, { id, action, resources = [], source }) {
    if (typeof this.#ctx.permission?.reply !== "function") return this.#askInWindow(thread, id)
    const input = source?.type === "tool" ? (await this.#toolOf(thread, source.id).catch(() => undefined))?.input : undefined
    const summary = oneLine(resources.join(", ")) || summaryOf(action, input)
    this.#ask(thread, id, { kind: "permission", tool: action, summary, input }, ({ decision, reason }) => {
      if (!decision) throw new Refusal("failed", "the request needs a decision")
      const reply = decision === "allow" ? { decision: "once" } : { decision: "reject", ...(reason && !isBlank(reason) && { message: reason }) }
      return () => this.#ctx.permission.reply({ sessionID: thread.id, requestID: id, ...reply })
    })
  }

  #form(thread, form) {
    if (typeof this.#ctx.session.form?.reply !== "function" || !isChoice(form)) return this.#askInWindow(thread, form.id)
    this.#ask(thread, form.id, { kind: "choice", questions: form.fields.map(questionOf) }, ({ answers }) => {
      if (answers?.length !== form.fields.length) throw new Refusal("failed", "answer every question once")
      const answer = Object.fromEntries(form.fields.map((field, index) => answerTo(field, index, answers)))
      return () => this.#ctx.session.form.reply({ sessionID: thread.id, formID: form.id, answer })
    })
  }

  async #answer(command) {
    const ask = this.#asks.get(command.request)
    if (!ask || ask.thread.id !== command.thread) throw new Refusal("gone")
    const reply = ask.prepare(command)
    try {
      await refused(reply)
    } catch (error) {
      if (error instanceof Refusal && error.code === "gone") this.#close(command.request)
      throw error
    }
    this.#asks.delete(command.request)
  }

  async #send({ id, thread, text }) {
    const message = await refused(() => this.#ctx.session.prompt({ sessionID: thread, text, delivery: "steer" }))
    shared.sent.set(message.id, id)
  }

  async #interrupt({ thread }) {
    await refused(() => this.#ctx.session.interrupt({ sessionID: thread }))
  }

  async #history({ id, thread: key, since }, link) {
    const thread = await refused(() => this.#load(key))
    if (!thread) throw new Refusal("gone")
    const messages = await refused(() => this.#context(thread))
    const last = messages.findLast((message) => message.type === "idle")
    if (thread.status === "done" && last?.outcome === "failed") Object.assign(thread, { status: "error", error: last.error?.type })
    this.#name(thread)
    for (const message of messages) {
      for (const one of entriesOf(message, thread)) if (one.at >= since) link.send({ type: "entry", thread: key, history: id, ...one })
      await link.drained()
    }
  }

  async #folders() {
    const { data } = await refused(() => this.#ctx.session.list({ limit: LIST_LIMIT }))
    const folders = data.filter((session) => !session.parentID).map((session) => session.location.directory)
    const isFirst = (folder, index) => folders.findIndex((other) => other.toLowerCase() === folder.toLowerCase()) === index
    return { folders: folders.filter(isFirst).slice(0, FOLDERS) }
  }
}

export const logTo = (folder) => (text) => {
  try {
    const path = join(folder, LOG_FILE)
    if (statSync(path, { throwIfNoEntry: false })?.size > LOG_BYTES) renameSync(path, `${path}.old`)
    appendFileSync(path, `${new Date().toISOString()} ${text}\n`)
  } catch {}
}

export default {
  id: "pult",
  setup(ctx) {
    const log = logTo(dataFolder())
    try {
      const agent = new OpenCodeAgent(ctx, log)
      void agent.run()
      return () => agent.close()
    } catch (error) {
      log(`plugin is off, ${describe(error)}`)
    }
  },
}
