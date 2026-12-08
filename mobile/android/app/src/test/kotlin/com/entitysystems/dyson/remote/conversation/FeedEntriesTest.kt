package com.entitysystems.dyson.remote.conversation

import com.entitysystems.dyson.remote.protocol.ActionDto
import com.entitysystems.dyson.remote.protocol.InterimTextDto
import com.entitysystems.dyson.remote.protocol.ToolCallDto
import com.entitysystems.dyson.remote.protocol.TurnDto
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/** The pure feed model (S6.d / S6.d9): one place decides the items, so the follow rule's count and last key cannot drift. */
class FeedEntriesTest {
    private fun call(id: String, round: Int, status: String = "Completed") = ToolCallDto(callId = id, name = "ReadFile", round = round, status = status)

    private fun turn(
        id: String,
        calls: List<ToolCallDto> = emptyList(),
        interim: List<InterimTextDto> = emptyList(),
        done: Boolean = true,
        text: String? = "reply $id",
        count: Int = calls.size,
        actions: List<ActionDto> = emptyList(),
    ) = TurnDto(
        id = id, kind = "Normal", instruction = "ask $id", assistantText = text, startedUtc = "2026-01-01T00:00:00Z",
        completedUtc = if (done) "2026-01-01T00:01:00Z" else null, toolCallCount = count, toolCalls = calls, interimTexts = interim, actions = actions,
    )

    private fun state(vararg turns: TurnDto, expanded: Set<String> = emptySet(), hasMore: Boolean = false, pending: List<PendingSend> = emptyList()) =
        ConversationUiState(loading = false, turns = turns.toList(), expandedTurnLogs = expanded, hasMore = hasMore, pending = pending)

    private fun keys(s: ConversationUiState, chips: List<AgentChip> = emptyList(), log: Boolean = true) = feedEntries(s, chips, log).map { it.key }

    @Test
    fun classicTurnSplitsIntoHeadThenPerRoundInterimAndCallsThenTail() {
        val t = turn(
            "a", done = false,
            calls = listOf(call("c1", 0), call("c2", 0), call("c3", 1)),
            interim = listOf(InterimTextDto(0, "looking"), InterimTextDto(1, "now editing")),
        )
        assertEquals(listOf("t-a", "i-a-0", "c-a-c1", "c-a-c2", "i-a-1", "c-a-c3", "a-a"), keys(state(t)))
    }

    @Test
    fun aClassicTurnFromAnOldServerStaysOneLegacyItemWithoutAHeader() {
        val t = turn("a", count = 3) // toolCallCount 3 but no toolCalls / interimTexts on the wire
        val entries = feedEntries(state(t), emptyList(), true)
        assertEquals(listOf(FeedEntry.TurnHead(t, withTail = true)), entries)
        assertEquals(listOf("t-a"), entries.map { it.key })
    }

    @Test
    fun aMetaRootIsOneItemPerTurnEvenWithCalls() {
        val t = turn("a", calls = listOf(call("c1", 0)), interim = listOf(InterimTextDto(0, "x")))
        assertEquals(listOf("t-a", "t-b"), keys(state(t, turn("b")), log = false))
    }

    @Test
    fun anOlderCompletedTurnCollapsesToItsHeaderUntilExpanded() {
        val old = turn("a", calls = listOf(call("c1", 0), call("c2", 1)))
        val newest = turn("b", calls = listOf(call("c3", 0)))
        assertEquals(listOf("t-a", "h-a", "a-a", "t-b", "c-b-c3", "a-b"), keys(state(old, newest)))
        assertEquals(listOf("t-a", "h-a", "c-a-c1", "c-a-c2", "a-a", "t-b", "c-b-c3", "a-b"), keys(state(old, newest, expanded = setOf("a"))))
        val h = feedEntries(state(old, newest), emptyList(), true).filterIsInstance<FeedEntry.LogHeader>().single()
        assertEquals(2, h.count)
        assertTrue(h.toggleable && !h.expanded)
    }

    @Test
    fun theInFlightTurnIsAlwaysExpandedEvenWhenNotNewest() {
        val running = turn("a", calls = listOf(call("c1", 0, "Working")), done = false)
        assertEquals(listOf("t-a", "c-a-c1", "a-a", "t-b"), keys(state(running, turn("b")))) // b has no log: the single legacy item
    }

