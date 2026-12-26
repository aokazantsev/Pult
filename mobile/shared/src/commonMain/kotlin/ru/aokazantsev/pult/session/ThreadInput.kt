package ru.aokazantsev.pult.session

import ru.aokazantsev.pult.protocol.message.PultMode
import ru.aokazantsev.pult.protocol.message.ThreadAction
import ru.aokazantsev.pult.protocol.message.ThreadStatus

data class ThreadInput(
    val canSend: Boolean,
    val canStop: Boolean,
    val stopping: Boolean,
    val notes: List<InputNote>,
    val draft: Draft,
) {

    companion object {

        fun of(content: SessionContent, thread: String): ThreadInput? {
            val info = content.row(thread)?.info ?: return null
            if (content.mode != PultMode.Phone) return null
            val canSend = ThreadAction.Send in info.can
            val canStop = ThreadAction.Interrupt in info.can && info.status == ThreadStatus.Working
            if (!canSend && !canStop) return null
            val commands = content.commands[thread].orEmpty()
            val stop = commands.lastOrNull { it.action == ThreadAction.Interrupt }
            val draft = content.inputs[thread] ?: Draft()
            return ThreadInput(
                canSend = canSend,
                canStop = canStop,
                stopping = stop?.waiting == true,
                notes = buildList {
                    if (canStop && stop?.failed == true) add(InputNote.StopFailed)
                    if (canStop && stop?.uncertain == true) add(InputNote.StopUncertain)
                    if (canSend && commands.any { it.action == ThreadAction.Send && it.failed } && draft.text.isNotBlank()) add(InputNote.TextReturned)
                },
                draft = draft,
            )
        }
    }
}
