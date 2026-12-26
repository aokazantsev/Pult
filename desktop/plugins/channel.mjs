import { randomUUID } from "node:crypto"
import { closeSync, fsyncSync, mkdirSync, openSync, readFileSync, readdirSync, renameSync, rmSync, statSync, writeSync } from "node:fs"
import { homedir, uptime } from "node:os"
import { join } from "node:path"
import { setTimeout as pause } from "node:timers/promises"
import { Link } from "./link.mjs"
import { cut, describe, isId, nameOfTask, splitText } from "./protocol.mjs"
import { Refusal } from "./refusal.mjs"

const DEFAULT_PORT = 47652
const SECRET_LENGTH = 32

export const LIMITS = { stepMs: 5000, retryMs: [1000, 2000, 4000, 8000, 16000, 30000], steadyMs: 30000, queueBytes: 8 * 1024 * 1024 }

export const dataFolder = () => join(homedir(), ".pult")

const read = (folder, name) => {
  try {
    return readFileSync(join(folder, name), "utf8")
  } catch {
    return ""
  }
}

const readPort = (folder) => {
  const lines = read(folder, "settings.txt").split("\n").map((line) => line.split("=").map((part) => part.trim()))
  const port = Number(lines.findLast(([key]) => key === "hook_port")?.[1])
  return Number.isInteger(port) && port >= 1 && port <= 65535 ? port : DEFAULT_PORT
}

const readSecret = (folder) => {
  const secret = read(folder, "hook-secret.txt").trim()
  return secret.length >= SECRET_LENGTH ? secret : null
}

export class Channel {
  #agent
  #folder
  #limits
  #log
  #link = null
  #timer
  #attempt = 0
  #closed = false
  #problem = null

  constructor(agent, log, folder = dataFolder(), limits = LIMITS) {
    this.#agent = agent
    this.#log = log
    this.#folder = folder
    this.#limits = limits
  }

  get ready() {
    return this.#link?.ready ?? false
  }

