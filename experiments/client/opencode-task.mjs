import { OpenCodeAgent, logTo } from "./opencode.mjs"
import { dataFolder } from "./channel.mjs"
import { Refusal } from "./refusal.mjs"

const MODES = {
  ask: undefined,
  auto: undefined,
  rules: [{ action: "*", resource: "*", effect: "allow" }],
}
const PART = 16000

const partsOf = (text) => {
  const letters = Array.from(text)
  return Array.from({ length: Math.ceil(letters.length / PART) }, (_, index) => letters.slice(index * PART, (index + 1) * PART).join(""))
}

const modelOf = (name) => {
  const [providerID, ...rest] = name.split("/")
  return { providerID, id: rest.join("/") }
}

const create = (ctx, unattended) => async ({ session, folder, title, model, mode, text }) => {
  if (!Object.hasOwn(MODES, mode)) throw new Refusal("failed", "unknown mode")
  const made = await ctx.session.create({
    id: session, title, location: { directory: folder }, permissions: MODES[mode], model: model && modelOf(model),
  })
  if (mode === "auto") unattended.add(made.id)
  const message = await ctx.session.prompt({ sessionID: made.id, text: text.join(""), delivery: "queue" })
  return { thread: made.id, message: message.id }
}

const isUnattended = async (ctx, unattended, id) => {
  for (let next = id; next; next = (await ctx.session.get({ sessionID: next })).parentID) if (unattended.has(next)) return true
  return false
}

const allowUnattended = async (ctx, unattended, signal) => {
  for await (const { data } of ctx.event.subscribe({ types: ["permission.asked"], signal })) {
    if (await isUnattended(ctx, unattended, data.sessionID)) await ctx.permission.reply({ sessionID: data.sessionID, requestID: data.id, decision: "once" }).catch(() => {})
  }
}

const backgroundOf = (messages) => {
  const parts = messages.flatMap((one) => one.content ?? []).filter((part) => part.type === "tool" && part.state.metadata?.status === "running")
  const delivered = JSON.stringify(messages.filter((one) => one.type !== "assistant"))
  return parts.map(({ state: { metadata } }) => metadata.shellID ?? metadata.sessionID ?? metadata.sessionId).filter((id) => !delivered.includes(`<background-result`) || !delivered.includes(id))
}

const result = (ctx) => async ({ thread, message }) => {
  const [session, messages] = [await ctx.session.get({ sessionID: thread }), await ctx.session.context({ sessionID: thread })]
  const after = messages.slice(messages.findIndex((one) => one.id === message) + 1)
  const answer = after.findLast((one) => one.type === "assistant" && one.content.some((part) => part.type === "text"))
  const text = answer?.content.filter((part) => part.type === "text").map((part) => part.text).join("") ?? ""
  return { text: partsOf(text), background: backgroundOf(after), tokens: session.tokens, outcome: session.outcome ?? "none", model: session.model && `${session.model.providerID}/${session.model.id}` }
}

export default {
  id: "pult",
  setup(ctx) {
    const log = logTo(dataFolder())
    const agent = new OpenCodeAgent(ctx, log)
    const unattended = globalThis[Symbol.for("pult.lab.unattended")] ??= new Set()
    const stop = new AbortController()
    agent.can.push("create")
    Object.assign(agent.commands, { create: create(ctx, unattended), result: result(ctx) })
    void agent.run()
    void allowUnattended(ctx, unattended, stop.signal).catch((error) => stop.signal.aborted || log(`unattended ${error}`))
    return () => {
      stop.abort()
      agent.close()
    }
  },
}
