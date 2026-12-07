package com.entitysystems.dyson.remote.share

import com.entitysystems.dyson.remote.hub.ConnState
import com.entitysystems.dyson.remote.hub.HubResult
import com.entitysystems.dyson.remote.net.ApiResult
import com.entitysystems.dyson.remote.protocol.SendPromptResult
import com.entitysystems.dyson.remote.protocol.SessionDto
import com.entitysystems.dyson.remote.protocol.WorkDirectoryDto
import com.entitysystems.dyson.remote.storage.PairedHost
import java.io.File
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
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

@OptIn(ExperimentalCoroutinesApi::class)
class ShareViewModelTest {
    private val conn = MutableStateFlow<ConnState>(ConnState.Connected)
    private val epoch = MutableStateFlow(1)
    private val tmp = File(System.getProperty("java.io.tmpdir"), "share-vm-${System.nanoTime()}")

    @Before fun setMain() = Dispatchers.setMain(StandardTestDispatcher())
    @After fun resetMain() { Dispatchers.resetMain(); tmp.deleteRecursively() }

    private fun host(id: String, token: Boolean = true) =
        PairedHost(id, "PC $id", "10.0.0.1", 47100, "ab", 1, tokenCiphertext = if (token) "ct" else null)

    private class FakeHub : ShareHub {
        var dirs: HubResult<List<WorkDirectoryDto>> = HubResult.Ok(
            listOf(
                WorkDirectoryDto("old", "Old", "/old", "2026-01-01T00:00:00Z"),
                WorkDirectoryDto("new", "New", "/new", "2026-03-01T00:00:00Z"),
            ),
        )
        var open: HubResult<SessionDto> = HubResult.Ok(SessionDto("meta1", null, "Meta Agent", "Idle", isMetaAgent = true))
        var send: HubResult<SendPromptResult> = HubResult.Ok(SendPromptResult("t1"))
        val calls = mutableListOf<String>()
        override suspend fun listWorkDirectories() = dirs
        override suspend fun openMetaSession(workDirectoryId: String) = open.also { calls += "open:$workDirectoryId" }
        override suspend fun sendPrompt(sessionId: String, text: String, clientMessageId: String?) = send.also { calls += "prompt:$sessionId:$text:$clientMessageId" }
        override suspend fun sendPromptWithUploads(sessionId: String, text: String?, clientMessageId: String?, uploadIds: List<String>) =
            send.also { calls += "uploads:$sessionId:$text:$clientMessageId:${uploadIds.joinToString(",")}" }
    }

    private class FakeUpload : ShareUpload {
        val results = ArrayDeque<ApiResult<UploadedFile>>()
        val names = mutableListOf<String>()
        override suspend fun upload(host: PairedHost, file: File, name: String, onProgress: (Long) -> Unit): ApiResult<UploadedFile> {
            names += name
            onProgress(file.length())
            return results.removeFirstOrNull() ?: ApiResult.Ok(UploadedFile("up-${names.size}", name, file.length()))
        }
    }

    private fun item(id: String, size: Long = 10, issue: ShareIssue? = null): ShareItem {
        tmp.mkdirs()
        val f = File(tmp, id).apply { writeBytes(ByteArray(size.toInt())) }
        return ShareItem(id, if (issue == null) f else null, "$id.pdf", "application/pdf", size, issue)
    }

    private fun vm(
        hosts: List<PairedHost> = listOf(host("h1")),
        hub: FakeHub = FakeHub(),
        up: FakeUpload = FakeUpload(),
        last: String? = null,
        selected: MutableList<String> = mutableListOf(),
        input: ShareInput = ShareInput("hello", emptyList()),
    ) = ShareViewModel(
        loadHosts = { hosts }, lastHostId = { last }, selectHost = { selected += it.id },
        connState = conn, connectedEpoch = epoch, hub = hub, uploader = up, workDir = tmp,
        io = Dispatchers.Unconfined, newMessageId = { "cm-1" },
    ).also { it.read { input } }

