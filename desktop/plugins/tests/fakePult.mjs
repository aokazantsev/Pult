import { mkdtempSync, rmSync, writeFileSync } from "node:fs"
import { createServer } from "node:net"
import { tmpdir } from "node:os"
import { join } from "node:path"
import { setTimeout as pause } from "node:timers/promises"
import { macOf } from "../protocol.mjs"

export const SECRET = "0123456789abcdef0123456789abcdef"
const NONCE = "xo_C0H3MSuQWsyhXFkUhyqJR4Q7Pj0uhvhM5jh46YsQ"

export const until = async (check, what) => {
  const deadline = performance.now() + 5000
  while (performance.now() < deadline) {
    const value = check()
    if (value) return value
    await pause(2)
  }
  throw new Error(`not happened: ${what}`)
}

export class FakePult {
  data = mkdtempSync(join(tmpdir(), "pult-plugin-"))
  connections = []
  shake = true
  #server
  #counter = 0

  async start(port = 0) {
    this.#server = createServer((socket) => this.#accept(socket))
    await new Promise((resolve) => this.#server.listen(port, "127.0.0.1", resolve))
    this.port = this.#server.address().port
    writeFileSync(join(this.data, "settings.txt"), `server=x\nhook_port=${this.port}\n`)
    writeFileSync(join(this.data, "hook-secret.txt"), `${SECRET}\r\n`)
    return this
  }

  async stop() {
    for (const { socket } of this.connections) socket.destroy()
    await new Promise((resolve) => this.#server.close(resolve))
  }

  async finish() {
    await this.stop()
    rmSync(this.data, { recursive: true, force: true })
  }

  get last() {
    return this.connections.at(-1)
  }

  get messages() {
    return this.last?.messages ?? []
  }

  synced(count = 1) {
    return until(() => this.connections.length >= count && this.messages.some((message) => message.type === "synced"), "synced")
  }

  of(type) {
    return this.messages.filter((message) => message.type === type)
  }

  wait(type, count = 1) {
    return until(() => this.of(type).length >= count && this.of(type)[count - 1], `${type} ${count}`)
  }

  write(text) {
    this.last.socket.write(text)
  }

  async ask(command) {
    const id = `c${++this.#counter}`
    this.write(JSON.stringify({ id, ...command }) + "\n")
    return until(() => this.of("reply").find((reply) => reply.id === id), `reply to ${command.type}`)
  }

  #accept(socket) {
    const connection = { socket, messages: [], closed: false }
    this.connections.push(connection)
    let text = ""
    socket.setEncoding("utf8")
    socket.on("error", () => {})
    socket.on("close", () => { connection.closed = true })
    socket.on("data", (chunk) => {
      text += chunk
      const lines = text.split("\n")
      text = lines.pop()
      for (const line of lines) {
        const message = JSON.parse(line)
        connection.messages.push(message)
        if (message.type === "connect" && this.shake) {
          socket.write(JSON.stringify({ type: "challenge", nonce: NONCE, mac: macOf(SECRET, "pult", message.nonce, NONCE) }) + "\n")
        }
      }
    })
  }
}
