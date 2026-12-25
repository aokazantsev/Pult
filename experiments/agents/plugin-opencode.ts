import { Plugin } from "@opencode/plugin"
import { appendFileSync, readdirSync, readFileSync, renameSync, unlinkSync, writeFileSync } from "node:fs"

const root = process.env.PULT_LAB
const record = (entry) => appendFileSync(root + "/events.jsonl", JSON.stringify(entry) + "\n")
const noisy = /delta|updated$|session\.(step|usage|text\.started|tool\.input)|models-dev/

export default Plugin.define({
  id: "pultlab",
  async setup(ctx) {
    const stop = new AbortController()
    void (async () => {
      for await (const event of ctx.event.subscribe({ signal: stop.signal })) {
        if (!noisy.test(event.type)) record({ type: event.type, data: event.data })
      }
    })().catch((error) => record({ subscriptionError: String(error) }))
    const timer = setInterval(async () => {
      for (const file of readdirSync(root + "/commands").filter((name) => name.endsWith(".json"))) {
        const path = root + "/commands/" + file
        const command = JSON.parse(readFileSync(path, "utf8"))
        unlinkSync(path)
        const names = command.call.split(".")
        const method = names.pop()
        let result
        try {
          const owner = names.reduce((value, name) => value[name], ctx)
          result = { ok: await owner[method](...command.args) }
        } catch (error) {
          result = { error: String(error) }
        }
        writeFileSync(path + ".draft", JSON.stringify(result))
        renameSync(path + ".draft", path + ".out")
      }
    }, 100)
    record({ ready: true })
    return () => { stop.abort(); clearInterval(timer) }
  },
})
