import assert from "node:assert/strict"
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, utimesSync, writeFileSync } from "node:fs"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { afterEach, beforeEach, test } from "node:test"
import { setTimeout as pause } from "node:timers/promises"
import { Tasks } from "../channel.mjs"
import { encode, parse, problemOf, splitText } from "../protocol.mjs"
import { Refusal } from "../refusal.mjs"
import { TASK_TIMES, forgetProcess, killSleepers, sleeper } from "./taskBench.mjs"
import { expand } from "./vectors.mjs"

const vectors = JSON.parse(readFileSync(new URL("../../../protocol/vectors/tasks.json", import.meta.url), "utf8"))
const CREATE = { task: "k1", folder: "D:\\work", mode: "full", text: ["a", "b"] }
let folder
let log
let driver
let tasks

const newDriver = () => ({
  id: "demo", did: [], threads: new Map(), modes: new Map(),
  threadOf: (task) => `thread-${task}`,
  has: async (thread) => driver.threads.has(thread),
  isGiven: async (thread, task) => driver.threads.get(thread).includes(task),
  isBusy: async () => false,
  check: async () => {},
  make: async (thread) => { driver.threads.set(thread, []) },
  wake: async () => {},
  setMode: (thread, mode) => {
    driver.did.push(`mode ${mode}`)
    driver.modes.set(thread, mode)
  },
  give: async (thread, task, text) => {
    driver.did.push(`give ${text}`)
    driver.threads.get(thread).push(task)
  },
  look: async () => ({ isTaken: true, isOpen: true, works: new Map(), text: "", ...driver.seen }),
  recall: async () => ({ text: "recalled", ...driver.recalled }),
  halt: async () => { driver.did.push("halt") },
})

const open = () => {
  tasks = new Tasks(driver, (text) => log.push(text), folder, TASK_TIMES)
  return tasks.open()
}

const restart = () => {
  forgetProcess()
  return open()
}

const files = () => (existsSync(join(folder, "tasks", "demo")) ? readdirSync(join(folder, "tasks", "demo")) : [])
const records = () => files().map((name) => JSON.parse(readFileSync(join(folder, "tasks", "demo", name), "utf8")))
const change = (fields) => writeFileSync(join(folder, "tasks", "demo", files()[0]), JSON.stringify({ ...records()[0], ...fields }))
const refusal = (code) => (error) => error instanceof Refusal && error.code === code

beforeEach(async () => {
  folder = mkdtempSync(join(tmpdir(), "pult-tasks-"))
  log = []
  driver = newDriver()
  await open()
})

afterEach(async () => {
  await killSleepers()
  forgetProcess()
  rmSync(folder, { recursive: true, force: true })
})

test("task commands: valid and rejected examples", () => {
  for (const { name, to, message } of vectors.agent_valid) {
    const sent = expand(message)
    if (to === "plugin") assert.equal(problemOf(parse(Buffer.from(JSON.stringify(sent)))), null, name)
    else assert.deepEqual(JSON.parse(encode(sent).toString()), sent, name)
  }
  for (const { name, message, error } of vectors.agent_reject.filter(({ to }) => to === "plugin")) assert.equal(problemOf(expand(message)), error, name)
})

test("a long text is cut into strings, one that does not fit the channel is marked", () => {
  const letters = "a" + "😀".repeat(40000)
  const { text, truncated } = splitText(letters)
  assert.equal(text.join(""), letters)
  assert.ok(text.every((piece) => [...piece].length <= 16000 && piece.isWellFormed()))
  assert.equal(truncated, undefined)
  assert.deepEqual(splitText(""), { text: [] })
  const huge = "\u0001я".repeat(500000)
  const cut = splitText(huge)
  assert.equal(cut.truncated, true)
  assert.ok(huge.startsWith(cut.text.join("")))
  const line = encode({ type: "reply", id: "c".repeat(64), state: "error", ...cut, model: "я".repeat(200), turn_error: "e".repeat(64), turn_message: "\u0001".repeat(1000) })
  assert.ok(line.length > 1000000, "the line is nearly full")
})

test("the task is on the disk before the mode changes and the text is given", async () => {
  let atMode
  const { setMode } = driver
  driver.setMode = (...args) => {
    atMode ??= records()
    setMode(...args)
  }
  await tasks.commands.create(CREATE)
  assert.deepEqual(atMode.map(({ task, thread, mode, owes, end }) => ({ task, thread, mode, owes, end })), [{ task: "k1", thread: "thread-k1", mode: "full", owes: true, end: undefined }])
  assert.deepEqual(driver.did, ["mode full", "give ab"])
})

test("two equal commands at once give the text once", async () => {
  await Promise.all([tasks.commands.create(CREATE), tasks.commands.create(CREATE)])
  assert.deepEqual(driver.did, ["mode full", "give ab"])
})

test("a refused text: the mode is back, the task is forgotten, the next command starts anew", async () => {
  const { give } = driver
  driver.give = async () => { throw new Refusal("failed", "no") }
  await assert.rejects(tasks.commands.create(CREATE), refusal("failed"))
  assert.deepEqual([driver.did, files()], [["mode full", "mode ask"], []])
  assert.equal(await tasks.isUnattended(["thread-k1"]), false)
  driver.give = give
  await tasks.commands.create(CREATE)
  assert.equal(driver.did.at(-1), "give ab")
})

test("an error after the text was taken is a success", async () => {
  const { give } = driver
  driver.give = async (...args) => {
    await give(...args)
    throw new Error("late")
  }
  assert.deepEqual(await tasks.commands.create(CREATE), { thread: "thread-k1" })
})

