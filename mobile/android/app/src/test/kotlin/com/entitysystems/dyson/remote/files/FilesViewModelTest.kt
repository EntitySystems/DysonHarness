package com.entitysystems.dyson.remote.files

import android.graphics.Bitmap
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.hub.HubResult
import com.entitysystems.dyson.remote.net.HttpClients
import com.entitysystems.dyson.remote.protocol.ScratchFileDto
import com.entitysystems.dyson.remote.protocol.WorkDirectoryEntryDto
import com.entitysystems.dyson.remote.protocol.WorkDirectoryListingDto
import com.entitysystems.dyson.remote.protocol.WorkFileDto
import com.entitysystems.dyson.remote.testing.FakeDysonServer
import java.nio.file.Files
import java.util.ArrayDeque
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import kotlinx.coroutines.test.setMain
import mockwebserver3.MockResponse
import mockwebserver3.RecordedRequest
import okio.Buffer
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

private fun wf(path: String, kind: String = "text") = WorkFileDto(relativePath = path, fileName = path.substringAfterLast('/'), kind = kind, size = 10, text = "hi")

private class FakeFilesHub : FilesHub {
    val calls = mutableListOf<String>()
    val files = ArrayDeque<HubResult<WorkFileDto>>()
    var file: HubResult<WorkFileDto> = HubResult.Ok(wf("a.txt"))
    var listing: HubResult<WorkDirectoryListingDto> = HubResult.Ok(WorkDirectoryListingDto("", null, listOf(WorkDirectoryEntryDto("a.txt", "a.txt"))))
    var scratch: HubResult<ScratchFileDto> = HubResult.Ok(ScratchFileDto(7, "Notes", "# body"))

    override suspend fun getWorkFile(workDirectoryId: String, relativePath: String): HubResult<WorkFileDto> {
        calls += "file($workDirectoryId,$relativePath)"
        return files.pollFirst() ?: file
    }

    override suspend fun listWorkDirectoryEntries(workDirectoryId: String, relativePath: String): HubResult<WorkDirectoryListingDto> {
        calls += "dir($relativePath)"
        return listing
    }

    override suspend fun getScratchFile(workDirectoryId: String, scratchId: Long): HubResult<ScratchFileDto> {
        calls += "scratch($scratchId)"
        return scratch
    }
}

private class MediaOnce : FakeDysonServer() {
    val codes = ArrayDeque<Int>()
    override fun dispatchOther(request: RecordedRequest): MockResponse? {
        if (!request.url.encodedPath.startsWith("/api/remote/media/")) return null
        val code = codes.pollFirst() ?: 200
        return if (code != 200) MockResponse.Builder().code(code).build()
        else MockResponse.Builder().code(200).addHeader("Content-Type", "image/jpeg").body(Buffer().write(ByteArray(100))).build()
    }
}

