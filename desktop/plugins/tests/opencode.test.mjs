import assert from "node:assert/strict"
import { existsSync, mkdirSync, readFileSync, statSync, writeFileSync } from "node:fs"
import { join } from "node:path"
import { afterEach, beforeEach, test } from "node:test"
import { setTimeout as pause } from "node:timers/promises"
import { LIMITS } from "../channel.mjs"
import plugin, { OpenCodeAgent, logTo } from "../opencode.mjs"
import { FakeOpenCode, taggedError } from "./fakeOpenCode.mjs"
import { FakePult, until } from "./fakePult.mjs"

const recorded = JSON.parse(readFileSync(new URL("fixtures/opencode-events.json", import.meta.url), "utf8"))
const FAST = { ...LIMITS, stepMs: 300, retryMs: [10, 20, 40] }
const TIMES = { commandMs: 150, restartMs: 20 }
const DEMO = "D:\\work\\demo"
const COLOR = { key: "q0", title: "Color", description: "Which color?", type: "string", custom: true, options: [{ value: "red", label: "Red", description: "warm" }, { value: "blue", label: "Blue" }] }
let pult
let code
let log
let agents

beforeEach(async () => {
  pult = await new FakePult().start()
  code = new FakeOpenCode()
  log = []
  agents = []
})

afterEach(async () => {
  for (const agent of agents) agent.close()
  await pult.finish()
})

const start = (ctx = code.context()) => {
  const agent = new OpenCodeAgent(ctx, (text) => log.push(text), pult.data, FAST, TIMES)
  agents.push(agent)
  void agent.run()
  return agent
}

const connected = async (ctx) => {
  start(ctx)
  await pult.synced()
}

const working = (id = "ses_1", extra) => {
  if (!code.sessions.has(id)) code.add(id, extra)
  code.emit("session.execution.started", { sessionID: id })
  return id
}

const flush = async () => {
  await pause(20)
  await pult.ask({ type: "folders" })
}

const play = (repeat = 1) => {
  for (const { session, context } of recorded.sessions) code.sessions.set(session.id, { session, context, permissions: [], forms: [] })
  for (const { type, data, created, id } of recorded.events) for (let time = 0; time < repeat; time++) code.emit(type, data, created, id)
}

const line = ({ type, thread, ...message }) => [thread, ...{
  thread: [message.status, message.error],
  entry: [message.kind, message.key],
  request: [type, message.request],
  request_closed: [type, message.request],
}[type]].filter((part) => part !== undefined).join(" ")

const told = (messages = pult.messages) => messages.filter((message) => ["thread", "entry", "request", "request_closed"].includes(message.type)).map(line)

const RECORDED = [
  "ses_1 done", "ses_1 working", "ses_1 user msg_1", "ses_1 tool_call call:toolu_1", "ses_1 request per_1", "ses_1 request_closed per_1", "ses_1 tool_result result:toolu_1",
  "ses_1 assistant msg_3:0", "ses_1 done",
]

test("recorded turns: allow, reject, question, steer, stop, model error, subagent", async () => {
  await connected()
  play()
  await until(() => pult.messages.some((message) => message.thread === "ses_2" && message.status === "done"), "end")
  await flush()
  const lines = told()
  assert.deepEqual(lines.slice(0, RECORDED.length - 1), RECORDED.slice(1))
  const entries = pult.of("entry")
  assert.deepEqual(entries.find((entry) => entry.key === "call:toolu_1"), {
    type: "entry", thread: "ses_1", key: "call:toolu_1", at: 1798285243, kind: "tool_call", call: "toolu_1", tool: "shell", summary: "echo allow", input: { command: "echo allow" },
  })
  assert.deepEqual(entries.filter((entry) => entry.kind === "tool_result").slice(0, 2).map(({ error, output }) => [error, output]), [[false, "allow\n"], [true, "do it otherwise"]])
  assert.deepEqual(entries.filter((entry) => entry.kind === "notice").map(({ thread, text }) => [thread, text]), [["ses_1", "lab failure"], ["ses_2", "LAB tool shell {\"command\":\"echo kid\"}\nLAB say kid done"]])
  assert.ok(entries.some((entry) => entry.kind === "assistant" && entry.text.startsWith("one two")), "the text of a stopped answer")
  const threads = pult.of("thread")
  assert.equal(threads.find((thread) => thread.status === "error").error, "provider.invalid-request")
  assert.deepEqual(threads.find((thread) => thread.thread === "ses_2"), { type: "thread", thread: "ses_2", title: "lab child", folder: DEMO, parent: "ses_1", status: "working" })
  assert.deepEqual(log, [])
})

