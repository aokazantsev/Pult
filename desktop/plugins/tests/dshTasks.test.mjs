import assert from "node:assert/strict"
import { afterEach, beforeEach, test } from "node:test"
import { setTimeout as pause } from "node:timers/promises"
import { nameOfTask } from "../protocol.mjs"
import { DshTaskBench } from "./dshTaskBench.mjs"
import { FakePult, until } from "./fakePult.mjs"
import { DEMO, forgetProcess, GONE_MS } from "./taskBench.mjs"

const THREAD = `pult-${nameOfTask("k1")}`
const CREATE = { type: "create", task: "k1", folder: DEMO, mode: "full", text: ["a", "b"] }
const RESULT = { type: "result", task: "k1" }
const TURN = { thread: "ses_k1", by: "task", task: "k1" }
const END = { thread: "ses_k1", outcome: "ok" }
let pult
let bench
let dsh

beforeEach(async () => {
  pult = await new FakePult().start()
  bench = new DshTaskBench(pult)
  dsh = bench.dsh
  bench.start()
  await pult.synced()
})

afterEach(async () => {
  bench.close()
  forgetProcess()
  await pult.finish()
})

const begin = async (fields) => {
  await pult.ask({ ...CREATE, ...fields })
  bench.turn(TURN)
}

const settled = (childId) => ({ id: `settled-${childId}`, source: { kind: "subagent-settled", senderSessionId: childId }, content: [{ type: "text", text: "finished" }] })

const startChild = () => {
  const child = dsh.session("child", { cwd: DEMO, origin: "subagent", parentSession: THREAD })
  dsh.emit(dsh.live.get(THREAD), "subagent/catalog", { childId: "child" })
  dsh.emit(child, "turn/start", { turn: 1 })
  return child
}

const state = async () => (await pult.ask(RESULT)).state

test("create: folder, model, mode, the text in one piece", async () => {
  await begin({ model: "lab/lab" })
  const [create, model, preset, [, prompt]] = dsh.calls
  assert.deepEqual([create, model, preset], [["create", THREAD, DEMO], ["model", THREAD, { provider: "lab", model: "lab" }], ["preset", THREAD, "danger-full-access"]])
  assert.deepEqual([prompt.sessionId, prompt.mode, prompt.content[0].text], [THREAD, "queue", "ab"])
  assert.equal((await pult.wait("entry")).send, undefined)
})

test("an unknown model and an agent without modes: refused before the thread", async () => {
  assert.equal((await pult.ask({ ...CREATE, model: "lab/none" })).error, "model")
  dsh.permissionPresets = undefined
  assert.equal((await pult.ask(CREATE)).error, "unsupported")
  assert.deepEqual(dsh.calls, [])
})

test("tokens and the model are of the turns of the task", async () => {
  await begin()
  bench.text({ thread: "ses_k1", text: "one" })
  bench.text({ thread: "ses_k1", text: "two" })
  bench.turn_end(END)
  bench.turn({ thread: "ses_k1", by: "person" })
  bench.text({ thread: "ses_k1", text: "three" })
  const { text, tokens, model } = await pult.ask(RESULT)
  assert.deepEqual([text, tokens, model], [["two"], { input: 6, output: 4 }, "lab/lab"])
})

test("a mode that a person has made stricter is not touched", async () => {
  await begin()
  dsh.presets.set(THREAD, "read-only")
  bench.turn_end(END)
  assert.equal(await state(), "done")
  assert.equal(dsh.presets.get(THREAD), "read-only")
  await pult.ask({ ...CREATE, task: "k2", folder: undefined, thread: THREAD, mode: "ask" })
  assert.equal(dsh.presets.get(THREAD), "read-only")
})

test("a subagent is awaited until its report has started a turn", async () => {
  await begin()
  const child = startChild()
  bench.turn_end(END)
  await pause(GONE_MS * 2)
  assert.equal(await state(), "working")
  dsh.emit(child, "turn/end", { turn: 1, reason: { kind: "completed" } })
  dsh.begin(dsh.live.get(THREAD), settled("child"))
  bench.text({ thread: "ses_k1", text: "late" })
  assert.equal(await state(), "working")
  bench.turn_end(END)
  assert.deepEqual((await pult.ask(RESULT)).text, ["late"])
})

test("a subagent that was given more work is awaited again", async () => {
  await begin()
  const child = startChild()
  dsh.emit(child, "turn/end", { turn: 1, reason: { kind: "completed" } })
  dsh.emit(dsh.live.get(THREAD), "user/message", settled("child"))
  dsh.emit(child, "turn/start", { turn: 2 })
  bench.turn_end(END)
  assert.equal(await state(), "working")
  dsh.emit(child, "turn/end", { turn: 2, reason: { kind: "completed" } })
  await until(() => !bench.log.length, "no errors")
  await pause(GONE_MS * 3)
  assert.equal(await state(), "done")
})

test("a message of a subagent starts a turn of the task", async () => {
  await begin()
  startChild()
  bench.turn_end(END)
  dsh.begin(dsh.live.get(THREAD), { id: "m1", source: { kind: "agent-message", senderSessionId: "child" }, content: [{ type: "text", text: "news" }] })
  bench.text({ thread: "ses_k1", text: "heard" })
  await pult.ask({ type: "stop", task: "k1" })
  assert.deepEqual((await pult.ask(RESULT)).text, ["heard"])
  assert.deepEqual(dsh.calls.filter(([type]) => ["cancel", "interruptByUser"].includes(type)), [["cancel", THREAD], ["interruptByUser", "child"]])
})

