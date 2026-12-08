package co.entitysystems.dysonremote.testing

import androidx.datastore.core.DataStore
import co.entitysystems.dysonremote.discovery.Discovery
import co.entitysystems.dysonremote.discovery.DiscoveryRepository
import co.entitysystems.dysonremote.net.ApiResult
import co.entitysystems.dysonremote.net.HostEndpoint
import co.entitysystems.dysonremote.pairing.PairingApi
import co.entitysystems.dysonremote.protocol.AuthPoll
import co.entitysystems.dysonremote.protocol.AuthRequestCreated
import co.entitysystems.dysonremote.protocol.InfoDto
import co.entitysystems.dysonremote.protocol.MeDto
import co.entitysystems.dysonremote.storage.HostStore
import co.entitysystems.dysonremote.storage.HostsFile
import co.entitysystems.dysonremote.storage.KeySource
import co.entitysystems.dysonremote.storage.TokenCipher
import java.util.ArrayDeque
import javax.crypto.KeyGenerator
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow

object Fixtures {
    fun text(name: String): String =
        checkNotNull(Fixtures::class.java.classLoader.getResourceAsStream("v1/$name")) { "missing fixture v1/$name" }
            .use { it.readBytes().toString(Charsets.UTF_8) }
}

const val FP = "a3f1c9d2e45b7860b1d4c2f9e8a7063514d2b9c8e7f6a5b4c3d2e1f0a9b8c7d6"

/** In-memory DataStore so ViewModel tests stay on virtual time. */
class FakeDataStore(initial: HostsFile = HostsFile()) : DataStore<HostsFile> {
    private val state = MutableStateFlow(initial)
    override val data: Flow<HostsFile> = state
    override suspend fun updateData(transform: suspend (t: HostsFile) -> HostsFile): HostsFile =
        transform(state.value).also { state.value = it }
    val file: HostsFile get() = state.value
}

/** A software AES key instead of the Android Keystore. */
fun softwareKeySource() = KeySource { SOFTWARE_KEY }
private val SOFTWARE_KEY = KeyGenerator.getInstance("AES").apply { init(256) }.generateKey()

fun testHostStore(api: PairingApi = FakePairingApi(), store: FakeDataStore = FakeDataStore()) =
    HostStore(store, TokenCipher(softwareKeySource()), api)

/** Scriptable PairingApi: results are consumed in order; the last one repeats when [repeatLast] is set. */
class FakePairingApi : PairingApi {
    val createResults = ArrayDeque<ApiResult<AuthRequestCreated>>()
    val pollResults = ArrayDeque<ApiResult<AuthPoll>>()
    var createCalls = 0
    var pollCalls = 0
    val cancelled = mutableListOf<String>()
    val deleteMeCalls = mutableListOf<String>()
    val createdNames = mutableListOf<String>()
    var cancelResult: ApiResult<Unit> = ApiResult.Ok(Unit)

    /** When set, createRequest suspends until it completes (a POST still in flight). */
    var createGate: kotlinx.coroutines.CompletableDeferred<Unit>? = null

    override suspend fun info(ep: HostEndpoint): ApiResult<InfoDto> = ApiResult.Unreachable
    override suspend fun probe(address: String, port: Int): Pair<ApiResult<InfoDto>, String?> = ApiResult.Unreachable to null

    override suspend fun createRequest(ep: HostEndpoint, deviceName: String, appVersion: String): ApiResult<AuthRequestCreated> {
        createCalls++
        createdNames += deviceName
        createGate?.await()
        return createResults.pollFirst() ?: ApiResult.Ok(created())
    }

    override suspend fun poll(ep: HostEndpoint, ticketId: String): ApiResult<AuthPoll> {
        pollCalls++
        return pollResults.peekFirst().also { if (pollResults.size > 1) pollResults.pollFirst() } ?: ApiResult.Ok(AuthPoll("pending", 2000))
    }

    override suspend fun cancel(ep: HostEndpoint, ticketId: String): ApiResult<Unit> {
        cancelled += ticketId
        return cancelResult
    }

    override suspend fun getMe(ep: HostEndpoint, token: String): ApiResult<MeDto> = ApiResult.Unreachable
    override suspend fun deleteMe(ep: HostEndpoint, token: String): ApiResult<Unit> {
        deleteMeCalls += token
        return ApiResult.Ok(Unit)
    }

    companion object {
        fun created(expiresInMs: Long = 300_000, pollAfterMs: Long = 2000) =
            AuthRequestCreated(FakeDysonServer.TICKET_ID, "048213", pollAfterMs, expiresInMs)
    }
}

class FakeDiscovery(initial: Discovery = Discovery()) : DiscoveryRepository {
    val flow = MutableStateFlow(initial)
    override fun discover(): Flow<Discovery> = flow
}