test("history gives the same entries as the live feed", async () => {
  await connected()
  play()
  await until(() => pult.messages.some((message) => message.thread === "ses_2" && message.status === "done"), "end")
  await flush()
  const live = pult.of("entry")
  for (const thread of ["ses_1", "ses_2"]) {
    const count = pult.messages.length
    const reply = await pult.ask({ type: "history", thread, since: 0 })
    assert.equal(reply.error, undefined)
    const history = pult.messages.slice(count).filter((message) => message.type === "entry")
    assert.deepEqual(history.map(({ history: id, ...entry }) => entry), live.filter((entry) => entry.thread === thread))
    assert.ok(history.every((entry) => entry.history === reply.id))
  }
})

test("an event delivered three times is told once", async () => {
  await connected()
  play(3)
  await until(() => pult.messages.some((message) => message.thread === "ses_2" && message.status === "done"), "end")
  await flush()
  const lines = told().filter((text) => !/ (working|done|error)( |$)/.test(text))
  assert.equal(new Set(lines).size, lines.length)
  assert.equal(pult.of("request").length, 4)
})

test("a copy tells only about its own folder", async () => {
  await connected()
  for (const [id, directory] of [["ses_other", "D:\\work\\other"], ["ses_case", "d:\\work\\demo"], ["ses_1", DEMO]]) {
    working(id, { directory })
    code.say(id, "text")
    code.askPermission(id, `per_${id}`)
  }
  await pult.wait("request")
  await flush()
  assert.deepEqual(told(), ["ses_1 working", "ses_1 user msg_3", "ses_1 request per_ses_1"])
  assert.equal(pult.of("hello")[0].folder, DEMO)
  assert.equal((await pult.ask({ type: "history", thread: "ses_other", since: 0 })).error, "gone")
})

test("the state is named before synced: working threads and open requests of this run", async () => {
  code.add("ses_idle")
  code.add("ses_parent")
  code.add("ses_stale", { time: { created: 1, updated: 1, busy: 5 } })
  code.add("ses_first", { working: true, title: "First" })
  code.add("ses_child", {
    working: true, parentID: "ses_parent", forms: [{ id: "frm_1", sessionID: "ses_child", fields: [COLOR] }],
    permissions: [{ id: "per_1", sessionID: "ses_child", action: "shell", resources: ["echo one"], source: { type: "tool", id: "call_1" } }],
    context: [{ id: "msg_1", type: "assistant", time: { created: 1 }, content: [{ type: "tool", id: "call_1", name: "shell", state: { status: "running", input: { command: "echo one" } }, time: { created: 1, ran: 2 } }] }],
  })
  await connected()
  await flush()
  const before = pult.messages.slice(0, pult.messages.findIndex((message) => message.type === "synced"))
  assert.deepEqual(told(before), ["ses_first working", "ses_parent done", "ses_child working", "ses_child request per_1", "ses_child request frm_1"])
  assert.deepEqual(pult.of("request")[0].input, { command: "echo one" })
  assert.equal(pult.messages.filter((message) => message.type === "request").length, 2)
})

test("events that come during the start are not lost and not repeated", async () => {
  const ctx = code.context()
  const { list } = ctx.session
  code.add("ses_1")
  ctx.session.list = async (query) => {
    working("ses_1")
    code.askPermission("ses_1", "per_1")
    return list(query)
  }
  await connected(ctx)
  await pult.wait("request")
  await flush()
  assert.deepEqual(told(), ["ses_1 working", "ses_1 request per_1"])
})

