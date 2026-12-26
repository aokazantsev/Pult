import assert from "node:assert/strict"
import { mkdirSync, rmSync, writeFileSync } from "node:fs"
import { join } from "node:path"
import { afterEach, beforeEach, test } from "node:test"
import { setTimeout as pause } from "node:timers/promises"
import { Channel, dataFolders, LIMITS } from "../channel.mjs"
import { encode, isHandshake, keyOf, macOf, parse, problemOf } from "../protocol.mjs"
import { Refusal } from "../refusal.mjs"
import { FakePult, until } from "./fakePult.mjs"
import { expand, lineOf, vectors } from "./vectors.mjs"

const FAST = { ...LIMITS, stepMs: 300, retryMs: [10, 20, 400] }
let pult
let channel
let log
let agent

beforeEach(async () => {
  pult = await new FakePult().start()
  log = []
  agent = {
    id: "demo", name: "Demo", version: "1.0", pluginVersion: "2", can: ["send"],
    snapshot() { channel.send({ type: "thread", thread: "t", folder: "D:\\work", status: "working" }) },
    commands: {
      send: () => {},
      interrupt: () => { throw new Refusal("gone") },
      history: () => { throw new Error("secret text") },
      folders: () => ({ folders: ["D:\\work"] }),
    },
  }
})

afterEach(async () => {
  channel?.close()
  channel = undefined
  await pult.finish()
})

const open = (limits = FAST) => {
  channel = new Channel(agent, (text) => log.push(text), [join(pult.data, "none"), pult.data], limits)
  channel.open()
}

test("mac vectors", () => {
  for (const example of vectors.mac) {
    for (const role of ["pult", "plugin"]) {
      assert.equal(macOf(example.secret, role, example.plugin_nonce, example.pult_nonce), example[role].mac)
    }
  }
})

test("line vectors", () => {
  const own = vectors.lines.filter((example) => example.to === "plugin")
  assert.ok(own.length > 0)
  for (const example of own) assert.equal(parse(Buffer.from(lineOf(example))) === null, example.closes, example.name)
})

test("valid vectors are accepted by the plugin", () => {
  const own = vectors.valid.filter((example) => example.to === "plugin")
  assert.ok(own.length > 0)
  for (const example of own) {
    const message = parse(Buffer.from(lineOf(example)))
    assert.ok(["challenge", "refused"].includes(message.type) ? isHandshake(message) : problemOf(message) === null, example.name)
  }
})

test("valid vectors are sent unchanged", () => {
  const own = vectors.valid.filter((example) => example.to === "pult")
  assert.ok(own.length > 0)
  for (const example of own) {
    const message = expand(example.message)
    assert.deepEqual(JSON.parse(encode(message).toString()), message, example.name)
  }
})

test("reject vectors", () => {
  const own = vectors.reject.filter((example) => example.to === "plugin")
  assert.ok(own.length > 0)
  for (const example of own) {
    const message = parse(Buffer.from(lineOf(example)))
    if (example.closes) assert.ok(message === null || !isHandshake(message), example.name)
    else assert.notEqual(problemOf(message), null, example.name)
    if (example.error) assert.equal(problemOf(message), example.error, example.name)
  }
})

test("lines that must close the connection", () => {
  const deep = (count) => `{"type":"send","input":${"[".repeat(count)}${"]".repeat(count)}}`
  assert.ok(parse(Buffer.from(deep(31))))
  assert.equal(parse(Buffer.from(deep(32))), null)
  assert.equal(parse(Buffer.from('{"type":"send","a":{"b":1,"\\u0062":2}}')), null)
  assert.ok(parse(Buffer.from('{"type":"send","a":{"b":"{[\\"b\\":"},"b":1}')))
  assert.equal(parse(Buffer.from([0x7b, 0x22, 0xff, 0x22, 0x7d])), null)
  assert.equal(parse(Buffer.from('\uFEFF{"type":"send"}')), null)
})

test("limits of foreign fields", () => {
  const command = { type: "folders", id: "c1" }
  assert.equal(problemOf({ ...command, extra: "a".repeat(16000) }), null)
  assert.equal(problemOf({ ...command, extra: "😀".repeat(16000) }), null)
  assert.equal(problemOf({ ...command, extra: "a".repeat(16001) }), "failed")
  assert.equal(problemOf({ ...command, extra: null }), "failed")
  assert.equal(problemOf({ ...command, input: { a: null } }), null)
  assert.equal(problemOf({ ...command, extra: "\ud800" }), "failed")
})

test("outgoing strings are cut and repaired", () => {
  const sent = (message) => JSON.parse(encode(message).toString())
  assert.equal(sent({ type: "entry", text: "a" + "😀".repeat(16000) }).text, "a" + "😀".repeat(15999))
  assert.equal(sent({ type: "entry", text: "a\ud800" }).text, "a\ufffd")
  assert.deepEqual(sent({ type: "entry", send: undefined }), { type: "entry" })
})

