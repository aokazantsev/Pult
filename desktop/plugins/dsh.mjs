import { randomUUID } from "node:crypto"
import { readFileSync } from "node:fs"
import { basename, dirname } from "node:path"
import { fileURLToPath } from "node:url"
import { Channel } from "./channel.mjs"
import { cut, describe, isBlank, keyOf } from "./protocol.mjs"
import { Refusal } from "./refusal.mjs"

const PROFILE = "desktop"
const SEND_PREFIX = "pult-"
const BUSY = "session/agent-busy"
const INTERNAL = "gateway/internal"
const PAGE_MESSAGES = 200
const FOLDERS = 50
const MAX_QUESTIONS = 4
const MAX_OPTIONS = 8
const QUESTION_LENGTH = 4000
const OPTION_LENGTH = 1000
const SUMMARY_LENGTH = 1000
const ATTACHMENT = "вложение не показано"
const SUMMARY_FIELDS = ["description", "command", "file_path", "path", "pattern", "query", "url"]

export const name = "pult"
export const inject = ["sessions", "sessionController"]

const seconds = (event) => Math.floor(event.time / 1000)

const textOf = (blocks, other) => blocks.map((block) => (block.type === "text" ? block.text : other)).filter((text) => text !== undefined).join("\n")

const inputOf = (json) => {
  try {
    const input = JSON.parse(json)
    return typeof input === "object" && input !== null && !Array.isArray(input) ? input : undefined
  } catch {
    return undefined
  }
}

const oneLine = (text) => cut(text.replace(/\s+/g, " ").trim(), SUMMARY_LENGTH)

const summaryOf = (tool, input) => {
  const field = SUMMARY_FIELDS.find((key) => typeof input?.[key] === "string" && !isBlank(input[key]))
  return field ? oneLine(input[field]) : tool
}

const TRANSLATIONS = {
  "user/message": ({ id, source, content }) => {
    if (source.kind !== "user") return []
    const text = textOf(content)
    const send = source.rpcId?.startsWith(SEND_PREFIX) ? source.rpcId.slice(SEND_PREFIX.length) : undefined
    const attachments = content.flatMap((block, index) => (block.type === "text" ? [] : [{ key: `${id}:${index}`, kind: "notice", text: ATTACHMENT }]))
    return isBlank(text) ? attachments : [{ key: id, kind: "user", text, send }, ...attachments]
  },
  "assistant/message": ({ message }) => message.content.flatMap((block, index) =>
    (block.type === "text" && !isBlank(block.text) ? [{ key: `${message.id}:${index}`, kind: "assistant", text: block.text }] : [])),
  "tool/call": ({ callId, name: tool, arguments: json }) => {
    const input = inputOf(json)
    return [{ key: `call:${callId}`, kind: "tool_call", call: keyOf(callId), tool, summary: summaryOf(tool, input), input }]
  },
  "tool/result": ({ message }) => [{
    key: `result:${message.toolCallId}`, kind: "tool_result", call: keyOf(message.toolCallId),
    output: textOf(message.content, ATTACHMENT), error: message.isError === true,
  }],
  "turn/end": ({ reason }, seq) => {
    const text = reason.kind === "error" ? reason.error.message : ""
    return isBlank(text) ? [] : [{ key: `error:${seq}`, kind: "notice", text }]
  },
}

export const entriesOf = (event) => (Object.hasOwn(TRANSLATIONS, event.type) ? TRANSLATIONS[event.type](event.data, event.seq) : [])
  .map((entry) => ({ ...entry, key: keyOf(entry.key), at: seconds(event) }))

const statusOf = (event) => {
  if (event.type === "turn/start") return { status: "working" }
  if (event.type !== "turn/end") return null
  const { reason } = event.data
  return reason.kind === "error" ? { status: "error", error: reason.error.code } : { status: "done" }
}

const stateOf = (count, eventAt) => {
  let title
  let status
  for (let index = count - 1; index >= 0 && !(title && status); index--) {
    const event = eventAt(index)
    status ??= statusOf(event)
    if (event.type === "session/title") title ??= event.data.title
  }
  return { title, ...(status ?? { status: "done" }) }
}

