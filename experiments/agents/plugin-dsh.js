import { appendFileSync, readdirSync, readFileSync, renameSync, unlinkSync, writeFileSync } from "node:fs"

const root = process.env.PULT_LAB
const record = (entry) => appendFileSync(root + "/events.jsonl", JSON.stringify(entry) + "\n")
const noisy = /^(request\/header|llm\/|assistant\/stream)/

export const name = "pultlab"
export const inject = ["sessions", "sessionController"]

export function apply(ctx) {
  const waiting = new Map()
  const race = (kind) => async (request, next) => {
    const id = kind + "-" + crypto.randomUUID()
    const phone = Promise.withResolvers()
    const answered = new AbortController()
    waiting.set(id, phone)
    record({ asked: id })
    request.signal = request.signal ? AbortSignal.any([request.signal, answered.signal]) : answered.signal
    const window = next()
    window.catch(() => {})
    try {
      return await Promise.race([window, phone.promise.then((value) => {
        answered.abort(new Error("answered on phone"))
        return value
      })])
    } finally {
      waiting.delete(id)
      record({ closed: id })
    }
  }
  ctx.on("approval/request", race("approval"), { prepend: true })
  ctx.on("user-questions/request", race("question"), { prepend: true })
  ctx.on("session/event", (session, event) => {
    if (!noisy.test(event.type)) record({ type: event.type, data: event.data })
  })
  const signal = () => new AbortController().signal
  const send = (mode) => (sessionId, text) => ctx.sessionController.prompt(
    { sessionId, requestId: crypto.randomUUID(), mode, content: [{ type: "text", text }] }, signal())
  const methods = {
    waiting: () => [...waiting.keys()],
    answer: (id, value) => { waiting.get(id).resolve(value) },
    create: (cwd) => ctx.sessionController.create({ cwd }),
    list: () => ctx.sessionController.list({}, signal()),
    history: (sessionId) => ctx.sessionController.page({ address: { kind: "session", sessionId }, maxMessages: 5 }, signal()),
    interrupt: (sessionId) => ctx.sessionController.cancel({ sessionId }),
    queue: send("queue"),
    steer: send("steer"),
  }
  const timer = setInterval(async () => {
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
  }, 100)
  ctx.effect(() => () => clearInterval(timer))
  record({ ready: true })
}
