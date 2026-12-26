package ru.aokazantsev.pult.session

import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertNotNull
import kotlin.test.assertNull
import kotlin.test.assertTrue
import ru.aokazantsev.pult.protocol.Outcome
import ru.aokazantsev.pult.protocol.message.ClosedOutcome
import ru.aokazantsev.pult.protocol.message.FeedEntry
import ru.aokazantsev.pult.protocol.message.PcMessage
import ru.aokazantsev.pult.protocol.message.PultMode
import ru.aokazantsev.pult.protocol.message.RequestKind
import ru.aokazantsev.pult.protocol.message.ThreadAction
import ru.aokazantsev.pult.protocol.message.ThreadStatus
import ru.aokazantsev.pult.session.SessionFixtures.agentThread
import ru.aokazantsev.pult.session.SessionFixtures.snapshot
import ru.aokazantsev.pult.session.SessionFixtures.user

class OutboxTest {

    private val model = SessionModel().also {
        it.apply(PcMessage.Mode(PultMode.Phone))
        it.apply(PcMessage.ThreadUpdate(agentThread("t1")))
    }

    private fun send(id: String, text: String = "text"): PhoneCommand = assertNotNull(model.command(id, "t1", ThreadAction.Send, text))

    private fun stop(id: String): PhoneCommand = assertNotNull(model.command(id, "t1", ThreadAction.Interrupt))

    private fun resolve(id: String, outcome: Outcome) = model.apply(PcMessage.Resolved(id, outcome))

    private fun feed(vararg entries: FeedEntry) = model.apply(PcMessage.Feed("t1", entries.toList()))

    private fun shown(): List<String> =
        model.content().timeline("t1").filterIsInstance<TimelineItem.Outgoing>().map { it.command.requestId }

    private fun input(): ThreadInput = assertNotNull(ThreadInput.of(model.content(), "t1"))

    @Test
    fun sentTextIsShownAtTheEndUntilItsEntryComes() {
        feed(user(1, "old"))
        send("p1")
        assertEquals("outp1", model.content().timeline("t1").last().key)
        feed(user(2, "text", requestId = "p1"))
        assertEquals(emptyList(), shown())
        resolve("p1", Outcome.Failed)
        assertEquals("", input().draft.text)
    }

    @Test
    fun entryWithoutRequestIdReplacesTheAcceptedTextInAnyOrder() {
        send("p1")
        resolve("p1", Outcome.Answered)
        assertEquals(listOf("p1"), shown())
        feed(user(1, " text\n"))
        assertEquals(emptyList(), shown())
        send("p2")
        feed(user(2, "text"))
        assertEquals(listOf("p2"), shown())
        resolve("p2", Outcome.Unknown)
        assertEquals(emptyList(), shown())
    }

    @Test
    fun entryWrittenBeforeTheSendingIsNotCounted() {
        feed(user(1, "text"))
        send("p1")
        resolve("p1", Outcome.Answered)
        assertEquals(listOf("p1"), shown())
    }

    @Test
    fun oldEntryThatComesAfterTheRestartIsNotCounted() {
        model.apply(PcMessage.ThreadUpdate(agentThread("t1", lastSeq = 7)))
        send("p1")
        resolve("p1", Outcome.Answered)
        feed(user(7, "text"))
        assertEquals(listOf("p1"), shown())
        feed(user(8, "text"))
        assertEquals(emptyList(), shown())
    }

    @Test
    fun oneEntryTakesOnlyTheEarliestText() {
        send("p1")
        send("p2")
        feed(user(1, "text"))
        resolve("p1", Outcome.Answered)
        assertEquals(listOf("p2"), shown())
        resolve("p2", Outcome.Answered)
        assertEquals(listOf("p2"), shown())
        feed(user(2, "text"))
        assertEquals(emptyList(), shown())
    }

