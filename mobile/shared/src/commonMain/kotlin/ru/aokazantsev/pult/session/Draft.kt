package ru.aokazantsev.pult.session

data class Draft(
    val typed: String = "",
    val returned: String = "",
    val revision: Int = 0,
) {

    val text: String
        get() = joined(returned, typed)

    fun edited(text: String, seenRevision: Int): Draft =
        if (seenRevision == revision) copy(typed = text, returned = "") else copy(typed = text, revision = revision + 1)

    fun withReturned(text: String): Draft = copy(returned = joined(returned, text), revision = revision + 1)

    private fun joined(first: String, second: String): String = when {
        first.isBlank() -> second
        second.isBlank() -> first
        else -> "$first\n$second"
    }
}