for (const isAsked of [true, false]) {
  test(`a subagent of a stopped task works for a person later, ${isAsked ? "asked in the thread" : "asked in its own thread"}`, async () => {
    await begin()
    const child = startChild()
    dsh.emit(child, "turn/end", { turn: 1, reason: { kind: "completed" } })
    dsh.emit(dsh.live.get(THREAD), "user/message", settled("child"))
    await pult.ask({ type: "stop", task: "k1" })
    bench.turn_end({ thread: "ses_k1", outcome: "aborted" })
    if (isAsked) {
      bench.turn({ thread: "ses_k1", by: "person" })
      bench.turn_end(END)
    }
    dsh.emit(child, "turn/start", { turn: 2 })
    dsh.emit(child, "turn/end", { turn: 2, reason: { kind: "completed" } })
    dsh.begin(dsh.live.get(THREAD), settled("child"))
    await pause(GONE_MS)
    assert.deepEqual(dsh.calls.filter(([type]) => ["cancel", "interruptByUser"].includes(type)), [["cancel", THREAD]])
  })
}

test("a subagent that a person has given work does not write into the task that waits", async () => {
  await begin()
  bench.background({ task: "k1", work: "w1", state: "started" })
  const child = startChild()
  dsh.emit(child, "turn/end", { turn: 1, reason: { kind: "completed" } })
  dsh.emit(dsh.live.get(THREAD), "user/message", settled("child"))
  bench.text({ thread: "ses_k1", text: "of the task" })
  bench.turn_end(END)
  bench.turn({ thread: "ses_k1", by: "person" })
  bench.turn_end(END)
  dsh.begin(dsh.live.get(THREAD), settled("child"))
  bench.text({ thread: "ses_k1", text: "to the person" })
  bench.turn_end(END)
  assert.equal(await state(), "working")
  bench.background({ task: "k1", work: "w1", state: "gone" })
  await pause(GONE_MS * 4)
  assert.deepEqual((await pult.ask(RESULT)).text, ["of the task"])
})

test("a question of a person does not make the task forget the subagent it waits for", async () => {
  await begin()
  const child = startChild()
  bench.turn_end(END)
  await state()
  bench.turn({ thread: "ses_k1", by: "person" })
  bench.turn_end(END)
  dsh.begin(dsh.live.get(THREAD), { id: "m1", source: { kind: "agent-message", senderSessionId: "child" }, content: [{ type: "text", text: "news" }] })
  bench.text({ thread: "ses_k1", text: "heard" })
  dsh.emit(dsh.live.get(THREAD), "user/message", settled("child"))
  bench.turn_end(END)
  assert.equal(await state(), "working", "the child still works after its report")
  dsh.emit(child, "turn/end", { turn: 1, reason: { kind: "completed" } })
  await pause(GONE_MS * 4)
  const { state: end, text } = await pult.ask(RESULT)
  assert.deepEqual([end, text], ["done", ["heard"]])
})

test("a message of a subagent that outlives the stop does not go on with the task", async () => {
  await begin()
  startChild()
  await pult.ask({ type: "stop", task: "k1" })
  bench.turn_end({ thread: "ses_k1", outcome: "aborted" })
  dsh.begin(dsh.live.get(THREAD), { id: "m1", source: { kind: "agent-message", senderSessionId: "child" }, content: [{ type: "text", text: "news" }] })
  await pause(GONE_MS)
  assert.equal(dsh.calls.filter(([type]) => type === "cancel").length, 2)
})

test("a stopped task that has not begun leaves the queue", async () => {
  await pult.ask(CREATE)
  assert.equal(dsh.inboxOf(THREAD).nextTurn.length, 1)
  await pult.ask({ type: "stop", task: "k1" })
  assert.equal(dsh.inboxOf(THREAD).nextTurn.length, 0)
  assert.equal(await state(), "stopped")
  assert.equal(dsh.presets.get(THREAD), "workspace-write")
})

test("a task in a thread that is not loaded", async () => {
  bench.add("ses_1")
  dsh.cold.set("ses_1", dsh.live.get("ses_1"))
  dsh.live.delete("ses_1")
  assert.deepEqual(await pult.ask({ type: "create", task: "k1", thread: "ses_1", mode: "full", text: ["a"] }).then(({ thread }) => thread), "ses_1")
  assert.equal(dsh.presets.get("ses_1"), "danger-full-access")
})

test("when the plugin cannot tell whose request it is, a person answers", async () => {
  await begin()
  const session = dsh.live.get(THREAD)
  const { get } = dsh.sessions
  let reads = 0
  dsh.sessions.get = (id) => {
    if (reads++ === 0) throw new Error("away")
    return get(id)
  }
  const shown = dsh.request("approval/request", { agent: { session }, toolName: "pwsh" })
  await until(() => shown.shown, "the window is shown")
  dsh.sessions.get = get
  shown.answer("rejected")
  assert.equal(await shown.result, "rejected")
})
