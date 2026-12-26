import assert from "node:assert/strict"
import { readFileSync, writeFileSync } from "node:fs"
import { join } from "node:path"
import { afterEach, beforeEach, test } from "node:test"
import { setTimeout as pause } from "node:timers/promises"
import { LIMITS } from "../channel.mjs"
import { DshAgent, apply, entriesOf } from "../dsh.mjs"
import { isBlank } from "../protocol.mjs"
import { FakeDsh } from "./fakeDsh.mjs"
import { FakePult, until } from "./fakePult.mjs"
import { RemoteError } from "./remoteError.mjs"

const recorded = JSON.parse(readFileSync(new URL("fixtures/dsh-events.json", import.meta.url), "utf8"))
const FAST = { ...LIMITS, stepMs: 300, retryMs: [10, 20, 40] }
const COLOR = { id: "color", question: "Which color?", header: "Color", options: [{ label: "Red", description: "warm" }, { label: "Blue" }] }
let pult
let dsh
let log

beforeEach(async () => {
  pult = await new FakePult().start()
  dsh = new FakeDsh()
  log = []
})

afterEach(async () => {
  dsh.dispose()
  await pult.finish()
})

const start = () => new DshAgent(dsh, (text) => log.push(text), [pult.data], FAST).start()

const connected = async () => {
  start()
  await pult.synced()
}

const working = async (id, header) => {
  const session = dsh.session(id, header)
  dsh.emit(session, "turn/start", { turn: 1 })
  return session
}

const types = () => pult.messages.slice(pult.messages.findIndex((message) => message.type === "synced") + 1).map((message) => message.type)
const permission = (session, extra) => dsh.request("approval/request", { agent: { session }, toolName: "pwsh", ...extra })
const question = (session, questions = [COLOR], extra) => dsh.request("user-questions/request", { agent: { session }, questions, ...extra })
const flush = () => pult.ask({ type: "folders" })

test("recorded turn: allow, reject, question, steer, stop, model error", async () => {
  await connected()
  const session = dsh.session()
  for (const { type, data, time } of recorded) dsh.emit(session, type, data, time)
  await flush()
  const seen = pult.messages.filter((message) => ["thread", "entry"].includes(message.type)).map((message) =>
    (message.type === "thread" ? [message.status, message.title, message.error] : [message.kind, message.key]).filter((part) => part !== undefined).join(" "))
  assert.deepEqual(seen, [
    "working",
    "user message-1", "working LAB tool pwsh {\"command\": \"echo", "tool_call call:toolu_1", "working lab title",
    "tool_result result:toolu_1", "assistant message-7:0", "done lab title",
    "working lab title", "user message-8", "tool_call call:toolu_2", "tool_result result:toolu_2", "assistant message-11:0", "done lab title",
    "working lab title", "user message-12", "tool_call call:toolu_3", "tool_result result:toolu_3", "assistant message-15:0", "done lab title",
    "working lab title", "user message-16", "assistant message-17:0", "user message-18", "assistant message-19:0", "done lab title",
    "working lab title", "user message-20", "assistant message-21:0", "done lab title",
    "working lab title", "user message-22", "done lab title",
    "working lab title", "user message-23", "notice error:93", "error lab title INVALID_REQUEST",
  ])
  const entries = pult.of("entry")
  assert.deepEqual(entries.find((entry) => entry.key === "call:toolu_1"), {
    type: "entry", thread: "session-1", key: "call:toolu_1", at: 1798193212, kind: "tool_call", call: "toolu_1", tool: "pwsh", summary: "lab",
    input: { command: "echo allow", description: "lab", sandbox_permissions: "danger-full-access", justification: "lab" },
  })
  assert.deepEqual(entries.filter((entry) => entry.kind === "tool_result").map((entry) => [entry.call, entry.error]), [["toolu_1", false], ["toolu_2", true], ["toolu_3", false]])
  assert.equal(pult.of("thread")[0].folder, "D:\\work\\demo")
  assert.deepEqual(log, [])
})

