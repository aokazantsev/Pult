import { readFileSync } from "node:fs"

export const vectors = JSON.parse(readFileSync(new URL("../../../protocol/vectors/agent.json", import.meta.url), "utf8"))

const nest = (count) => (count === 1 ? [] : [nest(count - 1)])

export const expand = (value) => {
  if (typeof value !== "object" || value === null) return value
  if (Array.isArray(value)) return value.map(expand)
  if (value.$repeat) return value.$repeat[0].repeat(value.$repeat[1])
  if (value.$nest) return nest(value.$nest)
  return Object.fromEntries(Object.entries(value).map(([name, item]) => [name, expand(item)]))
}

export const lineOf = (example) => {
  const line = example.line ?? JSON.stringify(expand(example.message))
  return example.pad ? line.slice(0, -1) + " ".repeat(example.pad - Buffer.byteLength(line) - 1) + "}" : line
}
