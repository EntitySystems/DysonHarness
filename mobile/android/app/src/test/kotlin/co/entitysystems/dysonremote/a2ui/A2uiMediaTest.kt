package co.entitysystems.dysonremote.a2ui

import android.graphics.Bitmap
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.test.ext.junit.runners.AndroidJUnit4
import co.entitysystems.dysonremote.files.WorkImage
import co.entitysystems.dysonremote.protocol.A2uiMediaDto
import co.entitysystems.dysonremote.protocol.DysonJson
import co.entitysystems.dysonremote.ui.theme.DysonTheme
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class A2uiMediaTest {
    @get:Rule
    val compose = createComposeRule()

    private fun setUi(content: @androidx.compose.runtime.Composable () -> Unit) = compose.setContent {
        androidx.compose.runtime.CompositionLocalProvider(co.entitysystems.dysonremote.conversation.LocalMarkdownRenderer provides { t, m -> androidx.compose.material3.Text(t, m) }) { DysonTheme { content() } }
    }

    private fun show(component: String, ctx: A2uiContext) {
        val json = """{"surfaceId":"s","revision":1,"dataModel":{},"components":[$component]}"""
        setUi { A2uiSurface(DysonJson.parseToJsonElement(json).jsonObject, "t1", ctx) }
    }

    @Test
    fun everyMediaExampleRendersItsNode() {
        val names = mediaRenderers.keys.toList()
        var name by mutableStateOf(names.first())
        setUi { key(name) { RenderExample(name) } }
        for (n in names) {
            name = n
            compose.waitForIdle()
            compose.onNodeWithTag("a2ui:$n").assertExists()
            compose.onNodeWithTag("S6.k1").assertDoesNotExist()
        }
    }

    @Test
    fun audioUrlOnlyPlaysPublicHosts() {
        assertEquals("https://example.com/a.mp3", A2uiAudioUrl.playable("https://example.com/a.mp3"))
        assertEquals("https://example.com/a", A2uiAudioUrl.playable("open_url:https://example.com/a"))
        assertEquals("http://8.8.8.8/a", A2uiAudioUrl.playable("http://8.8.8.8/a"))
        for (bad in listOf(
            "http://localhost/a", "http://127.0.0.1/a", "http://192.168.1.2/a", "http://10.0.0.1/a", "http://172.16.0.1/a",
            "http://169.254.1.1/a", "http://100.64.0.1/a", "http://127.1/a", "https://0177.0.0.1/a", "https://010.0.0.1/a", "http://0x7f.0.0.1/a", "http://printer.local/a",
            "http://intranet/a", "http://nas.home.arpa/a", "http://[::1]/a", "https://user:pw@example.com/a",
            "ftp://example.com/a", "file:///a", "javascript:alert(1)", "", "not a url",
        )) assertNull(bad, A2uiAudioUrl.playable(bad))
    }

    @Test
    fun mediaFuncKeepsBuiltinsAndWrapsHttpOnly() {
        assertEquals("open_plan:3", a2uiMediaFunc("open_plan:3"))
        assertEquals("open_url:https://example.com", a2uiMediaFunc("https://example.com"))
        assertEquals("", a2uiMediaFunc("javascript:alert(1)"))
        assertEquals("example.com", a2uiMediaHost("https://Example.com/x"))
        assertEquals("example.org", a2uiMediaHost("", "Example.org"))
        assertEquals("1.5 KB", a2uiMediaSize(1536))
    }

    @Test
    fun urlImageIsNeverLoadedAndShowsItsText() {
        var loads = 0
        val hooks = object : A2uiMediaHooks {
            override suspend fun loadImage(relativePath: String, media: A2uiMediaDto): WorkImage { loads++; return WorkImage.Failed }
            @androidx.compose.runtime.Composable
            override fun Player(relativePath: String, media: A2uiMediaDto, modifier: androidx.compose.ui.Modifier) = Unit
        }
        setUi { RenderExample("Image", A2uiContext(media = hooks)) }
        compose.waitForIdle()
        compose.onNodeWithText("d").assertExists()
        assertEquals(0, loads)
    }

    @Test
    fun decoratedImageLoadsAndZoomsOnTap() {
        val hooks = object : A2uiMediaHooks {
            override suspend fun loadImage(relativePath: String, media: A2uiMediaDto): WorkImage =
                WorkImage.Loaded(Bitmap.createBitmap(4, 4, Bitmap.Config.ARGB_8888))
            @androidx.compose.runtime.Composable
            override fun Player(relativePath: String, media: A2uiMediaDto, modifier: androidx.compose.ui.Modifier) = Unit
        }
        show("""{"id":"root","component":"Image","path":"x.png","@media":{"token":"tk","kind":"image","contentType":"image/png","size":4}}""", A2uiContext(media = hooks))
        compose.waitForIdle()
        compose.onNodeWithTag("a2ui:Image.zoom").assertDoesNotExist()
        compose.onNodeWithTag("a2ui:Image.bitmap", useUnmergedTree = true).assertExists()
        compose.onNodeWithTag("a2ui:Image").performClick()
        compose.waitForIdle()
        compose.onNodeWithTag("a2ui:Image.zoom", useUnmergedTree = true).assertExists()
    }

    @Test
    fun mediaErrorTextShowsInsteadOfTheImage() {
        show("""{"id":"root","component":"Image","path":"x.png","@mediaError":"Too large to show"}""", A2uiContext.Inert)
        compose.onNodeWithText("Too large to show").assertExists()
    }

    @Test
    fun linkCardOpenRoutesTheUrlThroughOnFunc() {
        val funcs = mutableListOf<String>()
        show("""{"id":"root","component":"LinkCard","url":"https://example.com","title":"Site"}""", A2uiContext(onFunc = { funcs += it }))
        compose.onNodeWithText("Site").assertExists()
        compose.onNodeWithText("Open").performClick()
        assertEquals(listOf("open_url:https://example.com"), funcs)
    }

    @Test
    fun linkCardWithAnUnsafeUrlHasNoWorkingOpen() {
        val funcs = mutableListOf<String>()
        show("""{"id":"root","component":"LinkCard","url":"javascript:alert(1)","title":"Site"}""", A2uiContext(onFunc = { funcs += it }))
        compose.onNodeWithText("Open").performClick()
        assertTrue(funcs.isEmpty())
    }

    @Test
    fun citationMarkerTogglesThePanelWithAnOpenButton() {
        val funcs = mutableListOf<String>()
        setUi { RenderExample("Citation", A2uiContext(onFunc = { funcs += it })) }
        compose.onNodeWithTag("a2ui:Citation.panel").assertDoesNotExist()
        compose.onNodeWithTag("a2ui:Citation.marker").performClick()
        compose.waitForIdle()
        compose.onNodeWithTag("a2ui:Citation.panel").assertExists()
        compose.onNodeWithText("Open").performClick()
        assertEquals(listOf("open_plan:3"), funcs)
    }

    @Test
    fun entityCardShowsOpenAndAtMostThreeActions() {
        val funcs = mutableListOf<String>()
        show(
            """{"id":"root","component":"EntityCard","title":"T","href":"https://example.com","rating":3.7,"actions":[
              {"label":"a1","href":"open_file:a.md"},{"label":"a2","href":"open_plan:1"},{"label":"a3","href":"open_scratch:2"},{"label":"a4","href":"open_plan:9"}]}""",
            A2uiContext(onFunc = { funcs += it }),
        )
        compose.onNodeWithText("a3").assertExists()
        compose.onNodeWithText("a4").assertDoesNotExist()
        compose.onNodeWithText("a1").performClick()
        compose.onNodeWithText("Open").performClick()
        assertEquals(listOf("open_file:a.md", "open_url:https://example.com"), funcs)
    }

    @Test
    fun audioWithAPrivateUrlFallsBackToTheLinkCard() {
        show("""{"id":"root","component":"AudioPlayer","url":"http://192.168.1.2/a.mp3","title":"Song"}""", A2uiContext.Inert)
        compose.onNodeWithText("Song").assertExists()
        compose.onNodeWithTag("a2ui:AudioPlayer.play").assertDoesNotExist()
    }

    @Test
    fun audioWithAPublicUrlWaitsForThePlayTap() {
        show("""{"id":"root","component":"AudioPlayer","url":"https://example.com/a.mp3"}""", A2uiContext.Inert)
        compose.onNodeWithTag("a2ui:AudioPlayer.play").assertExists()
    }
}
