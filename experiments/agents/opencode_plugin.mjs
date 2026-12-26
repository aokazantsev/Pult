import { spawn, spawnSync } from "node:child_process"
import { randomUUID } from "node:crypto"
import { copyFileSync, existsSync, mkdirSync, openSync, readFileSync, renameSync, rmSync, writeFileSync } from "node:fs"
import { dirname, join } from "node:path"
import { setTimeout as pause } from "node:timers/promises"
import { fileURLToPath, pathToFileURL } from "node:url"
import { FakePult } from "../../desktop/plugins/tests/fakePult.mjs"

const HERE = dirname(fileURLToPath(import.meta.url))
const ROOT = join(HERE, "lab", "opencode-plugin")
const HOME = join(ROOT, "home")
const WORK = join(ROOT, "work")
const OTHER = join(ROOT, "other")
const DATA = join(HOME, ".pult")
const SOURCES = join(HERE, "..", "..", "desktop", "plugins")
const PLUGINS = join(HOME, ".config", "opencode", "plugins")
const CLI = join(process.env.LOCALAPPDATA, "Programs", "@opencode-aidesktop", "opencode-cli.exe")
const PYTHON = process.argv[2] ?? "python"
const only = process.argv[3]
const MODEL = 47710
const SERVER = 47711
const AGENT_VARIABLES = /^(CLAUDE|OPENCODE|DSH|ANTHROPIC|DEEPSEEK|XDG_|AI_AGENT)/i
const processes = []
let failed = 0

const until = async (check, what, seconds = 15) => {
  for (const end = Date.now() + seconds * 1000; Date.now() < end; await pause(25)) {
    const value = await check()
    if (value) return value
  }
  throw new Error(`not happened: ${what}`)
}

const start = (command, args, env) => {
  const log = openSync(join(ROOT, `process-${processes.length}.log`), "w")
  processes.push(spawn(command, args, { cwd: WORK, env, stdio: ["ignore", log, log], windowsHide: true }))
}

const install = (version) => {
  const folder = join(DATA, "plugins", "opencode", version)
  mkdirSync(folder, { recursive: true })
  for (const file of ["channel.mjs", "link.mjs", "protocol.mjs", "refusal.mjs", "opencode.mjs"]) copyFileSync(join(SOURCES, file), join(folder, file))
  mkdirSync(join(PLUGINS, "pult"), { recursive: true })
  writeFileSync(join(PLUGINS, "pult", "index.ts"), `export { default } from "${pathToFileURL(join(folder, "opencode.mjs")).href}"\n`)
}

const http = async (path, body) => {
  const reply = await fetch(`http://127.0.0.1:${SERVER}${path}`, {
    method: body ? "POST" : "GET", body: body && JSON.stringify(body),
    headers: { "Content-Type": "application/json", Authorization: `Basic ${Buffer.from("opencode:lab").toString("base64")}` },
  })
  if (!reply.ok) throw new Error(`${path}: ${reply.status}`)
  return (await reply.json()).data
}

const lab = async (call, fields) => {
  const request = join(ROOT, "commands", `${randomUUID()}.json`)
  writeFileSync(`${request}.tmp`, JSON.stringify({ call, args: [fields] }))
  renameSync(`${request}.tmp`, request)
  await until(() => existsSync(`${request}.out`), call)
  const { ok, error } = JSON.parse(readFileSync(`${request}.out`, "utf8"))
  if (error) throw new Error(error)
  return ok
}

const pult = await new FakePult().start()
const connect = () => {
  mkdirSync(DATA, { recursive: true })
  for (const file of ["settings.txt", "hook-secret.txt"]) copyFileSync(join(pult.data, file), join(DATA, file))
}
const linkOf = (folder) => pult.connections.findLast(({ closed, messages }) => !closed && messages.some((message) => message.type === "synced")
  && messages.find((message) => message.type === "hello").folder === folder)

let link
let seen = 0
const fresh = () => link.messages.slice(seen)
const synced = async (previous) => {
  link = await until(() => linkOf(WORK) !== previous && linkOf(WORK), "synced", 40)
  seen = 0
}
const ask = async (command, target = link) => {
  const id = randomUUID().replaceAll("-", "")
  target.socket.write(`${JSON.stringify({ id, ...command })}\n`)
  return until(() => target.messages.find((message) => message.type === "reply" && message.id === id), `reply to ${command.type}`)
}
const show = (title) => {
  console.log(`--- ${title}`)
  for (const { type, ...fields } of fresh()) console.log("  ", type, JSON.stringify(fields).slice(0, 260))
  seen = link.messages.length
}
const wait = (test, what) => until(() => fresh().find(test), what)
const check = (condition, what) => {
  console.log(condition ? "ok   " : "FAIL ", what)
  if (!condition) failed++
}
const step = async (title, action) => {
  if (only && !title.includes(only)) return
  try {
    await action()
  } catch (error) {
    console.log("FAIL ", title, error.message)
    failed++
  }
  show(title)
}