@OptIn(ExperimentalCoroutinesApi::class)
@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class FilesViewModelTest {
    private val hub = FakeFilesHub()

    @Before fun setMain() = Dispatchers.setMain(StandardTestDispatcher())
    @After fun resetMain() = Dispatchers.resetMain()

    private fun cache(server: FakeDysonServer? = null) = WorkImageCache(
        Files.createTempDirectory("fvm").toFile(), "h1", HttpClients("t", false),
        { server?.endpoint() }, { FakeDysonServer.TOKEN },
        decode = { Bitmap.createBitmap(2, 2, Bitmap.Config.ARGB_8888) },
    )

    private fun TestScope.vm(images: WorkImageCache = cache()) = FilesViewModel(hub, "wd1", "h1", images).also { runCurrent() }

    private fun FilesViewModel.fileReady() = (state.value.file!!.file as FilesLoad.Ready).value

    @Test
    fun openFileLoadsTheFile() = runTest {
        val v = vm()
        v.open(FuncRoute.OpenFile("a.txt"))
        assertEquals(FilesLoad.Loading, v.state.value.file!!.file)
        runCurrent()
        assertEquals(listOf("file(wd1,a.txt)"), hub.calls)
        assertEquals("a.txt", v.fileReady().relativePath)
        v.closeFile()
        assertNull(v.state.value.file)
    }

    @Test
    fun openFolderListsAndNavigates() = runTest {
        val v = vm()
        v.open(FuncRoute.OpenFolder(""))
        runCurrent()
        assertEquals("", v.state.value.directory!!.path)
        assertTrue(v.state.value.directory!!.listing is FilesLoad.Ready)
        v.navigate("src/app")
        runCurrent()
        assertEquals("src/app", v.state.value.directory!!.path)
        assertEquals(listOf("dir()", "dir(src/app)"), hub.calls)
        v.closeDirectory()
        assertNull(v.state.value.directory)
    }

    @Test
    fun aFileFromADirectoryRowOpensOverTheSheet() = runTest {
        val v = vm()
        v.open(FuncRoute.OpenFolder("src"))
        runCurrent()
        v.openFile("src/a.txt")
        runCurrent()
        assertNotNull(v.state.value.directory)
        assertEquals("src/a.txt", v.state.value.file!!.path)
        v.closeFile()
        assertNotNull(v.state.value.directory) // back to the sheet
    }

    @Test
    fun openScratchLoadsTheBody() = runTest {
        val v = vm()
        v.open(FuncRoute.OpenScratch(7))
        runCurrent()
        assertEquals("# body", ((v.state.value.scratch!!.scratch) as FilesLoad.Ready).value.markdown)
        v.closeScratch()
        assertNull(v.state.value.scratch)
    }

    @Test
    fun planAndUrlRoutesAreNotHandledHere() = runTest {
        val v = vm()
        v.open(FuncRoute.OpenPlan(1))
        v.open(FuncRoute.OpenUrl("https://x.test"))
        runCurrent()
        assertEquals(FilesUiState(), v.state.value)
        assertTrue(hub.calls.isEmpty())
    }

    @Test
    fun aMissingMethodIsFeatureUnavailableOnEverySheet() = runTest {
        val missing = HubResult.Failed("Failed to invoke 'GetWorkFile' due to an error on the server. HubException: Method does not exist.")
        hub.file = missing
        hub.listing = missing
        hub.scratch = missing
        val v = vm()
        v.openFile("a.txt"); v.openDirectory(""); v.openScratch(1)
        runCurrent()
        val unavailable = FilesLoad.Failed(FilesError(FilesError.Kind.Unavailable))
        assertEquals(unavailable, v.state.value.file!!.file)
        assertEquals(unavailable, v.state.value.directory!!.listing)
        assertEquals(unavailable, v.state.value.scratch!!.scratch)
    }

    @Test
    fun serverAndOfflineErrorsAreDistinguishedAndRetryReloads() = runTest {
        hub.file = HubResult.Failed("Failed to invoke 'GetWorkFile' due to an error on the server. HubException: file_not_found")
        val v = vm()
        v.openFile("gone.txt")
        runCurrent()
        assertEquals(FilesLoad.Failed(FilesError(FilesError.Kind.Server, "file_not_found")), v.state.value.file!!.file)
        hub.file = HubResult.NotConnected
        v.retryFile()
        runCurrent()
        assertEquals(FilesLoad.Failed(FilesError(FilesError.Kind.Offline)), v.state.value.file!!.file)
        hub.file = HubResult.Ok(wf("gone.txt"))
        v.retryFile()
        runCurrent()
        assertEquals("gone.txt", v.fileReady().relativePath)
    }

    @Test
    fun aLateResultForAClosedOrReplacedFileIsDropped() = runTest {
        val v = vm()
        v.openFile("a.txt")
        v.closeFile()
        runCurrent()
        assertNull(v.state.value.file)
    }

    @Test
    fun refreshTokenCallsGetWorkFileOnceAndUpdatesTheOpenFile() = runTest {
        val v = vm()
        v.openFile("p.png")
        runCurrent()
        hub.files.add(HubResult.Ok(wf("p.png", "image").copy(mediaToken = "new", etag = "e2")))
        val fresh = v.refreshToken("p.png")
        assertEquals("new", fresh!!.mediaToken)
        assertEquals("new", v.fileReady().mediaToken)
        assertEquals(2, hub.calls.size)
        hub.file = HubResult.NotConnected
        assertNull(v.refreshToken("p.png"))
    }

    @Test
    fun anExpiredImageTokenIsRefreshedOnceAndRetried() = runTest {
        val server = MediaOnce().also { it.start() }
        try {
            server.codes.add(404)
            val v = vm(cache(server))
            hub.files.add(HubResult.Ok(wf("p.png", "image").copy(mediaToken = "fresh", etag = "e1")))
            val bitmap = v.loadImage(wf("p.png", "image").copy(mediaToken = "stale", etag = "e1"))
            assertNotNull(bitmap)
            assertEquals(2, server.requests.filter { it.path.startsWith("/api/remote/media/") }.size)
            assertEquals("/api/remote/media/fresh", server.requests.last().path)
            assertEquals(1, hub.calls.size)
        } finally {
            server.close()
        }
    }

    @Test
    fun anImageWithoutATokenFailsWithoutARequest() = runTest {
        val v = vm()
        assertNull(v.loadImage(wf("p.png", "image")))
        assertTrue(hub.calls.isEmpty())
    }
}
