package ru.aokazantsev.pult.session

import kotlin.test.Test
import kotlin.test.assertEquals

class DraftTest {

    @Test
    fun editKeepsTheRevision() {
        assertEquals(Draft(typed = "a"), Draft().edited("a", seenRevision = 0))
    }

    @Test
    fun returnedTextStandsBeforeTheTypedOne() {
        val draft = Draft(typed = "new").withReturned("sent")
        assertEquals("sent\nnew", draft.text)
        assertEquals(1, draft.revision)
        assertEquals("sent", Draft(typed = " ").withReturned("sent").text)
    }

    @Test
    fun twoReturnedTextsKeepTheirOrder() {
        assertEquals("a\nb\nnew", Draft(typed = "new").withReturned("a").withReturned("b").text)
    }

    @Test
    fun editOfTheReturnedTextReplacesIt() {
        val draft = Draft(typed = "new").withReturned("sent").edited("sent", seenRevision = 1)
        assertEquals("sent", draft.text)
        assertEquals(1, draft.revision)
    }

    @Test
    fun editMadeBeforeTheReturnWasSeenDoesNotEraseIt() {
        val draft = Draft(typed = "ne").withReturned("sent").edited("new", seenRevision = 0)
        assertEquals("sent\nnew", draft.text)
        assertEquals(2, draft.revision)
    }
}
