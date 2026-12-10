package co.entitysystems.dysonremote.hub

import co.entitysystems.dysonremote.net.HostEndpoint
import kotlinx.coroutines.Deferred

/**
 * One connection attempt to a host's hub (plan 491). [HubConnectionManager] owns the policy (loop, backoff, blocks,
 * foreground, push routing); an implementation owns the wire. A fresh instance is made per attempt by a [HubTransportFactory].
 * [SignalRTransport] is the only real one today; a relay or mTLS transport would be another.
 */
interface HubTransport {
    /** Connects (pinned TLS, bearer). Never throws for expected failures; only cancellation propagates. */
    suspend fun start(): StartOutcome

    /**
     * One hub call, arguments positionally (null stays a JSON null in its slot). Expected failures are values:
     * a HubException is [HubResult.Failed], a missing or dying connection is [HubResult.NotConnected].
     * [HubResult.Ok] carries the raw JSON of the result ("" for void methods).
     */
    suspend fun invoke(method: String, args: Array<Any?>, hasResult: Boolean): HubResult<String>

    /**
     * Completes once when the connection ends (server close, socket drop, [stop], a Revoked push). On a Revoked push the
     * transport calls its `onPush(HubEvent.Revoked)` first and completes this after, so the manager's revoked flag is set in time.
     */
    val closed: Deferred<Unit>

    /** Closes the connection; bounded and never throws. */
    suspend fun stop()
}

/** How [HubTransport.start] ended. [TransientNoToken]: the keystore failed transiently, retry like [Unreachable] and never wipe. */
enum class StartOutcome { Started, Pin, Unauthorized, TransientNoToken, RateLimited, Unreachable }

/** Makes one transport for [ep]; the transport hands every decoded server push to [onPush]. */
typealias HubTransportFactory = (ep: HostEndpoint, onPush: (HubEvent) -> Unit) -> HubTransport
