export class RemoteError extends Error {
  isDSHRemoteError = true

  constructor(code) {
    super(`secret text ${code}`)
    this.code = code
  }
}