    @Test
    fun acceptedTextWhoseEntryWasSkippedDoesNotStayForever() {
        model.apply(PcMessage.ThreadUpdate(agentThread("t1", lastSeq = 7)))
        send("p1")
        send("p2")
        resolve("p1", Outcome.Answered)
        resolve("p2", Outcome.Unknown)
        feed(user(8, "other"))
        assertEquals(listOf("p1", "p2"), shown())
        model.applySnapshot(listOf(snapshot(threads = listOf(agentThread("t1", lastSeq = 90)))))
        val restored = Outbox().also { it.restore(model.outbox.stored()) }
        restored.settle("t1", listOf(user(60, "late"), user(61, "later")))
        assertEquals(setOf("p2"), restored.commands.keys)
    }

    @Test
    fun textThatNeverLeftReturnsAfterRestartEvenIfTheSnapshotMarkedItLost() {
        send("p1")
        model.applySnapshot(listOf(snapshot(threads = listOf(agentThread("t1", lastSeq = 0)))))
        val restored = Outbox().also { it.restore(model.outbox.stored()) }
        assertEquals("text", restored.drafts().getValue("t1").text)
    }

    @Test
    fun noteAboutTheReturnedTextLeavesWithTheText() {
        send("p1")
        resolve("p1", Outcome.Failed)
        model.outbox.edit("t1", "", seenRevision = input().draft.revision)
        model.outbox.edit("t1", "new", seenRevision = input().draft.revision)
        assertEquals(emptyList(), input().notes)
    }

    @Test
    fun failedTextReturnsToTheFieldAndKeepsWhatIsTyped() {
        send("p1")
        model.outbox.edit("t1", "typed", seenRevision = 0)
        resolve("p1", Outcome.Failed)
        assertEquals(emptyList(), shown())
        assertEquals("text\ntyped", input().draft.text)
        assertEquals(listOf(InputNote.TextReturned), input().notes)
        send("p2")
        assertEquals(emptyList(), input().notes)
    }

    @Test
    fun uncertainTextStaysAndDoesNotReturnToTheField() {
        send("p1")
        resolve("p1", Outcome.Unknown)
        send("p2")
        model.outbox.markLost("p2")
        assertEquals(listOf("p1", "p2"), shown())
        assertTrue(model.outbox.commands.values.all { it.uncertain })
        assertEquals("", input().draft.text)
    }

    @Test
    fun firstOutcomeIsFinalAndUnexpectedOneIsUncertain() {
        send("p1")
        resolve("p1", Outcome.Expired)
        resolve("p1", Outcome.Failed)
        assertEquals(Outcome.Unknown, model.outbox.commands.getValue("p1").outcome)
        assertEquals("", input().draft.text)
    }

    @Test
    fun acceptedTextDoesNotGoBackToSent() {
        send("p1")
        resolve("p1", Outcome.Answered)
        model.outbox.markSent("p1")
        model.outbox.markLost("p1")
        assertEquals(CardState.Closed, model.outbox.commands.getValue("p1").state)
    }

    @Test
    fun snapshotWithoutTheTextMarksItLostAndALaterOutcomeClosesIt() {
        send("p1")
        model.applySnapshot(listOf(snapshot(threads = listOf(agentThread("t1", lastSeq = 0)))))
        assertEquals(CardState.Missing, model.outbox.commands.getValue("p1").state)
        resolve("p1", Outcome.Answered)
        assertFalse(model.outbox.commands.getValue("p1").uncertain)
    }

    @Test
    fun snapshotRemovesTextsAndDraftsOfAGoneThread() {
        send("p1")
        model.outbox.edit("t1", "typed", seenRevision = 0)
        model.applySnapshot(listOf(snapshot(threads = listOf(agentThread("t2", lastSeq = 0)))))
        assertEquals(StoredOutbox(), model.outbox.stored())
    }