test("history gives the same entries as the live feed", async () => {
  await connected()
  const session = dsh.session()
  dsh.pageSize = 7
  for (const { type, data, time } of recorded) dsh.emit(session, type, data, time)
  await flush()
  const live = pult.of("entry")
  const reply = await pult.ask({ type: "history", thread: "session-1", since: 0 })
  assert.equal(reply.error, undefined)
  const history = pult.of("entry").slice(live.length)
  assert.deepEqual(history.map(({ history: id, ...entry }) => entry), live)
  assert.ok(history.every((entry) => entry.history === reply.id))
})

test("history starts at since and does not read older pages", async () => {
  await connected()
  const session = dsh.session()
  for (let second = 0; second < 40; second++) {
    dsh.put(session, "user/message", { id: `m${second}`, source: { kind: "user" }, content: [{ type: "text", text: "x" }] }, second * 1000 + 999)
  }
  dsh.pageSize = 10
  await pult.ask({ type: "history", thread: "session-1", since: 25 })
  assert.deepEqual(pult.of("entry").map((entry) => entry.at), Array.from({ length: 15 }, (_, index) => index + 25))
  assert.deepEqual(dsh.calls.map((call) => call[2]), [undefined, 30])
  assert.equal(pult.messages.findIndex((message) => message.type === "thread") < pult.messages.findIndex((message) => message.type === "entry"), true)
})

test("history of a cold thread and of a subagent", async () => {
  await connected()
  const cold = dsh.session("session-cold")
  cold.title = "Old thread"
  dsh.put(cold, "turn/start", { turn: 1 })
  dsh.put(cold, "turn/end", { turn: 1, reason: { kind: "error", error: { message: "no money", code: "QUOTA" } } })
  dsh.live.delete(cold.id)
  dsh.cold.set(cold.id, cold)
  await pult.ask({ type: "history", thread: "session-cold", since: 0 })
  assert.deepEqual(pult.of("thread"), [{ type: "thread", thread: "session-cold", folder: "D:\\work\\demo", title: "Old thread", status: "error", error: "QUOTA" }])
  assert.equal(pult.of("entry")[0].text, "no money")
  dsh.session("session-child", { origin: "subagent", parentSession: "session-cold" })
  await pult.ask({ type: "history", thread: "session-child", since: 0 })
  assert.deepEqual(dsh.calls.at(-1)[1], { kind: "subagent", parentSessionId: "session-cold", childSessionId: "session-child", mode: "unknown" })
  assert.equal((await pult.ask({ type: "history", thread: "session-none", since: 0 })).error, "gone")
})

test("state at connection: working and asking threads, parent first, then synced", async () => {
  const parent = await working("session-parent")
  dsh.put(parent, "session/title", { title: "Parent" })
  await working("session-child", { origin: "subagent", parentSession: "session-parent" })
  dsh.live = new Map([...dsh.live].reverse())
  const idle = dsh.session("session-idle")
  dsh.put(idle, "turn/start", { turn: 1 })
  const orphan = dsh.session("session-orphan")
  dsh.put(orphan, "turn/end", { turn: 1, reason: { kind: "completed" } })
  await connected()
  assert.deepEqual(pult.messages.slice(2), [
    { type: "thread", thread: "session-parent", folder: "D:\\work\\demo", title: "Parent", status: "working" },
    { type: "thread", thread: "session-child", folder: "D:\\work\\demo", parent: "session-parent", status: "working" },
    { type: "synced" },
  ])
})

test("a side conversation has no parent, a thread without a folder is not named", async () => {
  await connected()
  await working("session-side", { origin: "side", parentSession: "session-main" })
  await working("session-homeless", { cwd: undefined })
  await flush()
  assert.deepEqual(pult.of("thread").map((thread) => [thread.thread, thread.parent]), [["session-side", undefined]])
})

