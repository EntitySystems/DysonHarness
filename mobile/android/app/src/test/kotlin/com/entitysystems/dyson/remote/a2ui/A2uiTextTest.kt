package com.entitysystems.dyson.remote.a2ui

import android.graphics.Bitmap
import androidx.compose.foundation.clickable
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalUriHandler
import androidx.compose.ui.platform.UriHandler
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.longClick
import androidx.compose.ui.test.onAllNodesWithContentDescription
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTouchInput
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.conversation.LocalMarkdownRenderer
import com.entitysystems.dyson.remote.files.WorkImage
import com.entitysystems.dyson.remote.protocol.A2uiMediaDto
import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.ui.theme.DysonTheme
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class A2uiTextTest {
    @get:Rule
    val compose = createComposeRule()

    private fun surface(json: String): JsonObject = DysonJson.parseToJsonElement(json).jsonObject

    // The mikepenz renderer needs JDK 21 classes the Robolectric JVM lacks: swap the app's markdown seam for a plain Text, as the other UI tests do.
    private fun show(json: String, ctx: A2uiContext = A2uiContext.Inert, md: @Composable (String, Modifier) -> Unit = { t, m -> Text(t, m) }, outer: @Composable (@Composable () -> Unit) -> Unit = { it() }) =
        compose.setContent { CompositionLocalProvider(LocalMarkdownRenderer provides md) { DysonTheme { outer { A2uiSurface(surface(json), "t1", ctx) } } } }

    @Test
    fun textResolvesPathBindingAndFormatString() {
        val d = "$"
        show(
            """{"surfaceId":"s","revision":1,"dataModel":{"v":"a"},"components":[
              {"id":"root","component":"Column","children":["p","f"]},
              {"id":"p","component":"Text","text":{"@path":"/v"}},
              {"id":"f","component":"Text","text":{"@call":"formatString","args":{"value":"Hi ${d}{/v}!"}}}]}""",
        )
        compose.onNodeWithText("a").assertExists()
        compose.onNodeWithText("Hi a!").assertExists()
    }

    @Test
    fun markdownLinkIsInertAndImagesShowAltText() {
        val opened = mutableListOf<String>()
        val recorder = object : UriHandler {
            override fun openUri(uri: String) { opened += uri }
        }
        // The stand-in renderer opens a link on tap through the ambient UriHandler, like the real one does.
        val md: @Composable (String, Modifier) -> Unit = { t, m ->
            val uri = LocalUriHandler.current
            Text(t, m.clickable { uri.openUri("https://example.com") })
        }
        show(
            """{"surfaceId":"s","revision":1,"components":[{"id":"root","component":"Markdown","text":"[golink](https://example.com) ![logoalt](https://example.com/a.png)"}]}""",
            md = md,
            outer = { content -> CompositionLocalProvider(LocalUriHandler provides recorder) { content() } },
        )
        compose.onNodeWithText("golink", substring = true).performClick()
        compose.waitForIdle()
        assertTrue("an agent markdown link never opens: $opened", opened.isEmpty())
        compose.onNodeWithText("logoalt", substring = true).assertExists()
        compose.onNodeWithText("https://example.com/a.png", substring = true).assertDoesNotExist()
    }

    @Test
    fun linkRoutesOnlyValidatedFuncs() {
        val funcs = mutableListOf<String>()
        show(
            """{"surfaceId":"s","revision":1,"components":[
              {"id":"root","component":"Column","children":["a","b","c"]},
              {"id":"a","component":"Link","text":"LinkA","href":"open_url:https://example.com"},
              {"id":"b","component":"Link","text":"LinkB","href":"javascript:alert(1)"},
              {"id":"c","component":"Link","text":"LinkC","href":"https://example.com/docs"}]}""",
            A2uiContext(onFunc = { funcs += it }),
        )
        compose.onNodeWithText("LinkA").performClick()
        assertEquals(listOf("open_url:https://example.com"), funcs)
        compose.onNodeWithText("LinkB").performClick()
        assertEquals("a javascript: href never reaches the router", 1, funcs.size)
        compose.onNodeWithText("LinkC").performClick()
        assertEquals("open_url:https://example.com/docs", funcs.last())
    }

    @Test
    fun safeFuncRules() {
        assertEquals(null, a2uiSafeFunc("open_url:javascript:alert(1)"))
        assertEquals(null, a2uiSafeFunc("intent://x"))
        assertEquals("open_plan:7", a2uiSafeFunc("open_plan:7"))
        assertEquals("example.com", a2uiHost("https://www.Example.com/x"))
    }

    @Test
    fun tooltipShowsOnLongPress() {
        compose.setContent { DysonTheme { RenderExample("Tooltip") } }
        compose.onNodeWithText("tip").assertDoesNotExist()
        compose.onNodeWithTag("a2ui:Tooltip").performTouchInput { longClick() }
        compose.waitUntil(5_000) { compose.onAllNodesWithText("tip").fetchSemanticsNodes().isNotEmpty() }
    }

    @Test
    fun videoEmbedOpensOnlyHttpUrls() {
        val funcs = mutableListOf<String>()
        show(
            """{"surfaceId":"s","revision":1,"components":[{"id":"root","component":"VideoEmbed","url":"https://www.example.com/v","title":"Clip"}]}""",
            A2uiContext(onFunc = { funcs += it }),
        )
        compose.onNodeWithText("example.com").assertExists()
        compose.onNodeWithText("Open").performClick()
        assertEquals(listOf("open_url:https://www.example.com/v"), funcs)
    }

    private class FakeMedia : A2uiMediaHooks {
        val loaded = mutableListOf<String>()
        override suspend fun loadImage(relativePath: String, media: A2uiMediaDto): WorkImage {
            loaded += relativePath
            return WorkImage.Loaded(Bitmap.createBitmap(4, 4, Bitmap.Config.ARGB_8888))
        }

        @Composable
        override fun Player(relativePath: String, media: A2uiMediaDto, modifier: Modifier) = Unit
    }

    @Test
    fun galleryLoadsDecoratedPathsErrorsAndNeverLoadsUrls() {
        val media = FakeMedia()
        show(
            """{"surfaceId":"s","revision":1,"components":[{"id":"root","component":"Column","children":["g1","g2","g3"]},
              {"id":"g1","component":"ImageGallery","images":[{"path":"c.jpg","alt":"Cat"}],
                "@media":{"c.jpg":{"token":"tk","contentType":"image/jpeg","size":1,"kind":"image"}}},
              {"id":"g2","component":"ImageGallery","images":[{"path":"bad.png"}],"@mediaError":{"bad.png":"Too big for the phone"}},
              {"id":"g3","component":"ImageGallery","images":["https://example.com/a.png"]}]}""",
            A2uiContext(media = media),
        )
        compose.waitUntil(5_000) { compose.onAllNodesWithContentDescription("Cat").fetchSemanticsNodes().isNotEmpty() }
        compose.onNodeWithContentDescription("Cat").assertExists()
        compose.onNodeWithText("Too big for the phone").assertExists()
        compose.onNodeWithText("image not loaded").assertExists()
        assertEquals("only the decorated path is fetched", listOf("c.jpg"), media.loaded)
    }

    @Test
    fun everyTextExampleRendersItsNode() {
        val names = textRenderers.keys.toList()
        var name by mutableStateOf(names.first())
        compose.setContent {
            CompositionLocalProvider(LocalMarkdownRenderer provides { t, m -> Text(t, m) }) { DysonTheme { key(name) { RenderExample(name) } } }
        }
        for (n in names) {
            name = n
            compose.waitForIdle()
            compose.onNodeWithTag("a2ui:$n").assertExists()
            compose.onNodeWithTag("S6.k1").assertDoesNotExist()
        }
    }
}
