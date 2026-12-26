package ru.aokazantsev.pult.session

class MemoryOutboxStore : OutboxStore {

    private var pair: String? = null
    var saved: StoredOutbox? = null
        private set

    override fun load(pair: String): StoredOutbox? = saved.takeIf { this.pair == pair }

    override fun save(pair: String, outbox: StoredOutbox) {
        this.pair = pair
        saved = outbox
    }

    override fun clear() {
        pair = null
        saved = null
    }
}