test("permission: allow from the phone answers first and dismisses the window", async () => {
  await connected()
  const session = await working()
  dsh.emit(session, "tool/call", { callId: "call-1", name: "pwsh", arguments: '{"command":"echo one"}' })
  const shown = permission(session, { callId: "call-1", reason: "leave the\n sandbox", signal: new AbortController().signal })
  const request = await pult.wait("request")
  assert.deepEqual({ ...request, request: "" }, {
    type: "request", thread: "session-1", request: "", kind: "permission", tool: "pwsh", summary: "leave the sandbox", input: { command: "echo one" }, reason_allowed: false,
  })
  assert.equal(shown.shown, true)
  const reply = await pult.ask({ type: "answer", thread: "session-1", request: request.request, decision: "allow" })
  assert.deepEqual(reply, { type: "reply", id: reply.id })
  assert.equal(await shown.result, "allowed-once")
  assert.equal(shown.dismissed, true)
  assert.equal(pult.of("request_closed").length, 0)
  assert.equal((await pult.ask({ type: "answer", thread: "session-1", request: request.request, decision: "deny" })).error, "gone")
})

test("permission: deny, no reason, no call", async () => {
  await connected()
  const shown = permission(await working())
  const request = await pult.wait("request")
  assert.equal(request.summary, "pwsh")
  assert.equal("input" in request, false)
  assert.equal((await pult.ask({ type: "answer", thread: "session-1", request: request.request, answers: [{ question: "q0", selected: [] }] })).error, "failed")
  assert.equal((await pult.ask({ type: "answer", thread: "other", request: request.request, decision: "deny" })).error, "gone")
  assert.equal(shown.settled, false)
  await pult.ask({ type: "answer", thread: "session-1", request: request.request, decision: "deny" })
  assert.equal(await shown.result, "rejected")
})

test("permission: the window answers first", async () => {
  await connected()
  const shown = permission(await working())
  const { request } = await pult.wait("request")
  shown.answer("allowed-once")
  assert.equal(await shown.result, "allowed-once")
  assert.deepEqual(await pult.wait("request_closed"), { type: "request_closed", thread: "session-1", request })
  assert.equal((await pult.ask({ type: "answer", thread: "session-1", request, decision: "allow" })).error, "gone")
})

test("stop: the request closes before the status, the window decides the outcome", async () => {
  await connected()
  const session = await working()
  const turn = new AbortController()
  const shown = permission(session, { signal: turn.signal })
  await pult.wait("request")
  turn.abort(new Error("stopped"))
  dsh.emit(session, "turn/end", { turn: 1, reason: { kind: "aborted", reason: { kind: "user" } } })
  await assert.rejects(shown.result, /stopped/)
  await flush()
  assert.deepEqual(types(), ["thread", "request", "request_closed", "thread", "reply"])
  assert.equal(pult.of("thread").at(-1).status, "done")
})

test("end of the turn and disposal close a request that nobody has cancelled", async () => {
  await connected()
  const session = await working()
  permission(session)
  dsh.emit(session, "turn/end", { turn: 1, reason: { kind: "completed" } })
  permission(session)
  dsh.listeners.get("session/disposed")(session)
  await flush()
  assert.deepEqual(types(), ["thread", "request", "request_closed", "thread", "request", "request_closed", "reply"])
})

test("a withdrawn request closes even when the window keeps it", async () => {
  await connected()
  const session = await working()
  const turn = new AbortController()
  dsh.listeners.get("approval/request")({ agent: { session }, toolName: "pwsh", signal: turn.signal }, () => new Promise(() => {}))
  await pult.wait("request")
  turn.abort(new Error("timeout"))
  await pult.wait("request_closed")
})

test("a thread that was unloaded is read again", async () => {
  await connected()
  const session = await working()
  dsh.listeners.get("session/disposed")(session)
  dsh.put(session, "session/title", { title: "Changed" })
  dsh.say(session, "hello")
  await pult.wait("entry")
  assert.equal(pult.of("thread").at(-1).title, "Changed")
})

