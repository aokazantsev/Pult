import { readFileSync } from "node:fs"
import { homedir } from "node:os"
import { join } from "node:path"
import { Link } from "./link.mjs"

const DEFAULT_PORT = 47652
const SECRET_LENGTH = 32

export const LIMITS = { stepMs: 5000, retryMs: [1000, 2000, 4000, 8000, 16000, 30000], steadyMs: 30000, queueBytes: 8 * 1024 * 1024 }

export const dataFolder = () => join(homedir(), ".pult")

const read = (folder, name) => {
  try {
    return readFileSync(join(folder, name), "utf8")
  } catch {
    return ""
  }
}

const readPort = (folder) => {
  const lines = read(folder, "settings.txt").split("\n").map((line) => line.split("=").map((part) => part.trim()))
  const port = Number(lines.findLast(([key]) => key === "hook_port")?.[1])
  return Number.isInteger(port) && port >= 1 && port <= 65535 ? port : DEFAULT_PORT
}

const readSecret = (folder) => {
  const secret = read(folder, "hook-secret.txt").trim()
  return secret.length >= SECRET_LENGTH ? secret : null
}

export class Channel {
  #agent
  #folder
  #limits
  #log
  #link = null
  #timer
  #attempt = 0
  #closed = false
  #problem = null

  constructor(agent, log, folder = dataFolder(), limits = LIMITS) {
    this.#agent = agent
    this.#log = log
    this.#folder = folder
    this.#limits = limits
  }

  get ready() {
    return this.#link?.ready ?? false
  }

  open() {
    const secret = readSecret(this.#folder)
    if (!secret) return this.#retry()
    const started = performance.now()
    const link = new Link(this.#agent, this.#limits, this.#log, readPort(this.#folder), secret, () => {
      if (link.problem !== this.#problem && link.problem) this.#log(link.problem)
      if (link.problem || link.accepted) this.#problem = link.problem
      if (performance.now() - started >= this.#limits.steadyMs) this.#attempt = 0
      this.#retry(link.refused)
    })
    this.#link = link
  }

  send(message) {
    this.#link?.send(message)
  }

  close() {
    this.#closed = true
    clearTimeout(this.#timer)
    this.#link?.close()
  }

  #retry(refused = false) {
    if (this.#closed) return
    const pauses = this.#limits.retryMs
    const pause = refused ? pauses.at(-1) : pauses[Math.min(this.#attempt, pauses.length - 1)]
    this.#attempt++
    this.#timer = setTimeout(() => this.open(), pause)
    this.#timer.unref()
  }
}
