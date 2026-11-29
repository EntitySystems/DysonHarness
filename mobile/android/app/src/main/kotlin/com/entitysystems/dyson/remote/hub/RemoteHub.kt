package com.entitysystems.dyson.remote.hub

import com.entitysystems.dyson.remote.protocol.ConversationDto
import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.protocol.SendPromptResult
import com.entitysystems.dyson.remote.protocol.ServerInfo
import com.entitysystems.dyson.remote.protocol.SessionDto
import com.entitysystems.dyson.remote.protocol.WorkDirectoryDto
import kotlinx.serialization.SerializationException
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.builtins.serializer

/**
 * Typed hub methods (C11), one line each. EVERY argument is always sent positionally, with null for an absent
 * optional one: the server binds by position, so there are deliberately no overloads that drop trailing arguments.
 */
class RemoteHub(private val manager: HubConnectionManager) {
    suspend fun getServerInfo() = call(ServerInfo.serializer(), "GetServerInfo")
    suspend fun listWorkDirectories() = call(ListSerializer(WorkDirectoryDto.serializer()), "ListWorkDirectories")
    suspend fun listSessions(workDirectoryId: String) = call(ListSerializer(SessionDto.serializer()), "ListSessions", workDirectoryId)

    suspend fun getConversation(sessionId: String, beforeTurnId: String?, sinceTurnId: String?, limit: Int?) =
        call(ConversationDto.serializer(), "GetConversation", sessionId, beforeTurnId, sinceTurnId, limit)

    suspend fun subscribe(sessionId: String) = callVoid("Subscribe", sessionId)
    suspend fun unsubscribe(sessionId: String) = callVoid("Unsubscribe", sessionId)

    suspend fun sendPrompt(sessionId: String, text: String, clientMessageId: String?) =
        call(SendPromptResult.serializer(), "SendPrompt", sessionId, text, clientMessageId)

    suspend fun cancelPrompt(sessionId: String) = callVoid("CancelPrompt", sessionId)

    suspend fun answerQuestion(sessionId: String, questionId: String, selected: List<String>, customText: String?) =
        callVoid("AnswerQuestion", sessionId, questionId, ArrayList(selected), customText)

    private suspend fun <T> call(ser: kotlinx.serialization.KSerializer<T>, method: String, vararg args: Any?): HubResult<T> =
        when (val raw = manager.invokeRaw(method, arrayOf(*args), hasResult = true)) {
            is HubResult.Ok -> try {
                HubResult.Ok(DysonJson.decodeFromString(ser, raw.value))
            } catch (_: SerializationException) {
                HubResult.Failed("malformed_response")
            } catch (_: IllegalArgumentException) {
                HubResult.Failed("malformed_response")
            }
            is HubResult.Failed -> raw
            HubResult.NotConnected -> HubResult.NotConnected
        }

    private suspend fun callVoid(method: String, vararg args: Any?): HubResult<Unit> =
        when (val raw = manager.invokeRaw(method, arrayOf(*args), hasResult = false)) {
            is HubResult.Ok -> HubResult.Ok(Unit)
            is HubResult.Failed -> raw
            HubResult.NotConnected -> HubResult.NotConnected
        }
}
