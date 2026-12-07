package com.entitysystems.dyson.remote.a2ui

import android.provider.Settings
import androidx.compose.runtime.Composable
import androidx.compose.runtime.Stable
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import com.entitysystems.dyson.remote.files.WorkImage
import com.entitysystems.dyson.remote.hub.HubResult
import com.entitysystems.dyson.remote.protocol.A2uiMediaDto
import com.entitysystems.dyson.remote.protocol.AgentNodeDto
import com.entitysystems.dyson.remote.protocol.PipelineCardDto
import com.entitysystems.dyson.remote.protocol.QuestionDto
import com.entitysystems.dyson.remote.protocol.WorkDirectoryListingDto
import kotlinx.serialization.json.JsonObject

/** A QuestionSlot's target, from the surface's `embeddedQuestions` (C34): the open/answered question, or one the server says is withdrawn. */
sealed interface A2uiEmbeddedQuestion {
    data class Present(val question: QuestionDto) : A2uiEmbeddedQuestion
    data object Withdrawn : A2uiEmbeddedQuestion
}

/**
 * Phone hooks for work-directory media (plan 464's `WorkImageCache` and `MediaPlayerView`). Renderers never touch the network:
 * only paths the server decorated with `@media` (C37) can be loaded, by token, over the pinned client.
 */
interface A2uiMediaHooks {
    /** Loads the PC's 1080 px rendition of an image (phone cache first). [relativePath] is the component's `path` (cache key). */
    suspend fun loadImage(relativePath: String, media: A2uiMediaDto): WorkImage

    /** The streamed, seekable audio/video player for a decorated path; "Can't play on phone" is its own state. */
    @Composable
    fun Player(relativePath: String, media: A2uiMediaDto, modifier: Modifier)

    object Inert : A2uiMediaHooks {
        override suspend fun loadImage(relativePath: String, media: A2uiMediaDto): WorkImage = WorkImage.Failed

        @Composable
        override fun Player(relativePath: String, media: A2uiMediaDto, modifier: Modifier) = Unit
    }
}

/**
 * Everything a surface needs from the screen that hosts it. Built by the conversation feed (slice A1) per surface; group
 * renderers read it through [A2uiNode.ctx] and never reach for a ViewModel or hub themselves. Every callback has a safe
 * no-op default, so a test builds `A2uiContext(...)` with only the pieces it checks, or uses [Inert] / [Preview].
 *
 * @property questionBound the surface belongs to a still-open question (C34 `questionId`) the phone may answer through C35.
 *   False: Buttons render disabled with the `a2ui_not_bound` note (S6.k4).
 * @property answered the bound question was answered (here or on the desktop): inputs and Buttons are read-only. ActionButtons stay enabled.
 * @property busy an action of this surface is in flight: inputs and Buttons are disabled.
 * @property error host error text for the last action (e.g. `checks_failed: ...`), shown in the surface's error strip.
 * @property onAction C35: a question-bound Button/Pressable was tapped. Receives the source component id and a copy of the local
 *   data model; the host adds turn and surface ids. Null = actions unavailable.
 * @property onFunc a built-in func key (`open_plan:7`, `open_url:https://...`) from ActionButton, Link, EntityCard. The caller routes it
 *   through `files/FuncRouter`; renderers pass agent strings here and nowhere else (never into an Intent).
 * @property onAnswer an embedded QuestionSlot's Submit: answers question [questionId] (the existing `AnswerQuestion` path).
 * @property submittingQuestions ids of embedded questions whose answer is in flight; [errorQuestions] those whose last answer failed.
 * @property media image and player hooks (plan 464). [listDirectory] reads one folder of the work directory (C31 equivalent).
 * @property pipelineCard C36: one snapshot of a PipelineRun component; the PipelineRun renderer polls it while active and on screen.
 * @property agents the C21 agent tree of the Meta session (SubagentTasks derives its rows from it); [onOpenAgent] opens an agent's log by [AgentNodeDto.id].
 * @property workDirectoryId the work directory the session belongs to (media and directory calls).
 * @property live the surface just arrived on screen: nodes fade in once (honouring the system animator scale). False = static.
 */
@Stable
data class A2uiContext(
    val questionBound: Boolean = false,
    val answered: Boolean = false,
    val busy: Boolean = false,
    val error: String? = null,
    val onAction: ((sourceComponentId: String, localModel: JsonObject) -> Unit)? = null,
    val onFunc: (func: String) -> Unit = {},
    val onAnswer: (questionId: String, selected: List<String>, customText: String?) -> Unit = { _, _, _ -> },
    val submittingQuestions: Set<String> = emptySet(),
    val errorQuestions: Set<String> = emptySet(),
    val media: A2uiMediaHooks = A2uiMediaHooks.Inert,
    val listDirectory: suspend (relativePath: String) -> HubResult<WorkDirectoryListingDto> = { HubResult.NotConnected },
    val pipelineCard: suspend (componentId: String) -> HubResult<PipelineCardDto> = { HubResult.NotConnected },
    val agents: List<AgentNodeDto> = emptyList(),
    val onOpenAgent: (agentId: String) -> Unit = {},
    val workDirectoryId: String? = null,
    val live: Boolean = false,
) {
    companion object {
        /** Nothing wired: static, read-only, actions unavailable. The default for tests that only render. */
        val Inert = A2uiContext()

        /** A question-bound surface whose actions are accepted and dropped: interaction tests that do not check the action. */
        val Preview = A2uiContext(questionBound = true, onAction = { _, _ -> })
    }
}

/** False when the system animator duration scale is 0 (reduced motion): ShimmerText, PulseIndicator and the entrance fade then stay static. */
@Composable
fun rememberA2uiAnimationsEnabled(): Boolean {
    val resolver = LocalContext.current.contentResolver
    return remember(resolver) { Settings.Global.getFloat(resolver, Settings.Global.ANIMATOR_DURATION_SCALE, 1f) != 0f }
}
