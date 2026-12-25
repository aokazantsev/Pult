export class FakeSession {
  events = []

  constructor(id, header = {}) {
    this.id = id
    this.header = { id, cwd: "D:\\work\\demo", ...header }
  }

  get seq() {
    return this.events.length
  }

  eventAt(seq) {
    return this.events[seq]
  }
}
