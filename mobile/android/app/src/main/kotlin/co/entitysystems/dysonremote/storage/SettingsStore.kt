package co.entitysystems.dysonremote.storage

import androidx.datastore.core.DataStore
import androidx.datastore.core.Serializer
import co.entitysystems.dysonremote.protocol.DysonJson
import java.io.InputStream
import java.io.OutputStream
import kotlin.math.abs
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.map
import kotlinx.serialization.SerializationException
import kotlinx.serialization.Serializable
import kotlinx.serialization.decodeFromString
import kotlinx.serialization.encodeToString

/** Allowed reconnect intervals in minutes (plan 443, Q5). */
val INTERVAL_CHOICES = listOf(5, 10, 15, 30, 60)

/** The nearest allowed interval (a hand-edited or future file may hold anything). */
fun clampInterval(minutes: Int): Int = INTERVAL_CHOICES.minBy { abs(it - minutes) }

/**
 * App settings (S12). [lastActiveHostId] and [notifPromptShown] have no UI here: the keeper (B2/B3) and the notification
 * prompt (B4) use them.
 */
@Serializable
data class AppSettings(
    val version: Int = 1,
    val keepConnected: Boolean = true,
    val autoReconnect: Boolean = true,
    val intervalMin: Int = 5,
    val notifyAttention: Boolean = true,
    val notifPromptShown: Boolean = false,
    val lastActiveHostId: String? = null,
    /** S6.l: the Meta HUD drawer opens only from its tab (Manual) instead of on every new revision (Auto, the default). */
    val hudManual: Boolean = false,
)

object SettingsFileSerializer : Serializer<AppSettings> {
    override val defaultValue = AppSettings()

    // A corrupt file reads as defaults instead of crashing the app (same rule as HostsFileSerializer).
    override suspend fun readFrom(input: InputStream): AppSettings =
        try {
            DysonJson.decodeFromString<AppSettings>(input.readBytes().decodeToString())
        } catch (_: SerializationException) {
            defaultValue
        }

    override suspend fun writeTo(t: AppSettings, output: OutputStream) {
        output.write(DysonJson.encodeToString(t).encodeToByteArray())
    }
}

/** App-scoped settings (settings.json in filesDir/datastore). */
class SettingsStore(private val store: DataStore<AppSettings>) {
    /** The interval is clamped to [INTERVAL_CHOICES] on read. */
    val data: Flow<AppSettings> = store.data.map { it.copy(intervalMin = clampInterval(it.intervalMin)) }

    suspend fun update(transform: (AppSettings) -> AppSettings) {
        store.updateData(transform)
    }
}
