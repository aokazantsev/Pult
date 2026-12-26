import { createHash, createHmac, timingSafeEqual } from "node:crypto"

export const LINE_BYTES = 1024 * 1024
const DEPTH = 32
const STRING = 16000
const KEY = 200
const REPLY_RESERVE = 16 * 1024
const ID = /^[A-Za-z0-9_-]{1,64}$/
const NONCE = /^[A-Za-z0-9_-]{43}$/
const BLANK = /^\p{White_Space}*$/u
const TOKENS = /"([^"\\]*(?:\\.[^"\\]*)*)"(\s*:)?|[{}[\]]/g

export const isBlank = (text) => BLANK.test(text)

export const keyOf = (text) => {
  const key = String(text)
  return key && key.isWellFormed() && lengthOf(key) <= KEY ? key : createHash("sha256").update(key).digest("hex")
}

export const cut = (text, limit) => {
  if (text.length <= limit) return text
  let end = 0
  for (let taken = 0; taken < limit && end < text.length; taken++) end += text.codePointAt(end) > 0xffff ? 2 : 1
  return text.slice(0, end)
}

export const nameOfTask = (task) => createHash("sha256").update(`pult-task/1\n${task}`).digest("hex").slice(0, 40)

export const splitText = (text) => {
  const pieces = []
  let rest = text.toWellFormed()
  let free = LINE_BYTES - REPLY_RESERVE
  while (rest) {
    let piece = cut(rest, STRING)
    while (piece && sizeOf(piece) > free) piece = cut(piece, Math.floor(lengthOf(piece) / 2))
    if (!piece) return { text: pieces, truncated: true }
    pieces.push(piece)
    free -= sizeOf(piece)
    rest = rest.slice(piece.length)
  }
  return { text: pieces }
}

const sizeOf = (piece) => Buffer.byteLength(JSON.stringify(piece)) + 1

const lengthOf = (text) => {
  let length = 0
  for (const _ of text) length++
  return length
}

const isObject = (value) => typeof value === "object" && value !== null && !Array.isArray(value)

const depthOf = (value) => {
  if (typeof value !== "object" || value === null) return 0
  let deepest = 0
  for (const child of Object.values(value)) deepest = Math.max(deepest, depthOf(child))
  return deepest + 1
}

const clean = (value) => {
  if (typeof value === "string") return cut(value.toWellFormed(), STRING)
  if (Array.isArray(value)) return value.map(clean)
  if (!isObject(value)) return value
  return Object.fromEntries(Object.entries(value).filter(([, item]) => item !== undefined).map(([name, item]) => [name, clean(item)]))
}

const hasGoodNames = (value) => typeof value !== "object" || value === null || Object.entries(value).every(
  ([name, item]) => (Array.isArray(value) || (name.isWellFormed() && lengthOf(name) <= STRING)) && hasGoodNames(item))

const lineOf = (message) => {
  try {
    if (depthOf(message) > DEPTH || !hasGoodNames(message.input)) return null
    const line = Buffer.from(JSON.stringify(clean(message)) + "\n")
    return line.length <= LINE_BYTES ? line : null
  } catch {
    return null
  }
}

export const encode = (message) => {
  const { input, ...rest } = message
  return lineOf(message) ?? (input === undefined ? null : lineOf(rest))
}

export const macOf = (secret, role, pluginNonce, pultNonce) =>
  createHmac("sha256", Buffer.from(secret, "ascii")).update(`pult-agent/1\n${role}\n${pluginNonce}\n${pultNonce}`).digest("base64url")

export const proves = (secret, given, pluginNonce, pultNonce) =>
  timingSafeEqual(Buffer.from(given), Buffer.from(macOf(secret, "pult", pluginNonce, pultNonce)))

const checkShape = (line) => {
  const open = []
  for (const [token, name, colon] of line.matchAll(TOKENS)) {
    if (token === "{" || token === "[") {
      open.push(new Set())
      if (open.length > DEPTH) throw new Error("too deep")
    } else if (token === "}" || token === "]") {
      open.pop()
    } else if (colon) {
      const key = JSON.parse(`"${name}"`)
      if (open.at(-1).has(key)) throw new Error("repeated key")
      open.at(-1).add(key)
    }
  }
}

export const parse = (bytes) => {
  if (bytes.length + 1 > LINE_BYTES) return null
  try {
    const line = new TextDecoder("utf-8", { fatal: true, ignoreBOM: true }).decode(bytes)
    const message = JSON.parse(line)
    if (!isObject(message) || typeof message.type !== "string") return null
    checkShape(line)
    return message
  } catch {
    return null
  }
}

const hasGoodStrings = (value, insideInput = false) => {
  if (value === null) return insideInput
  if (typeof value === "string") return value.isWellFormed() && lengthOf(value) <= STRING
  if (typeof value !== "object") return true
  return Object.entries(value).every(([name, item]) =>
    hasGoodStrings(name) && hasGoodStrings(item, insideInput || (!Array.isArray(value) && name === "input")))
}

const isKey = (value) => typeof value === "string" && value !== "" && lengthOf(value) <= KEY
export const isId = (value) => typeof value === "string" && ID.test(value)
const isTextOrNothing = (value) => value === undefined || typeof value === "string"
const isAnswer = (value) => isObject(value) && isId(value.question) && Array.isArray(value.selected)
  && value.selected.every(isId) && isTextOrNothing(value.other)

const isDecision = (message) => message.answers === undefined && ["allow", "deny"].includes(message.decision) && isTextOrNothing(message.reason)
const isChoice = (message) => message.decision === undefined && Array.isArray(message.answers)
  && message.answers.length >= 1 && message.answers.length <= 4 && message.answers.every(isAnswer)

const isTextful = (value) => typeof value === "string" && !isBlank(value)
const isTextfulOrNothing = (value) => value === undefined || isTextful(value)
const isOfTask = (message) => isId(message.task) && (message.thread === undefined || isKey(message.thread))
const isPlaced = ({ thread, folder, title, model }) => (thread === undefined
  ? isTextful(folder) && isTextfulOrNothing(title) && isTextfulOrNothing(model)
  : [folder, title, model].every((value) => value === undefined))
const isAssignment = (text) => Array.isArray(text) && text.length > 0 && text.every((piece) => typeof piece === "string" && piece !== "")

const COMMANDS = {
  answer: (message) => isKey(message.thread) && isKey(message.request) && (isDecision(message) || isChoice(message)),
  send: (message) => isKey(message.thread) && typeof message.text === "string" && !isBlank(message.text),
  interrupt: (message) => isKey(message.thread),
  history: (message) => isKey(message.thread) && Number.isSafeInteger(message.since) && message.since >= 0,
  folders: () => true,
  create: (message) => isOfTask(message) && isPlaced(message) && ["full", "ask"].includes(message.mode) && isAssignment(message.text),
  result: isOfTask,
  stop: isOfTask,
}

const HANDSHAKE = {
  challenge: (message) => [message.nonce, message.mac].every((value) => typeof value === "string" && NONCE.test(value)),
  refused: () => true,
}

const isKnown = (table, message) => Object.hasOwn(table, message.type)

export const isHandshake = (message) => isKnown(HANDSHAKE, message) && HANDSHAKE[message.type](message) && hasGoodStrings(message)

export const problemOf = (message) => {
  if (!isKnown(COMMANDS, message)) return "unsupported"
  return isId(message.id) && COMMANDS[message.type](message) && hasGoodStrings(message) ? null : "failed"
}

export const describe = (error) => [error?.name, error?.code].filter((part) => typeof part === "string").join(" ") || "error"
