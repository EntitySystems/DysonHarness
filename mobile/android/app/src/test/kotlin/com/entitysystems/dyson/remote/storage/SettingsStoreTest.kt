package com.entitysystems.dyson.remote.storage

import androidx.datastore.core.DataStore
import androidx.datastore.core.DataStoreFactory
import kotlinx.coroutines.flow.MutableStateFlow
import java.io.ByteArrayInputStream
import java.io.File
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class SettingsStoreTest {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val dir = File.createTempFile("settings", "").also { it.delete(); it.mkdirs() }

    @After
    fun tearDown() {
        scope.cancel()
        dir.deleteRecursively()
    }

    private fun store(file: File = File(dir, "datastore/settings.json")) = SettingsStore(DataStoreFactory.create(SettingsFileSerializer, scope = scope) { file })

    @Test
    fun defaults() = runBlocking {
        val s = store().data.first()
        assertEquals(AppSettings(), s)
        assertTrue(s.keepConnected && s.autoReconnect && s.notifyAttention)
        assertFalse(s.notifPromptShown)
        assertEquals(5, s.intervalMin)
    }

    @Test
    fun roundTripSurvivesANewStoreOnTheSameFile() = runBlocking {
        val file = File(dir, "datastore/settings.json")
        val first = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        SettingsStore(DataStoreFactory.create(SettingsFileSerializer, scope = first) { file })
            .update { it.copy(keepConnected = false, intervalMin = 30, notifPromptShown = true, lastActiveHostId = "h1") }
        first.cancel() // release the file before reopening
        val again = store(file).data.first()
        assertEquals(AppSettings(keepConnected = false, intervalMin = 30, notifPromptShown = true, lastActiveHostId = "h1"), again)
    }

    @Test
    fun corruptFileReadsAsDefaults() = runBlocking {
        assertEquals(AppSettings(), SettingsFileSerializer.readFrom(ByteArrayInputStream("{ not json".toByteArray())))
        val file = File(dir, "datastore/settings.json").also { it.parentFile!!.mkdirs(); it.writeText("garbage") }
        assertEquals(AppSettings(), store(file).data.first())
    }

    @Test
    fun outOfRangeIntervalIsClampedToTheNearestChoiceOnRead() = runBlocking {
        // In-memory DataStore: repeated atomic file renames fail on Windows, and this test is about the read mapping only.
        val mem = MutableStateFlow(AppSettings())
        val s = SettingsStore(object : DataStore<AppSettings> {
            override val data = mem
            override suspend fun updateData(transform: suspend (t: AppSettings) -> AppSettings) = transform(mem.value).also { mem.value = it }
        })
        s.update { it.copy(intervalMin = 1) }
        assertEquals(5, s.data.first().intervalMin)
        s.update { it.copy(intervalMin = 12) }
        assertEquals(10, s.data.first().intervalMin)
        s.update { it.copy(intervalMin = 100) }
        assertEquals(60, s.data.first().intervalMin)
        s.update { it.copy(intervalMin = 30) }
        assertEquals(30, s.data.first().intervalMin)
    }
}
