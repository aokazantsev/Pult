import { randomBytes } from "node:crypto"
import { connect } from "node:net"
import { LINE_BYTES, describe, encode, isHandshake, isId, macOf, parse, problemOf, proves } from "./protocol.mjs"
import { Refusal } from "./refusal.mjs"

const VERSION = 1
const NEWLINE = 10

export class Link {
  #agent
  #limits
  #log
  #secret
  #nonce = randomBytes(32).toString("base64url")
  #socket
  #timer
  #chunks = []
  #size = 0
  #ended = false
  ready = false
  refused = false
  accepted = false
  problem = null

  constructor(agent, limits, log, port, secret, ended) {
    this.#agent = agent
    this.#limits = limits
    this.#log = log
    this.#secret = secret
    this.#socket = connect({ host: "127.0.0.1", port })
    this.#socket.unref()
    this.#socket.setNoDelay(true)
    this.#wait()
    this.#socket.on("connect", () => {
      this.#wait()
      this.#write({ type: "connect", v: VERSION, nonce: this.#nonce })
    })
    this.#socket.on("data", (chunk) => this.#guard(() => this.#receive(chunk)))
    this.#socket.on("error", () => {})
    this.#socket.on("close", () => {
      this.#finish()
      ended()
    })
  }

  send(message) {
    if (this.ready) this.#guard(() => this.#write(message))
  }

  async drained() {
    if (this.#ended || !this.#socket.writableNeedDrain) return
    await new Promise((resolve) => {
      const done = () => {
        this.#socket.off("drain", done).off("close", done)
        resolve()
      }
      this.#socket.on("drain", done).on("close", done)
    })
  }

  close(problem = null) {
    this.problem ??= problem
    this.#finish()
    this.#socket.destroy()
  }

  #finish() {
    this.#ended = true
    this.ready = false
    clearTimeout(this.#timer)
  }

  #wait() {
    clearTimeout(this.#timer)
    this.#timer = setTimeout(() => this.close("Pult is silent"), this.#limits.stepMs)
    this.#timer.unref()
  }

  #guard(action) {
    try {
      action()
    } catch (error) {
      this.close(`plugin error ${describe(error)}`)
    }
  }

  #write(message) {
    if (this.#ended) return
    const line = encode(message)
    if (!line) {
      this.#log(`${message.type} does not fit the channel, skipped`)
      return
    }
    this.#socket.write(line)
    if (this.#socket.writableLength > this.#limits.queueBytes) this.close("Pult does not read")
  }

  #receive(chunk) {
    let start = 0
    for (let end = chunk.indexOf(NEWLINE); end >= 0 && !this.#ended; end = chunk.indexOf(NEWLINE, start)) {
      this.#chunks.push(chunk.subarray(start, end))
      const line = Buffer.concat(this.#chunks)
      this.#chunks = []
      this.#size = 0
      start = end + 1
      this.#handle(line)
    }
    if (this.#ended) return
    const rest = chunk.subarray(start)
    this.#chunks.push(rest)
    this.#size += rest.length
    if (this.#size >= LINE_BYTES) this.close("line is too long")
  }

  #handle(line) {
    const message = parse(line)
    if (!message) this.close("bad line")
    else if (this.ready) void this.#run(message)
    else this.#shake(message)
  }

  #shake(message) {
    if (!isHandshake(message)) return this.close("bad handshake")
    if (message.type === "refused") {
      this.refused = true
      return this.close("Pult does not support this version of the plugin")
    }
    if (!proves(this.#secret, message.mac, this.#nonce, message.nonce)) return this.close("the port is not held by Pult")
    clearTimeout(this.#timer)
    const { id, name, version, pluginVersion, can, folder } = this.#agent
    this.#write({
      type: "hello", mac: macOf(this.#secret, "plugin", this.#nonce, message.nonce),
      agent: id, name, agent_version: version, plugin_version: pluginVersion, can, folder,
    })
    this.ready = true
    this.accepted = true
    this.#agent.snapshot()
    this.#write({ type: "synced" })
  }

  async #run(message) {
    const reply = (fields) => isId(message.id) && this.send({ type: "reply", id: message.id, ...fields })
    if (!Object.hasOwn(this.#agent.commands, message.type)) return reply({ error: "unsupported" })
    const problem = problemOf(message)
    if (problem) return reply({ error: problem })
    const command = this.#agent.commands[message.type]
    try {
      reply(await command(message, this))
    } catch (error) {
      if (error instanceof Refusal) reply({ error: error.code, message: error.message })
      else this.#log(`${message.type}: outcome unknown, ${describe(error)}`)
    }
  }
}
