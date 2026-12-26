package ru.aokazantsev.pult.protocol.message

enum class ThreadAction(val wire: String) {
    Send("send"),
    Interrupt("interrupt");

    companion object {
        fun fromWire(value: String): ThreadAction? = entries.firstOrNull { it.wire == value }
    }
}
