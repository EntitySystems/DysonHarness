package com.entitysystems.dyson.remote.share

import android.content.ClipData
import android.content.Intent
import android.net.Uri
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.core.app.ApplicationProvider
import java.io.ByteArrayInputStream
import java.io.File
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class ShareIntentReaderTest {
    private fun uri(name: String): Uri = Uri.parse("content://media/external/$name")

    @Test
    fun singleText() {
        val i = Intent(Intent.ACTION_SEND).putExtra(Intent.EXTRA_TEXT, "https://example.com/a")
        val c = ShareIntentReader.read(i)
        assertEquals("https://example.com/a", c.text)
        assertTrue(c.uris.isEmpty())
    }

    @Test
    fun singleImage() {
        val i = Intent(Intent.ACTION_SEND).setType("image/png").putExtra(Intent.EXTRA_STREAM, uri("photo.png"))
        val c = ShareIntentReader.read(i)
        assertEquals("", c.text)
        assertEquals(listOf(uri("photo.png")), c.uris)
    }

    @Test
    fun multipleMixedAreDeduplicatedWithClipData() {
        val a = uri("a.pdf")
        val b = uri("b.jpg")
        val i = Intent(Intent.ACTION_SEND_MULTIPLE).setType("*/*")
            .putParcelableArrayListExtra(Intent.EXTRA_STREAM, arrayListOf(a, b))
        i.clipData = ClipData.newRawUri("", a).apply { addItem(ClipData.Item(b)) }
        assertEquals(listOf(a, b), ShareIntentReader.read(i).uris)
    }

    @Test
    fun clipDataOnly() {
        val a = uri("a.txt")
        val i = Intent(Intent.ACTION_SEND).setType("text/plain")
        i.clipData = ClipData.newRawUri("", a)
        assertEquals(listOf(a), ShareIntentReader.read(i).uris)
    }

    @Test
    fun subjectIsPrependedWhenDifferent() {
        val i = Intent(Intent.ACTION_SEND).putExtra(Intent.EXTRA_SUBJECT, "Title").putExtra(Intent.EXTRA_TEXT, "Body")
        assertEquals("Title\nBody", ShareIntentReader.read(i).text)
        assertEquals("Same", ShareIntentReader.mergeText("Same", "Same"))
        assertEquals("Only subject", ShareIntentReader.mergeText(null, "Only subject"))
    }

    @Test
    fun fileUrisAndOtherActionsAreIgnored() {
        val i = Intent(Intent.ACTION_SEND).putExtra(Intent.EXTRA_STREAM, Uri.parse("file:///data/data/x/secret"))
        assertTrue(ShareIntentReader.read(i).uris.isEmpty())
        assertEquals("", ShareIntentReader.read(Intent(Intent.ACTION_VIEW).putExtra(Intent.EXTRA_TEXT, "x")).text)
    }

    @Test
    fun leafNameDropsAnyPath() {
        assertEquals("a.pdf", ShareIntentReader.leafName("../../etc/a.pdf"))
        assertEquals("a.pdf", ShareIntentReader.leafName("C:\\x\\a.pdf"))
        assertEquals("file", ShareIntentReader.leafName(".."))
        assertEquals("file", ShareIntentReader.leafName(null))
    }

    @Test
    fun loadCopiesFilesAndMarksOversizeAndUnreadable() {
        val ctx = ApplicationProvider.getApplicationContext<android.app.Application>()
        val ok = uri("report.pdf")
        val big = uri("big.bin")
        val gone = uri("gone.bin")
        shadowOf(ctx.contentResolver).registerInputStream(ok, ByteArrayInputStream(ByteArray(10) { 1 }))
        shadowOf(ctx.contentResolver).registerInputStream(big, ByteArrayInputStream(ByteArray(50)))
        val dir = File(ctx.cacheDir, "share-test-${System.nanoTime()}")
        try {
            val input = ShareIntentReader.load(ctx.contentResolver, SharedContent("hi", listOf(ok, big, gone)), dir, maxBytes = 20, newId = counter())
            assertEquals("hi", input.text)
            val (a, b, c) = input.items
            assertEquals("report.pdf", a.name)
            assertEquals(10L, a.size)
            assertNull(a.issue)
            assertTrue(a.file!!.isFile)
            assertEquals(ShareIssue.TooLarge, b.issue)
            assertNull(b.file)
            assertEquals(ShareIssue.Unreadable, c.issue)
            assertNotNull(c.name)
            assertEquals(listOf("0"), dir.list()!!.toList()) // only the good copy stays on disk
        } finally {
            dir.deleteRecursively()
        }
    }

    @Test
    fun emptyFileIsMarkedEmptyAndNotKept() {
        val ctx = ApplicationProvider.getApplicationContext<android.app.Application>()
        val empty = uri("empty.txt")
        shadowOf(ctx.contentResolver).registerInputStream(empty, ByteArrayInputStream(ByteArray(0)))
        val dir = File(ctx.cacheDir, "share-test-${System.nanoTime()}")
        try {
            val (a) = ShareIntentReader.load(ctx.contentResolver, SharedContent("", listOf(empty)), dir, newId = counter()).items
            assertEquals(ShareIssue.Empty, a.issue)
            assertNull(a.file)
            assertEquals(0L, a.size)
            assertTrue(dir.list()!!.isEmpty())
        } finally {
            dir.deleteRecursively()
        }
    }

    @Test
    fun onlyTheFirstEightAreCopiedTheRestAreOverCountUnopened() {
        val ctx = ApplicationProvider.getApplicationContext<android.app.Application>()
        val uris = (1..10).map { uri("f$it.bin") }
        uris.forEach { shadowOf(ctx.contentResolver).registerInputStream(it, ByteArrayInputStream(ByteArray(3))) }
        val dir = File(ctx.cacheDir, "share-test-${System.nanoTime()}")
        try {
            val items = ShareIntentReader.load(ctx.contentResolver, SharedContent("", uris), dir, newId = counter()).items
            assertEquals(10, items.size)
            assertTrue(items.take(MAX_SHARE_FILES).all { it.issue == null && it.file!!.isFile })
            assertTrue(items.drop(MAX_SHARE_FILES).all { it.issue == ShareIssue.OverCount && it.file == null })
            assertEquals(MAX_SHARE_FILES, dir.list()!!.size) // the extra two were never opened or copied
        } finally {
            dir.deleteRecursively()
        }
    }

    @Test
    fun extensionlessNamesGetOneFromTheMimeType() {
        val map = mapOf("image/jpeg" to "jpg", "application/pdf" to "pdf")
        val ext = { m: String -> map[m] }
        assertEquals("image:1234.jpg", ShareIntentReader.withExtension("image:1234", "image/jpeg", ext))
        assertEquals("IMG_1.jpg", ShareIntentReader.withExtension("IMG_1", "image/jpeg; charset=x", ext))
        assertEquals("a.pdf", ShareIntentReader.withExtension("a.pdf", "image/jpeg", ext)) // has one already
        assertEquals("blob", ShareIntentReader.withExtension("blob", "application/x-unknown", ext))
        assertEquals("blob", ShareIntentReader.withExtension("blob", null, ext))
        assertEquals("x.png", ShareIntentReader.withExtension("x", "image/png")) // the real MimeTypeMap
    }

    private fun counter(): () -> String {
        var n = 0
        return { (n++).toString() }
    }
}