test("question: options, several options, own text", async () => {
  await connected()
  const session = await working()
  const both = { ...COLOR, id: "many", multiSelect: true, detail: "Pick all", header: undefined }
  const shown = question(session, [COLOR, both])
  const { request, questions } = await pult.wait("request")
  assert.deepEqual(questions, [
    { id: "q0", header: "Color", question: "Which color?", multi: false, other: true, options: [{ id: "o0", label: "Red", description: "warm" }, { id: "o1", label: "Blue" }] },
    { id: "q1", question: "Which color?\n\nPick all", multi: true, other: true, options: [{ id: "o0", label: "Red", description: "warm" }, { id: "o1", label: "Blue" }] },
  ])
  const answer = (...answers) => pult.ask({ type: "answer", thread: "session-1", request, answers })
  const good = { question: "q0", selected: ["o1"] }
  for (const bad of [
    [good], [good, good], [good, { question: "q1", selected: [] }], [good, { question: "q1", selected: ["o0", "o0"] }],
    [good, { question: "q1", selected: ["o7"] }], [good, { question: "q1", selected: [], other: " " }],
    [{ question: "q0", selected: ["o0", "o1"] }, { question: "q1", selected: ["o0"] }],
    [{ question: "q0", selected: ["o0"], other: "Green" }, { question: "q1", selected: ["o0"] }],
  ]) assert.equal((await answer(...bad)).error, "failed", JSON.stringify(bad))
  assert.equal((await pult.ask({ type: "answer", thread: "session-1", request, decision: "allow" })).error, "failed")
  assert.equal(shown.settled, false)
  assert.equal((await answer({ question: "q1", selected: ["o0", "o1"], other: "Green" }, good)).error, undefined)
  assert.deepEqual(await shown.result, { answers: [{ id: "color", selected: ["Blue"] }, { id: "many", selected: ["Red", "Blue"], custom: "Green" }] })
})

test("question: own text only", async () => {
  await connected()
  const shown = question(await working())
  const { request } = await pult.wait("request")
  await pult.ask({ type: "answer", thread: "session-1", request, answers: [{ question: "q0", selected: [], other: "Green" }] })
  assert.deepEqual(await shown.result, { answers: [{ id: "color", selected: [], custom: "Green" }] })
})

test("question: an approval card does not take own text", async () => {
  await connected()
  question(await working(), [{ ...COLOR, intent: { kind: "approval", approve: "Red", reject: "Blue" } }])
  const { request, questions } = await pult.wait("request")
  assert.equal(questions[0].other, false)
  assert.equal((await pult.ask({ type: "answer", thread: "session-1", request, answers: [{ question: "q0", selected: [], other: "Green" }] })).error, "failed")
})

test("question that does not fit the channel stays in the window", async () => {
  await connected()
  const session = await working()
  const option = { label: "x" }
  const forms = [Array(5).fill(COLOR), [{ ...COLOR, options: Array(9).fill(option) }], [{ ...COLOR, options: undefined }], [{ ...COLOR, options: [] }]]
  for (const [index, questions] of forms.entries()) {
    const shown = question(session, questions)
    const request = await pult.wait("request", index + 1)
    assert.deepEqual(request, { type: "request", thread: "session-1", request: request.request, kind: "other" })
    assert.equal((await pult.ask({ type: "answer", thread: "session-1", request: request.request, answers: [{ question: "q0", selected: ["o0"] }] })).error, "failed")
    shown.answer({ answers: [] })
    await shown.result
    await pult.wait("request_closed", index + 1)
  }
})

test("question: refusal in the window reaches the agent unchanged", async () => {
  await connected()
  const shown = question(await working())
  await pult.wait("request")
  const refusal = Object.assign(new Error("closed"), { code: "ASK_ABORTED" })
  shown.fail(refusal)
  await assert.rejects(shown.result, (error) => error === refusal)
  await pult.wait("request_closed")
})

