package com.entitysystems.dyson.remote.files

import androidx.test.ext.junit.runners.AndroidJUnit4
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

/** The client-side lexical re-check of a phone action's func (C28); Robolectric for android.net.Uri. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class FuncRouterTest {
    private fun rejected(vararg funcs: String?) = funcs.forEach { assertNull("should be rejected: $it", FuncRouter.route(it)) }

    @Test
    fun eachPrefixRoutes() {
        assertEquals(FuncRoute.OpenPlan(464), FuncRouter.route("open_plan:464"))
        assertEquals(FuncRoute.OpenScratch(12), FuncRouter.route("open_scratch:12"))
        assertEquals(FuncRoute.OpenFile("docs/remote/README.md"), FuncRouter.route("open_file:docs/remote/README.md"))
        assertEquals(FuncRoute.OpenFolder("docs"), FuncRouter.route("open_folder:docs"))
        assertEquals(FuncRoute.OpenUrl("https://example.com/docs"), FuncRouter.route("open_url:https://example.com/docs"))
        assertEquals(FuncRoute.OpenUrl("http://example.com"), FuncRouter.route("open_url:http://example.com"))
    }

    @Test
    fun keyAndPayloadAreTrimmedAndBackslashesNormalised() {
        assertEquals(FuncRoute.OpenPlan(5), FuncRouter.route("  open_plan: 5 "))
        assertEquals(FuncRoute.OpenFile("a/b.txt"), FuncRouter.route("open_file:a\\b.txt"))
        assertEquals(FuncRoute.OpenFile("a.txt"), FuncRouter.route("open_file:./a.txt"))
    }

    @Test
    fun folderDotIsTheWorkRoot() {
        assertEquals(FuncRoute.OpenFolder(""), FuncRouter.route("open_folder:."))
    }

    @Test
    fun badUrlsAreRejected() {
        rejected(
            "javascript:alert(1)", "open_url:javascript:alert(1)", "open_url:ftp://x", "open_url:https://", "open_url:", "open_url:example.com",
            "open_url:file:///etc/passwd",
        )
    }

    @Test
    fun badPathsAreRejected() {
        rejected(
            "open_file:../x", "open_file:a/../../x", "open_file:/etc/passwd", "open_file:C:\\x", "open_file:\\\\srv\\share", "open_file:",
            "open_file:.", "open_folder:../x", "open_folder:/", "open_folder:C:/",
        )
    }

    @Test
    fun badIdsAreRejected() {
        rejected("open_plan:12a", "open_plan:0", "open_plan:", "open_plan:-1", "open_scratch:-1", "open_scratch:1.5", "open_plan:99999999999999999999")
    }

    @Test
    fun unknownAndBlankAreRejected() {
        rejected("rebuild_index", "OPEN_PLAN:1", "", "   ", null)
    }
}
