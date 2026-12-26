package ru.aokazantsev.pult.session

import kotlinx.serialization.Serializable
import ru.aokazantsev.pult.protocol.Outcome
import ru.aokazantsev.pult.protocol.message.ThreadAction

@Serializable
data class PhoneCommand(
    val requestId: String,
    val thread: String,
    val action: ThreadAction,
    val text: String = "",
    val afterSeq: Long = 0,
    val state: CardState = CardState.Sending,
    val outcome: Outcome? = null,
    val attempted: Boolean = false,
) {

    val failed: Boolean
        get() = state == CardState.Closed && outcome == Outcome.Failed

    val accepted: Boolean
        get() = action == ThreadAction.Send && state == CardState.Closed && outcome == Outcome.Answered

    val uncertain: Boolean
        get() = state == CardState.Missing || (state == CardState.Closed && outcome == Outcome.Unknown)

    val waiting: Boolean
        get() = state == CardState.Sending || state == CardState.Sent

    val visible: Boolean
        get() = action == ThreadAction.Send && !failed
}