const isChoice = (questions) => questions.length >= 1 && questions.length <= MAX_QUESTIONS
  && questions.every(({ options }) => options?.length >= 1 && options.length <= MAX_OPTIONS)

const questionOf = ({ header, question, detail, options, multiSelect, intent }, index) => ({
  id: `q${index}`,
  header: header && cut(header, OPTION_LENGTH),
  question: cut(detail ? `${question}\n\n${detail}` : question, QUESTION_LENGTH),
  multi: multiSelect === true,
  other: intent?.kind !== "approval",
  options: options.map(({ label, description }, number) => ({
    id: `o${number}`, label: cut(label, OPTION_LENGTH), description: description && cut(description, OPTION_LENGTH),
  })),
})

const answerTo = (question, index, answers) => {
  const own = answers.filter((answer) => answer.question === `q${index}`)
  const { multi, other, options } = questionOf(question, index)
  if (own.length !== 1) throw new Refusal("failed", "answer every question once")
  const { selected, other: text } = own[0]
  const labels = options.flatMap(({ id }, number) => (selected.includes(id) ? [question.options[number].label] : []))
  if (labels.length !== selected.length) throw new Refusal("failed", "unknown or repeated option")
  if (text !== undefined && (!other || isBlank(text))) throw new Refusal("failed", "own text is not accepted")
  const count = labels.length + (text === undefined ? 0 : 1)
  if (count === 0 || (count > 1 && !multi)) throw new Refusal("failed", "wrong number of options")
  return { id: question.id, selected: labels, ...(text === undefined ? {} : { custom: text }) }
}

const choose = (questions) => ({ answers }) => {
  if (!answers || answers.length !== questions.length) throw new Refusal("failed", "answer every question once")
  return { answers: questions.map((question, index) => answerTo(question, index, answers)) }
}

const decide = ({ decision }) => {
  if (!decision) throw new Refusal("failed", "the request needs a decision")
  return decision === "allow" ? "allowed-once" : "rejected"
}

const refusalOf = (error) => {
  if (error?.isDSHRemoteError !== true || typeof error.code !== "string") return error
  return new Refusal(error.code.endsWith("/not-found") ? "gone" : "failed", error.code)
}

const refused = async (action) => {
  try {
    return await action()
  } catch (error) {
    throw refusalOf(error)
  }
}

const versionOf = (context) => {
  try {
    return String(JSON.parse(readFileSync(context.installAnchor, "utf8")).version)
  } catch {
    return "unknown"
  }
}

export class DshAgent {
  id = "dsh"
  name = "DeepSeek"
  pluginVersion = basename(dirname(fileURLToPath(import.meta.url)))
  #ctx
  #log
  #channel
  #states = new Map()
  #named = new Map()
  #asks = new Map()

