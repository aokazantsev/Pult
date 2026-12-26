import assert from "node:assert/strict"
import { afterEach, beforeEach, test } from "node:test"
import { setTimeout as pause } from "node:timers/promises"
import { nameOfTask } from "../protocol.mjs"
import { FakePult, until } from "./fakePult.mjs"
import { OpenCodeTaskBench } from "./openCodeTaskBench.mjs"
import { DEMO, forgetProcess, GONE_MS, killSleepers, sleeper } from "./taskBench.mjs"

const THREAD = `ses_pult_${nameOfTask("k1")}`
const CREATE = { type: "create", task: "k1", folder: DEMO, mode: "full", text: ["a", "b"] }
const RESULT = { type: "result", task: "k1" }
const TURN = { thread: "ses_k1", by: "task", task: "k1" }
let pult
let bench
let code

beforeEach(async () => {
  pult = await new FakePult().start()
  bench = new OpenCodeTaskBench(pult)
  code = bench.code
})

afterEach(async () => {
  bench.close()
  await killSleepers()
  forgetProcess()
  await pult.finish()
})

const begin = async (fields) => {
  bench.start()
  await pult.synced()
  await pult.ask({ ...CREATE, ...fields })
  bench.turn(TURN)
}

const ended = async () => {
  let result
  for (let attempt = 0; attempt < 100; attempt++) {
    result = await pult.ask(RESULT)
    if (result.state !== "working") return result
    await pause(10)
  }
  return result
}

const child = (id, { state = "completed" } = {}) => ({
  type: "synthetic", text: `<background-result kind="subagent" sessionID="${id}" state="${state}">`, metadata: { source: "subagent", childID: id, state: "completed" },
})

test("create: folder, title, model, the text in one piece", async () => {
  await begin({ title: "Check", model: "lab/lab" })
  assert.deepEqual(code.calls, [
    ["create", THREAD, { folder: DEMO, title: "Check", model: { providerID: "lab", id: "lab" } }],
    ["prompt", THREAD, { id: `msg_pult_${nameOfTask("k1")}`, text: "ab", delivery: "queue" }],
  ])
})

test("an unknown model is refused before the thread, in a folder of another copy the agent decides", async () => {
  bench.start()
  await pult.synced()
  assert.equal((await pult.ask({ ...CREATE, model: "lab/none" })).error, "model")
  assert.equal(code.calls.length, 0)
  assert.equal((await pult.ask({ ...CREATE, model: "lab/none", folder: "D:\\other" })).thread, THREAD)
})

test("tokens and the model are of the answers of the task", async () => {
  await begin()
  const answer = (tokens) => code.message(THREAD, { type: "assistant", model: { providerID: "lab", id: "lab" }, tokens, content: [{ type: "text", text: "x" }] })
  answer({ input: 10, output: 1 })
  answer({ input: 20, output: 2 })
  code.finish(THREAD)
  code.begin(THREAD, { type: "user", text: "person" })
  answer({ input: 500, output: 500 })
  const { tokens, model } = await ended()
  assert.deepEqual([tokens, model], [{ input: 30, output: 3 }, "lab/lab"])
})

test("an answer is counted once, however often the turn is looked at", async () => {
  await begin()
  code.message(THREAD, { type: "assistant", tokens: { input: 10, output: 1 }, content: [{ type: "text", text: "x" }] })
  for (let look = 0; look < 3; look++) await pult.ask(RESULT)
  code.finish(THREAD)
  assert.deepEqual((await ended()).tokens, { input: 10, output: 1 })
})

test("compaction in the middle of the task loses neither the turn nor the work", async () => {
  await begin()
  const { pid } = await sleeper()
  code.answer(THREAD, "early")
  code.runInBackground(THREAD, { shellID: "sh_1", pid })
  await pult.ask(RESULT)
  code.of(THREAD).context.splice(0, Infinity, { id: "msg_c", type: "compaction", status: "completed", time: { created: 1 } })
  code.emit("session.compaction.ended", { sessionID: THREAD })
  code.finish(THREAD)
  assert.equal((await pult.ask(RESULT)).state, "working")
  code.begin(THREAD, { type: "synthetic", text: "<background-result kind=\"shell\" state=\"completed\">", metadata: { shellID: "sh_1" } })
  assert.equal((await pult.ask(RESULT)).state, "working")
  code.finish(THREAD)
  const { state, text } = await ended()
  assert.deepEqual([state, text], ["done", ["early"]])
})