test("without Pult the window works, the request is named later with the same key", async () => {
  await pult.stop()
  start()
  const session = await working()
  const first = permission(session)
  const second = question(session)
  first.answer("rejected")
  assert.equal(await first.result, "rejected")
  await pult.start()
  await pult.synced()
  const [request] = pult.of("request")
  assert.equal(pult.of("request").length, 1)
  assert.equal(request.kind, "choice")
  pult.last.socket.destroy()
  await pult.synced(2)
  assert.deepEqual(pult.of("request"), [request])
  assert.equal(pult.of("thread")[0].thread, "session-1")
  await pult.ask({ type: "answer", thread: "session-1", request: request.request, answers: [{ question: "q0", selected: ["o0"] }] })
  assert.deepEqual(await second.result, { answers: [{ id: "color", selected: ["Red"] }] })
})

test("request keys do not repeat between runs of the plugin", async () => {
  await connected()
  const session = await working()
  permission(session)
  const first = await pult.wait("request")
  dsh.dispose()
  dsh.cleanups = []
  start()
  await pult.synced(2)
  permission(session)
  const second = await pult.wait("request")
  assert.notEqual(first.request, second.request)
})

test("requests without a thread go past the plugin", async () => {
  await connected()
  const aborted = AbortSignal.abort(new Error("late"))
  for (const request of [{ questions: [COLOR] }, { questions: [COLOR], agent: { session: dsh.session("homeless", { cwd: undefined }) } }, { questions: [COLOR], agent: { session: dsh.session() }, signal: aborted }]) {
    const shown = dsh.request("user-questions/request", request)
    shown.answer("own")
    assert.equal(await shown.result, "own")
  }
  await flush()
  assert.equal(pult.of("request").length, 0)
})

test("a failure of the plugin leaves the request to the window", async () => {
  await connected()
  const session = await working()
  const frozen = dsh.request("approval/request", Object.freeze({ agent: { session }, toolName: "pwsh" }))
  frozen.answer("allowed-once")
  assert.equal(await frozen.result, "allowed-once")
  session.eventAt = () => { throw new TypeError("secret text") }
  const broken = permission(session, { callId: "call-1" })
  broken.answer("rejected")
  assert.equal(await broken.result, "rejected")
  assert.deepEqual(log, ["request stays in the window only, TypeError", "request stays in the window only, TypeError"])
})

test("a window that throws at once", async () => {
  await connected()
  const session = await working()
  const result = dsh.listeners.get("approval/request")({ agent: { session }, toolName: "pwsh" }, () => { throw new Error("no window") })
  await assert.rejects(result, /no window/)
  await pult.wait("request_closed")
})

test("an event of an unknown form does not break the agent", async () => {
  await connected()
  const session = await working()
  dsh.emit(session, "assistant/message", {})
  dsh.say(session, "still here")
  await pult.wait("entry")
  assert.deepEqual(log, ["event is skipped, TypeError"])
})

test("send: text goes as a step message, its entry carries the command", async () => {
  await connected()
  const session = await working()
  const reply = await pult.ask({ type: "send", thread: "session-1", text: "go on" })
  assert.equal(reply.error, undefined)
  const [, request] = dsh.calls.at(-1)
  assert.deepEqual(request, { sessionId: "session-1", requestId: `pult-${reply.id}`, mode: "steer", content: [{ type: "text", text: "go on" }] })
  dsh.say(session, "go on", { kind: "user", rpcId: request.requestId })
  assert.equal((await pult.wait("entry")).send, reply.id)
  dsh.say(session, "from the window")
  assert.equal("send" in await pult.wait("entry", 2), false)
})

test("send: refusals of DSH and an unsure outcome", async () => {
  await connected()
  dsh.session()
  for (const [code, error] of [["session/not-found", "gone"], ["session/agent-busy", "failed"]]) {
    dsh.sessionController.prompt = async () => { throw new RemoteError(code) }
    const reply = await pult.ask({ type: "send", thread: "session-1", text: "x" })
    assert.deepEqual([reply.error, reply.message], [error, code])
  }
  dsh.sessionController.prompt = async () => { throw new TypeError("secret text") }
  pult.write('{"type":"send","id":"unsure","thread":"session-1","text":"x"}\n')
  await flush()
  assert.equal(pult.of("reply").some((reply) => reply.id === "unsure"), false)
  assert.deepEqual(log, ["send: outcome unknown, TypeError"])
})

