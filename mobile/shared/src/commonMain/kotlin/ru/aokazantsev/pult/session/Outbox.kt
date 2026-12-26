package ru.aokazantsev.pult.session

import ru.aokazantsev.pult.protocol.Outcome
import ru.aokazantsev.pult.protocol.message.ClosedOutcome
import ru.aokazantsev.pult.protocol.message.FeedEntry
import ru.aokazantsev.pult.protocol.message.ProtocolText
import ru.aokazantsev.pult.protocol.message.ThreadAction

class Outbox {

    internal val commands = LinkedHashMap<String, PhoneCommand>()
    private val drafts = HashMap<String, Draft>()

    fun add(command: PhoneCommand) {
        commands.values.removeAll { it.thread == command.thread && it.action == command.action && (it.failed || it.action == ThreadAction.Interrupt) }
        commands[command.requestId] = command
    }

    fun edit(thread: String, text: String, seenRevision: Int) {
        val draft = (drafts[thread] ?: Draft()).edited(text, seenRevision)
        drafts[thread] = draft
        if (draft.text.isBlank()) commands.values.removeAll { it.thread == thread && it.action == ThreadAction.Send && it.failed }
    }

    fun giveBack(thread: String, text: String) {
        drafts[thread] = (drafts[thread] ?: Draft()).withReturned(text)
    }

    fun isPending(requestId: String): Boolean = commands[requestId]?.let { it.state != CardState.Closed } ?: false

    fun markAttempted(requestId: String) = change(requestId) { it.copy(attempted = true) }

    fun markSent(requestId: String) = change(requestId) { if (it.state == CardState.Sending) it.copy(state = CardState.Sent) else it }

    fun markLost(requestId: String) = change(requestId) { if (it.waiting) it.copy(state = CardState.Missing) else it }

    fun close(requestId: String, outcome: Outcome, entries: List<FeedEntry>) {
        val command = commands[requestId] ?: return
        if (command.state == CardState.Closed) return
        val known = if (outcome == Outcome.Answered || outcome == Outcome.Failed) outcome else Outcome.Unknown
        commands[requestId] = command.copy(state = CardState.Closed, outcome = known)
        if (command.action == ThreadAction.Send && known == Outcome.Failed) giveBack(command.thread, command.text)
        settle(command.thread, entries)
    }

    fun settle(thread: String, entries: List<FeedEntry>) {
        val own = commands.values.filter { it.thread == thread && it.visible }
        if (own.isEmpty()) return
        val typed = entries.filterIsInstance<FeedEntry.User>()
        val named = typed.mapNotNull { it.requestId }.toSet()
        own.filter { it.requestId in named }.forEach { commands.remove(it.requestId) }
        typed.filter { it.requestId == null }.forEach { entry -> takeEarliest(thread, entry) }
        commands.values.removeAll { it.thread == thread && it.accepted && isSkipped(it, entries) }
    }

    fun stopWaitingForStop(thread: String) {
        commands.values.removeAll { it.thread == thread && it.action == ThreadAction.Interrupt }
    }

    fun applySnapshot(threads: Set<String>, outcomes: List<ClosedOutcome>, entriesOf: (String) -> List<FeedEntry>) {
        commands.values.removeAll { it.thread !in threads }
        drafts.keys.retainAll(threads)
        outcomes.forEach { close(it.requestId, it.outcome, entriesOf(it.thread)) }
        commands.replaceAll { _, command -> if (command.waiting) command.copy(state = CardState.Missing) else command }
    }

    fun restore(stored: StoredOutbox) {
        stored.drafts.forEach { (thread, text) -> giveBack(thread, text) }
        stored.commands.forEach { command ->
            commands[command.requestId] = command
            if (command.state != CardState.Closed && !command.attempted) close(command.requestId, Outcome.Failed, emptyList())
        }
    }

    fun stored(): StoredOutbox = StoredOutbox(
        commands = commands.values.filter { it.visible },
        drafts = drafts.mapValues { it.value.text }.filterValues { it.isNotEmpty() },
    )

    fun commandsByThread(): Map<String, List<PhoneCommand>> = commands.values.groupBy { it.thread }

    fun drafts(): Map<String, Draft> = drafts.toMap()

    fun clear() {
        commands.clear()
        drafts.clear()
    }

    private fun isSkipped(command: PhoneCommand, entries: List<FeedEntry>): Boolean {
        val next = entries.filter { it.seq > command.afterSeq }.minOfOrNull { it.seq } ?: return false
        return next > command.afterSeq + 1
    }

    private fun takeEarliest(thread: String, entry: FeedEntry.User) {
        val same = commands.values.filter {
            it.thread == thread && it.visible && it.afterSeq < entry.seq && trimmed(it.text) == trimmed(entry.text)
        }
        val shown = same.firstOrNull { it.state == CardState.Closed } ?: return
        commands.remove(shown.requestId)
        same.filter { it !== shown }.forEach { commands[it.requestId] = it.copy(afterSeq = entry.seq) }
    }

    private fun trimmed(text: String): String = text.trim(ProtocolText::isWhiteSpace)

    private fun change(requestId: String, action: (PhoneCommand) -> PhoneCommand) {
        commands[requestId]?.let { commands[requestId] = action(it) }
    }
}
