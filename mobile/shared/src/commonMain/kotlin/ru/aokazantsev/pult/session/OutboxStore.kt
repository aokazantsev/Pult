package ru.aokazantsev.pult.session

interface OutboxStore {

    fun load(pair: String): StoredOutbox?

    fun save(pair: String, outbox: StoredOutbox)

    fun clear()
}
