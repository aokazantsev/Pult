package ru.aokazantsev.pult.session

import kotlinx.serialization.Serializable

@Serializable
data class StoredOutbox(
    val commands: List<PhoneCommand> = emptyList(),
    val drafts: Map<String, String> = emptyMap(),
)