test("permission: allow once, deny with and without a reason", async () => {
  await connected()
  working()
  code.call("ses_1", "call_1", "shell", { command: "echo one", description: "why" })
  const cases = [[{ decision: "allow" }, { decision: "once" }], [{ decision: "deny" }, { decision: "reject" }], [{ decision: "deny", reason: " " }, { decision: "reject" }], [{ decision: "deny", reason: "other way" }, { decision: "reject", message: "other way" }]]
  for (const [index, [answer, expected]] of cases.entries()) {
    code.askPermission("ses_1", `per_${index}`, { source: { type: "tool", id: "call_1" } })
    const request = await pult.wait("request", index + 1)
    assert.deepEqual(request, { type: "request", thread: "ses_1", request: `per_${index}`, kind: "permission", tool: "shell", summary: "echo one", input: { command: "echo one", description: "why" } })
    assert.equal((await pult.ask({ type: "answer", thread: "ses_1", request: `per_${index}`, ...answer })).error, undefined)
    assert.deepEqual(code.calls.at(-1), ["permission", `per_${index}`, expected])
  }
  await flush()
  assert.equal(pult.of("request_closed").length, 0)
})

test("permission without resources is described by the call", async () => {
  await connected()
  working()
  code.askPermission("ses_1", "per_1", { action: "edit", resources: [] })
  code.askPermission("ses_1", "per_2", { action: "read", resources: ["a.txt", "b\nc.txt"] })
  await pult.wait("request", 2)
  assert.deepEqual(pult.of("request").map(({ tool, summary }) => [tool, summary]), [["edit", "edit"], ["read", "a.txt, b c.txt"]])
})

test("the first answer wins", async () => {
  const ctx = code.context()
  await connected(ctx)
  working()
  code.askPermission("ses_1", "per_1")
  await pult.wait("request")
  code.replyPermission("ses_1", "per_1", "once")
  await pult.wait("request_closed")
  assert.equal((await pult.ask({ type: "answer", thread: "ses_1", request: "per_1", decision: "allow" })).error, "gone")
  code.askPermission("ses_1", "per_2")
  await pult.wait("request", 2)
  code.of("ses_1").permissions.length = 0
  const reply = await pult.ask({ type: "answer", thread: "ses_1", request: "per_2", decision: "allow" })
  assert.equal(reply.error, "gone")
  assert.deepEqual(told(pult.messages.slice(0, pult.messages.indexOf(reply))).at(-1), "ses_1 request_closed per_2")
  code.askForm("ses_1", "frm_1", [COLOR])
  await pult.wait("request", 3)
  assert.equal((await pult.ask({ type: "answer", thread: "ses_2", request: "frm_1", answers: [{ question: "q0", selected: ["o0"] }] })).error, "gone")
  code.of("ses_1").forms.length = 0
  assert.equal((await pult.ask({ type: "answer", thread: "ses_1", request: "frm_1", answers: [{ question: "q0", selected: ["o0"] }] })).error, "gone")
})

test("an answer with an unknown outcome is silent, the request closes later", async () => {
  const ctx = code.context()
  ctx.permission.reply = async () => { throw new Error("socket is broken") }
  await connected(ctx)
  working()
  code.askPermission("ses_1", "per_1")
  await pult.wait("request")
  pult.write(JSON.stringify({ type: "answer", id: "silent", thread: "ses_1", request: "per_1", decision: "allow" }) + "\n")
  await until(() => log.length, "log")
  code.replyPermission("ses_1", "per_1", "once")
  await pult.wait("request_closed")
  assert.equal(pult.of("reply").some((reply) => reply.id === "silent"), false)
  assert.deepEqual(log, ["answer: outcome unknown, Error"])
})

test("a refused answer leaves the request open", async () => {
  const ctx = code.context()
  const { reply } = ctx.permission
  ctx.permission.reply = async () => { throw taggedError("SchemaError") }
  await connected(ctx)
  working()
  code.askPermission("ses_1", "per_1")
  await pult.wait("request")
  assert.equal((await pult.ask({ type: "answer", thread: "ses_1", request: "per_1", decision: "allow" })).error, "failed")
  assert.equal((await pult.ask({ type: "answer", thread: "ses_1", request: "per_1", answers: [{ question: "q0", selected: [] }] })).error, "failed")
  ctx.permission.reply = reply
  assert.equal((await pult.ask({ type: "answer", thread: "ses_1", request: "per_1", decision: "allow" })).error, undefined)
  assert.equal(pult.of("request_closed").length, 0)
})

