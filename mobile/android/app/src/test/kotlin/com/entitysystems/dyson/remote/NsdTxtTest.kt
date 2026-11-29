package com.entitysystems.dyson.remote

import com.entitysystems.dyson.remote.discovery.DiscoveryMerger
import com.entitysystems.dyson.remote.discovery.NsdTxt
import com.entitysystems.dyson.remote.discovery.fingerprintLines
import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.testing.FP
import com.entitysystems.dyson.remote.testing.Fixtures
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class NsdTxtTest {
    @Test
    fun everyFixtureCase() {
        val cases = DysonJson.parseToJsonElement(Fixtures.text("txt-records.json")).jsonObject["cases"]!!.jsonArray
        for (case in cases) {
            val c = case.jsonObject
            val name = c["name"]!!.jsonPrimitive.content
            val txt = c["txt"]!!.jsonObject.mapValues { it.value.jsonPrimitive.content.toByteArray(Charsets.UTF_8) }
            val expect = c["expect"]!!.jsonObject
            val parsed = NsdTxt.parse(c["serviceName"]!!.jsonPrimitive.content, txt, appMajor = 1)
            if (expect["valid"]!!.jsonPrimitive.booleanOrNull == false) {
                assertNull(name, parsed)
                continue
            }
            parsed!!
            assertEquals(name, expect["compatible"]!!.jsonPrimitive.booleanOrNull, parsed.compatible)
            assertEquals(name, expect["id"]!!.jsonPrimitive.content, parsed.id)
            assertEquals(name, expect["name"]!!.jsonPrimitive.content, parsed.name)
            assertEquals(name, expect["api"]!!.jsonPrimitive.intOrNull, parsed.api)
            assertEquals(name, expect["fp"]!!.jsonPrimitive.contentOrNull, parsed.fp)
            assertEquals(name, expect["incompatibleReason"]?.jsonPrimitive?.contentOrNull, parsed.incompatible?.name?.lowercase())
        }
    }

    @Test
    fun mergesByIdWithAddressesAndLostServices() {
        val a = NsdTxt.parse("Dyson (Desk)", mapOf("id" to "x".toByteArray(), "api" to "1".toByteArray(), "tls" to "1".toByteArray(), "fp" to FP.toByteArray()), 1)!!
        val b = NsdTxt.parse("Dyson (Desk) (2)", mapOf("id" to "x".toByteArray(), "api" to "1".toByteArray(), "tls" to "1".toByteArray(), "fp" to FP.toByteArray()), 1)!!
        val m = DiscoveryMerger()
        m.resolved("Dyson (Desk)", a, listOf("192.168.1.10"), 47100)
        m.resolved("Dyson (Desk) (2)", b, listOf("fe80::1", "192.168.1.10"), 47100)
        val host = m.snapshot().single()
        assertEquals(listOf("192.168.1.10", "fe80::1"), host.addresses)
        assertEquals("192.168.1.10", host.bestAddress)
        m.lost("Dyson (Desk)")
        assertEquals(1, m.snapshot().size)
        m.lost("Dyson (Desk) (2)")
        assertTrue(m.snapshot().isEmpty())
    }

    @Test
    fun fingerprintIsGroupedFourByFour() {
        val lines = fingerprintLines(FP)
        assertEquals(4, lines.size)
        assertEquals("a3f1 c9d2 e45b 7860", lines[0])
        assertNotNull(lines.last())
    }
}