test("a mode that could not be returned is returned after a restart", async () => {
  const { setMode } = driver
  driver.give = async () => { throw new Error("no") }
  driver.setMode = (thread, mode) => {
    if (mode === "ask") throw new Error("busy")
    setMode(thread, mode)
  }
  await assert.rejects(tasks.commands.create(CREATE), refusal("failed"))
  driver.setMode = setMode
  await restart()
  assert.equal(driver.modes.get("thread-k1"), "ask")
  assert.ok(records().every(({ owes }) => !owes))
  assert.ok(await tasks.commands.create(CREATE).catch(({ code }) => code === "failed"), "the number is free")
})

test("the mode of a deleted thread is not awaited", async () => {
  await tasks.commands.create(CREATE)
  driver.wake = async () => { throw new Refusal("gone") }
  await restart()
  assert.equal(records()[0].owes, undefined)
})

test("a task that cannot be saved is refused before anything is done", async () => {
  mkdirSync(join(folder, "tasks"), { recursive: true })
  writeFileSync(join(folder, "tasks", "demo"), "a file in place of the folder")
  await assert.rejects(tasks.commands.create(CREATE), refusal("failed"))
  assert.deepEqual([driver.did, driver.threads.size], [[], 0])
})

test("a broken record and a draft do not harm, old ones are removed", async () => {
  await tasks.commands.create(CREATE)
  const path = (name) => join(folder, "tasks", "demo", name)
  for (const name of ["bad.json", "half.tmp", "old.json", "old.tmp"]) writeFileSync(path(name), '{"task":"k')
  for (const name of ["old.json", "old.tmp"]) utimesSync(path(name), 1, 1)
  await restart()
  assert.deepEqual(files().filter((name) => name.length < 10).sort(), ["bad.json", "half.tmp"])
  assert.equal((await tasks.commands.result({ task: "k1" })).turn_error, "lost")
  assert.deepEqual(log, [])
})

test("a finished task is forgotten after its time", async () => {
  await tasks.commands.create(CREATE)
  driver.seen = { end: "done", isOpen: false, text: "ready" }
  assert.deepEqual((await tasks.commands.result({ task: "k1" })).text, ["ready"])
  change({ endedAt: Date.now() - TASK_TIMES.keepMs - 1 })
  await restart()
  assert.deepEqual(files(), [])
  assert.equal(tasks.knows("thread-k1"), false)
  driver.recalled = { end: "done" }
  assert.deepEqual(await tasks.commands.result({ task: "k1" }), { state: "done", text: ["recalled"], tokens: undefined, model: undefined })
  driver.recalled = { isOpen: true }
  assert.deepEqual(await tasks.commands.result({ task: "k1" }), { state: "working" })
  driver.recalled = {}
  assert.equal((await tasks.commands.result({ task: "k1" })).turn_error, "lost")
  assert.deepEqual(await tasks.commands.create(CREATE), { thread: "thread-k1" })
  assert.equal(await tasks.commands.stop({ task: "k1" }), undefined)
  assert.equal(driver.did.filter((one) => one.startsWith("give")).length, 1)
})

test("a task led by another living copy of the agent is not lost", async () => {
  await tasks.commands.create(CREATE)
  const other = await sleeper()
  change({ run: "other", pid: other.pid })
  await restart()
  assert.deepEqual(await tasks.commands.result({ task: "k1" }), { state: "working" })
  assert.deepEqual(await tasks.commands.create(CREATE), { thread: "thread-k1" })
  await assert.rejects(tasks.commands.stop({ task: "k1" }), refusal("failed"))
  assert.equal(await tasks.isUnattended(["thread-k1"]), false)
  await killSleepers()
  assert.equal((await tasks.commands.result({ task: "k1" })).turn_error, "lost")
  assert.equal(driver.modes.get("thread-k1"), "ask")
})

test("full access ends with the task, though another task goes on elsewhere", async () => {
  await tasks.commands.create(CREATE)
  await tasks.commands.create({ ...CREATE, task: "k2" })
  assert.equal(await tasks.isUnattended(["thread-k1"]), true)
  driver.look = async ({ record }) => ({ isTaken: true, works: new Map(), text: "", ...(record.task === "k1" ? { end: "done" } : { isOpen: true }) })
  assert.equal(await tasks.isUnattended(["thread-k1"]), false)
  assert.equal(await tasks.isUnattended(["thread-other", "thread-k2"]), true)
  assert.equal(await tasks.isUnattended(["thread-other"]), false)
})

test("two tasks at once for one thread: the second is refused", async () => {
  driver.threads.set("old", [])
  const { folder: _, ...fields } = { ...CREATE, thread: "old" }
  const both = await Promise.allSettled([tasks.commands.create(fields), tasks.commands.create({ ...fields, task: "k2", mode: "ask" })])
  assert.deepEqual(both.map(({ status, reason }) => reason?.code ?? status), ["fulfilled", "busy"])
  assert.deepEqual(driver.did, ["mode full", "give ab"])
})

test("the text of an error is limited", async () => {
  await tasks.commands.create(CREATE)
  driver.seen = { end: "error", isOpen: false, error: "e".repeat(100), note: "n".repeat(2000), text: "", model: "m".repeat(300) }
  const { turn_error: error, turn_message: note, model } = await tasks.commands.result({ task: "k1" })
  assert.deepEqual([error.length, note.length, model.length], [64, 1000, 200])
})

test("a task is not finished while its thread cannot be read", async () => {
  await tasks.commands.create(CREATE)
  driver.look = async () => { throw new Error("away") }
  tasks.notice("thread-k1")
  await pause(10)
  assert.deepEqual(log, ["a task is not checked, Error"])
  assert.equal(records()[0].end, undefined)
})