test("question: options, own text, several answers", async () => {
  await connected()
  working()
  const many = { ...COLOR, key: "many", type: "multiselect", title: undefined, custom: false }
  code.askForm("ses_1", "frm_1", [COLOR, many])
  assert.deepEqual(await pult.wait("request"), {
    type: "request", thread: "ses_1", request: "frm_1", kind: "choice", questions: [
      { id: "q0", header: "Color", question: "Which color?", multi: false, other: true, options: [{ id: "o0", label: "Red", description: "warm" }, { id: "o1", label: "Blue" }] },
      { id: "q1", question: "Which color?", multi: true, other: false, options: [{ id: "o0", label: "Red", description: "warm" }, { id: "o1", label: "Blue" }] },
    ],
  })
  const ask = (...answers) => pult.ask({ type: "answer", thread: "ses_1", request: "frm_1", answers })
  const first = { question: "q0", selected: ["o1"] }
  const second = { question: "q1", selected: ["o0", "o1"] }
  for (const wrong of [
    [first], [first, first], [first, second, second], [{ question: "q0", selected: ["o0", "o1"] }, second], [{ question: "q0", selected: [] }, second], [{ question: "q0", selected: ["o7"] }, second],
    [{ question: "q0", selected: [], other: " " }, second], [first, { question: "q1", selected: [], other: "Green" }], [first, { question: "q1", selected: ["o0", "o0"] }],
  ]) assert.equal((await ask(...wrong)).error, "failed", JSON.stringify(wrong))
  assert.equal((await pult.ask({ type: "answer", thread: "ses_1", request: "frm_1", decision: "allow" })).error, "failed")
  assert.deepEqual(code.calls, [])
  assert.equal((await ask(second, first)).error, undefined)
  assert.deepEqual(code.calls, [["form", "frm_1", { q0: "blue", many: ["red", "blue"] }]])
  code.askForm("ses_1", "frm_2", [COLOR])
  await pult.wait("request", 2)
  await pult.ask({ type: "answer", thread: "ses_1", request: "frm_2", answers: [{ question: "q0", selected: [], other: "Green" }] })
  assert.deepEqual(code.calls.at(-1), ["form", "frm_2", { q0: "Green" }])
})

test("a form that is not a choice stays in the window", async () => {
  await connected()
  working()
  const forms = [
    [], undefined, Array(5).fill(COLOR), [{ ...COLOR, type: "boolean" }], [{ ...COLOR, options: undefined }], [{ ...COLOR, options: [] }],
    [{ ...COLOR, options: Array(9).fill(COLOR.options[0]) }], [{ ...COLOR, when: { key: "x" } }],
  ]
  for (const [index, fields] of forms.entries()) {
    code.askForm("ses_1", `frm_${index}`, fields)
    assert.deepEqual(await pult.wait("request", index + 1), { type: "request", thread: "ses_1", request: `frm_${index}`, kind: "other" })
  }
  assert.equal((await pult.ask({ type: "answer", thread: "ses_1", request: "frm_0", decision: "allow" })).error, "failed")
  code.emit("form.cancelled", { id: "frm_0", sessionID: "ses_1" })
  await pult.wait("request_closed")
})

test("what the agent does not have is not promised", async () => {
  const ctx = code.context()
  delete ctx.session.prompt
  delete ctx.session.interrupt
  delete ctx.session.form
  delete ctx.permission
  await connected(ctx)
  assert.deepEqual(pult.of("hello")[0].can, [])
  working()
  code.askPermission("ses_1", "per_1")
  code.askForm("ses_1", "frm_1", [COLOR])
  await pult.wait("request", 2)
  assert.deepEqual(pult.of("request").map((request) => request.kind), ["other", "other"])
  assert.equal((await pult.ask({ type: "send", thread: "ses_1", text: "x" })).error, "unsupported")
  assert.equal((await pult.ask({ type: "interrupt", thread: "ses_1" })).error, "unsupported")
})

