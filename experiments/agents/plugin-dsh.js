import { appendFileSync, readdirSync, readFileSync, renameSync, unlinkSync, writeFileSync } from "node:fs"

const root = process.env.PULT_LAB
const plain = (path) => String(path ?? "").replaceAll("\\", "/").replace(/\/+$/, "").toLowerCase()
const folder = plain(root + "/work")
const noisy = /^(request\/header|llm\/|assistant\/stream)/

export const name = "pultlab"
export const inject = ["sessions", "sessionController"]

export function apply(ctx) {
  if (!root || ctx.get("profileContext")?.name === "headless") return
  const record = (entry) => {
    try {
      appendFileSync(root + "/events.jsonl", JSON.stringify({ at: new Date().toISOString(), ...entry }) + "\n")
    } catch {}
  }
  const threads = new Set()
  const isOurs = (session) => {
    if (!session || plain(session.header?.cwd) !== folder) return false
    threads.add(String(session.id))
    return true
  }
  const waiting = new Map()
  const race = (kind) => async (request, next) => {
    if (!isOurs(request.agent?.session)) return next()
    const id = kind + "-" + crypto.randomUUID()
    const phone = Promise.withResolvers()
    const answered = new AbortController()
    waiting.set(id, phone)
    record({ asked: id, sessionId: request.agent.session.id })
    request.signal = request.signal ? AbortSignal.any([request.signal, answered.signal]) : answered.signal
    const window = next().then((value) => ({ by: "window", value }))
    window.catch(() => {})
    let winner
    try {
      winner = await Promise.race([window, phone.promise.then((value) => ({ by: "phone", value }))])
      return winner.value
    } finally {
      waiting.delete(id)
      record({ closed: id, by: winner?.by })
      if (winner?.by === "phone") answered.abort(new Error("answered on phone"))
    }
  }
  ctx.on("approval/request", race("approval"), { prepend: true })
  ctx.on("user-questions/request", race("question"), { prepend: true })
  ctx.on("session/event", (session, event) => {
    if (isOurs(session) && !noisy.test(event.type)) record({ type: event.type, sessionId: session.id, data: event.data })
  })

  const signal = () => new AbortController().signal
  const own = (method) => (sessionId, ...rest) => {
    if (!threads.has(sessionId)) throw new Error("not a thread of the lab folder")
    return method(sessionId, ...rest)
  }
  const send = (mode) => own((sessionId, text) => ctx.sessionController.prompt(
    { sessionId, requestId: crypto.randomUUID(), mode, content: [{ type: "text", text }] }, signal()))
  const methods = {
    waiting: () => [...waiting.keys()],
    answer: (id, value) => { waiting.get(id).resolve(value) },
    create: async () => {
      const created = await ctx.sessionController.create({ cwd: root + "/work" })
      threads.add(String(created.sessionId ?? created.id))
      return created
    },
    history: own((sessionId) => ctx.sessionController.page({ address: { kind: "session", sessionId }, maxMessages: 5 }, signal())),
    interrupt: own((sessionId) => ctx.sessionController.cancel({ sessionId })),
    queue: send("queue"),
    steer: send("steer"),
  }
  const poll = async () => {
    for (const file of readdirSync(root + "/commands").filter((entry) => entry.endsWith(".json"))) {
      const path = root + "/commands/" + file
      const command = JSON.parse(readFileSync(path, "utf8"))
      unlinkSync(path)
      let result
      try {
        result = { ok: await methods[command.call](...command.args) }
      } catch (error) {
        result = { error: String(error) }
      }
      writeFileSync(path + ".draft", JSON.stringify(result))
      renameSync(path + ".draft", path + ".out")
    }
  }
  const timer = setInterval(() => poll().catch((error) => record({ commandError: String(error) })), 100)
  ctx.effect(() => () => clearInterval(timer))
  record({ ready: true })
}
