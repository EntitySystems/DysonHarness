package com.entitysystems.dyson.remote.conversation

import com.entitysystems.dyson.remote.protocol.SessionDto
import org.junit.Assert.assertEquals
import org.junit.Test

class ConversationTitleTest {
    private fun session(meta: Boolean, title: String?, mode: String = if (meta) "Meta Agent" else "Work") =
        SessionDto(id = "s", title = title, agentMode = mode, status = "Active", isMetaAgent = meta)

    private fun title(s: SessionDto?, wd: String?) = conversationTitle(s, wd, { "Meta - $it" }, "Meta")

    @Test fun metaRootReadsMetaDashWorkDirectory() = assertEquals("Meta - DysonHarness", title(session(true, "ignored"), "DysonHarness"))
    @Test fun metaRootWithoutTheNameYetIsJustMeta() {
        assertEquals("Meta", title(session(true, null), null))
        assertEquals("Meta", title(session(true, null), "  "))
    }
    @Test fun otherSessionsKeepTheirTitle() = assertEquals("Fix build", title(session(false, "Fix build"), "DysonHarness"))
    @Test fun untitledOtherSessionFallsBackToAgentMode() = assertEquals("Work", title(session(false, null), "DysonHarness"))
    @Test fun noSessionRowYetIsEmpty() = assertEquals("", title(null, "DysonHarness"))
}