    @Test
    fun notPairedWhenNoHostHasAToken() = runTest {
        val v = vm(hosts = listOf(host("h1", token = false)))
        runCurrent()
        assertEquals(SharePhase.NotPaired, v.state.value.phase)
        assertFalse(v.state.value.canSend)
    }

    @Test
    fun pickingPreselectsLastHostAndMostRecentWorkDirectory() = runTest {
        val selected = mutableListOf<String>()
        val v = vm(hosts = listOf(host("h1"), host("h2")), last = "h2", selected = selected)
        runCurrent()
        val s = v.state.value
        assertEquals(SharePhase.Picking, s.phase)
        assertEquals("h2", s.hostId)
        assertEquals(listOf("h2"), selected)
        assertEquals("new", s.dirId) // most recently opened first
        assertEquals("hello", s.text)
        assertTrue(s.canSend)
        v.onHost("h1")
        assertEquals(listOf("h2", "h1"), selected)
        assertNull(v.state.value.dirId) // the old host's directories are gone until the new list arrives
    }

    @Test
    fun cannotSendWhenNothingToSendOrTooLongOrAnItemIsTooLarge() = runTest {
        val v = vm(input = ShareInput("", listOf(item("a", issue = ShareIssue.TooLarge))))
        runCurrent()
        assertFalse(v.state.value.canSend)
        v.onRemove("a")
        assertFalse(v.state.value.canSend) // empty: no text, no files
        v.onText("x".repeat(20_001))
        assertFalse(v.state.value.canSend)
        v.onText("ok")
        assertTrue(v.state.value.canSend)
    }

    @Test
    fun moreThanEightFilesBlockSendUntilRemoved() = runTest {
        val v = vm(input = ShareInput("", (1..9).map { item("f$it") }))
        runCurrent()
        assertEquals(ShareIssue.OverCount, v.state.value.issueOf(8))
        assertFalse(v.state.value.canSend)
        v.onRemove("f9")
        assertTrue(v.state.value.canSend)
    }

    @Test
    fun uploadsEachFileThenSendsOnceAndEndsDoneWithTheTarget() = runTest {
        val hub = FakeHub()
        val up = FakeUpload()
        val v = vm(hub = hub, up = up, input = ShareInput("see these", listOf(item("a"), item("b"))))
        runCurrent()
        v.onSend()
        assertEquals(SharePhase.Uploading, v.state.value.phase)
        runCurrent()
        assertEquals(listOf("a.pdf", "b.pdf"), up.names)
        assertEquals(listOf("open:new", "uploads:meta1:see these:cm-1:up-1,up-2"), hub.calls)
        assertEquals(SharePhase.Done, v.state.value.phase)
        assertEquals(ShareTarget("h1", "new", "meta1"), v.state.value.target)
    }

    @Test
    fun textOnlyUsesSendPromptWithNoUpload() = runTest {
        val hub = FakeHub()
        val up = FakeUpload()
        val v = vm(hub = hub, up = up)
        runCurrent()
        v.onSend()
        runCurrent()
        assertTrue(up.names.isEmpty())
        assertEquals(listOf("open:new", "prompt:meta1:hello:cm-1"), hub.calls)
        assertEquals(SharePhase.Done, v.state.value.phase)
    }

    @Test
    fun oldDesktopUploadRouteIsAnUpdateErrorAndRetryKeepsTheText() = runTest {
        val up = FakeUpload().apply { results += ApiResult.NotFound }
        val hub = FakeHub()
        val v = vm(hub = hub, up = up, input = ShareInput("keep me", listOf(item("a"))))
        runCurrent()
        v.onSend()
        runCurrent()
        assertEquals(SharePhase.Error, v.state.value.phase)
        assertEquals(ShareErrorKind.UpdateDesktop, v.state.value.error?.kind)
        assertEquals("keep me", v.state.value.text)
        v.onSend() // Retry
        runCurrent()
        assertEquals(SharePhase.Done, v.state.value.phase)
        assertEquals(2, up.names.size)
    }