test("text: own, of another folder, of a missing thread, unknown outcome", async () => {
  const ctx = code.context()
  await connected(ctx)
  code.add("ses_1")
  code.add("ses_other", { directory: "D:\\work\\other" })
  const { prompt } = ctx.session
  ctx.session.prompt = async (request) => {
    const result = await prompt(request)
    await pause(40)
    return result
  }
  const reply = await pult.ask({ type: "send", thread: "ses_1", text: "go" })
  const entry = await pult.wait("entry")
  assert.deepEqual([entry.text, entry.send, entry.kind], ["go", reply.id, "user"])
  assert.deepEqual(code.calls[0], ["prompt", "ses_1", { text: "go", delivery: "steer" }])
  assert.equal((await pult.ask({ type: "send", thread: "ses_other", text: "go" })).error, undefined)
  assert.equal((await pult.ask({ type: "send", thread: "ses_none", text: "go" })).error, "gone")
  await pult.ask({ type: "history", thread: "ses_1", since: 0 })
  assert.equal(pult.of("entry").at(-1).send, reply.id)
  ctx.session.prompt = async () => { throw new Error("no answer") }
  pult.write(JSON.stringify({ type: "send", id: "silent", thread: "ses_1", text: "x" }) + "\n")
  await until(() => log.length, "log")
  assert.equal(pult.of("reply").some((message) => message.id === "silent"), false)
})

test("text sent through one copy is marked in the feed of another", async () => {
  await connected(code.context("D:\\work\\other"))
  const first = pult.last
  start()
  await pult.synced(2)
  code.add("ses_1")
  first.socket.write(JSON.stringify({ type: "send", id: "through-other", thread: "ses_1", text: "go" }) + "\n")
  assert.equal((await pult.wait("entry")).send, "through-other")
  assert.equal(first.messages.some((message) => message.type === "entry"), false)
})

test("interrupt", async () => {
  await connected()
  code.add("ses_1")
  assert.equal((await pult.ask({ type: "interrupt", thread: "ses_1" })).error, undefined)
  assert.deepEqual(code.calls, [["interrupt", "ses_1"]])
})

test("the end of a turn closes its requests first", async () => {
  await connected()
  working()
  working("ses_2")
  code.askPermission("ses_1", "per_1")
  code.askPermission("ses_2", "per_2")
  code.emit("session.execution.interrupted", { sessionID: "ses_1" })
  code.emit("session.execution.failed", { sessionID: "ses_2", error: { type: "provider.auth", message: "no key" } }, 5000)
  await until(() => pult.of("thread").some((message) => message.status === "error"), "error")
  assert.deepEqual(told().slice(-5), ["ses_1 request_closed per_1", "ses_1 done", "ses_2 request_closed per_2", "ses_2 notice error:5000", "ses_2 error provider.auth"])
})

test("attachments, empty texts, inserts of the agent, compaction", async () => {
  await connected()
  working()
  code.say("ses_1", "look", { files: [{ uri: "data:" }, { uri: "data:" }] })
  code.say("ses_1", undefined, { files: [{ uri: "data:" }] })
  code.emit("session.inbox.delivered", { sessionID: "ses_1", inboxID: code.message("ses_1", { type: "synthetic", text: "insert" }) })
  code.emit("session.text.ended", { sessionID: "ses_1", assistantMessageID: "msg_x", ordinal: 0, text: "" })
  code.message("ses_1", { type: "compaction", status: "completed", summary: "secret summary" })
  code.emit("session.compaction.ended", { sessionID: "ses_1" })
  code.answer("ses_1", "end")
  await until(() => pult.of("entry").some((entry) => entry.text === "end"), "end")
  const shown = ["look", "вложение не показано", "вложение не показано", "вложение не показано", "Контекст сжат", "end"]
  assert.deepEqual(pult.of("entry").map((entry) => entry.text), shown)
  const count = pult.of("entry").length
  await pult.ask({ type: "history", thread: "ses_1", since: 0 })
  assert.deepEqual(pult.of("entry").slice(count).map(({ history, ...entry }) => entry), pult.of("entry").slice(0, count))
})

