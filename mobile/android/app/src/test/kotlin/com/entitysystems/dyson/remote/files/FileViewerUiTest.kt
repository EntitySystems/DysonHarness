package com.entitysystems.dyson.remote.files

import android.graphics.Bitmap
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.ui.semantics.SemanticsProperties
import androidx.compose.ui.test.SemanticsMatcher
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.assertTextContains
import androidx.compose.ui.test.assertTextEquals
import androidx.compose.ui.test.hasContentDescription
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.res.stringResource
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.conversation.LocalMarkdownRenderer
import com.entitysystems.dyson.remote.protocol.WorkFileDto
import com.entitysystems.dyson.remote.ui.theme.DysonTheme
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class FileViewerUiTest {
    @get:Rule
    val compose = createComposeRule()

    /** The markdown library needs Java 21 and unit tests run on 17: render markdown as plain text here. */
    private fun setUi(content: @Composable () -> Unit) {
        compose.setContent {
            CompositionLocalProvider(LocalMarkdownRenderer provides { text, mod -> Text(text, mod) }) { DysonTheme(content) }
        }
    }

    private fun dto(path: String, kind: String, text: String? = null) =
        WorkFileDto(relativePath = path, fileName = path.substringAfterLast('/'), kind = kind, size = 2048, contentType = "application/x-test", text = text)

    private fun viewer(
        file: WorkFileDto,
        load: suspend (WorkFileDto) -> Bitmap? = { null },
        media: @Composable (WorkFileDto) -> Unit = { FileInfoCard(it) },
    ) = setUi { FileViewer(FileViewerState(file.relativePath, FilesLoad.Ready(file)), {}, {}, load, media) }

    @Test
    fun textShowsLineNumbersAndTheTruncatedBanner() {
        viewer(dto("src/a.cs", "text", "one\ntwo\nthree").copy(lineCount = 3000, textTruncated = true))
        compose.onAllNodesWithTag("S13.text.gutter").assertCountEquals(3)
        compose.onNodeWithText("two").assertExists()
        compose.onNodeWithTag("S13.truncated").assertExists()
        compose.onNodeWithText("Showing the first 256 KB").assertExists()
        compose.onNodeWithTag("S13.name").assertTextEquals("a.cs")
        compose.onNodeWithTag("S13.path").assertTextEquals("src/a.cs")
        compose.onNodeWithTag("S13.copy").assertExists()
    }

    @Test
    fun anUntruncatedTextHasNoBanner() {
        viewer(dto("a.txt", "text", "x"))
        compose.onAllNodesWithTag("S13.truncated").assertCountEquals(0)
    }

    @Test
    fun markdownIsRenderedAndTheToggleShowsTheSource() {
        viewer(dto("README.md", "markdown", "# Title"))
        compose.onNodeWithTag("S13.markdown").assertExists()
        compose.onAllNodesWithTag("S13.text").assertCountEquals(0)
        compose.onNodeWithText("Show source").assertExists()
        compose.onNodeWithTag("S13.toggle").performClick()
        compose.waitForIdle()
        compose.onNodeWithTag("S13.text").assertExists()
        compose.onAllNodesWithTag("S13.markdown").assertCountEquals(0)
        compose.onNodeWithText("Show rendered").assertExists()
        compose.onNodeWithTag("S13.toggle").performClick()
        compose.waitForIdle()
        compose.onNodeWithTag("S13.markdown").assertExists()
    }

    @Test
    fun anImageOpensTheZoomViewer() {
        val bmp = Bitmap.createBitmap(8, 8, Bitmap.Config.ARGB_8888).also { it.eraseColor(android.graphics.Color.RED) }
        viewer(dto("p.png", "image").copy(mediaToken = "t", etag = "e", width = 8, height = 8), load = { bmp })
        compose.waitForIdle()
        compose.onNodeWithTag("S13.image", useUnmergedTree = true).assertExists()
    }

    @Test
    fun aFailedImageShowsTheMediaError() {
        viewer(dto("p.png", "image").copy(mediaToken = "t", etag = "e"), load = { null })
        compose.waitForIdle()
        compose.onNodeWithText("Couldn't load this file").assertExists()
    }

    @Test
    fun theInfoCardShowsNameSizeTypeAndAPcIcon() {
        viewer(dto("dist/a.zip", "zip").copy(contentType = "application/zip"))
        compose.onNodeWithTag("S13.info").assertExists()
        compose.onNodeWithTag("S13.info.name").assertTextEquals("a.zip")
        compose.onNodeWithTag("S13.info.meta").assertTextContains("application/zip", substring = true)
        compose.onNodeWithTag("S13.info.pc", useUnmergedTree = true).assertExists()
    }

    @Test
    fun openOnPcIsDisabledAndSaysItRunsOnPcOnly() {
        viewer(dto("dist/a.zip", "zip"))
        val disabled = compose.onAllNodes(SemanticsMatcher.keyIsDefined(SemanticsProperties.Disabled), useUnmergedTree = true)
        assertTrue(disabled.fetchSemanticsNodes().size >= 2) // header + card
        val labelled = compose.onAllNodes(hasContentDescription("Runs on PC only", substring = true), useUnmergedTree = true)
        assertTrue(labelled.fetchSemanticsNodes().size >= 2)
        assertTrue(compose.onAllNodes(hasContentDescription("Open on PC. Runs on PC only"), useUnmergedTree = true).fetchSemanticsNodes().isNotEmpty())
    }

    @Test
    fun tooLargeAndUnknownKindsAreInfoCards() {
        viewer(dto("huge.png", "tooLarge"))
        compose.onNodeWithText("Too large to show on the phone").assertExists()
        compose.onNodeWithTag("S13.info").assertExists()
    }

    @Test
    fun anUnknownKindIsTheInfoCard() {
        viewer(dto("x.bin", "somethingNew"))
        compose.onNodeWithTag("S13.info").assertExists()
        compose.onNodeWithTag("S13.info.meta").assertTextContains("application/x-test", substring = true)
    }

    @Test
    fun videoUsesTheMediaSlotAndTheCardCanCarryCantPlayOnPhone() {
        viewer(dto("v.avi", "video").copy(contentType = "video/x-msvideo"), media = { FileInfoCard(it, stringResource(R.string.media_unplayable)) })
        compose.onNodeWithTag("S13.info.title").assertTextEquals("Can't play on phone")
        compose.onNodeWithTag("S13.info.name").assertTextEquals("v.avi")
        compose.onNodeWithTag("S13.info.meta").assertTextContains("video/x-msvideo", substring = true)
    }

    @Test
    fun loadingAndErrorStatesAreShown() {
        setUi {
            FileViewer(FileViewerState("a.txt", FilesLoad.Failed(FilesError(FilesError.Kind.Unavailable))), {}, {}, { null })
        }
        compose.onNodeWithText("Not available on this desktop version. Update Dyson on the PC.").assertExists()
        compose.onNodeWithTag("S0.b").assertExists()
    }

    @Test
    fun theCloseButtonCallsBack() {
        var closed = false
        setUi { FileViewer(FileViewerState("a.txt", FilesLoad.Ready(dto("a.txt", "text", "x"))), { closed = true }, {}, { null }) }
        compose.onNodeWithTag("S13.close").performClick()
        assertTrue(closed)
    }
}
