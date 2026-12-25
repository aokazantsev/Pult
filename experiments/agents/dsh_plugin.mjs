import { spawn, spawnSync } from "node:child_process"
import { randomUUID } from "node:crypto"
import { copyFileSync, existsSync, mkdirSync, openSync, readFileSync, renameSync, rmSync, writeFileSync } from "node:fs"
import { basename, dirname, join } from "node:path"
import { setTimeout as pause } from "node:timers/promises"
import { fileURLToPath, pathToFileURL } from "node:url"
import { FakePult } from "../../desktop/plugins/tests/fakePult.mjs"

const HERE = dirname(fileURLToPath(import.meta.url))
const ROOT = join(HERE, "lab", "dsh")
const HOME = join(ROOT, "dsh-home")
const PLUGINS = join(HERE, "..", "..", "desktop", "plugins")
const LOCAL = join(ROOT, "local")
const APP = join(process.env.LOCALAPPDATA, "Programs", "DeepSeek Harness")
const CLI = join(APP, "resources/app.asar/dsh/node_modules/@deepseek-ai/dsh-desktop-host/lib/cli.js")
const PYTHON = process.argv[2] ?? "python"
const AGENT_VARIABLES = /^(CLAUDE|OPENCODE|DSH|ANTHROPIC|DEEPSEEK|XDG_|AI_AGENT)/i
const processes = []
let failed = 0

const start = (command, args, env) => {
  const log = openSync(join(ROOT, `plugin-process-${processes.length}.log`), "w")
  processes.push(spawn(command, args, { cwd: join(ROOT, "work"), env, stdio: ["ignore", log, log], windowsHide: true }))
}

const install = (version) => {
  const folder = join(ROOT, "plugins", "dsh", version)
  mkdirSync(folder, { recursive: true })
  for (const file of ["channel.mjs", "link.mjs", "protocol.mjs", "refusal.mjs"]) copyFileSync(join(PLUGINS, file), join(folder, file))
  const source = readFileSync(join(PLUGINS, "dsh.mjs"), "utf8")
  writeFileSync(join(folder, "dsh.mjs"), source.replace('const PROFILE = "desktop"', 'const PROFILE = "web"'))
  return pathToFileURL(join(folder, "dsh.mjs")).href
}

const patch = (url) => {
  const entry = (id, name) => `    - id: ${id}\n      name: "${name}"\n`
  writeFileSync(join(HOME, "cordis.patch.yml"), `- insert:\n${entry("pultlab", pathToFileURL(join(ROOT, "plugin", "index.js")).href)}${url ? entry(`pult-${basename(dirname(url))}`, url) : ""}`)
}

const lab = async (call, ...args) => {
  const request = join(ROOT, "commands", `${randomUUID()}.json`)
  writeFileSync(`${request}.tmp`, JSON.stringify({ call, args }))
  renameSync(`${request}.tmp`, request)
  for (let attempt = 0; attempt < 400; attempt++) {
    if (existsSync(`${request}.out`)) return JSON.parse(readFileSync(`${request}.out`, "utf8")).ok
    await pause(50)
  }
  throw new Error(`lab does not answer: ${call}`)
}

const pult = await new FakePult().start()
let seen = 0
const connect = () => {
  mkdirSync(join(LOCAL, "Pult"), { recursive: true })
  for (const file of ["settings.txt", "hook-secret.txt"]) copyFileSync(join(pult.data, file), join(LOCAL, "Pult", file))
}

const fresh = () => pult.messages.slice(seen)
const line = ({ type, ...fields }) => `${type} ${JSON.stringify(fields).slice(0, 260)}`
const show = (title) => {
  console.log(`--- ${title}`)
  for (const message of fresh()) console.log("  ", line(message))
  seen = pult.messages.length
}
const wait = async (test, what) => {
  for (let attempt = 0; attempt < 300; attempt++) {
    const found = fresh().find(test)
    if (found) return found
    await pause(50)
  }
  show(`NOT HAPPENED: ${what}`)
  failed++
  throw new Error(`not happened: ${what}`)
}
const check = (condition, what) => {
  console.log(condition ? "ok   " : "FAIL ", what)
  if (!condition) failed++
}
const only = process.argv[3]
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
const synced = async (count) => {
  for (let attempt = 0; attempt < 700 && pult.connections.length < count; attempt++) await pause(50)
  await pult.synced(count)
}
const status = (value, thread) => (message) => message.type === "thread" && message.status === value && (!thread || message.thread === thread)
const shell = (text) => `LAB tool pwsh ${JSON.stringify({ command: `echo ${text}`, description: "lab", sandbox_permissions: "danger-full-access", justification: "lab" })}\nLAB say after ${text}`
const question = `LAB tool ask_user_question ${JSON.stringify({ questions: [{ id: "color", question: "Which color?", header: "Color", options: [{ label: "Red" }, { label: "Blue" }] }] })}\nLAB say after question`