test("name, move, deletion", async () => {
  await connected()
  code.add("ses_quiet")
  code.emit("session.renamed", { sessionID: "ses_quiet", title: "quiet" })
  working()
  code.askPermission("ses_1", "per_1")
  code.emit("session.renamed", { sessionID: "ses_1", title: "Named" })
  await until(() => pult.of("thread").some((thread) => thread.title === "Named"), "name")
  code.of("ses_1").session.location.directory = "D:\\work\\other"
  code.emit("session.moved", { sessionID: "ses_1" })
  await pult.wait("request_closed")
  code.say("ses_1", "not ours")
  code.of("ses_1").session.location.directory = DEMO
  code.emit("session.moved", { sessionID: "ses_1" })
  code.say("ses_1", "ours again")
  await until(() => pult.of("entry").some((entry) => entry.text === "ours again"), "back")
  assert.equal(pult.of("entry").length, 1)
  working()
  code.sessions.delete("ses_1")
  code.emit("session.deleted", { sessionID: "ses_1" })
  await until(() => pult.of("thread").at(-1).status === "done", "deleted")
  assert.equal(pult.of("thread").some((thread) => thread.thread === "ses_quiet"), false)
})

test("a move inside the folder keeps the thread and its request", async () => {
  await connected()
  working("ses_1", { working: true })
  code.askPermission("ses_1", "per_1")
  code.emit("session.moved", { sessionID: "ses_1" })
  code.say("ses_1", "after")
  await pult.wait("entry")
  assert.equal(pult.of("request_closed").length, 0)
  assert.equal((await pult.ask({ type: "answer", thread: "ses_1", request: "per_1", decision: "allow" })).error, undefined)
  code.emit("session.execution.succeeded", { sessionID: "ses_1" })
  await until(() => pult.of("thread").at(-1).status === "done", "done")
  const count = pult.of("thread").length
  await pult.ask({ type: "history", thread: "ses_1", since: 0 })
  assert.equal(pult.of("thread").length, count)
})

test("history: since, unfinished parts, error of the last turn", async () => {
  await connected()
  code.add("ses_1", { context: [
    { id: "msg_a", type: "user", text: "old", time: { created: 24999 } },
    { id: "msg_b", type: "user", text: "new", time: { created: 25000 } },
    { id: "msg_c", type: "assistant", time: { created: 26000 }, content: [
      { type: "reasoning", text: "thoughts" }, { type: "text", text: "whole" },
      { type: "tool", id: "call_1", name: "shell", state: { status: "running", input: { command: "echo" } }, time: { created: 26000, ran: 26500 } },
      { type: "tool", id: "call_2", name: "shell", state: { status: "streaming" }, time: { created: 26000 } },
      { type: "text", text: "not finish" },
    ] },
    { id: "msg_d", type: "idle", outcome: "failed", error: { type: "provider.auth", message: "no key" }, time: { created: 27000 } },
  ] })
  await pult.ask({ type: "history", thread: "ses_1", since: 25 })
  assert.deepEqual(told(), ["ses_1 error provider.auth", "ses_1 user msg_b", "ses_1 assistant msg_c:0", "ses_1 tool_call call:call_1", "ses_1 notice error:27000"])
  assert.equal((await pult.ask({ type: "history", thread: "ses_none", since: 0 })).error, "gone")
})

test("folders: latest first, without subagents and repeats", async () => {
  await connected()
  for (let index = 0; index < 60; index++) code.add(`ses_${index}`, { directory: `D:\\work\\${index}` })
  code.add("ses_same", { directory: "d:\\WORK\\1" })
  const { folders } = await pult.ask({ type: "folders" })
  assert.deepEqual([folders.length, folders[0], folders[1]], [50, "D:\\work\\0", "D:\\work\\1"])
  code.sessions.clear()
  code.add("ses_child", { directory: "D:\\work\\child", parentID: "ses_x" })
  assert.deepEqual((await pult.ask({ type: "folders" })).folders, [])
})

test("a lost stream of events: a new connection with the current state", async () => {
  await connected()
  working()
  code.askPermission("ses_1", "per_1")
  await pult.wait("request")
  code.of("ses_1").session.time = { created: 1, updated: 1, busy: Date.now() }
  code.breakStreams(new Error("lost"))
  await pult.synced(2)
  assert.deepEqual(told(), ["ses_1 working", "ses_1 request per_1"])
  code.breakStreams()
  await pult.synced(3)
  assert.equal(code.subscribers.size, 1)
  assert.deepEqual(log, ["events are lost, Error", "events are over"])
})

