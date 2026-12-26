package ru.aokazantsev.pult.session

class DeliveryTrace {

    private var unanswered = 0

    val mayHaveArrived: Boolean
        get() = unanswered > 0

    fun record(event: DeliveryEvent) {
        when (event) {
            DeliveryEvent.Started -> unanswered++
            DeliveryEvent.Refused -> unanswered--
        }
    }
}
