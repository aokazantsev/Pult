import { isDeepStrictEqual } from "node:util"
import { OpenCodeAgent } from "../opencode.mjs"
import { nameOfTask } from "../protocol.mjs"
import { FakeOpenCode } from "./fakeOpenCode.mjs"
import { DEMO, FAST, GONE_MS, TASK_TIMES, sleeper } from "./taskBench.mjs"

const NAMES = {
  create: "create thread", prompt: "prompt", interrupt: "interrupt",
  permission: (reply) => (isDeepStrictEqual(reply, { decision: "once" }) ? "allow once" : `permission ${JSON.stringify(reply)}`),
  form: (answer) => (/^Человека рядом нет/.test(answer.q0) ? "say nobody is here" : `form ${JSON.stringify(answer)}`),
}
const nameOf = ([type, , details]) => (typeof NAMES[type] === "function" ? NAMES[type](details) : NAMES[type])
const FIELD = { key: "q0", title: "Color", type: "string", custom: true, options: [{ value: "red", label: "Red" }] }

export class OpenCodeTaskBench {
  static keepsMode = false
  code = new FakeOpenCode()
  log = []
  extra = []
  #pult
  #works = new Map()
  #asks = 0
  #pauseMs = 0

  constructor(pult) {
    this.#pult = pult
    this.code.isLive = true
  }

  start(folder = DEMO) {
    this.agent = new OpenCodeAgent(this.code.context(folder), (text) => this.log.push(text), this.#pult.data, FAST, { commandMs: 150, restartMs: 20, tasks: TASK_TIMES })
    void this.agent.run()
  }

  close() {
    this.agent.close()
  }

  threadOf(name) {
    return name.replace(/^ses_(k.*)$/, (_, task) => `ses_pult_${nameOfTask(task)}`)
  }

  add(name, extra) {
    this.code.add(this.threadOf(name), extra)
  }

  get calls() {
    return this.code.calls
  }

  get did() {
    return [...this.calls.map(nameOf), ...this.extra]
  }

  turn({ thread, by, task, work }) {
    const id = this.threadOf(thread)
    if (by === "task") this.code.begin(id, { id: `msg_pult_${nameOfTask(task)}`, type: "user", text: "x" })
    if (by === "person") this.code.begin(id, { type: "user", text: "x" })
    if (by === "background") this.code.begin(id, this.#resultOf(work))
  }

  text({ thread, text }) {
    this.code.answer(this.threadOf(thread), text)
  }

  turn_end({ thread, outcome, turn_error: type, turn_message: message }) {
    this.code.finish(this.threadOf(thread), { ok: "succeeded", error: "failed", aborted: "interrupted" }[outcome], type && { type, message })
    return this.#pauseMs
  }

  async background({ task, work, state }) {
    const thread = this.threadOf(`ses_${task}`)
    if (state === "started") {
      const child = await sleeper(() => this.extra.push("stop background"))
      this.#works.set(work, child)
      return this.code.runInBackground(thread, { shellID: work, pid: child.pid })
    }
    this.#works.get(work).kill()
    this.code.emit("shell.exited", { id: work })
    if (state === "joined") this.code.deliver(thread, this.#resultOf(work))
    if (state === "gone") this.#pauseMs = GONE_MS * 2
    return this.#pauseMs
  }

  ask({ thread, kind, parent }) {
    const id = this.threadOf(thread)
    if (!this.code.sessions.has(id)) this.code.add(id, { parentID: parent && this.threadOf(parent) })
    if (kind === "permission") this.code.askPermission(id, `per_${++this.#asks}`)
    else this.code.askForm(id, `frm_${++this.#asks}`, [FIELD])
  }

  leave() {
    for (const child of this.#works.values()) child.kill()
    this.#works.clear()
    for (const { session } of this.code.sessions.values()) Object.assign(session.time, { idle: Date.now() + 1 })
  }

  #resultOf(work) {
    return { type: "synthetic", text: `<background-result kind="shell" id="${work}" state="completed">`, metadata: { source: "shell", shellID: work, state: "completed" } }
  }
}