test("history that a person has cut off is not counted again and again", async () => {
  await begin()
  const answer = { type: "assistant", tokens: { input: 10, output: 1 }, content: [{ type: "text", text: "x" }] }
  const { pid } = await sleeper()
  code.message(THREAD, answer)
  code.runInBackground(THREAD, { shellID: "sh_1", pid })
  code.finish(THREAD)
  await pult.ask(RESULT)
  code.of(THREAD).context.pop()
  for (let look = 0; look < 3; look++) await pult.ask(RESULT)
  code.finish(THREAD)
  await pult.ask(RESULT)
  code.begin(THREAD, { type: "synthetic", text: "<background-result kind=\"shell\" state=\"completed\">", metadata: { shellID: "sh_1" } })
  code.finish(THREAD)
  assert.deepEqual((await ended()).tokens, { input: 10, output: 1 })
})

for (const isOld of [true, false]) {
  test(`a person cuts off the turn of the task, ${isOld ? "earlier turns stay" : "nothing stays"}`, async () => {
    if (isOld) code.begin(code.add("old"), { type: "user", text: "earlier" })
    if (isOld) code.finish("old")
    const thread = isOld ? "old" : THREAD
    bench.start()
    await pult.synced()
    const { folder, ...fields } = CREATE
    await pult.ask({ ...fields, mode: "full", ...(isOld ? { thread } : { folder }) })
    code.begin(thread, { id: `msg_pult_${nameOfTask("k1")}`, type: "user", text: "a" })
    const child = await sleeper()
    code.runInBackground(thread, { shellID: "sh_1", pid: child.pid })
    code.finish(thread)
    await pult.ask(RESULT)
    const { context } = code.of(thread)
    context.splice(context.findIndex(({ id }) => id.startsWith("msg_pult_")))
    child.kill()
    for (const text of ["one", "two"]) {
      code.begin(thread, { type: "user", text })
      await pult.ask(RESULT)
      code.finish(thread)
    }
    assert.equal((await ended()).state, "done")
    code.begin(thread, { type: "user", text: "three" })
    code.askPermission(thread, "per_1")
    await pause(100)
    assert.equal(code.calls.some(([type]) => type === "permission"), false)
  })
}

test("a subagent that goes on after its first answer is still awaited", async () => {
  await begin()
  code.add("ses_c", { parentID: THREAD })
  code.runInBackground(THREAD, { sessionID: "ses_c" })
  code.finish(THREAD)
  code.begin("ses_c", { type: "user", text: "do" })
  const { pid } = await sleeper()
  code.runInBackground("ses_c", { shellID: "sh_1", pid })
  code.finish("ses_c")
  code.begin(THREAD, child("ses_c", { state: "running" }))
  code.finish(THREAD)
  await pause(GONE_MS * 2)
  assert.equal((await pult.ask(RESULT)).state, "working")
  code.begin("ses_c", { type: "synthetic", text: "<background-result kind=\"shell\" state=\"completed\">", metadata: { shellID: "sh_1" } })
  code.finish("ses_c")
  code.begin(THREAD, child("ses_c"))
  code.answer(THREAD, "late")
  code.finish(THREAD)
  assert.deepEqual((await ended()).text, ["late"])
})

test("a subagent that never reports does not hold the task", async () => {
  await begin()
  code.add("ses_c", { parentID: THREAD })
  code.runInBackground(THREAD, { sessionID: "ses_c" })
  code.finish(THREAD)
  code.begin("ses_c", { type: "user", text: "do" })
  assert.equal((await pult.ask(RESULT)).state, "working")
  code.finish("ses_c")
  assert.equal((await ended()).state, "done")
})

test("work that returns into a turn of a person does not make the turn a turn of the task", async () => {
  await begin()
  const { pid } = await sleeper()
  code.answer(THREAD, "of the task")
  code.runInBackground(THREAD, { shellID: "sh_1", pid })
  code.finish(THREAD)
  code.begin(THREAD, { type: "user", text: "person" })
  code.message(THREAD, { type: "synthetic", text: "<background-result kind=\"shell\" state=\"completed\">", metadata: { shellID: "sh_1" } })
  code.answer(THREAD, "to the person")
  const { state, text } = await ended()
  assert.deepEqual([state, text], ["done", ["of the task"]])
})

