package com.entitysystems.dyson.remote

import java.io.File
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * Drift guard (rules/rules_mobile_parity.md): mobile/strings/v1/strings.json and res/values/strings.xml must
 * carry the same keys and the same English values. The Gradle test working dir is the app module dir.
 */
class SharedStringsTest {
    private val stringsXml = locate("src/main/res/values/strings.xml")
    private val stringsJson = locate("../../strings/v1/strings.json")

    private fun locate(relative: String): File {
        val module = File(requireNotNull(System.getProperty("user.dir")))
        // Gradle runs unit tests in the module dir; also tolerate running from the android/ root or the repo root.
        val candidates = listOf(
            File(module, relative),
            File(module, "app/$relative"),
            File(module, "mobile/android/app/$relative"),
        ).map { it.canonicalFile }
        return candidates.firstOrNull { it.isFile }
            ?: error("Cannot find $relative from ${module.path}; tried ${candidates.joinToString()}")
    }

    private fun jsonStrings(): Map<String, String> =
        Json.parseToJsonElement(stringsJson.readText(Charsets.UTF_8)).jsonObject.toStrings()

    private fun JsonObject.toStrings() = mapValues { it.value.jsonPrimitive.content }

    private fun xmlStrings(): Map<String, String> {
        val entry = Regex("""<string\s+name="([^"]+)"[^>]*>(.*?)</string>""", RegexOption.DOT_MATCHES_ALL)
        return entry.findAll(stringsXml.readText(Charsets.UTF_8)).associate { it.groupValues[1] to it.groupValues[2] }
    }

    /** Android resource value -> text: unescape quotes and XML entities, then %N$s / %N$d -> {N}. */
    private fun normalizeAndroid(value: String): String =
        value
            .replace(Regex("""%(\d+)\$[sd]"""), "{$1}")
            .replace("\\'", "'")
            .replace("\\\"", "\"")
            .replace("&lt;", "<")
            .replace("&gt;", ">")
            .replace("&amp;", "&")

    @Test
    fun keySetsAreIdentical() {
        val json = jsonStrings().keys
        val xml = xmlStrings().keys
        assertTrue("strings.xml has no strings", xml.isNotEmpty())
        assertEquals("keys only in strings.json: ${json - xml}; keys only in strings.xml: ${xml - json}", json, xml)
    }

    @Test
    fun valuesAreIdenticalAfterNormalising() {
        val json = jsonStrings()
        val xml = xmlStrings()
        val diffs = json.keys.intersect(xml.keys).filter { json[it] != normalizeAndroid(xml.getValue(it)) }
        assertTrue(
            "values differ for: " + diffs.joinToString { "$it json='${json[it]}' xml='${normalizeAndroid(xml.getValue(it))}'" },
            diffs.isEmpty(),
        )
    }

    @Test
    fun keysAreValidResourceNames() {
        val bad = jsonStrings().keys.filterNot { it.matches(Regex("^[a-z][a-z0-9_]*$")) }
        assertTrue("invalid keys: $bad", bad.isEmpty())
    }
}
