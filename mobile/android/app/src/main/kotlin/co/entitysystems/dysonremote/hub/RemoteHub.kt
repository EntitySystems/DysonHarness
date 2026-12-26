package co.entitysystems.dysonremote.hub

import co.entitysystems.dysonremote.protocol.A2uiActionResult
import co.entitysystems.dysonremote.protocol.ConversationDto
import co.entitysystems.dysonremote.protocol.DysonJson
import co.entitysystems.dysonremote.protocol.ImageUploadDto
import co.entitysystems.dysonremote.protocol.MetaAgentsDto
import co.entitysystems.dysonremote.protocol.MetaHudDto
import co.entitysystems.dysonremote.protocol.PendingQuestionDto
import co.entitysystems.dysonremote.protocol.PlanDetailDto
import co.entitysystems.dysonremote.protocol.PipelineCardDto
import co.entitysystems.dysonremote.protocol.PlanDto
import co.entitysystems.dysonremote.protocol.ScratchFileDto
import co.entitysystems.dysonremote.protocol.SendPromptResult
import co.entitysystems.dysonremote.protocol.ServerInfo
import co.entitysystems.dysonremote.protocol.SessionDto
import co.entitysystems.dysonremote.protocol.SessionModelDto
import co.entitysystems.dysonremote.protocol.ToolCallDetailDto
import co.entitysystems.dysonremote.protocol.WorkDirectoryDto
import co.entitysystems.dysonremote.protocol.WorkDirectoryListingDto
import co.entitysystems.dysonremote.protocol.WorkFileDto
import com.google.gson.JsonParser
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.serialization.SerializationException
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.builtins.nullable
import kotlinx.serialization.builtins.serializer
import kotlinx.serialization.json.JsonObject

/**
 * Typed hub methods (C11), one line each. EVERY argument is always sent positionally, with null for an absent
 * optional one: the server binds by position, so there are deliberately no overloads that drop trailing arguments.
 */
class RemoteHub(private val manager: HubConnectionManager) {
    suspend fun getServerInfo() = call(ServerInfo.serializer(), "GetServerInfo")
    suspend fun listWorkDirectories() = call(ListSerializer(WorkDirectoryDto.serializer()), "ListWorkDirectories")
    suspend fun listSessions(workDirectoryId: String) = call(ListSerializer(SessionDto.serializer()), "ListSessions", workDirectoryId)

    /** C25: find-or-create the work directory's Meta root; a work directory therefore always has one. */
    suspend fun openMetaSession(workDirectoryId: String) = call(SessionDto.serializer(), "OpenMetaSession", workDirectoryId)

    // Meta panel (C21, C22): read-only.
    suspend fun listMetaAgents(sessionId: String) = call(MetaAgentsDto.serializer(), "ListMetaAgents", sessionId)
    suspend fun listPlans(workDirectoryId: String) = call(ListSerializer(PlanDto.serializer()), "ListPlans", workDirectoryId)
    suspend fun getPlan(workDirectoryId: String, planId: Long) = call(PlanDetailDto.serializer(), "GetPlan", workDirectoryId, planId)

    /** C38: the Meta root's open question cards, oldest first. An old server answers "method does not exist" as [HubResult.Failed]. */
    suspend fun listPendingQuestions(sessionId: String) = call(ListSerializer(PendingQuestionDto.serializer()), "ListPendingQuestions", sessionId)

    /** C45: the Meta root's HUD, null when there is none (or not a Meta root). An old server answers "method does not exist" as [HubResult.Failed]. */
    suspend fun getMetaHud(sessionId: String) = call(MetaHudDto.serializer().nullable, "GetMetaHud", sessionId)

    // File viewer (C29-C31): read-only. An old server answers "method does not exist" as [HubResult.Failed] (feature unavailable).
    suspend fun getScratchFile(workDirectoryId: String, scratchId: Long) =
        call(ScratchFileDto.serializer(), "GetScratchFile", workDirectoryId, scratchId)

    /** C30: metadata, inline text (first 256 KiB) or a media token for `GET /api/remote/media/{token}` (C32). */
    suspend fun getWorkFile(workDirectoryId: String, relativePath: String) =
        call(WorkFileDto.serializer(), "GetWorkFile", workDirectoryId, relativePath)

    suspend fun listWorkDirectoryEntries(workDirectoryId: String, relativePath: String) =
        call(WorkDirectoryListingDto.serializer(), "ListWorkDirectoryEntries", workDirectoryId, relativePath)

    suspend fun getConversation(sessionId: String, beforeTurnId: String?, sinceTurnId: String?, limit: Int?) =
        call(ConversationDto.serializer(), "GetConversation", sessionId, beforeTurnId, sinceTurnId, limit)