    @Test
    fun retryDoesNotUploadAlreadyUploadedFilesAgain() = runTest {
        val hub = FakeHub().apply { send = HubResult.NotConnected }
        val up = FakeUpload()
        val v = vm(hub = hub, up = up, input = ShareInput("t", listOf(item("a"))))
        runCurrent()
        v.onSend()
        runCurrent()
        assertEquals(ShareErrorKind.Offline, v.state.value.error?.kind)
        hub.send = HubResult.Ok(SendPromptResult("t1"))
        v.onSend()
        runCurrent()
        assertEquals(listOf("a.pdf"), up.names)
        assertEquals(SharePhase.Done, v.state.value.phase)
    }

    @Test
    fun switchingHostForgetsUploadIdsSoFilesGoUpAgain() = runTest {
        val hub = FakeHub().apply { send = HubResult.NotConnected }
        val up = FakeUpload()
        val v = vm(hosts = listOf(host("h1"), host("h2")), hub = hub, up = up, last = "h1", input = ShareInput("t", listOf(item("a"))))
        runCurrent()
        v.onSend()
        runCurrent()
        assertEquals(SharePhase.Error, v.state.value.phase)
        assertEquals("up-1", v.state.value.items.single().uploadId)
        v.onHost("h2")
        assertNull(v.state.value.items.single().uploadId)
        epoch.value += 1 // the new host connects: its directories load again
        runCurrent()
        hub.send = HubResult.Ok(SendPromptResult("t1"))
        v.onSend()
        runCurrent()
        assertEquals(listOf("a.pdf", "a.pdf"), up.names)
        assertEquals(SharePhase.Done, v.state.value.phase)
    }

    @Test
    fun emptyFileKeepsSendDisabled() = runTest {
        val v = vm(input = ShareInput("hi", listOf(ShareItem("e", null, "e.txt", "text/plain", 0, ShareIssue.Empty))))
        runCurrent()
        assertEquals(ShareIssue.Empty, v.state.value.issueOf(0))
        assertFalse(v.state.value.canSend)
        v.onRemove("e")
        assertTrue(v.state.value.canSend)
    }

    @Test
    fun errorMappingCoversEveryOutcome() {
        assertEquals(ShareErrorKind.BadFile, apiError(ApiResult.HttpError(400, null)).kind)
        assertEquals(ShareErrorKind.Server, apiError(ApiResult.HttpError(500, null)).kind)
        assertEquals(ShareErrorKind.TooLarge, apiError(ApiResult.HttpError(413, null)).kind)
        assertEquals(ShareErrorKind.TooMany, apiError(ApiResult.RateLimited(5, false)).kind)
        assertEquals(ShareErrorKind.Unpaired, apiError(ApiResult.Unauthorized(false)).kind)
        assertEquals(ShareErrorKind.Offline, apiError(ApiResult.Unreachable).kind)
        assertEquals(ShareErrorKind.UpdateDesktop, hubError(HubResult.Failed("HubException: Method does not exist.")).kind)
        val desktop = hubError(HubResult.Failed("HubException: Open this session on the desktop first."))
        assertEquals(ShareErrorKind.Desktop, desktop.kind)
        assertEquals("Open this session on the desktop first.", desktop.message)
    }

    @Test
    fun revokedConnectionShowsUnpairedAndBlocksSend() = runTest {
        val v = vm()
        runCurrent()
        conn.value = ConnState.Unauthorized
        runCurrent()
        assertEquals(ShareErrorKind.Unpaired, v.state.value.blocked?.kind)
        assertFalse(v.state.value.canSend)
    }

    @Test
    fun clearingTheViewModelWipesTheCacheCopies() = runTest {
        val v = vm(input = ShareInput("", listOf(item("a"))))
        runCurrent()
        assertTrue(tmp.exists())
        v.wipe() // what onCleared does
        assertFalse(tmp.exists())
    }
}
