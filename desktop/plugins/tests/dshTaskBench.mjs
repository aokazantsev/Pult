import { randomUUID } from "node:crypto"
import { DshAgent } from "../dsh.mjs"
import { nameOfTask } from "../protocol.mjs"
import { FakeDsh } from "./fakeDsh.mjs"
import { DEMO, FAST, GONE_MS, TASK_TIMES } from "./taskBench.mjs"

const NAMES = { create: "create thread", prompt: "prompt", cancel: "interrupt", kill: "stop background" }
const MODES = { "danger-full-access": "set mode full", "workspace-write": "set mode ask" }
const COLOR = { id: "color", question: "Which color?", options: [{ label: "Red" }] }

const NAMES_OF_ANSWERS = [
  [(answer) => answer === "allowed-once", "allow once"],
  [(answer) => /^Человека рядом нет/.test(answer.answers?.[0].custom), "say nobody is here"],
]

export class DshTaskBench {
  static keepsMode = true
  dsh = new FakeDsh().lead()
  log = []
  extra = []
  #pult

  constructor(pult) {
    this.#pult = pult
  }

  start() {
    this.agent = new DshAgent(this.dsh, (text) => this.log.push(text), this.#pult.data, FAST, TASK_TIMES)
    this.agent.start()
  }

  close() {
    this.dsh.dispose()
    this.dsh.cleanups.length = 0
  }

  threadOf(name) {
    return name.replace(/^ses_(k.*)$/, (_, task) => `pult-${nameOfTask(task)}`)
  }

  add(name) {
    this.dsh.session(this.threadOf(name), { cwd: DEMO })
  }

  get calls() {
    return this.dsh.calls
  }

  get did() {
    return [...this.calls.flatMap(([type, , preset]) => (type === "preset" ? MODES[preset] : NAMES[type] ?? [])), ...this.extra]
  }

  turn({ thread, by, task, work }) {
    const id = randomUUID()
    const content = [{ type: "text", text: "x" }]
    if (by === "task") this.dsh.begin(this.#session(thread), { id, source: { kind: "user", rpcId: `task-pult-${nameOfTask(task)}` }, content })
    if (by === "person") this.dsh.begin(this.#session(thread), { id, source: { kind: "user", rpcId: id }, content })
    if (by === "background") this.dsh.begin(this.#session(thread), this.#resultOf(work))
  }

  text({ thread, text }) {
    this.dsh.emit(this.#session(thread), "assistant/message", { message: { id: randomUUID(), content: [{ type: "text", text }], source: { provider: "lab", model: "lab" } }, usage: { inputTokens: 3, outputTokens: 2 } })
  }

  turn_end({ thread, outcome, turn_error: code, turn_message: message }) {
    this.dsh.emit(this.#session(thread), "turn/end", { turn: 1, reason: { kind: { ok: "completed", error: "error", aborted: "aborted" }[outcome], ...(code && { error: { code, message } }) } })
  }

  background({ task, work, state }) {
    const session = this.#session(`ses_${task}`)
    const jobs = this.dsh.jobsOf
    if (state === "started") {
      jobs.set(session.id, [...jobs.get(session.id) ?? [], { id: work, status: "running" }])
      this.dsh.emit(session, "job/registered", { jobId: work })
      return 0
    }
    jobs.get(session.id).find((job) => job.id === work).status = "completed"
    const inbox = this.dsh.inboxOf(session.id)
    inbox.remove(this.#resultOf(work).id)
    if (state === "returned") inbox.nextTurn.push(this.#resultOf(work))
    this.dsh.emit(session, "job/settled", { jobId: work })
    if (state === "joined") this.dsh.emit(session, "user/message", this.#resultOf(work))
    return state === "gone" ? GONE_MS * 2 : 0
  }

  ask({ thread, kind, parent }) {
    const id = this.threadOf(thread)
    const session = this.dsh.live.get(id) ?? this.dsh.session(id, { cwd: DEMO, ...(parent && { origin: "subagent", parentSession: this.threadOf(parent) }) })
    const shown = kind === "permission"
      ? this.dsh.request("approval/request", { agent: { session }, toolName: "pwsh" })
      : this.dsh.request("user-questions/request", { agent: { session }, questions: [COLOR] })
    shown.result.then((answer) => this.extra.push(NAMES_OF_ANSWERS.find(([isIt]) => isIt(answer))?.[1] ?? `answer ${JSON.stringify(answer)}`), () => {})
  }

  leave() {
    this.dsh.unload()
  }

  #session(name) {
    return this.dsh.live.get(this.threadOf(name)) ?? this.dsh.session(this.threadOf(name), { cwd: DEMO })
  }

  #resultOf(work) {
    return { id: `result-${work}`, source: { kind: "tool-jobs" }, content: [{ type: "text", text: `background job ${work} [completed]` }] }
  }
}