const isRequest = (message) => message.type === "request"
const status = (value, thread) => (message) => message.type === "thread" && message.status === value && message.thread === thread
const shell = (text) => `LAB tool shell ${JSON.stringify({ command: `echo ${text}` })}\nLAB say after ${text}`
const question = (multiple) => `LAB tool question ${JSON.stringify({ questions: [{ question: "Which color?", header: "Color", multiple, options: [{ label: "Red", description: "r" }, { label: "Blue", description: "b" }] }] })}\nLAB say after question`

try {
  rmSync(ROOT, { recursive: true, force: true })
  for (const folder of [WORK, OTHER, join(ROOT, "commands"), join(PLUGINS, "pultlab")]) mkdirSync(folder, { recursive: true })
  writeFileSync(join(HOME, ".config", "opencode", "opencode.json"), JSON.stringify({
    update: "disable", snapshots: false, model: "lab/lab", permissions: [{ action: "shell", resource: "*", effect: "ask" }],
    providers: { lab: {
      package: "@opencode/ai/providers/anthropic-compatible", models: { lab: { limit: { context: 200000, output: 8000 } } },
      settings: { baseURL: `http://127.0.0.1:${MODEL}/v1`, apiKey: "lab" },
    } },
  }))
  copyFileSync(join(HERE, "plugin-opencode.ts"), join(PLUGINS, "pultlab", "index.ts"))
  connect()
  const env = Object.fromEntries(Object.entries(process.env).filter(([key]) => !AGENT_VARIABLES.test(key)))
  Object.assign(env, {
    HOME, USERPROFILE: HOME, PULT_LAB: ROOT, XDG_CONFIG_HOME: join(HOME, ".config"), XDG_DATA_HOME: join(HOME, ".local", "share"),
    XDG_STATE_HOME: join(HOME, ".local", "state"), XDG_CACHE_HOME: join(HOME, ".cache"),
    OPENCODE_PASSWORD: "lab", OPENCODE_SERVER_PASSWORD: "lab", OPENCODE_DISABLE_AUTOUPDATE: "1",
  })
  start(PYTHON, [join(HERE, "fake_model.py"), String(MODEL), join(ROOT, "model.log")], env)
  start(CLI, ["serve", "--hostname", "127.0.0.1", "--port", String(SERVER)], env)
  await until(() => http("/api/session").catch(() => null), "server", 30)
  const create = async (directory) => (await http("/api/session", { location: { directory } })).id
  const thread = await create(WORK)
  const other = await create(OTHER)
  await http(`/api/session/${thread}/prompt`, { text: "LAB say before the plugin" })
  await until(() => existsSync(join(ROOT, "events.jsonl")) && readFileSync(join(ROOT, "events.jsonl"), "utf8").includes("succeeded"), "folder is open")
  install("000000000001")
  await synced()
  show("installed into an open folder")
  const send = (text, to = thread) => ask({ type: "send", thread: to, text })
  const answer = (request, fields) => ask({ type: "answer", thread: request.thread, request: request.request, ...fields })
  const window = async (reply, target = thread) => {
    const [request] = await until(async () => (await lab("permission.list", { sessionID: target })).length && lab("permission.list", { sessionID: target }), "request in the window")
    await lab("permission.reply", { sessionID: target, requestID: request.id, ...reply })
  }

  await step("send wakes an idle thread; allow from the phone", async () => {
    const reply = await send(shell("allow"))
    check(!reply.error, "send is accepted")
    check((await wait((message) => message.kind === "user", "own text")).send === reply.id, "own text carries the command")
    const request = await wait(isRequest, "request")
    check(request.kind === "permission" && request.summary === "echo allow", `card: ${request.tool} ${request.summary}`)
    check(!(await answer(request, { decision: "allow" })).error, "answer is accepted")
    const result = await wait((message) => message.kind === "tool_result", "tool result")
    check(!result.error && result.output.includes("allow"), "the command has run")
    await wait(status("done", thread), "done")
    check(!fresh().some((message) => message.type === "request_closed"), "reply only")
  })
  await step("deny from the phone with a reason", async () => {
    await send(shell("deny"))
    await answer(await wait(isRequest, "request"), { decision: "deny", reason: "do it otherwise" })
    const result = await wait((message) => message.kind === "tool_result", "tool result")
    check(result.error && result.output.includes("do it otherwise"), `the agent has the reason: ${result.output}`)
    await wait(status("done", thread), "done")
  })
  await step("allow in the window", async () => {
    await send(shell("window"))
    const request = await wait(isRequest, "request")
    await window({ decision: "once" })
    await wait((message) => message.type === "request_closed", "closed")
    check((await answer(request, { decision: "allow" })).error === "gone", "late answer is gone")
    await wait(status("done", thread), "done")
  })
  await step("questions: option, own text, several, window", async () => {
    for (const [multiple, fields, expected] of [[false, { selected: ["o1"] }, "Blue"], [false, { selected: [], other: "Green" }, "Green"], [true, { selected: ["o0", "o1"] }, "Blue"]]) {
      await send(question(multiple))
      const request = await wait(isRequest, "request")
      const reply = await answer(request, { answers: [{ question: "q0", ...fields }] })
      check(!reply.error, `answer is accepted: ${reply.error} ${reply.message}`)
      check((await wait((message) => message.kind === "tool_result", "answer")).output.includes(expected), `the agent has ${expected}`)
      await wait(status("done", thread), "done")
      show(`question ${expected}`)
    }
    await send(question(false))
    const { request } = await wait(isRequest, "request")
    await lab("session.form.reply", { sessionID: thread, formID: request, answer: { q0: "Red" } })
    await wait((message) => message.type === "request_closed", "closed")
    await wait(status("done", thread), "done")
  })
  await step("text into a working thread", async () => {
    await send("LAB slow 2 slow text\nLAB say second")
    await pause(700)
    const reply = await send("LAB say steered")
    await wait((message) => message.kind === "assistant" && message.text === "steered", "steered")
    check(fresh().some((message) => message.kind === "user" && message.send === reply.id), "own text carries the command")
    await wait(status("done", thread), "done")
  })
  await step("interrupt during the answer", async () => {
    await send("LAB slow 20 one two three")
    await wait(status("working", thread), "working")
    await pause(700)
    check(!(await ask({ type: "interrupt", thread })).error, "interrupt is accepted")
    await wait(status("done", thread), "done")
    check(!(await ask({ type: "interrupt", thread })).error, "interrupt of an idle thread")
  })
  await step("interrupt in the window with a running command", async () => {
    await send(`LAB tool shell ${JSON.stringify({ command: "sleep 30" })}\nLAB say after sleep`)
    await answer(await wait(isRequest, "request"), { decision: "allow" })
    await pause(1500)
    await http(`/api/session/${thread}/interrupt`, {})
    await wait((message) => message.kind === "tool_result" && message.error, "the command is stopped")
    await wait(status("done", thread), "done")
  })
  await step("interrupt with an open request: closed, then status", async () => {
    await send(shell("stopped"))
    await wait(isRequest, "request")
    await ask({ type: "interrupt", thread })
    await wait(status("done", thread), "done")
    const order = fresh().map((message) => (message.type === "thread" ? message.status : message.type)).filter((type) => ["request", "request_closed", "done"].includes(type))
    check(order.join() === "request,request_closed,done", `order: ${order}`)
  })
  await step("model error", async () => {
    await send("LAB fail 400")
    const last = await wait(status("error", thread), "error")
    check(Boolean(last.error) && fresh().some((message) => message.kind === "notice" && message.text.includes("lab failure")), `code and text: ${last.error}`)
  })
  await step("subagent", async () => {
    await send(`LAB tool subagent ${JSON.stringify({ description: "lab child", agent: "general", prompt: shell("child") })}\nLAB say after child`)
    const request = await wait(isRequest, "request of the child")
    const child = fresh().find((message) => message.type === "thread" && message.thread === request.thread)
    check(child.parent === thread, "the request belongs to the child")
    await answer(request, { decision: "allow" })
    await wait(status("done", child.thread), "child is done")
    await wait(status("done", thread), "parent is done")
    await pause(500)
    check(fresh().find((message) => message.type === "entry" && message.thread === child.thread).kind === "notice", "the task of the child is not a word of the user")
    show("subagent, child")
    const text = await send("LAB say child follow-up", child.thread)
    check(!text.error, "text to the child is accepted")
    check((await wait((message) => message.kind === "user" && message.thread === child.thread, "text in the child")).send === text.id, "its entry carries the command")
    await wait((message) => message.kind === "assistant" && message.text === "child follow-up", "answer of the child")
    await wait(status("done", child.thread), "child is done again")
  })
  await step("two folders", async () => {
    await http(`/api/session/${other}/prompt`, { text: shell("other") })
    const second = await until(() => linkOf(OTHER), "connection of the second folder")
    const request = await until(() => second.messages.find(isRequest), "request of the second folder")
    check(!(await ask({ type: "answer", thread: other, request: request.request, decision: "allow" }, second)).error, "answered by its own copy")
    await until(() => second.messages.some((message) => message.text === "after other"), "second folder works")
    const reply = await send("LAB say through the first")
    check(!reply.error, "own thread")
    const foreign = await send("LAB say foreign", other)
    check(!foreign.error, "text for the second folder is accepted by the first copy")
    await until(() => second.messages.some((message) => message.kind === "assistant" && message.text === "foreign"), "it has arrived")
    check(second.messages.find((message) => message.kind === "user" && message.text === "LAB say foreign").send === foreign.id, "its entry carries the command")
    check(!link.messages.some((message) => message.thread === other) && !second.messages.some((message) => message.thread === thread), "no copy tells about the other folder")
    await wait(status("done", thread), "done")
  })
  await step("history is the live feed", async () => {
    const live = new Map(pult.connections.flatMap(({ messages }) => messages).filter((message) => message.type === "entry" && message.thread === thread && !message.history).map((message) => [message.key, message]))
    const reply = await ask({ type: "history", thread, since: 0 })
    const entries = fresh().filter((message) => message.history === reply.id)
    const known = entries.filter((entry) => live.has(entry.key))
    const plain = ({ history, ...entry }) => JSON.stringify(entry)
    const changed = known.find((entry) => plain(entry) !== plain(live.get(entry.key)))
    check(!reply.error && new Set(entries.map((entry) => entry.key)).size === entries.length, `entries: ${entries.length}`)
    check(known.length === live.size, `live ones in the history: ${known.length} of ${live.size}`)
    check(!changed, `the same content ${changed ? plain(changed) + plain(live.get(changed.key)) : ""}`)
    seen = link.messages.length
    console.log("   folders", (await ask({ type: "folders" })).folders)
  })
  await step("restart of Pult with an open request", async () => {
    await send(shell("restart"))
    const request = await wait(isRequest, "request")
    const previous = link
    const { port } = pult
    await pult.stop()
    await pause(1500)
    await pult.start(port)
    connect()
    await synced(previous)
    const again = await wait(isRequest, "request again")
    check(again.request === request.request && again.thread === thread, "the same request")
    await answer(again, { decision: "allow" })
    await wait(status("done", thread), "done")
  })
  await step("broken socket, the window answers without Pult", async () => {
    await send(shell("broken"))
    await wait(isRequest, "request")
    const previous = link
    const { port } = pult
    await pult.stop()
    await window({ decision: "once" })
    await pause(1000)
    await pult.start(port)
    connect()
    await synced(previous)
    const reply = await ask({ type: "history", thread, since: 0 })
    check(!reply.error && fresh().some((message) => message.text === "after broken") && !fresh().some(isRequest), "the turn has ended without Pult")
    seen = link.messages.length
  })
  await step("new version on the fly, a request is open", async () => {
    await send(shell("swap"))
    const request = await wait(isRequest, "request")
    const previous = link
    install("000000000002")
    await synced(previous)
    check(link.messages.find((message) => message.type === "hello").plugin_version === "000000000002", "new version")
    const again = await wait(isRequest, "request of the new version")
    check(again.request === request.request && fresh().filter(isRequest).length === 1, "the same request, one copy")
    await answer(again, { decision: "allow" })
    await wait((message) => message.text === "after swap", "the new version works")
    await wait(status("done", thread), "done")
  })
  await step("compaction", async () => {
    await lab("session.compact", { sessionID: thread })
    await wait((message) => message.kind === "notice" && message.text === "Контекст сжат", "notice")
    await pause(1000)
    const count = link.messages.length
    await ask({ type: "history", thread, since: 0 })
    check(link.messages.slice(count).filter((message) => message.type === "entry").length === 1, "the history starts at the compaction")
  })
  await step("removal on the fly", async () => {
    const previous = link
    rmSync(join(PLUGINS, "pult"), { recursive: true })
    await until(() => previous.closed, "the connection is closed")
    await lab("session.prompt", { sessionID: thread, text: shell("alone"), delivery: "queue" })
    await window({ decision: "once" })
    await pause(1500)
    check(!linkOf(WORK), "the plugin does not come back")
  })
  const log = join(DATA, "opencode-log.txt")
  console.log("--- log of the plugin\n" + (existsSync(log) ? readFileSync(log, "utf8") : "   empty"))
} catch (error) {
  failed++
  console.log("FAIL ", error)
} finally {
  for (const child of processes.reverse()) spawnSync("taskkill", ["/T", "/F", "/PID", String(child.pid)], { windowsHide: true })
  await pult.finish()
}
console.log(failed ? `failed: ${failed}` : "all checks passed")
process.exit(failed ? 1 : 0)
