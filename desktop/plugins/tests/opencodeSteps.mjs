import { OpenCodeAgent } from "../opencode.mjs"
import { FakeOpenCode } from "./fakeOpenCode.mjs"

const ID = "ses_1"
const OTHER = "ses_2"

export const start = (say, data, limits) => {
  const code = new FakeOpenCode()
  code.time = Date.now()
  code.add(ID)
  code.add(OTHER, { directory: "D:\\elsewhere" })
  code.calls.push = (...calls) => calls.forEach((call) => say({ call }))
  let requests = 0
  const emit = (type, fields) => {
    code.time = Date.now()
    code.emit(type, { sessionID: ID, ...fields })
  }
  for (const folder of ["D:\\work\\demo", "D:\\elsewhere"]) void new OpenCodeAgent(code.context(folder), (text) => say({ log: text }), data, limits).run()
  return {
    turn: () => {
      code.of(ID).session.time.busy = Date.now()
      emit("session.execution.started")
    },
    say: (text) => {
      code.time = Date.now()
      code.answer(ID, text)
    },
    ask: () => {
      code.call(ID, "call_1", "shell", { command: "echo one" })
      code.askPermission(ID, `per_${++requests}`, { source: { type: "tool", id: "call_1" } })
    },
    askOther: () => {
      emit("session.execution.started", { sessionID: OTHER })
      code.askPermission(OTHER, "per_other")
    },
    question: () => code.askForm(ID, "frm_1", [{ key: "q0", title: "Color", description: "Which color?", type: "string", options: [{ value: "red", label: "Red" }, { value: "blue", label: "Blue" }] }]),
    window: (value) => code.replyPermission(ID, `per_${requests}`, value),
    end: (error) => (error ? emit("session.execution.failed", { error: { type: "provider.quota", message: error } }) : emit("session.execution.succeeded")),
  }
}