  constructor(ctx, log, folders, limits) {
    this.#ctx = ctx
    this.#log = log
    this.version = versionOf(ctx.get("profileContext"))
    const has = (method) => typeof ctx.sessionController[method] === "function"
    this.can = [...(has("prompt") ? ["send"] : []), ...(has("cancel") ? ["interrupt"] : [])]
    this.commands = {
      answer: (command) => this.#answer(command),
      ...(has("prompt") && { send: (command) => this.#send(command) }),
      ...(has("cancel") && { interrupt: (command) => this.#interrupt(command) }),
      ...(has("page") && has("list") && { history: (command, link) => this.#history(command, link) }),
      ...(has("list") && { folders: () => this.#folders() }),
    }
    this.#channel = new Channel(this, log, folders, limits)
  }

  start() {
    const safely = (action) => (...args) => {
      try {
        action(...args)
      } catch (error) {
        this.#log(`event is skipped, ${describe(error)}`)
      }
    }
    this.#ctx.on("session/event", safely((session, event) => this.#onEvent(session, event)))
    this.#ctx.on("session/disposed", safely((session) => this.#forget(session)))
    this.#ctx.on("approval/request", (request, next) => this.#race(request, next, () => this.#permission(request)), { prepend: true })
    this.#ctx.on("user-questions/request", (request, next) => this.#race(request, next, () => this.#question(request)), { prepend: true })
    this.#ctx.effect(() => () => this.#channel.close())
    this.#channel.open()
  }

  snapshot() {
    this.#named.clear()
    const asking = new Set([...this.#asks.values()].map((ask) => ask.session))
    for (const session of this.#ctx.sessions.list()) {
      if (session.header.cwd && (asking.has(session) || this.#stateOf(session).status === "working")) this.#name(session)
    }
    for (const [request, ask] of this.#asks) this.#channel.send({ type: "request", thread: ask.session.id, request, ...ask.fields })
  }

  #stateOf(session) {
    let state = this.#states.get(session.id)
    if (!state) {
      state = stateOf(session.seq, (index) => session.eventAt(index))
      if (state.status === "working" && this.#ctx.get("agents")?.get(session.id)?.status !== "running") state = { title: state.title, status: "done" }
      this.#states.set(session.id, state)
    }
    return state
  }

  #name(session) {
    const { header } = session
    const parent = header.origin === "subagent" ? header.parentSession : undefined
    const live = parent && !this.#named.has(parent) && this.#ctx.sessions.get(parent)
    if (live && live.header.cwd) this.#name(live)
    this.#announce(session.id, { folder: header.cwd, parent, ...this.#stateOf(session) })
  }

  #announce(thread, fields) {
    if (!this.#channel.ready) return
    const text = JSON.stringify(fields)
    if (this.#named.get(thread) === text) return
    this.#named.set(thread, text)
    this.#channel.send({ type: "thread", thread, ...fields })
  }

  #onEvent(session, event) {
    if (!session.header.cwd) return
    const state = this.#stateOf(session)
    const status = statusOf(event)
    if (event.type === "turn/end") this.#closeAll(session)
    if (this.#channel.ready) {
      const entries = entriesOf(event)
      if (entries.length) this.#name(session)
      for (const entry of entries) this.#channel.send({ type: "entry", thread: session.id, ...entry })
    }
    const title = event.type === "session/title" ? event.data.title : state.title
    this.#states.set(session.id, { title, ...(status ?? { status: state.status, error: state.error }) })
    if (status || event.type === "session/title") this.#name(session)
  }

  #forget(session) {
    this.#closeAll(session)
    this.#states.delete(session.id)
  }

  #closeAll(session) {
    for (const [key, ask] of this.#asks) if (ask.session === session) this.#close(key)
  }

  #close(key) {
    const ask = this.#asks.get(key)
    if (this.#asks.delete(key)) this.#channel.send({ type: "request_closed", thread: ask.session.id, request: key })
  }

  #permission({ agent, toolName, callId, reason }) {
    const { session } = agent
    let index = session.seq - 1
    while (index >= 0 && !(session.eventAt(index).type === "tool/call" && session.eventAt(index).data.callId === callId)) index--
    const input = callId === undefined || index < 0 ? undefined : inputOf(session.eventAt(index).data.arguments)
    const summary = reason && !isBlank(reason) ? oneLine(reason) : summaryOf(toolName, input)
    return { fields: { kind: "permission", tool: toolName, summary, input, reason_allowed: false }, decide }
  }

  #question({ questions }) {
    if (!isChoice(questions)) return { fields: { kind: "other" }, decide: () => { throw new Refusal("failed", "answer in the window") } }
    return { fields: { kind: "choice", questions: questions.map(questionOf) }, decide: choose(questions) }
  }

  #race(request, next, describeRequest) {
    const ask = this.#ask(request, describeRequest)
    if (!ask) return next()
    return new Promise((resolve, reject) => {
      ask.settle = (value) => {
        resolve(value)
        ask.answered.abort(new Error("answered in Pult"))
      }
      const window = new Promise((done) => done(next()))
      window.then((value) => {
        this.#close(ask.key)
        resolve(value)
      }, (error) => {
        this.#close(ask.key)
        reject(error)
      })
    })
  }

  #ask(request, describeRequest) {
    try {
      const session = request.agent?.session
      if (!session?.header.cwd || request.signal?.aborted) return null
      const ask = { key: randomUUID(), session, answered: new AbortController(), ...describeRequest() }
      const { signal } = request
      request.signal = signal ? AbortSignal.any([signal, ask.answered.signal]) : ask.answered.signal
      signal?.addEventListener("abort", () => this.#close(ask.key), { once: true })
      this.#name(session)
      this.#channel.send({ type: "request", thread: session.id, request: ask.key, ...ask.fields })
      this.#asks.set(ask.key, ask)
      return ask
    } catch (error) {
      this.#log(`request stays in the window only, ${describe(error)}`)
      return null
    }
  }

  #answer(command) {
    const ask = this.#asks.get(command.request)
    if (!ask || ask.session.id !== command.thread) throw new Refusal("gone")
    const value = ask.decide(command)
    this.#asks.delete(command.request)
    ask.settle(value)
  }

  async #send({ id, thread, text }) {
    const request = { requestId: SEND_PREFIX + id, content: [{ type: "text", text }] }
    const { signal } = new AbortController()
    try {
      await refused(() => this.#ctx.sessionController.prompt({ sessionId: thread, mode: "steer", ...request }, signal))
    } catch (error) {
      const subagents = this.#ctx.get("subagents")
      if (error.message !== BUSY || !subagents || (await this.#find(thread)).origin !== "subagent") throw error
      await refused(() => subagents.prompt({ childSessionId: thread, delivery: "steer", ...request }, signal).catch((failure) => {
        throw failure.code === INTERNAL ? new Error(INTERNAL) : failure
      }))
    }
  }

  async #interrupt({ thread }) {
    const isSubagent = this.#ctx.sessions.get(thread)?.header.origin === "subagent"
    const subagents = isSubagent ? this.#ctx.get("subagents") : undefined
    try {
      await refused(() => (subagents ? subagents.interruptByUser(thread) : this.#ctx.sessionController.cancel({ sessionId: thread })))
    } catch (error) {
      if (error.code !== "gone") throw error
    }
  }

  #list() {
    return refused(() => this.#ctx.sessionController.list({}, new AbortController().signal))
  }

  async #find(thread) {
    const live = this.#ctx.sessions.get(thread)
    if (live) return live.header
    const found = (await this.#list()).items.find((item) => item.sessionId === thread)
    if (!found) throw new Refusal("gone")
    return { cwd: found.cwd, origin: found.origin, parentSession: found.parentSessionId, title: found.projections?.values.title ?? undefined }
  }

  async #history({ id, thread, since }, link) {
    const header = await this.#find(thread)
    if (!header.cwd) throw new Refusal("gone")
    const parent = header.origin === "subagent" ? header.parentSession : undefined
    const events = await this.#read(parent
      ? { kind: "subagent", parentSessionId: parent, childSessionId: thread, mode: "unknown" }
      : { kind: "session", sessionId: thread }, since)
    const live = this.#ctx.sessions.get(thread)
    if (live) this.#name(live)
    else this.#announce(thread, { folder: header.cwd, parent, ...stateOf(events.length, (index) => events[index]), ...(header.title && { title: header.title }) })
    for (const event of events) {
      if (seconds(event) < since) continue
      for (const entry of entriesOf(event)) link.send({ type: "entry", thread, history: id, ...entry })
      await link.drained()
    }
  }

  async #read(address, since) {
    let events = []
    let beforeSeq
    let more = true
    while (more) {
      const page = await refused(() => this.#ctx.sessionController.page({ address, maxMessages: PAGE_MESSAGES, beforeSeq }, new AbortController().signal))
      const older = page.records.map((record) => record.event)
      events = [...older, ...events]
      more = page.hasMore && older.length > 0 && seconds(older[0]) >= since
      beforeSeq = older[0]?.seq
    }
    return events
  }

  async #folders() {
    const folders = (await this.#list()).items.filter((item) => item.cwd && item.origin !== "subagent").map((item) => item.cwd)
    return { folders: [...new Map(folders.map((folder) => [folder.toLowerCase(), folder])).values()].slice(0, FOLDERS) }
  }
}

export function apply(ctx) {
  if (ctx.get("profileContext")?.name !== PROFILE) return
  const log = (text) => ctx.logger.warn(`pult: ${text}`)
  try {
    new DshAgent(ctx, log).start()
  } catch (error) {
    log(`plugin is off, ${describe(error)}`)
  }
}