    /** C27: full args and result of one tool call. An old server answers with a "method does not exist" [HubResult.Failed]. */
    suspend fun getToolCall(sessionId: String, turnId: String, callId: String) =
        call(ToolCallDetailDto.serializer(), "GetToolCall", sessionId, turnId, callId)

    // Subscribe/Unsubscribe are serialized and refcounted per session by owner: a closing screen's late Unsubscribe must not
    // cancel the subscription a new screen for the same session just made (the server holds one flag per connection).
    private val subLock = Mutex()
    private val owners = HashMap<String, MutableSet<Any>>()

    /** Always sent (idempotent on the server), so a reconnect re-subscribes. */
    suspend fun subscribe(sessionId: String, owner: Any = Unit): HubResult<Unit> = subLock.withLock {
        owners.getOrPut(sessionId) { HashSet() }.add(owner)
        guarded { callVoid("Subscribe", sessionId) }
    }

    /** Only the last owner's Unsubscribe reaches the server. */
    suspend fun unsubscribe(sessionId: String, owner: Any = Unit): HubResult<Unit> = subLock.withLock {
        val set = owners[sessionId]
        set?.remove(owner)
        if (set != null && set.isNotEmpty()) return@withLock HubResult.Ok(Unit)
        owners.remove(sessionId)
        guarded { callVoid("Unsubscribe", sessionId) }
    }

    // A call on a connection that dies mid-flight may never complete; never hold the lock on it forever.
    private suspend fun guarded(block: suspend () -> HubResult<Unit>): HubResult<Unit> =
        withTimeoutOrNull(10_000) { block() } ?: HubResult.NotConnected

    suspend fun sendPrompt(sessionId: String, text: String, clientMessageId: String?) =
        call(SendPromptResult.serializer(), "SendPrompt", sessionId, text, clientMessageId)

    /** C23. Images are JSON objects `{ fileName, dataBase64 }`; sent as maps so the SignalR client serialises them. */
    suspend fun sendPromptWithImages(sessionId: String, text: String?, clientMessageId: String?, images: List<ImageUploadDto>) =
        call(
            SendPromptResult.serializer(), "SendPromptWithImages", sessionId, text, clientMessageId,
            ArrayList(images.map { linkedMapOf("fileName" to it.fileName, "dataBase64" to it.dataBase64) }),
        )

    /** C-SHARE: sends staged uploads (POST /api/remote/uploads ids, 1 to 8). An old desktop answers with a "method does not exist" [HubResult.Failed]. */
    suspend fun sendPromptWithUploads(sessionId: String, text: String?, clientMessageId: String?, uploadIds: List<String>) =
        call(SendPromptResult.serializer(), "SendPromptWithUploads", sessionId, text, clientMessageId, ArrayList(uploadIds))

    /** C24. A HubException `model_switch_unsupported` arrives as [HubResult.Failed]. */
    suspend fun getSessionModel(sessionId: String) = call(SessionModelDto.serializer(), "GetSessionModel", sessionId)

    suspend fun setSessionModel(sessionId: String, slug: String, effort: String?) =
        call(SessionModelDto.serializer(), "SetSessionModel", sessionId, slug, effort)

    suspend fun cancelPrompt(sessionId: String) = callVoid("CancelPrompt", sessionId)

    suspend fun answerQuestion(sessionId: String, questionId: String, selected: List<String>, customText: String?) =
        callVoid("AnswerQuestion", sessionId, questionId, ArrayList(selected), customText)

    /**
     * C35: a question-bound A2UI Button/Pressable. Only the component id and the local data model travel; the server resolves the
     * stored event. HubException texts (`unknown_surface`, `not_question_bound`, `already answered`, `checks_failed: ...`) arrive as [HubResult.Failed].
     */
    suspend fun submitA2uiAction(sessionId: String, turnId: String, surfaceId: String, sourceComponentId: String, localModel: JsonObject) =
        call(A2uiActionResult.serializer(), "SubmitA2uiAction", *a2uiActionArgs(sessionId, turnId, surfaceId, sourceComponentId, localModel))

    /** C36: server snapshot of a PipelineRun component (the server reads run and job ids from the stored surface). */
    suspend fun getPipelineCard(sessionId: String, turnId: String, componentId: String) =
        call(PipelineCardDto.serializer(), "GetPipelineCard", sessionId, turnId, componentId)

    internal companion object {
        /** The positional arguments of C35; the model goes as a Gson tree because the SignalR client serialises with Gson. */
        fun a2uiActionArgs(sessionId: String, turnId: String, surfaceId: String, sourceComponentId: String, localModel: JsonObject): Array<Any?> =
            arrayOf(sessionId, turnId, surfaceId, sourceComponentId, JsonParser.parseString(localModel.toString()))
    }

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