  open() {
    const secret = readSecret(this.#folder)
    if (!secret) return this.#retry()
    const started = performance.now()
    const link = new Link(this.#agent, this.#limits, this.#log, readPort(this.#folder), secret, () => {
      if (link.problem !== this.#problem && link.problem) this.#log(link.problem)
      if (link.problem || link.accepted) this.#problem = link.problem
      if (performance.now() - started >= this.#limits.steadyMs) this.#attempt = 0
      this.#retry(link.refused)
    })
    this.#link = link
  }

  send(message) {
    this.#link?.send(message)
  }

  close() {
    this.#closed = true
    clearTimeout(this.#timer)
    this.#link?.close()
  }

  #retry(refused = false) {
    if (this.#closed) return
    const pauses = this.#limits.retryMs
    const pause = refused ? pauses.at(-1) : pauses[Math.min(this.#attempt, pauses.length - 1)]
    this.#attempt++
    this.#timer = setTimeout(() => this.open(), pause)
    this.#timer.unref()
  }
}

export const TASK_TIMES = { keepMs: 7 * 24 * 60 * 60 * 1000, sweepMs: 60 * 60 * 1000, goneMs: 2000, wakeMs: [0, 1000, 5000, 30000] }

const TASKS_FOLDER = "tasks"
const LOST = { end: "error", error: "lost" }
const ERROR_LENGTH = 64
const NOTE_LENGTH = 1000
const MODEL_LENGTH = 200
const RENAME_ATTEMPTS = 20
const RENAME_PAUSE_MS = 10

const states = globalThis[Symbol.for("pult.tasks/1")] ??= new Map()

const isAlive = (pid) => {
  try {
    return process.kill(pid, 0)
  } catch (error) {
    return error.code === "EPERM"
  }
}

const replaceFile = (path, text) => {
  const draft = `${path}.${randomUUID()}.tmp`
  const file = openSync(draft, "w")
  try {
    writeSync(file, text)
    fsyncSync(file)
  } finally {
    closeSync(file)
  }
  for (let attempt = 1; ; attempt++) {
    try {
      return renameSync(draft, path)
    } catch (error) {
      if (attempt < RENAME_ATTEMPTS && ["EPERM", "EACCES", "EBUSY"].includes(error.code)) {
        Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, RENAME_PAUSE_MS)
        continue
      }
      rmSync(draft, { force: true })
      throw error
    }
  }
}

const parseRecord = (text) => {
  try {
    const record = JSON.parse(text)
    return isId(record.task) && typeof record.thread === "string" && Number.isFinite(record.at) ? record : null
  } catch {
    return null
  }
}

export class Tasks {
  #driver
  #folder
  #log
  #times
  #state

  constructor(driver, log, folder = dataFolder(), times = TASK_TIMES) {
    this.#driver = driver
    this.#log = log
    this.#times = times
    this.#folder = join(folder, TASKS_FOLDER, driver.id)
    if (!states.has(this.#folder)) states.set(this.#folder, { run: randomUUID(), tasks: new Map(), queues: new Map(), sweptAt: 0 })
    this.#state = states.get(this.#folder)
    this.commands = Object.fromEntries(Object.entries({ create: this.#create, result: this.#result, stop: this.#stop })
      .map(([type, action]) => [type, (command) => this.#inTurn(`command ${command.task}`, () => action.call(this, command))]))
  }

  get isIdle() {
    return this.#unfinished().length === 0
  }

  async open() {
    this.#sweep()
    const threads = new Set()
    for (const one of this.#state.tasks.values()) {
      if (one.record.owes) threads.add(one.record.thread)
      if (!one.record.end) this.#watch(one)
    }
    for (const wait of this.#times.wakeMs) {
      if (wait) await pause(wait, undefined, { ref: false })
      for (const thread of threads) await this.#giveBack(thread)
      if (![...this.#state.tasks.values()].some((one) => one.record.owes && one.record.end)) return
    }
  }

  notice(thread) {
    this.recheck(({ record }) => record.thread === thread)
  }

  knows(thread) {
    return [...this.#state.tasks.values()].some((one) => one.record.thread === thread)
  }

  recheck(isConcerned) {
    for (const one of this.#state.tasks.values()) if ((one.isStopped || !one.record.end) && isConcerned(one)) this.#watch(one)
  }

  async isUnattended(threads) {
    const leading = () => this.#unfinished().filter(({ record }) => record.mode === "full" && threads.includes(record.thread))
    for (const one of leading()) await this.#settle(one)
    return leading().length > 0
  }

  #unfinished() {
    return [...this.#state.tasks.values()].filter((one) => !one.record.end)
  }

  #inTurn(name, action) {
    const { queues } = this.#state
    const running = (queues.get(name) ?? Promise.resolve()).then(action)
    const settled = running.then(() => {}, () => {})
    queues.set(name, settled)
    void settled.then(() => {
      if (queues.get(name) === settled) queues.delete(name)
    })
    return running
  }

  #pathOf(task) {
    return join(this.#folder, `${nameOfTask(task)}.json`)
  }

  #save({ record }) {
    mkdirSync(this.#folder, { recursive: true })
    replaceFile(this.#pathOf(record.task), JSON.stringify(record))
  }

  #trySave(one) {
    try {
      this.#save(one)
    } catch (error) {
      this.#log(`a task is not saved, ${describe(error)}`)
    }
  }

  #find(task) {
    const known = this.#state.tasks.get(task)
    if (known) return known
    const record = this.#read(this.#pathOf(task))
    return record?.task === task ? this.#adopt(record) : undefined
  }

  #read(path) {
    try {
      return parseRecord(readFileSync(path, "utf8"))
    } catch {
      return null
    }
  }

  #adopt(record) {
    const one = { record }
    if (!record.end && this.#isLedByOther(record)) return { ...one, isForeign: true }
    this.#state.tasks.set(record.task, one)
    if (!record.end) this.#finish(one, LOST)
    return one
  }

  #isLedByOther({ run, pid, at }) {
    return run !== this.#state.run && pid !== process.pid && at > Date.now() - uptime() * 1000 && isAlive(pid)
  }

  #sweep() {
    const now = Date.now()
    this.#state.sweptAt = now
    const isOld = ({ end, endedAt }) => end && now - endedAt > this.#times.keepMs
    for (const [task, one] of this.#state.tasks) if (isOld(one.record)) this.#state.tasks.delete(task)
    let names = []
    try {
      names = readdirSync(this.#folder)
    } catch {}
    for (const name of names) {
      const path = join(this.#folder, name)
      try {
        const isDraft = name.endsWith(".tmp")
        const record = isDraft ? null : this.#read(path)
        if (record && !isOld(record)) this.#find(record.task)
        else if (record || now - statSync(path).mtimeMs > this.#times.keepMs) rmSync(path, { force: true })
      } catch (error) {
        this.#log(`a saved task is skipped, ${describe(error)}`)
      }
    }
  }

  #add(record) {
    if (Date.now() - this.#state.sweptAt > this.#times.sweepMs) this.#sweep()
    const one = { record: { ...record, at: Date.now(), run: this.#state.run, pid: process.pid } }
    if (record.mode === "full" && this.#driver.setMode) one.record.owes = true
    this.#state.tasks.set(record.task, one)
    try {
      this.#save(one)
    } catch (error) {
      this.#state.tasks.delete(record.task)
      throw new Refusal("failed", `the task cannot be saved: ${describe(error)}`)
    }
    return one
  }

  #drop({ record }) {
    this.#state.tasks.delete(record.task)
    rmSync(this.#pathOf(record.task), { force: true })
  }

  #finish(one, { end, error, note }) {
    if (one.record.end) return
    Object.assign(one.record, {
      end, endedAt: Date.now(), error: end === "error" && error ? cut(String(error), ERROR_LENGTH) : undefined,
      note: end === "error" && note ? cut(String(note), NOTE_LENGTH) : undefined,
    })
    this.#trySave(one)
  }

  #watch(one) {
    if (one.isWatched) return
    one.isWatched = true
    this.#settle(one).catch((error) => this.#log(`a task is not checked, ${describe(error)}`))
  }

  #settle(one) {
    return this.#inTurn(`look ${one.record.task}`, async () => {
      one.isWatched = false
      if (!one.isGiven || (one.record.end && !one.isStopped)) return
      const seen = await this.#look(one)
      if (one.isStopped) {
        if (seen.isOpen) await this.#driver.halt(one, seen)
        return
      }
      if (!seen.end) return
      one.outcome = seen
      this.#finish(one, seen)
      await this.#giveBack(one.record.thread)
    })
  }

  async #look(one) {
    const seen = await this.#driver.look(one, this.#times.goneMs)
    if (seen.recheckMs) setTimeout(() => this.#watch(one), seen.recheckMs).unref()
    return seen
  }

  async #giveBack(thread) {
    const ofThread = () => [...this.#state.tasks.values()].filter(({ record }) => record.thread === thread)
    const isOwed = () => ofThread().some(({ record }) => record.owes) && ofThread().every(({ record }) => record.end)
    if (!this.#driver.setMode || !isOwed()) return
    try {
      await this.#driver.wake(thread)
      if (!isOwed()) return
      this.#driver.setMode(thread, "ask")
    } catch (error) {
      if (error.code !== "gone") return this.#log(`the mode of a thread is not returned, ${describe(error)}`)
    }
    this.#forgetDebt(ofThread())
  }

  #forgetDebt(tasks) {
    for (const one of tasks) {
      if (!one.record.owes) continue
      delete one.record.owes
      this.#trySave(one)
    }
  }

  #create(command) {
    return command.thread ? this.#inTurn(`thread ${command.thread}`, () => this.#assign(command)) : this.#assign(command)
  }

  async #assign({ task, text, mode, thread: old, folder, title, model }) {
    const known = this.#find(task)
    if (known && (known.isForeign || known.isGiven || known.record.end)) return { thread: known.record.thread }
    const thread = known?.record.thread ?? old ?? this.#driver.threadOf(task)
    const isMade = await this.#driver.has(thread)
    if (old && !isMade) throw new Refusal("gone")
    if (isMade && await this.#driver.isGiven(thread, task)) {
      if (known) known.isGiven = true
      return { thread }
    }
    if (old) await this.#checkFree(thread, task)
    if (!isMade) await this.#driver.check({ model, folder })
    const one = known ?? this.#add({ task, thread, mode })
    try {
      if (!isMade) await this.#driver.make(thread, { folder, title, model })
      await this.#setMode(one)
      await this.#driver.give(thread, task, text.join(""))
    } catch (error) {
      if (!(await this.#driver.has(thread)) || !(await this.#driver.isGiven(thread, task))) {
        await this.#takeBack(one)
        throw error instanceof Refusal ? error : new Refusal("failed", describe(error))
      }
    }
    one.isGiven = true
    this.#watch(one)
    return { thread }
  }

  async #checkFree(thread, task) {
    const isBusy = await this.#driver.isBusy(thread)
    const others = this.#unfinished().filter(({ record }) => record.thread === thread && record.task !== task)
    for (const one of others) await this.#settle(one)
    if (isBusy || others.some((one) => !one.record.end)) throw new Refusal("busy")
  }

  async #setMode(one) {
    if (!this.#driver.setMode) return
    const { thread, mode } = one.record
    await this.#driver.wake(thread)
    one.hasMode = true
    this.#driver.setMode(thread, mode)
    if (mode === "ask") this.#forgetDebt([...this.#state.tasks.values()].filter(({ record }) => record.thread === thread))
  }

  async #takeBack(one) {
    one.record.end = "error"
    if (one.hasMode) await this.#giveBack(one.record.thread)
    const { owes, thread } = one.record
    this.#drop(one)
    if (one.hasMode && owes) this.#add({ task: randomUUID(), thread, mode: "full", end: "error", endedAt: Date.now() })
  }

  async #placeOf({ task, thread }) {
    const one = this.#find(task)
    const place = one?.record.thread ?? thread ?? this.#driver.threadOf(task)
    if (!(await this.#driver.has(place)) || (!one && !(await this.#driver.isGiven(place, task)))) throw new Refusal("gone")
    return one ?? { record: { task, thread: place }, isTrace: true }
  }

  async #result(command) {
    const one = await this.#placeOf(command)
    if (one.isForeign) return { state: "working" }
    if (one.isTrace) return this.#describeTrace(one)
    await this.#settle(one)
    const { record } = one
    if (!record.end) return { state: "working" }
    await this.#giveBack(record.thread)
    one.outcome ??= await this.#driver.recall(one.record)
    return this.#describe(record, one.outcome)
  }

  async #describeTrace({ record }) {
    const seen = await this.#driver.recall(record)
    if (!seen.end && seen.isOpen) return { state: "working" }
    return this.#describe(seen.end ? seen : LOST, seen)
  }

  #describe({ end, error, note }, { text, tokens, model }) {
    return {
      state: end, ...splitText(text), tokens, model: model && cut(model, MODEL_LENGTH),
      ...(end === "error" && { turn_error: error && cut(String(error), ERROR_LENGTH), turn_message: note && cut(String(note), NOTE_LENGTH) }),
    }
  }

  async #stop(command) {
    const one = await this.#placeOf(command)
    if (one.isForeign) throw new Refusal("failed", "another copy of the agent leads the task")
    if (one.isTrace) return
    await this.#settle(one)
    if (one.record.run === this.#state.run && one.isGiven) await this.#inTurn(`look ${one.record.task}`, () => this.#halt(one))
    await this.#giveBack(one.record.thread)
  }

  async #halt(one) {
    const seen = await this.#look(one)
    one.isStopped = true
    await this.#driver.halt(one, seen)
    if (one.record.end) return
    if (!seen.isOpen) one.outcome = seen
    this.#finish(one, { end: "stopped" })
  }
}