    @Test
    fun outcomeOfAnUnknownPhoneCommandMakesNoCard() {
        val outcomes = listOf(RequestKind.Send, RequestKind.Interrupt).map {
            ClosedOutcome("x-${it.wire}", it, "t1", 0, "s", Outcome.Failed)
        }
        model.applySnapshot(listOf(snapshot(threads = listOf(agentThread("t1", lastSeq = 0))).copy(outcomes = outcomes)))
        assertEquals(emptyList(), model.content().timeline("t1"))
    }

    @Test
    fun stopWaitsForItsOutcome() {
        stop("p1")
        assertTrue(input().stopping)
        resolve("p1", Outcome.Failed)
        assertFalse(input().stopping)
        assertEquals(listOf(InputNote.StopFailed), input().notes)
        assertEquals(emptyList(), shown())
        stop("p2")
        assertEquals(emptyList(), input().notes)
        resolve("p2", Outcome.Unknown)
        assertEquals(listOf(InputNote.StopUncertain), input().notes)
    }

    @Test
    fun finishedTurnForgetsTheStop() {
        stop("p1")
        model.apply(PcMessage.ThreadUpdate(agentThread("t1", status = ThreadStatus.Done)))
        assertFalse(model.outbox.isPending("p1"))
        model.apply(PcMessage.ThreadUpdate(agentThread("t1")))
        assertFalse(input().stopping)
    }

    @Test
    fun finishedTurnInTheSnapshotForgetsTheStop() {
        stop("p1")
        model.applySnapshot(listOf(snapshot(threads = listOf(agentThread("t1", status = ThreadStatus.Done, lastSeq = 0)))))
        assertFalse(model.outbox.isPending("p1"))
    }

    @Test
    fun commandsAreRefusedWhereTheyAreNotAllowed() {
        model.apply(PcMessage.ThreadUpdate(agentThread("t1", status = ThreadStatus.Done)))
        assertNull(model.command("p1", "t1", ThreadAction.Interrupt))
        assertNotNull(model.command("p2", "t1", ThreadAction.Send, "a"))
        model.apply(PcMessage.ThreadUpdate(SessionFixtures.thread("t2")))
        assertNull(model.command("p3", "t2", ThreadAction.Send, "a"))
        assertNull(model.command("p4", "t9", ThreadAction.Send, "a"))
        model.apply(PcMessage.Mode(PultMode.Pc))
        assertNull(model.command("p5", "t1", ThreadAction.Send, "a"))
    }

    @Test
    fun inputIsHiddenWithoutPermissionAndInThePcMode() {
        assertTrue(input().canSend && input().canStop)
        model.apply(PcMessage.ThreadUpdate(agentThread("t1", status = ThreadStatus.Done)))
        assertTrue(input().canSend && !input().canStop)
        model.apply(PcMessage.Mode(PultMode.Pc))
        assertNull(ThreadInput.of(model.content(), "t1"))
        model.apply(PcMessage.Mode(PultMode.Phone))
        model.apply(PcMessage.ThreadUpdate(SessionFixtures.thread("t1")))
        assertNull(ThreadInput.of(model.content(), "t1"))
        assertNull(ThreadInput.of(model.content(), "t9"))
    }

    @Test
    fun restartRestoresTextsAndDrafts() {
        send("p1", "sent")
        model.outbox.markAttempted("p1")
        model.outbox.markSent("p1")
        send("p2", "being sent")
        model.outbox.markAttempted("p2")
        send("p3", "not started")
        stop("p4")
        model.outbox.edit("t1", "typed", seenRevision = 0)
        val stored = model.outbox.stored()
        val outbox = Outbox().also { it.restore(stored) }
        assertEquals(CardState.Sent, outbox.commands.getValue("p1").state)
        assertEquals(CardState.Sending, outbox.commands.getValue("p2").state)
        assertTrue(outbox.commands.getValue("p3").failed)
        assertFalse("p4" in outbox.commands)
        assertEquals("typed\nnot started", outbox.drafts().getValue("t1").text)
    }

    @Test
    fun resetForgetsEverything() {
        send("p1")
        model.reset()
        assertEquals(StoredOutbox(), model.outbox.stored())
    }
}