test("a subagent is stopped once: later it may work for a person", async () => {
  await begin()
  code.add("ses_c", { parentID: THREAD })
  code.runInBackground(THREAD, { sessionID: "ses_c" })
  await pult.ask({ type: "stop", task: "k1" })
  code.begin("ses_c", { type: "user", text: "person" })
  await pult.ask({ type: "stop", task: "k1" })
  assert.equal(code.calls.filter(([type, id]) => type === "interrupt" && id === "ses_c").length, 1)
})

test("stop reaches the background work of a subagent", async () => {
  await begin()
  let isDead = false
  const { pid } = await sleeper(() => { isDead = true })
  code.add("ses_c", { parentID: THREAD })
  code.runInBackground(THREAD, { sessionID: "ses_c" })
  code.begin("ses_c", { type: "user", text: "do" })
  code.runInBackground("ses_c", { shellID: "sh_1", pid })
  await pult.ask({ type: "stop", task: "k1" })
  await until(() => isDead, "the command is dead")
  assert.deepEqual(code.calls.filter(([type]) => type === "interrupt").map(([, id]) => id), [THREAD, "ses_c"])
})

test("a request of the time before the plugin came is answered too", async () => {
  await begin()
  bench.close()
  code.askPermission(THREAD, "per_1")
  bench.start()
  await until(() => code.calls.some(([type]) => type === "permission"), "allowed")
  assert.deepEqual(code.calls.at(-1), ["permission", "per_1", { decision: "once" }])
})

test("a question that does not take text is cancelled, an unanswered one is left to a person", async () => {
  await begin()
  const field = { key: "q0", title: "Color", type: "string", options: [{ value: "red", label: "Red" }] }
  code.askForm(THREAD, "frm_1", [field])
  await until(() => code.calls.some(([type, id]) => type === "cancel" && id === "frm_1"), "cancelled")
  bench.close()
  const { connections: { length } } = pult
  const ctx = code.context()
  ctx.permission.reply = async () => { throw new Error("away") }
  code.context = () => ctx
  bench.start()
  await pult.synced(length + 1)
  code.askPermission(THREAD, "per_1")
  await pult.wait("request")
  assert.deepEqual(bench.log, ["a request is left to a person, Error"])
})

test("several answers get the same text as a list", async () => {
  await begin()
  code.askForm(THREAD, "frm_1", [{ key: "q0", title: "Color", type: "multiselect", custom: true, options: [{ value: "red", label: "Red" }] }])
  const [, , { q0 }] = await until(() => code.calls.find(([type]) => type === "form"), "answered")
  assert.match(q0[0], /Человека рядом нет/)
})

test("a task of a folder without its own copy: commands and history go through another copy", async () => {
  bench.start()
  await pult.synced()
  await pult.ask({ ...CREATE, folder: "D:\\other" })
  bench.turn(TURN)
  bench.text({ thread: "ses_k1", text: "done there" })
  bench.turn_end({ thread: "ses_k1", outcome: "ok" })
  assert.deepEqual((await ended()).text, ["done there"])
  assert.equal((await pult.ask({ type: "history", thread: THREAD, since: 0 })).error, undefined)
  assert.equal(pult.of("thread").find(({ thread }) => thread === THREAD).folder, "D:\\other")
  code.add("ses_other", { directory: "D:\\other" })
  assert.equal((await pult.ask({ type: "history", thread: "ses_other", since: 0 })).error, "gone")
})

test("a deleted thread: the task is gone and holds nothing", async () => {
  await begin()
  code.sessions.delete(THREAD)
  code.emit("session.deleted", { sessionID: THREAD })
  assert.equal((await pult.ask(RESULT)).error, "gone")
  assert.equal((await pult.ask({ type: "stop", task: "k1" })).error, "gone")
})

test("without what a task needs create is not promised", async () => {
  const ctx = code.context()
  delete ctx.permission.reply
  code.context = () => ctx
  bench.start()
  await pult.synced()
  assert.deepEqual(bench.agent.can, ["send", "interrupt"])
  assert.equal((await pult.ask(CREATE)).error, "unsupported")
})