const windowAnswer = async (value) => {
  for (let attempt = 0; attempt < 100; attempt++) {
    const [id] = await lab("waiting")
    if (id) return lab("answer", id, value)
    await pause(50)
  }
  throw new Error("the window has no request")
}

try {
  rmSync(join(ROOT, "plugins"), { recursive: true, force: true })
  copyFileSync(join(HERE, "plugin-dsh.js"), join(ROOT, "plugin", "index.js"))
  connect()
  patch(install("000000000001"))
  const env = Object.fromEntries(Object.entries(process.env).filter(([key]) => !AGENT_VARIABLES.test(key)))
  Object.assign(env, { HOME: join(ROOT, "home"), USERPROFILE: join(ROOT, "home"), LOCALAPPDATA: LOCAL, PULT_LAB: ROOT, DSH_HOME: HOME, DSH_TELEMETRY_DISABLED: "1", PULT_LAB_KEY: "lab", ELECTRON_RUN_AS_NODE: "1" })
  start(PYTHON, [join(HERE, "fake_model.py"), "47712", join(ROOT, "model.log")], env)
  start(join(APP, "DeepSeek Harness.exe"), ["--expose-internals", CLI, "web", "--no-open", "--port", "47713"], env)
  for (let attempt = 0; attempt < 600 && !pult.messages.some((message) => message.type === "synced"); attempt++) await pause(50)
  show("connected")
  const created = await lab("create")
  const thread = created.sessionId ?? created.id
  const send = (text) => pult.ask({ type: "send", thread, text })

  await step("send wakes an idle thread; allow from the phone", async () => {
    const reply = await send(shell("allow"))
    check(!reply.error, "send is accepted")
    const own = await wait((message) => message.type === "entry" && message.kind === "user", "own text")
    check(own.send === reply.id, "own text carries the command")
    const request = await wait((message) => message.type === "request", "request")
    await pult.ask({ type: "answer", thread, request: request.request, decision: "allow" })
    const result = await wait((message) => message.kind === "tool_result", "tool result")
    check(!result.error && result.output.includes("allow"), "the command has run")
    await wait(status("done"), "done")
    check((await lab("waiting")).length === 0, "the window has no card")
  })
  await step("deny from the phone", async () => {
    await send(shell("deny"))
    const request = await wait((message) => message.type === "request", "request")
    await pult.ask({ type: "answer", thread, request: request.request, decision: "deny" })
    check((await wait((message) => message.kind === "tool_result", "tool result")).error, "the command is refused")
    await wait(status("done"), "done")
  })
  await step("allow in the window", async () => {
    await send(shell("window"))
    const request = await wait((message) => message.type === "request", "request")
    await windowAnswer("allowed-once")
    await wait((message) => message.type === "request_closed", "closed")
    check((await pult.ask({ type: "answer", thread, request: request.request, decision: "allow" })).error === "gone", "late answer is gone")
    await wait(status("done"), "done")
  })
  await step("question: phone, then window", async () => {
    await send(question)
    const request = await wait((message) => message.type === "request", "request")
    await pult.ask({ type: "answer", thread, request: request.request, answers: [{ question: "q0", selected: ["o1"] }] })
    check((await wait((message) => message.kind === "tool_result", "answer")).output.includes("Blue"), "the agent has the answer")
    await wait(status("done"), "done")
    seen = pult.messages.length
    await send(question)
    await wait((message) => message.type === "request", "second request")
    await windowAnswer({ answers: [{ id: "color", selected: ["Red"] }] })
    await wait((message) => message.type === "request_closed", "closed")
    await wait(status("done"), "done")
  })
  await step("text into a working thread", async () => {
    await send("LAB slow 3 slow text\nLAB say second")
    await pause(1000)
    await send("LAB say steered")
    await wait((message) => message.kind === "assistant" && message.text === "steered", "steered")
    await wait(status("done"), "done")
  })
  await step("interrupt during the answer", async () => {
    await send("LAB slow 20 slow text")
    await pause(1000)
    check(!(await pult.ask({ type: "interrupt", thread })).error, "interrupt is accepted")
    await wait(status("done"), "done")
    check(!(await pult.ask({ type: "interrupt", thread })).error, "interrupt of an idle thread")
  })
  await step("interrupt with an open request: closed, then status", async () => {
    await send(shell("stopped"))
    await wait((message) => message.type === "request", "request")
    await pult.ask({ type: "interrupt", thread })
    await wait(status("done"), "done")
    const order = fresh().map((message) => (message.type === "thread" ? message.status : message.type)).filter((type) => ["request", "request_closed", "done"].includes(type))
    check(order.join() === "request,request_closed,done", `order: ${order}`)
  })
  await step("model error", async () => {
    await send("LAB fail 400")
    const last = await wait(status("error"), "error")
    check(Boolean(last.error) && fresh().some((message) => message.kind === "notice" && message.text.includes("lab failure")), `code and text: ${last.error}`)
  })
  await step("subagent", async () => {
    const args = { description: "lab child", prompt: shell("child") }
    await send(`LAB tool subagent ${JSON.stringify(args)}\nLAB say after child`)
    const child = await wait((message) => message.type === "thread" && message.parent === thread, "child")
    await wait(status("done", child.thread), "child is done")
    check(!fresh().some((message) => message.type === "request") && fresh().find((message) => message.thread === child.thread && message.kind === "tool_result").error, "DSH refuses the child itself, without a request")
    await wait(status("done", thread), "parent is done")
    const reply = await pult.ask({ type: "history", thread: child.thread, since: 0 })
    check(!reply.error && fresh().some((message) => message.history === reply.id && message.kind === "tool_result"), "history of the child")
    seen = pult.messages.length
    const text = await pult.ask({ type: "send", thread: child.thread, text: "LAB say child follow-up" })
    check(!text.error, `text to the child is accepted: ${text.message}`)
    check((await wait((message) => message.kind === "user" && message.thread === child.thread, "text in the child")).send === text.id, "its entry carries the command")
    await wait((message) => message.kind === "assistant" && message.thread === child.thread && message.text === "child follow-up", "answer of the child")
    await wait(status("done", child.thread), "child is done again")
  })
  await step("interrupt of a subagent", async () => {
    await send(`LAB tool subagent ${JSON.stringify({ description: "lab child", prompt: "LAB slow 20 slow text" })}\nLAB say after child`)
    const child = await wait((message) => message.type === "thread" && message.parent === thread && message.status === "working", "child")
    await pause(1500)
    check(!(await pult.ask({ type: "interrupt", thread: child.thread })).error, "interrupt is accepted")
    await wait(status("done", child.thread), "child is done")
    await wait(status("done", thread), "parent is done")
  })
  await step("history and folders", async () => {
    const reply = await pult.ask({ type: "history", thread, since: 0 })
    const entries = fresh().filter((message) => message.history === reply.id)
    check(!reply.error && entries.length > 20 && new Set(entries.map((entry) => entry.key)).size === entries.length, `entries: ${entries.length}`)
    console.log("   folders", (await pult.ask({ type: "folders" })).folders)
    seen = pult.messages.length
  })
  await step("restart of Pult with an open request", async () => {
    await send(shell("restart"))
    const request = await wait((message) => message.type === "request", "request")
    const { port } = pult
    await pult.stop()
    await pause(3000)
    await pult.start(port)
    connect()
    await synced(2)
    seen = 0
    const again = await wait((message) => message.type === "request", "request again")
    check(again.request === request.request && again.thread === thread, "the same request")
    await pult.ask({ type: "answer", thread, request: again.request, decision: "allow" })
    await wait(status("done"), "done")
  })
  await step("broken socket, the window answers without Pult", async () => {
    await send(shell("broken"))
    await wait((message) => message.type === "request", "request")
    const { port } = pult
    await pult.stop()
    await windowAnswer("allowed-once")
    await pause(1500)
    await pult.start(port)
    connect()
    await synced(3)
    seen = 0
    const reply = await pult.ask({ type: "history", thread, since: 0 })
    check(!reply.error && fresh().some((message) => message.text === "after broken") && !fresh().some((message) => message.type === "request"), "the turn has ended without Pult")
    seen = pult.messages.length
  })
  await step("new version on the fly, a request is open", async () => {
    await send(shell("swap"))
    await wait((message) => message.type === "request", "request")
    const count = pult.connections.length
    patch(install("000000000002"))
    await synced(count + 1)
    seen = 0
    check(pult.of("hello")[0].plugin_version === "000000000002", "new version")
    await windowAnswer("allowed-once")
    await wait(status("done"), "done")
    await send(shell("after swap"))
    const request = await wait((message) => message.type === "request", "request of the new version")
    check(fresh().filter((message) => message.type === "request").length === 1, "one copy of the plugin")
    await pult.ask({ type: "answer", thread, request: request.request, decision: "allow" })
    await wait((message) => message.text === "after after swap", "the new version works")
  })
  await step("removal on the fly", async () => {
    patch(null)
    const { last } = pult
    for (let attempt = 0; attempt < 200 && !last.closed; attempt++) await pause(50)
    check(last.closed, "the connection is closed")
    await lab("queue", thread, shell("alone"))
    await windowAnswer("allowed-once")
    await pause(2000)
    check(pult.last === last, "the plugin does not come back")
  })
} catch (error) {
  failed++
  console.log("FAIL ", error)
} finally {
  for (const child of processes.reverse()) spawnSync("taskkill", ["/T", "/F", "/PID", String(child.pid)], { windowsHide: true })
  await pult.finish()
}
console.log(failed ? `failed: ${failed}` : "all checks passed")
process.exit(failed ? 1 : 0)
