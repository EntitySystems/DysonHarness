package com.entitysystems.dyson.remote.sessions

import com.entitysystems.dyson.remote.hub.ConnState
import com.entitysystems.dyson.remote.hub.HubResult
import com.entitysystems.dyson.remote.protocol.SessionDto
import com.entitysystems.dyson.remote.protocol.WorkDirectoryDto
import com.entitysystems.dyson.remote.workdirs.WorkDirsViewModel
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import kotlinx.coroutines.test.setMain
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

@OptIn(ExperimentalCoroutinesApi::class)
class SessionsViewModelTest {
    private val conn = MutableStateFlow<ConnState>(ConnState.Connecting)
    private val epoch = MutableStateFlow(0)

    @Before fun setMain() = Dispatchers.setMain(StandardTestDispatcher())
    @After fun resetMain() = Dispatchers.resetMain()

    private fun s(id: String, meta: Boolean = false, at: String? = null) =
        SessionDto(id, id, if (meta) "Meta Agent" else "Work", "Idle", isMetaAgent = meta, lastActivityUtc = at)

    @Test
    fun metaSectionAndLatestActivityFirstAndRefreshAfterReconnect() = runTest {
        var loads = 0
        var data = listOf(s("old", at = "2026-01-01T00:00:00Z"), s("meta", meta = true), s("new", at = "2026-02-01T00:00:00Z"), s("none"))
        val v = SessionsViewModel({ loads++; HubResult.Ok(data) }, conn, epoch)
        runCurrent()
        assertEquals(0, loads) // not connected yet
        assertTrue(v.state.value.loading)
        conn.value = ConnState.Connected
        epoch.value = 1
        runCurrent()
        assertEquals(1, loads)
        assertEquals(listOf("meta"), v.state.value.meta.map { it.id })
        assertEquals(listOf("new", "old", "none"), v.state.value.other.map { it.id })
        data = listOf(s("only"))
        epoch.value = 2
        runCurrent()
        assertEquals(2, loads)
        assertEquals(listOf("only"), v.state.value.other.map { it.id })
    }

    @Test
    fun failureShowsErrorAndRefreshRecovers() = runTest {
        var ok = false
        val v = SessionsViewModel({ if (ok) HubResult.Ok(listOf(s("a"))) else HubResult.Failed("x") }, conn, epoch)
        conn.value = ConnState.Connected
        runCurrent()
        assertTrue(v.state.value.error)
        assertFalse(v.state.value.loading)
        ok = true
        v.onRefresh()
        runCurrent()
        assertFalse(v.state.value.error)
        assertEquals(1, v.state.value.other.size)
    }

    @Test
    fun workDirsAreSortedByLastOpenedWithNeverOpenedLast() = runTest {
        val dirs = listOf(
            WorkDirectoryDto("a", "A", "/a", null),
            WorkDirectoryDto("b", "B", "/b", "2026-01-01T00:00:00Z"),
            WorkDirectoryDto("c", "C", "/c", "2026-03-01T00:00:00Z"),
        )
        val v = WorkDirsViewModel({ HubResult.Ok(dirs) }, conn, epoch)
        conn.value = ConnState.Connected
        runCurrent()
        assertEquals(listOf("c", "b", "a"), v.state.value.items.map { it.id })
    }
}
