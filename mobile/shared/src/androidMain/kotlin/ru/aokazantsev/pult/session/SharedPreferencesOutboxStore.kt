package ru.aokazantsev.pult.session

import android.content.Context
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.Json

class SharedPreferencesOutboxStore(context: Context) : OutboxStore {

    private val preferences = context.getSharedPreferences(FILE_NAME, Context.MODE_PRIVATE)
    private val json = Json { ignoreUnknownKeys = true }

    override fun load(pair: String): StoredOutbox? {
        val saved = preferences.getString(KEY_OUTBOX, null) ?: return null
        if (preferences.getString(KEY_PAIR, null) != pair) return null
        return try {
            json.decodeFromString<StoredOutbox>(saved)
        } catch (ignored: SerializationException) {
            null
        }
    }

    override fun save(pair: String, outbox: StoredOutbox) {
        preferences.edit()
            .putString(KEY_PAIR, pair)
            .putString(KEY_OUTBOX, json.encodeToString(outbox))
            .commit()
    }

    override fun clear() {
        preferences.edit().clear().commit()
    }

    private companion object {
        const val FILE_NAME = "pult_outbox"
        const val KEY_PAIR = "pair"
        const val KEY_OUTBOX = "outbox"
    }
}
