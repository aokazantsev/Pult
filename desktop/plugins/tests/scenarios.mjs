import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import { afterEach, beforeEach, test } from "node:test"
import { setTimeout as pause } from "node:timers/promises"
import { FakePult } from "./fakePult.mjs"
import { forgetProcess, killSleepers } from "./taskBench.mjs"

const vectors = JSON.parse(readFileSync(new URL("../../../protocol/vectors/tasks.json", import.meta.url), "utf8"))
const SETTLE_MS = 12
const WAIT_MS = 1500
let pult
let bench

const equal = (one, other) => {
  try {
    assert.deepEqual(one, other)
    return true
  } catch {
    return false
  }
}

const play = async (Bench, scenario) => {
  bench = new Bench(pult)
  for (const thread of scenario.threads ?? []) bench.add(thread)
  bench.start()
  await pult.synced()
  for (const [number, { on, did = [], reply }] of scenario.steps.entries()) {
    const [name, value] = Object.entries(on)[0]
    const label = `${scenario.name}, step ${number + 1}`
    bench.calls.length = 0
    bench.extra.length = 0
    const requests = pult.of("request").length
    if (name === "command") {
      const { id, type, message, tokens, model, ...answer } = await pult.ask({ ...value, ...(value.thread && { thread: bench.threadOf(value.thread) }) })
      const thread = reply.thread && bench.threadOf(reply.thread)
      assert.deepEqual(answer, { ...reply, ...(thread && { thread }) }, label)
    } else if (name === "agent_restart") {
      const { length } = pult.connections
      bench.close()
      bench.leave()
      forgetProcess()
      bench.start()
      await pult.synced(length + 1)
    } else {
      await pause(await bench[name](value) || 0)
    }
    const wanted = Bench.keepsMode && !scenario.keeps_mode ? did.filter((one) => !one.startsWith("set mode")) : did
    const seen = () => [...bench.did, ...Array(name === "ask" ? pult.of("request").length - requests : 0).fill("request")]
      .filter((one) => scenario.keeps_mode || !one.startsWith("set mode"))
    const deadline = performance.now() + WAIT_MS
    while (!equal(seen(), wanted) && performance.now() < deadline) await pause(3)
    await pause(SETTLE_MS)
    assert.deepEqual(seen(), wanted, label)
  }
  assert.deepEqual(bench.log, [], "log")
}

export const playScenarios = (Bench) => {
  beforeEach(async () => {
    pult = await new FakePult().start()
  })

  afterEach(async () => {
    bench?.close()
    bench = undefined
    await killSleepers()
    forgetProcess()
    await pult.finish()
  })

  for (const scenario of vectors.plugin) {
    if (!scenario.keeps_mode || Bench.keepsMode) test(scenario.name, () => play(Bench, scenario))
  }
}
