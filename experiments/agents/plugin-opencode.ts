import { Plugin } from "@opencode/plugin"
import { appendFileSync, readdirSync, readFileSync, renameSync, unlinkSync, writeFileSync } from "node:fs"

const root = process.env.PULT_LAB
const plain = (path) => String(path ?? "").replaceAll("\\", "/").replace(/\/+$/, "").toLowerCase()
const folder = plain(root + "/work")
const noisy = /delta|updated$|session\.(step|usage|text\.started|tool\.input)|models-dev/

export default Plugin.define({
  id: "pultlab",
  async setup(ctx) {
    if (!root || plain(ctx.location.directory) !== folder) return
    const record = (entry) => {
      try {
        appendFileSync(root + "/events.jsonl", JSON.stringify({ at: new Date().toISOString(), ...entry }) + "\n")
      } catch {}
    }
    const known = new Map()
    const isOurs = async (sessionID) => {
      if (!sessionID) return false
      if (!known.has(sessionID)) {
        const listed = await ctx.session.list({ directory: ctx.location.directory })
        for (const session of listed.data ?? listed) known.set(session.id, plain(session.location?.directory) === folder)
        if (!known.has(sessionID)) known.set(sessionID, false)
      }
      return known.get(sessionID)
    }
    const stop = new AbortController()
    void (async () => {
      for await (const event of ctx.event.subscribe({ signal: stop.signal })) {
        if (noisy.test(event.type)) continue
        const data = event.data ?? {}
        if (event.type === "session.created") known.set(data.sessionID, plain(data.location?.directory) === folder)
        if (await isOurs(data.sessionID ?? data.form?.sessionID)) record({ type: event.type, data })
      }
    })().catch((error) => { if (!stop.signal.aborted) record({ subscriptionError: String(error) }) })

    const run = async (command) => {
      if (!(await isOurs(command.args[0]?.sessionID))) throw new Error("not a thread of the lab folder")
      const names = command.call.split(".")
      const method = names.pop()
      return names.reduce((value, name) => value[name], ctx)[method](...command.args)
    }
    const poll = async () => {
      for (const file of readdirSync(root + "/commands").filter((name) => name.endsWith(".json"))) {
        const path = root + "/commands/" + file
        const command = JSON.parse(readFileSync(path, "utf8"))
        unlinkSync(path)
        const result = await run(command).then((ok) => ({ ok }), (error) => ({ error: String(error) }))
        writeFileSync(path + ".draft", JSON.stringify(result))
        renameSync(path + ".draft", path + ".out")
      }
    }
    const timer = setInterval(() => poll().catch((error) => record({ commandError: String(error) })), 100)
    record({ ready: true })
    return () => { stop.abort(); clearInterval(timer) }
  },
})
