import { spawn } from "node:child_process"
import { setTimeout as pause } from "node:timers/promises"
import { LIMITS } from "../channel.mjs"

export const DEMO = "D:\\work\\demo"
export const GONE_MS = 150
export const FAST = { ...LIMITS, stepMs: 300, retryMs: [10, 20, 40] }
export const TASK_TIMES = { keepMs: 60000, sweepMs: 60000, goneMs: GONE_MS, wakeMs: [0, 10, 50] }

const sleepers = new Set()

export const forgetProcess = () => {
  globalThis[Symbol.for("pult.tasks/1")].clear()
  globalThis[Symbol.for("pult.opencode/1")]?.noticed.clear()
}

export const sleeper = async (died = () => {}) => {
  const child = spawn(process.execPath, ["-e", "setInterval(() => {}, 1000)"], { windowsHide: true, stdio: "ignore" })
  sleepers.add(child)
  child.on("exit", () => {
    sleepers.delete(child)
    if (child.exitCode !== null || !child.killed) died()
  })
  await new Promise((resolve) => child.on("spawn", resolve))
  return child
}

export const killSleepers = async () => {
  for (const child of [...sleepers]) child.kill()
  while (sleepers.size) await pause(5)
}