test("input over the limits is dropped", () => {
  const kept = (input) => "input" in JSON.parse(encode({ type: "entry", summary: "s", input }).toString())
  const nested = (count) => {
    let value = {}
    for (let level = 0; level < count; level++) value = { a: value }
    return value
  }
  assert.ok(kept(nested(30)))
  assert.ok(!kept(nested(31)))
  assert.ok(!kept(nested(20000)))
  assert.ok(!kept({ a: Array(70).fill("b".repeat(16000)) }))
  assert.ok(!kept({ "\ud800": 1 }))
  assert.equal(encode({ type: "entry", all: Array(70).fill("b".repeat(16000)) }), null)
})

test("long and broken keys are replaced by a stable hash", () => {
  assert.equal(keyOf("call:1"), "call:1")
  assert.equal(keyOf("k".repeat(200)), "k".repeat(200))
  assert.match(keyOf("k".repeat(201)), /^[0-9a-f]{64}$/)
  assert.equal(keyOf("k".repeat(201)), keyOf("k".repeat(201)))
  assert.match(keyOf(""), /^[0-9a-f]{64}$/)
})

test("handshake, state, synced", async () => {
  open()
  await pult.synced()
  const [connect, hello, thread, synced] = pult.messages
  assert.deepEqual({ ...connect, nonce: "" }, { type: "connect", v: 1, nonce: "" })
  assert.equal(hello.mac, macOf("0123456789abcdef0123456789abcdef", "plugin", connect.nonce, "xo_C0H3MSuQWsyhXFkUhyqJR4Q7Pj0uhvhM5jh46YsQ"))
  assert.deepEqual({ ...hello, mac: "" }, { type: "hello", mac: "", agent: "demo", name: "Demo", agent_version: "1.0", plugin_version: "2", can: ["send"] })
  assert.equal(thread.type, "thread")
  assert.deepEqual(synced, { type: "synced" })
  assert.deepEqual(log, [])
})

for (const example of vectors.handshake.filter((one) => one.to === "plugin" && one.expected !== "connected")) {
  test(`handshake vector: ${example.name}`, async () => {
    pult.shake = false
    open()
    await until(() => pult.messages.length === 1, "connect")
    const first = pult.last
    pult.write(example.messages.map((message) => JSON.stringify(message) + "\n").join(""))
    await until(() => first.closed, "closed")
    assert.deepEqual(first.messages.map((message) => message.type), ["connect"])
    await pause(100)
    assert.equal(pult.connections.length > 1, example.expected === "closed")
  })
}

test("replies to commands", async () => {
  open()
  await pult.synced()
  assert.deepEqual(await pult.ask({ type: "send", thread: "t", text: "x" }), { type: "reply", id: "c1" })
  assert.deepEqual(await pult.ask({ type: "folders" }), { type: "reply", id: "c2", folders: ["D:\\work"] })
  assert.deepEqual(await pult.ask({ type: "interrupt", thread: "t" }), { type: "reply", id: "c3", error: "gone", message: "gone" })
  assert.equal((await pult.ask({ type: "answer", thread: "t", request: "r", decision: "allow" })).error, "unsupported")
  assert.equal((await pult.ask({ type: "create" })).error, "unsupported")
  assert.equal((await pult.ask({ type: "send", thread: "t" })).error, "failed")
  assert.equal(pult.connections.length, 1)
})

test("an unsure outcome is not answered and its text is not logged", async () => {
  open()
  await pult.synced()
  pult.write('{"type":"history","id":"h","thread":"t","since":0}\n{"type":"send"}\n')
  await pult.ask({ type: "folders" })
  assert.equal(pult.of("reply").length, 1)
  assert.deepEqual(log, ["history: outcome unknown, Error"])
})

test("a command split into chunks", async () => {
  open()
  await pult.synced()
  const line = '{"type":"folders","id":"я"}\n{"type":"folders","id":"split"}\n'
  for (const byte of Buffer.from(line)) {
    pult.write(Buffer.from([byte]))
    await pause(0)
  }
  assert.equal((await pult.wait("reply")).id, "split")
})

test("a bad line closes the connection and the plugin comes back", async () => {
  open()
  await pult.synced()
  pult.write("{\n")
  await pult.synced(2)
  assert.deepEqual(log, ["bad line"])
})

test("an endless line closes the connection", async () => {
  open()
  await pult.synced()
  const first = pult.last
  pult.write("a".repeat(1024 * 1024))
  await until(() => first.closed, "closed")
  assert.deepEqual(log, ["line is too long"])
})

test("Pult that is silent in the handshake is dropped after the step limit", async () => {
  pult.shake = false
  open()
  await until(() => pult.connections.length === 3, "third connection")
  assert.deepEqual(log, ["Pult is silent"])
})

test("no secret: nothing is sent, the secret is read again", async () => {
  rmSync(join(pult.data, "hook-secret.txt"))
  open()
  await pause(60)
  assert.equal(pult.connections.length, 0)
  writeFileSync(join(pult.data, "hook-secret.txt"), "short")
  await pause(450)
  assert.equal(pult.connections.length, 0)
  writeFileSync(join(pult.data, "hook-secret.txt"), "0123456789abcdef0123456789abcdef")
  await pult.synced()
})