test("send: a subagent, live or unloaded, takes text through its own service", async () => {
  await connected()
  const child = dsh.session("session-child", { origin: "subagent", parentSession: "session-1" })
  const request = (id) => ["subagentPrompt", { childSessionId: "session-child", delivery: "steer", requestId: `pult-${id}`, content: [{ type: "text", text: "go on" }] }]
  const command = { type: "send", thread: "session-child", text: "go on" }
  const live = await pult.ask(command)
  assert.deepEqual([live.error, dsh.calls.at(-1)], [undefined, request(live.id)])
  dsh.live.delete(child.id)
  dsh.cold.set(child.id, child)
  const cold = await pult.ask(command)
  assert.deepEqual([cold.error, dsh.calls.at(-1)], [undefined, request(cold.id)])
  dsh.subagents.prompt = async () => { throw new RemoteError("subagent/not-resumable") }
  const refusal = await pult.ask(command)
  assert.deepEqual([refusal.error, refusal.message], ["failed", "subagent/not-resumable"])
  dsh.subagents.prompt = async () => { throw new RemoteError("gateway/internal") }
  pult.write('{"type":"send","id":"unsure","thread":"session-child","text":"x"}\n')
  await flush()
  assert.equal(pult.of("reply").some((reply) => reply.id === "unsure"), false)
  assert.equal(log.length, 1)
  dsh.subagents = undefined
  assert.equal((await pult.ask(command)).error, "failed")
})

test("history longer than the send queue", async () => {
  await connected()
  const session = dsh.session()
  for (let index = 0; index < 700; index++) {
    dsh.put(session, "user/message", { id: `m${index}`, source: { kind: "user" }, content: [{ type: "text", text: "a".repeat(16000) }] })
  }
  assert.equal((await pult.ask({ type: "history", thread: "session-1", since: 0 })).error, undefined)
  assert.equal(pult.of("entry").length, 700)
})

test("commands of one thread start in the order of arrival", async () => {
  await connected()
  dsh.session()
  pult.write(["a", "b"].map((id) => `{"type":"send","id":"${id}","thread":"session-1","text":"${id}"}\n`).join("") + '{"type":"interrupt","id":"c","thread":"session-1"}\n')
  await pult.wait("reply", 3)
  assert.deepEqual(dsh.calls.map(([name, request]) => request.requestId ?? name), ["pult-a", "pult-b", "cancel"])
})

test("interrupt: working, idle, subagent, refusal", async () => {
  await connected()
  await working()
  await working("session-child", { origin: "subagent", parentSession: "session-1" })
  assert.equal((await pult.ask({ type: "interrupt", thread: "session-1" })).error, undefined)
  assert.equal((await pult.ask({ type: "interrupt", thread: "session-cold" })).error, undefined)
  assert.equal((await pult.ask({ type: "interrupt", thread: "session-child" })).error, undefined)
  assert.deepEqual(dsh.calls, [["cancel", "session-1"], ["interruptByUser", "session-child"]])
  dsh.sessionController.cancel = () => { throw new RemoteError("session/agent-busy") }
  assert.equal((await pult.ask({ type: "interrupt", thread: "session-1" })).error, "failed")
})

test("folders: of threads, without repeats and subagents, up to 50", async () => {
  await connected()
  dsh.session("a", { cwd: "D:\\work\\one" })
  dsh.session("b", { cwd: "d:\\WORK\\one" })
  dsh.session("c", { cwd: "D:\\work\\child", origin: "subagent" })
  dsh.session("d", { cwd: undefined })
  assert.deepEqual((await flush()).folders, ["d:\\WORK\\one"])
  for (let index = 0; index < 60; index++) dsh.session(`s${index}`, { cwd: `D:\\work\\${index}` })
  assert.equal((await flush()).folders.length, 50)
})

test("missing functions of the agent are not promised", async () => {
  dsh.sessionController = {}
  await connected()
  assert.deepEqual(pult.of("hello")[0].can, [])
  for (const command of [{ type: "send", thread: "t", text: "x" }, { type: "interrupt", thread: "t" }, { type: "history", thread: "t", since: 0 }, { type: "folders" }]) {
    assert.equal((await pult.ask(command)).error, "unsupported", command.type)
  }
})

