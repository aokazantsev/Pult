import { createInterface } from "node:readline"
import { LIMITS } from "../channel.mjs"

const say = (message) => process.stdout.write(JSON.stringify(message) + "\n")
const [data, agent] = process.argv.slice(2)
const { start } = await import(`./${agent}Steps.mjs`)
const steps = start(say, data, { ...LIMITS, retryMs: [20, 50, 100] })

createInterface({ input: process.stdin }).on("line", (line) => {
  const withoutMark = line.replace(/^\uFEFF/, "")
  if (!withoutMark) return
  const { step, value } = JSON.parse(withoutMark)
  steps[step](value)
}).on("close", () => process.exit(0))