test("a failed start is repeated without a second stream", async () => {
  const ctx = code.context()
  const { list } = ctx.session
  ctx.session.list = async () => {
    ctx.session.list = list
    throw new Error("busy")
  }
  await connected(ctx)
  await until(() => code.subscribers.size === 1, "one stream")
  assert.deepEqual(log, ["events are lost, Error"])
})

test("a request that could not be read is not lost", async () => {
  const ctx = code.context()
  const { list } = ctx.permission
  ctx.permission.list = async () => {
    ctx.permission.list = list
    throw new Error("busy")
  }
  code.add("ses_1", { working: true, permissions: [{ id: "per_1", sessionID: "ses_1", action: "shell", resources: ["echo"] }] })
  await connected(ctx)
  assert.deepEqual(told(), ["ses_1 working", "ses_1 request per_1"])
})

test("a hung command holds the events once and not for long", async () => {
  const ctx = code.context()
  ctx.session.interrupt = () => new Promise(() => {})
  await connected(ctx)
  code.add("ses_1")
  pult.write(JSON.stringify({ type: "interrupt", id: "hung", thread: "ses_1" }) + "\n")
  await pause(20)
  const started = performance.now()
  for (let index = 0; index < 10; index++) code.say("ses_1", `text ${index}`)
  await pult.wait("entry", 10)
  const spent = performance.now() - started
  assert.ok(spent >= TIMES.commandMs / 2 && spent < TIMES.commandMs * 3, `spent ${spent}`)
})

test("a broken event is skipped", async () => {
  await connected()
  working()
  code.emit("form.created", { form: { id: 1, sessionID: "ses_1", fields: [{ ...COLOR, options: [null] }] } })
  code.emit("session.execution.started", null)
  code.say("ses_1", "alive")
  assert.equal((await pult.wait("entry")).text, "alive")
  assert.deepEqual(log, ["form.created is skipped, TypeError"])
})

test("a failed read of a thread is repeated on the next event", async () => {
  const ctx = code.context()
  const { get } = ctx.session
  ctx.session.get = async () => { throw new Error("busy") }
  await connected(ctx)
  working()
  await until(() => log.length, "log")
  ctx.session.get = get
  code.say("ses_1", "alive")
  await pult.wait("entry")
  assert.deepEqual(log, ["session.execution.started is skipped, Error"])
})

test("closing stops the stream and the connection", async () => {
  const agent = start()
  await pult.synced()
  agent.close()
  await until(() => pult.last.closed && code.subscribers.size === 0, "closed")
  await pause(80)
  assert.equal(pult.connections.length, 1)
})

test("the plugin does not fall into the agent", () => {
  assert.equal(plugin.id, "pult")
  for (const absent of ["get", "list", "context"]) {
    const ctx = code.context()
    delete ctx.session[absent]
    assert.throws(() => start(ctx), { code: "unsupported", message: absent })
  }
  assert.throws(() => start({ ...code.context(), event: undefined }), { code: "unsupported", message: "subscribe" })
})

test("the entry: a missing ability is only a line in the log, a connected copy is removed", async () => {
  const { USERPROFILE, HOME } = process.env
  mkdirSync(join(pult.data, ".pult"))
  Object.assign(process.env, { USERPROFILE: pult.data, HOME: pult.data })
  try {
    assert.equal(plugin.setup({}), undefined)
    assert.match(readFileSync(join(pult.data, ".pult", "opencode-log.txt"), "utf8"), /Z plugin is off, Error unsupported\n$/)
    const remove = plugin.setup(code.context())
    await until(() => code.subscribers.size === 1, "events")
    remove()
    await until(() => code.subscribers.size === 0, "removed")
  } finally {
    Object.assign(process.env, { USERPROFILE, HOME: HOME ?? USERPROFILE })
  }
})

test("the log is limited and does not break the plugin", () => {
  const path = join(pult.data, "opencode-log.txt")
  logTo(pult.data)("first")
  assert.match(readFileSync(path, "utf8"), /^\S+Z first\n$/)
  writeFileSync(path, "x".repeat(256 * 1024 + 1))
  logTo(pult.data)("second")
  assert.ok(statSync(path).size < 100 && statSync(`${path}.old`).size > 256 * 1024)
  logTo(join(pult.data, "none"))("lost")
  assert.equal(existsSync(join(pult.data, "none")), false)
})