    @Test
    fun omittedCallsGetAHeaderEvenOnTheNewestTurn() {
        val t = turn("a", calls = listOf(call("c1", 0)), count = 5)
        val h = feedEntries(state(t), emptyList(), true).filterIsInstance<FeedEntry.LogHeader>().single()
        assertEquals(4, h.omitted)
        assertEquals(5, h.count)
        assertTrue(!h.toggleable && h.expanded)
        assertEquals(listOf("t-a", "h-a", "c-a-c1", "a-a"), keys(state(t)))
    }

    @Test
    fun aTurnWithoutCallsOrTextIsOnlyItsHead() {
        assertEquals(listOf("t-a"), keys(state(turn("a", text = null))))
    }

    @Test
    fun chipsAndPendingKeepTheirKeysAndPlaceAfterTheTurn() {
        val s = state(turn("a", calls = listOf(call("c1", 0))), pending = listOf(PendingSend("p1", "x")))
        val chips = listOf(AgentChip("g1", 1, null, "a"), AgentChip("g2", 2, null, null))
        assertEquals(listOf("t-a", "c-a-c1", "a-a", "agent:g1", "agent:g2", "p-p1"), keys(s, chips))
    }

    @Test
    fun keysAreUniqueAndFeedKeysMatchTheEntries() {
        val t = turn("a", calls = (1..300).map { call("c$it", it % 3) }, interim = listOf(InterimTextDto(0, "x"), InterimTextDto(1, "y"), InterimTextDto(2, "z")))
        val s = state(t, turn("b", calls = listOf(call("c1", 0))), hasMore = true, expanded = setOf("a"))
        val entries = feedEntries(s, emptyList(), true)
        assertEquals(entries.size, entries.map { it.key }.toSet().size)
        val k = feedKeys(s, emptyList(), true)
        assertEquals(entries.size, k.count)
        assertEquals(entries.size + 1, k.expectedItems) // + the older-history loader
        assertEquals(entries.first().key, k.first)
        assertEquals(entries.last().key, k.last)
    }

    @Test
    fun anEmptyFeedHasNoEntries() {
        assertTrue(feedEntries(state(), emptyList(), true).isEmpty())
        assertEquals(0, feedKeys(state(), listOf(AgentChip("g", 1, null, null)), true).count)
    }

    @Test
    fun aMetaRootKeepsTodaysCountAndLastKey() {
        val s = state(turn("a", calls = listOf(call("c1", 0))), turn("b"))
        val k = feedKeys(s, emptyList(), showToolLog = false)
        assertEquals(2, k.count)
        assertEquals("t-b", k.last)
    }

    private val open = listOf(ActionDto("Open plan", "open_plan:1", "phone"), ActionDto("Rebuild", "rebuild", "pc"))

    @Test
    fun anActionsEntryFollowsTheTailAndPrecedesTheChips() {
        val s = state(turn("a", calls = listOf(call("c1", 0)), actions = open), turn("b"))
        // A finished turn's log is collapsed to its header (h-); the actions row follows the tail (a-), before the chips.
        assertEquals(listOf("t-a", "h-a", "a-a", "x-a", "agent:g1", "t-b"), keys(s, listOf(AgentChip("g1", 1, null, "a"))))
        val e = feedEntries(s, emptyList(), true).filterIsInstance<FeedEntry.Actions>().single()
        assertEquals(open, e.actions)
        assertEquals("actions", e.type)
    }

    @Test
    fun anActionsEntryFollowsALegacyHeadAndATurnWithoutText() {
        assertEquals(listOf("t-a", "x-a", "t-b"), keys(state(turn("a", actions = open), turn("b")), log = false))
        assertEquals(listOf("t-a", "x-a"), keys(state(turn("a", actions = open))))
        assertEquals(listOf("t-a", "c-a-c1", "x-a"), keys(state(turn("a", calls = listOf(call("c1", 0)), text = null, actions = open))))
    }

    @Test
    fun noActionsMeansNoActionsEntryAndEachTurnGetsOneUniqueKey() {
        assertTrue(feedEntries(state(turn("a"), turn("b")), emptyList(), true).none { it is FeedEntry.Actions })
        val entries = feedEntries(state(turn("a", actions = open), turn("b", actions = open)), emptyList(), true)
        assertEquals(listOf("x-a", "x-b"), entries.filterIsInstance<FeedEntry.Actions>().map { it.key })
        assertEquals(entries.size, entries.map { it.key }.toSet().size)
    }

    @Test
    fun contentTypesDifferPerKind() {
        val t = turn("a", done = false, calls = listOf(call("c1", 0)), interim = listOf(InterimTextDto(0, "x")))
        val types = feedEntries(state(t), emptyList(), true).map { it.type }
        assertEquals(listOf("head", "interim", "call", "tail"), types)
    }
}
