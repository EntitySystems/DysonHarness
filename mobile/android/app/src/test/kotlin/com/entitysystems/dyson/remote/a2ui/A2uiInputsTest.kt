package com.entitysystems.dyson.remote.a2ui

import androidx.compose.foundation.layout.Column
import androidx.compose.material3.Text
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.assertIsEnabled
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.assertIsNotEnabled
import androidx.compose.ui.test.assertTextEquals
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performSemanticsAction
import androidx.compose.ui.test.performTextClearance
import androidx.compose.ui.test.performTextInput
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.ui.theme.DysonTheme
import java.time.LocalDate
import java.time.LocalDateTime
import java.time.LocalTime
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class A2uiInputsTest {
    @get:Rule
    val compose = createComposeRule()

    /** The input group plus a Text and two probes that print a binding (`Probe` as a string, `ProbeList` as a comma-joined list). */
    private val renderers: Map<String, A2uiRenderer> = inputRenderers + mapOf(
        "Text" to { n -> Text(n.string("text")) },
        "Probe" to { n -> Text(n.string("value"), Modifier.testTag("probe")) },
        "ProbeList" to { n -> Text(n.stringList("value").joinToString(","), Modifier.testTag("probe")) },
    )

    private fun surface(root: String, extra: String, model: String = "{}"): JsonObject = DysonJson.parseToJsonElement(
        """{"surfaceId":"s","revision":1,"dataModel":$model,"components":[
            {"id":"root","component":"Form","children":[$root,"probe"]},$extra]}""",
    ).jsonObject

    private fun show(dto: JsonObject, ctx: A2uiContext = A2uiContext.Preview) =
        compose.setContent { DysonTheme { A2uiSurface(dto, "t1", ctx, renderers = renderers) } }

    private val required = """"@checks":[{"condition":{"@call":"required","args":{"value":{"@path":"/name"}}},"message":"Name needed"}]"""
    private val probeName = """{"id":"probe","component":"Probe","value":{"@path":"/name"}}"""

    private val form = surface(
        """"name","btn"""",
        """{"id":"name","component":"TextField","label":"Name","value":{"@path":"/name"},$required},
           {"id":"btn","component":"Button","child":"lbl","action":{"event":{"name":"go"}},$required},
           {"id":"lbl","component":"Text","text":"Send"},$probeName""",
        """{"name":""}""",
    )

    @Test
    fun failingChecksDisableTheButtonAndTapDeliversTheComponentIdAndTheLocalModel() {
        val sent = mutableListOf<Pair<String, JsonObject>>()
        show(form, A2uiContext(questionBound = true, onAction = { id, model -> sent += id to model }))
        compose.onNodeWithTag("a2ui:Button.btn").assertIsNotEnabled()
        compose.onNodeWithTag("a2ui:Button.btn").performClick()
        assertEquals(0, sent.size)

        compose.onNodeWithTag("a2ui:TextField.input").performTextInput("Ann")
        compose.onNodeWithTag("a2ui:Button.btn").assertIsEnabled()
        compose.onNodeWithTag("a2ui:Button.btn").performClick()
        assertEquals(1, sent.size)
        assertEquals("btn", sent[0].first)
        assertEquals(JsonPrimitive("Ann"), sent[0].second["name"])
    }

    @Test
    fun typingWritesTheBoundPath() {
        show(form)
        compose.onNodeWithTag("a2ui:TextField.input").performTextInput("Bob")
        compose.onNodeWithTag("probe").assertTextEquals("Bob")
    }

    @Test
    fun checkMessageShowsOnlyAfterTheUserEdited() {
        show(form)
        compose.onAllNodesWithText("Name needed", useUnmergedTree = true).assertCountEquals(0)
        compose.onNodeWithTag("a2ui:TextField.input").performTextInput("a")
        compose.onAllNodesWithText("Name needed", useUnmergedTree = true).assertCountEquals(0)
        compose.onNodeWithTag("a2ui:TextField.input").performTextClearance()
        // under the field and under the Button that carries the same @checks
        compose.onAllNodesWithText("Name needed", useUnmergedTree = true).assertCountEquals(2)
    }

    @Test
    fun buttonWithoutAQuestionShowsTheNotBoundCaptionAndStaysDisabled() {
        val dto = surface(""""btn"""", """{"id":"btn","component":"Button","child":"lbl","action":{"event":{"name":"go"}}},{"id":"lbl","component":"Text","text":"Send"}""")
        show(dto, A2uiContext(questionBound = false, onAction = { _, _ -> }))
        compose.onNodeWithTag("a2ui:Button.btn").assertIsNotEnabled()
        compose.onNodeWithTag("S6.k4").assertExists()
    }

    @Test
    fun answeredQuestionMakesInputsReadOnly() {
        show(form, A2uiContext(questionBound = true, answered = true, onAction = { _, _ -> }))
        compose.onNodeWithTag("a2ui:TextField.input").assertIsNotEnabled()
        compose.onNodeWithTag("a2ui:Button.btn").assertIsNotEnabled()
    }

    @Test
    fun pressableFiresTheActionWhenBound() {
        var sent: String? = null
        val dto = surface(""""p"""", """{"id":"p","component":"Pressable","child":"lbl","action":{"event":{"name":"go"}}},{"id":"lbl","component":"Text","text":"Tap me"}""")
        show(dto, A2uiContext(questionBound = true, onAction = { id, _ -> sent = id }))
        compose.onNodeWithText("Tap me").performClick()
        assertEquals("p", sent)
    }

    private fun picker(variant: String, style: String = "checkbox") = surface(
        "\"pick\"",
        """{"id":"pick","component":"ChoicePicker","options":[{"label":"A","value":"a"},{"label":"B","value":"b"}],"value":{"@path":"/sel"},
             "variant":"$variant","displayStyle":"$style"},
           {"id":"probe","component":"ProbeList","value":{"@path":"/sel"}}""",
        """{"sel":["a"]}""",
    )

    @Test
    fun choicePickerMultipleSelectionToggles() {
        show(picker("multipleSelection"))
        compose.onNodeWithTag("probe").assertTextEquals("a")
        compose.onNodeWithText("B").performClick()
        compose.onNodeWithTag("probe").assertTextEquals("a,b")
        compose.onNodeWithText("A").performClick()
        compose.onNodeWithTag("probe").assertTextEquals("b")
    }

    @Test
    fun choicePickerMutuallyExclusiveReplaces() {
        show(picker("mutuallyExclusive"))
        compose.onNodeWithText("B").performClick()
        compose.onNodeWithTag("probe").assertTextEquals("b")
    }

    @Test
    fun choicePickerChipsAlsoWrite() {
        show(picker("multipleSelection", "chips"))
        compose.onNodeWithText("B").performClick()
        compose.onNodeWithTag("probe").assertTextEquals("a,b")
    }

    @Test
    fun selectWritesTheChosenOptionValue() {
        val dto = surface(
            """"sel"""",
            """{"id":"sel","component":"Select","options":["a",{"value":"b","label":"Bee"}],"value":{"@path":"/name"},"placeholder":"p"},$probeName""",
            """{"name":"a"}""",
        )
        show(dto)
        compose.onNodeWithTag("a2ui:Select.input").performClick()
        compose.onNodeWithText("Bee").performClick()
        compose.onNodeWithTag("probe").assertTextEquals("b")
    }

    @Test
    fun radioGroupSegmentedAndRadioWrite() {
        val dto = surface(
            """"rg","sc","r"""",
            """{"id":"rg","component":"RadioGroup","options":["one","two"],"value":{"@path":"/name"}},
               {"id":"sc","component":"SegmentedControl","options":["left","right"],"value":{"@path":"/name"}},
               {"id":"r","component":"Radio","label":"Solo","option":"solo","value":{"@path":"/name"}},$probeName""",
            """{"name":""}""",
        )
        show(dto)
        compose.onNodeWithText("two").performClick()
        compose.onNodeWithTag("probe").assertTextEquals("two")
        compose.onNodeWithText("right").performClick()
        compose.onNodeWithTag("probe").assertTextEquals("right")
        compose.onNodeWithText("Solo").performClick()
        compose.onNodeWithTag("probe").assertTextEquals("solo")
    }

    @Test
    fun segmentedControlWithManyOptionsFallsBackToChips() {
        val dto = surface(
            """"sc"""",
            """{"id":"sc","component":"SegmentedControl","options":["a","b","c","d","e"],"value":{"@path":"/name"}},$probeName""",
            """{"name":""}""",
        )
        show(dto)
        compose.onNodeWithText("e").performClick()
        compose.onNodeWithTag("probe").assertTextEquals("e")
    }

    @Test
    fun checkBoxToggles() {
        val dto = surface(
            """"cb"""",
            """{"id":"cb","component":"CheckBox","label":"Agree","value":{"@path":"/name"}},$probeName""",
            """{"name":false}""",
        )
        show(dto)
        compose.onNodeWithText("Agree").performClick()
        compose.onNodeWithTag("probe").assertTextEquals("true")
        compose.onNodeWithText("Agree").performClick()
        compose.onNodeWithTag("probe").assertTextEquals("false")
    }

    @Test
    fun sliderWritesTheValueAndShowsTheUnit() {
        val dto = surface(
            """"sl"""",
            """{"id":"sl","component":"Slider","label":"Vol","value":{"@path":"/name"},"min":0,"max":10,"step":1,"unit":"x"},$probeName""",
            """{"name":5}""",
        )
        show(dto)
        compose.onNodeWithTag("a2ui:Slider.value").assertTextEquals("5x")
        compose.onNodeWithTag("a2ui:Slider.input").performSemanticsAction(SemanticsActions.SetProgress) { it(7f) }
        compose.onNodeWithTag("probe").assertTextEquals("7")
        compose.onNodeWithTag("a2ui:Slider.value").assertTextEquals("7x")
    }

    @Test
    fun dateTimeInputWritesAnIsoDateFromTheDialog() {
        val dto = surface(
            """"dt"""",
            """{"id":"dt","component":"DateTimeInput","label":"When","value":{"@path":"/name"},"min":"2026-01-01","max":"2026-12-31"},$probeName""",
            """{"name":"2026-06-01"}""",
        )
        show(dto)
        compose.onNodeWithTag("a2ui:DateTimeInput.open").performClick()
        compose.onNode(hasText("June 15, 2026", substring = true)).performClick() // a day cell's text is its full date
        compose.onNodeWithText("OK").performClick()
        compose.onNodeWithTag("probe").assertTextEquals("2026-06-15")
    }

    @Test
    fun isoHelpersMatchTheDesktopFormats() {
        assertEquals(LocalDateTime.of(2026, 6, 1, 0, 0), a2uiParseIso("2026-06-01"))
        assertEquals(LocalDateTime.of(2026, 6, 1, 13, 5), a2uiParseIso("2026-06-01T13:05"))
        assertEquals(LocalDateTime.of(2026, 6, 1, 13, 5, 9), a2uiParseIso("2026-06-01T13:05:09"))
        assertEquals(LocalTime.of(7, 30), a2uiParseIso("07:30")?.toLocalTime())
        assertNull(a2uiParseIso("junk"))
        val d = LocalDate.of(2026, 6, 1)
        val t = LocalTime.of(7, 5)
        assertEquals("2026-06-01", a2uiFormatIso(d, null))
        assertEquals("2026-06-01T07:05", a2uiFormatIso(d, t))
        assertEquals("07:05", a2uiFormatIso(null, t))
    }

    @Test
    fun formRendersATitleAndItsChildren() {
        val dto = DysonJson.parseToJsonElement(
            """{"surfaceId":"s","revision":1,"dataModel":{},"components":[
                {"id":"root","component":"Form","title":"Sign up","children":["t"]},{"id":"t","component":"Text","text":"inside"}]}""",
        ).jsonObject
        show(dto)
        compose.onNodeWithText("Sign up").assertExists()
        compose.onNodeWithText("inside").assertExists()
    }

    @Test
    fun everyInputExampleRenders() {
        val names = listOf(
            "Button", "Pressable", "TextField", "TextArea", "CheckBox", "ChoicePicker", "Select",
            "RadioGroup", "Radio", "SegmentedControl", "Slider", "DateTimeInput", "Form",
        )
        compose.setContent {
            DysonTheme {
                Column { for (name in names) RenderExample(name, renderers = renderers) }
            }
        }
        for (name in names) compose.onNodeWithTag("a2ui:$name").assertExists()
    }
}
