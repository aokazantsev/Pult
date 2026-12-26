import { DshAgent, entriesOf } from "./dsh.mjs"
import { Refusal } from "./refusal.mjs"

const PRESETS = { ask: "workspace-write", auto: "danger-full-access" }
const PART = 16000

const partsOf = (text) => {
  const letters = Array.from(text)
  return Array.from({ length: Math.ceil(letters.length / PART) }, (_, index) => letters.slice(index * PART, (index + 1) * PART).join(""))
}

const eventsOf = (session) => Array.from({ length: session.seq }, (_, index) => session.eventAt(index))

const create = (ctx) => async ({ session: sessionId, folder, model, mode, text }) => {
  if (!Object.hasOwn(PRESETS, mode)) throw new Refusal("failed", "unknown mode")
  const { signal } = new AbortController()
  const [provider, ...rest] = model?.split("/") ?? []
  const selected = model && { provider, model: rest.join("/") }
  if (selected) await ctx.llm.resolveCallConfig(selected).catch((error) => { throw new Refusal("failed", `model: ${error.message}`) })
  const { sessionId: id } = await ctx.sessionController.create({ cwd: folder, sessionId })
  ctx.get("permissionPresets").setPreset({ sessionId: id, preset: PRESETS[mode] })
  if (selected) ctx.get("agents").get(id).model.select(selected)
  const requestId = crypto.randomUUID()
  await ctx.sessionController.prompt({ sessionId: id, requestId, mode: "queue", content: [{ type: "text", text: text.join("") }] }, signal)
  return { thread: id, message: requestId }
}

const result = (ctx) => async ({ thread, message }) => {
  const session = ctx.sessions.get(thread)
  const agent = ctx.get("agents").get(thread)
  const events = eventsOf(session)
  const after = events.slice(events.findIndex(({ type, data }) => type === "user/message" && data.source.rpcId === message) + 1)
  const answers = after.filter((event) => event.type === "assistant/message" && entriesOf(event).length)
  const text = answers.at(-1)?.data.message.content.filter((block) => block.type === "text").map((block) => block.text).join("") ?? ""
  const steps = after.filter((event) => event.type === "assistant/message").map((event) => event.data)
  const source = steps.at(-1)?.message.source
  const tokens = steps.reduce((sum, { usage }) => ({ input: sum.input + (usage?.inputTokens ?? 0), output: sum.output + (usage?.outputTokens ?? 0) }), { input: 0, output: 0 })
  const busy = await Promise.race([ctx.get("subagents")?.waitForTreeWork(agent), new Promise((done) => setTimeout(() => done("pending"), 50))])
  const ends = after.filter((event) => event.type === "turn/end")
  return {
    text: partsOf(text), outcome: ends.at(-1)?.data.reason.kind ?? "none", tokens, model: source && `${source.provider}/${source.model}`,
    background: busy === "pending" ? ["subagents"] : [],
  }
}

export const name = "pult"
export const inject = ["sessions", "sessionController", "llm"]

export function apply(ctx) {
  if (ctx.get("profileContext")?.name !== "web") return
  const agent = new DshAgent(ctx, (text) => ctx.logger.warn(`pult: ${text}`))
  agent.can.push("create")
  Object.assign(agent.commands, { create: create(ctx), result: result(ctx) })
  agent.start()
}