test("another Pult holds the port: the secret of the next folder is tried", async () => {
  const stale = join(pult.data, "stale")
  mkdirSync(stale)
  writeFileSync(join(stale, "settings.txt"), `hook_port=${pult.port}`)
  writeFileSync(join(stale, "hook-secret.txt"), "f".repeat(32))
  channel = new Channel(agent, (text) => log.push(text), [stale, pult.data], FAST)
  channel.open()
  await pult.synced(2)
  assert.deepEqual(log, ["the port is not held by Pult"])
})

test("a stale folder does not repeat the line in the log while Pult is off", async () => {
  const stale = join(pult.data, "stale")
  mkdirSync(stale)
  writeFileSync(join(stale, "settings.txt"), "hook_port=1")
  writeFileSync(join(pult.data, "hook-secret.txt"), "f".repeat(32))
  channel = new Channel(agent, (text) => log.push(text), [stale, pult.data], { ...FAST, retryMs: [5] })
  channel.open()
  await until(() => pult.connections.length >= 3, "three attempts")
  assert.deepEqual(log, ["the port is not held by Pult"])
})

test("nobody listens on the port of the first folder: the next folder is tried", async () => {
  const stale = join(pult.data, "stale")
  mkdirSync(stale)
  writeFileSync(join(stale, "settings.txt"), "hook_port=1")
  channel = new Channel(agent, (text) => log.push(text), [stale, pult.data], FAST)
  channel.open()
  await pult.synced()
})

test("the port is read again and Pult is found after a restart", async () => {
  open()
  await pult.synced()
  await pult.stop()
  channel.send({ type: "thread" })
  await pult.start()
  await pult.synced(2)
})

test("pauses grow, a steady connection starts them anew", async () => {
  const pauses = async (limits) => {
    open(limits)
    const times = []
    for (let count = 1; count <= 4; count++) {
      await pult.synced(count)
      times.push(performance.now())
      pult.last.socket.destroy()
    }
    return times.slice(1).map((time, index) => time - times[index])
  }
  const growing = await pauses({ ...FAST, retryMs: [1, 1, 300] })
  assert.ok(growing[2] >= 290, String(growing))
  channel.close()
  pult.connections = []
  const steady = await pauses({ ...FAST, steadyMs: 0, retryMs: [1, 1, 300] })
  assert.ok(steady[2] < 250, String(steady))
})

test("a long answer waits for the reader and leaves no listeners", async () => {
  const warnings = []
  const onWarning = (warning) => warnings.push(warning.name)
  process.on("warning", onWarning)
  agent.commands.history = async (command, link) => {
    for (let count = 0; count < 400; count++) {
      link.send({ type: "entry", text: "a".repeat(16000) })
      await link.drained()
    }
  }
  open({ ...FAST, queueBytes: 100000 })
  await pult.synced()
  await pult.ask({ type: "history", thread: "t", since: 0 })
  process.off("warning", onWarning)
  assert.equal(pult.of("entry").length, 400)
  assert.deepEqual([log, warnings], [[], []])
})

test("a long answer ends with the connection", async () => {
  let finished = false
  agent.commands.history = async (command, link) => {
    while (channel.ready) {
      link.send({ type: "entry", text: "a".repeat(16000) })
      await link.drained()
    }
    finished = true
  }
  open()
  await pult.synced()
  pult.last.socket.pause()
  pult.write('{"type":"history","id":"h","thread":"t","since":0}\n')
  await pause(50)
  pult.last.socket.destroy()
  await until(() => finished, "the answer has ended")
})

test("Pult that does not read is dropped", async () => {
  open({ ...FAST, queueBytes: 100000 })
  await pult.synced()
  const first = pult.last
  first.socket.pause()
  for (let count = 0; count < 2000 && channel.ready; count++) {
    channel.send({ type: "entry", text: "a".repeat(16000) })
    if (count % 50 === 0) await pause(1)
  }
  assert.equal(channel.ready, false)
  first.socket.resume()
  await pult.synced(2)
  assert.deepEqual(log, ["Pult does not read"])
})

test("a message that cannot be sent is skipped, the connection lives", async () => {
  open()
  await pult.synced()
  channel.send({ type: "entry", all: Array(70).fill("b".repeat(16000)) })
  await pult.ask({ type: "folders" })
  assert.deepEqual(log, ["entry does not fit the channel, skipped"])
})

test("an error in the state of the agent does not go out", async () => {
  agent.snapshot = () => { throw new TypeError("secret text") }
  open()
  await until(() => pult.connections.length === 2, "second connection")
  assert.deepEqual(log, ["plugin error TypeError"])
})

test("closed channel does not come back", async () => {
  open()
  await pult.synced()
  channel.close()
  await pause(60)
  assert.equal(pult.connections.length, 1)
})

test("settings are looked for next to the plugin first, then in the data of the user", () => {
  process.env.LOCALAPPDATA = "D:\\user"
  assert.deepEqual(dataFolders("file:///D:/real%20data/Pult/plugins/dsh/0123456789ab/channel.mjs"), ["D:\\real data\\Pult\\", "D:\\user\\Pult"])
})
