import { createInterface } from "node:readline"
import { LIMITS } from "../channel.mjs"
import { DshAgent } from "../dsh.mjs"
import { FakeDsh } from "./fakeDsh.mjs"

const say = (message) => process.stdout.write(JSON.stringify(message) + "\n")
const dsh = new FakeDsh()
const session = dsh.session("session-1", { cwd: "D:\\work\\demo" })
const time = () => Date.now()
let shown

const steps = {
  turn: () => dsh.emit(session, "turn/start", { turn: 1 }, time()),
  say: (text) => dsh.emit(session, "assistant/message", { message: { id: text, content: [{ type: "text", text }] } }, time()),
  ask: () => {
    dsh.emit(session, "tool/call", { callId: "call-1", name: "pwsh", arguments: '{"command":"echo one"}' }, time())
    shown = dsh.request("approval/request", { agent: { session }, toolName: "pwsh", callId: "call-1", reason: "leave the sandbox" })
    shown.result.then((result) => say({ result, dismissed: shown.dismissed }))
  },
  question: () => {
    shown = dsh.request("user-questions/request", { agent: { session }, questions: [{ id: "color", question: "Which color?", options: [{ label: "Red" }, { label: "Blue" }] }] })
    shown.result.then((result) => say({ result, dismissed: shown.dismissed }))
  },
  window: (value) => shown.answer(value),
  end: (error) => dsh.emit(session, "turn/end", { turn: 1, reason: error ? { kind: "error", error: { message: error, code: "QUOTA" } } : { kind: "completed" } }, time()),
}

dsh.sessionController.prompt = async (request) => {
  say({ prompt: request.content[0].text })
  dsh.emit(session, "user/message", { id: request.requestId, source: { kind: "user", rpcId: request.requestId }, content: request.content }, time())
}
dsh.sessionController.cancel = () => say({ cancel: true })

new DshAgent(dsh, (text) => say({ log: text }), [process.argv[2]], { ...LIMITS, retryMs: [20, 50, 100] }).start()
createInterface({ input: process.stdin }).on("line", (line) => {
  const { step, value } = JSON.parse(line)
  steps[step](value)
}).on("close", () => process.exit(0))
