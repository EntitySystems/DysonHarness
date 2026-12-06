package com.entitysystems.dyson.remote.background

import com.entitysystems.dyson.remote.hub.HubEvent
import com.entitysystems.dyson.remote.protocol.AgentNodeDto
import com.entitysystems.dyson.remote.protocol.MetaAgentsDto
import com.entitysystems.dyson.remote.protocol.PlanDto
import com.entitysystems.dyson.remote.protocol.QuestionAnswerDto
import com.entitysystems.dyson.remote.protocol.QuestionDto
import com.entitysystems.dyson.remote.protocol.SessionStatusDto
import com.entitysystems.dyson.remote.protocol.TurnDto
import com.entitysystems.dyson.remote.storage.AppSettings
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class AttentionRulesTest {
    private val on = AppSettings()

    private fun question(id: String, answered: Boolean = false) = HubEvent.TurnUpserted(
        "s1",
        TurnDto(
            id = "t-$id", kind = "Question", startedUtc = "2026-01-01T00:00:00Z",
            question = QuestionDto(id, "Which?", answer = if (answered) QuestionAnswerDto(answeredUtc = "2026-01-01T00:00:01Z") else null),
        ),
    )

    private fun status(busy: Boolean, session: String = "s1") = HubEvent.SessionStatus(session, SessionStatusDto(if (busy) "Active" else "Completed", isBusy = busy))

    private fun agents(vararg a: Pair<String, String>) =
        HubEvent.MetaAgentsChanged("m1", MetaAgentsDto(a.mapIndexed { i, (id, st) -> AgentNodeDto(id, subagentId = i + 1, agentMode = "Drone", status = st) }))

    private fun plans(status: String) = HubEvent.PlansChanged("w1", listOf(PlanDto(7, "Plan seven", status, "2026-01-01T00:00:00Z")))

    private fun run(events: List<HubEvent>, visible: Boolean = false, settings: AppSettings = on): List<NotificationSpec> {
        var memory = AttentionMemory()
        val out = mutableListOf<NotificationSpec>()
        for (e in events) {
            val r = AttentionRules.decide(e, memory, visible, settings)
            memory = r.memory
            out += r.specs
        }
        return out
    }

    @Test
    fun unansweredQuestionNotifiesOncePerQuestionId() {
        val specs = run(listOf(question("q1"), question("q1"), question("q2")))
        assertEquals(listOf(AttentionKind.Question, AttentionKind.Question), specs.map { it.kind })
        assertEquals("s1", specs[0].sessionId)
    }

    @Test
    fun answeredQuestionAndTurnsWithoutOneAreSilent() {
        assertTrue(run(listOf(question("q1", answered = true))).isEmpty())
        assertTrue(run(listOf(HubEvent.TurnUpserted("s1", TurnDto("t", "Agent", startedUtc = "2026-01-01T00:00:00Z")))).isEmpty())
    }

    @Test
    fun busyToIdleNotifiesOnceAndIdleFirstDoesNot() {
        assertTrue(run(listOf(status(false))).isEmpty())
        assertEquals(listOf(AttentionKind.RunDone), run(listOf(status(true), status(true), status(false), status(false))).map { it.kind })
        // Another session's idle is not this session's finish.
        assertTrue(run(listOf(status(true, "s1"), status(false, "s2"))).isEmpty())
    }

    @Test
    fun firstAgentSnapshotIsABaselineAndNeverNotifies() {
        assertTrue(run(listOf(agents("a" to "Blocked", "b" to "Failed", "c" to "Completed"))).isEmpty())
    }

    @Test
    fun agentLeavingActiveNotifiesByNewStatus() {
        val specs = run(
            listOf(
                agents("a" to "Active", "b" to "Active", "c" to "Active", "d" to "Active"),
                agents("a" to "Blocked", "b" to "Failed", "c" to "Completed", "d" to "Active"),
                agents("a" to "Blocked", "b" to "Failed", "c" to "Completed", "d" to "Active"), // unchanged: nothing more
            ),
        )
        assertEquals(listOf(AttentionKind.AgentBlocked, AttentionKind.AgentFailed, AttentionKind.AgentDone), specs.map { it.kind })
        assertEquals(listOf("1", "2", "3"), specs.map { it.arg })
        assertEquals("m1", specs[0].sessionId)
    }

    @Test
    fun rebaselineSilencesTheNextSnapshotAfterAReconnect() {
        var m = AttentionRules.decide(agents("a" to "Active"), AttentionMemory(), false, on).memory
        m = m.rebaseline()
        assertTrue(AttentionRules.decide(agents("a" to "Completed"), m, false, on).specs.isEmpty())
    }

    @Test
    fun planBuildingToCompletedNotifies() {
        val specs = run(listOf(plans("Building"), plans("Building"), plans("Completed"), plans("Completed")))
        assertEquals(listOf(AttentionKind.PlanBuilt), specs.map { it.kind })
        assertEquals("Plan seven", specs[0].arg)
        assertEquals("w1", specs[0].workDirId)
        assertTrue(run(listOf(plans("Completed"))).isEmpty()) // first snapshot is the baseline
        assertTrue(run(listOf(plans("Draft"), plans("Completed"))).isEmpty())
    }

    @Test
    fun visibleOrDisabledSuppressesSpecsButMemoryAdvances() {
        assertTrue(run(listOf(question("q1"), status(true), status(false)), visible = true).isEmpty())
        assertTrue(run(listOf(question("q1")), settings = on.copy(notifyAttention = false)).isEmpty())
        // A question seen while visible is remembered: it does not notify later when the app is in the background.
        val seen = AttentionRules.decide(question("q1"), AttentionMemory(), visible = true, settings = on).memory
        assertTrue(AttentionRules.decide(question("q1"), seen, visible = false, settings = on).specs.isEmpty())
    }

    @Test
    fun revokedPostsNothing() {
        assertTrue(run(listOf(HubEvent.Revoked)).isEmpty())
    }
}