test("hello names the agent", async () => {
  const anchor = join(pult.data, "package.json")
  writeFileSync(anchor, '{"version":"0.3.0"}')
  dsh.profile.installAnchor = anchor
  await connected()
  const { agent, name, agent_version: version, plugin_version: plugin, can } = pult.of("hello")[0]
  assert.deepEqual([agent, name, version, plugin, can], ["dsh", "DeepSeek", "0.3.0", "plugins", ["send", "interrupt"]])
})

test("only the desktop profile", async () => {
  for (const profile of [{ name: "web" }, undefined]) {
    dsh.profile = profile
    apply(dsh)
    assert.equal(dsh.listeners.size, 0)
  }
})

test("apply starts the plugin and never throws", async () => {
  const saved = process.env.LOCALAPPDATA
  process.env.LOCALAPPDATA = pult.data
  try {
    apply(dsh)
    assert.deepEqual([...dsh.listeners.keys()].sort(), ["approval/request", "session/disposed", "session/event", "user-questions/request"])
    dsh.on = () => { throw new TypeError("secret text") }
    apply(dsh)
    assert.deepEqual(dsh.warnings, ["pult: plugin is off, TypeError"])
  } finally {
    process.env.LOCALAPPDATA = saved
  }
})

test("removal of the plugin closes the channel and leaves the window its request", async () => {
  await connected()
  const shown = permission(await working())
  await pult.wait("request")
  const { last } = pult
  dsh.dispose()
  await until(() => last.closed, "closed")
  await pause(60)
  assert.equal(pult.connections.length, 1)
  shown.answer("allowed-once")
  assert.equal(await shown.result, "allowed-once")
})

test("entries: attachments, reasoning, agent insertions, odd arguments", () => {
  const of = (type, data) => entriesOf({ type, seq: 5, time: 1999, data }).map(({ at, ...entry }) => {
    assert.equal(at, 1)
    return entry
  })
  assert.deepEqual(of("user/message", { id: "m", source: { kind: "user" }, content: [{ type: "text", text: "see" }, { type: "image" }, { type: "text", text: "this" }] }), [
    { key: "m", kind: "user", text: "see\nthis", send: undefined }, { key: "m:1", kind: "notice", text: "вложение не показано" },
  ])
  assert.deepEqual(of("user/message", { id: "m", source: { kind: "user" }, content: [{ type: "file" }] }), [{ key: "m:0", kind: "notice", text: "вложение не показано" }])
  assert.deepEqual(of("user/message", { id: "m", source: { kind: "time-context" }, content: [{ type: "text", text: "now" }] }), [])
  assert.deepEqual(of("assistant/message", { message: { id: "m", content: [{ type: "reasoning", text: "hm" }, { type: "text", text: " " }, { type: "text", text: "done" }] } }), [
    { key: "m:2", kind: "assistant", text: "done" },
  ])
  for (const json of ["{", "[1]", "null", "3"]) {
    assert.deepEqual(of("tool/call", { callId: "c", name: "read", arguments: json }), [{ key: "call:c", kind: "tool_call", call: "c", tool: "read", summary: "read", input: undefined }])
  }
  assert.equal(of("tool/call", { callId: "c", name: "read", arguments: '{"path":" a\\n b "}' })[0].summary, "a b")
  assert.deepEqual(of("tool/result", { message: { toolCallId: "c", content: [{ type: "text", text: "a" }, { type: "image" }] } }), [
    { key: "result:c", kind: "tool_result", call: "c", output: "a\nвложение не показано", error: false },
  ])
  assert.deepEqual(of("turn/end", { reason: { kind: "error", error: { message: "", code: "X" } } }), [])
  assert.deepEqual(of("step/end", {}), [])
  assert.ok(recorded.flatMap(entriesOf).every((entry) => entry.text === undefined || !isBlank(entry.text)))
})
