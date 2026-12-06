package com.entitysystems.dyson.remote.conversation

import com.entitysystems.dyson.remote.protocol.AgentNodeDto
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class AgentStartRulesTest {
    private fun agent(id: String, mode: String = "Drone", children: List<AgentNodeDto> = emptyList()) =
        AgentNodeDto(id = id, subagentId = 1, agentMode = mode, status = "Active", children = children)

    private fun ids(r: Pair<Set<String>, List<AgentNodeDto>>) = r.second.map { it.id }

    @Test
    fun firstSnapshotIsSilentAndOnlyRecordsIds() {
        val r = AgentStartRules.detect(null, listOf(agent("a"), agent("b")), silent = false)
        assertTrue(r.second.isEmpty())
        assertEquals(setOf("a", "b"), r.first)
    }

    @Test
    fun aNewDroneIsAnnouncedOnceAndTheSameSnapshotAgainAnnouncesNothing() {
        val known = AgentStartRules.detect(null, listOf(agent("a")), silent = true).first
        val snap = listOf(agent("a"), agent("b"))
        val r = AgentStartRules.detect(known, snap, silent = false)
        assertEquals(listOf("b"), ids(r))
        assertTrue(AgentStartRules.detect(r.first, snap, silent = false).second.isEmpty())
    }

    @Test
    fun nestedChildrenAndExploreOrReviewDirectChildrenAreIgnored() {
        val snap = listOf(
            agent("a", children = listOf(agent("nested"))),
            agent("e", "Explore"),
            agent("r", "Dyson Bug Review"),
            agent("m", "Meta Agent Drone"),
        )
        val r = AgentStartRules.detect(emptySet(), snap, silent = false)
        assertEquals(listOf("a", "m"), ids(r))
        assertEquals(setOf("a", "m"), r.first)
    }

    @Test
    fun aSilentSnapshotAnnouncesNothingAndTheNextOneOnlyTheThirdDrone() {
        val known = setOf("a")
        val silent = AgentStartRules.detect(known, listOf(agent("a"), agent("b"), agent("c")), silent = true)
        assertTrue(silent.second.isEmpty())
        val next = AgentStartRules.detect(silent.first, listOf(agent("a"), agent("b"), agent("c"), agent("d")), silent = false)
        assertEquals(listOf("d"), ids(next))
    }

    @Test
    fun anIdThatLeavesAndReturnsIsNotAnnouncedAgain() {
        val first = AgentStartRules.detect(emptySet(), listOf(agent("a")), silent = false)
        assertEquals(listOf("a"), ids(first))
        val gone = AgentStartRules.detect(first.first, emptyList(), silent = false)
        assertTrue(gone.first.contains("a")) // known only grows
        assertTrue(AgentStartRules.detect(gone.first, listOf(agent("a")), silent = false).second.isEmpty())
    }
}
