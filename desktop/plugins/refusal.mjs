export class Refusal extends Error {
  constructor(code, message = code) {
    super(message)
    this.code = code
  }
}
