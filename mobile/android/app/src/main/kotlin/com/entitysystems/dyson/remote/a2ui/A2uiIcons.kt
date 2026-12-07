package com.entitysystems.dyson.remote.a2ui

import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.filled.ArrowForward
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material.icons.filled.Add
import androidx.compose.material.icons.filled.Check
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.DateRange
import androidx.compose.material.icons.filled.Info
import androidx.compose.material.icons.filled.Person
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material.icons.filled.Search
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material.icons.filled.Star
import androidx.compose.material.icons.filled.Warning
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.graphics.vector.PathParser
import androidx.compose.ui.unit.dp

/**
 * The built-in A2UI icon set (port of `A2uiIcons.cs`): the model only ever picks a [name]; it never supplies a drawable.
 * material-icons-core covers some names; the rest are small Material path vectors written here (no new dependency).
 * An unknown name falls back to a plain circle.
 */
object A2uiIcons {
    /** Every name the desktop set knows (36), case-sensitive. The `icons` list of `a2ui-catalog.json` is the same set. */
    val names: Set<String> get() = icons.keys

    /** The icon for [name], or the generic circle when the name is unknown (never null). */
    fun get(name: String?): ImageVector = name?.let { icons[it] } ?: circle

    /** True when [name] is one of the desktop's names. */
    fun has(name: String?): Boolean = name != null && icons.containsKey(name)

    private fun vector(name: String, pathData: String): ImageVector =
        ImageVector.Builder(name, 24.dp, 24.dp, 24f, 24f)
            .addPath(PathParser().parsePathString(pathData).toNodes(), fill = SolidColor(Color.Black))
            .build()

    private val circle = vector("Circle", "M12 2C6.47 2 2 6.47 2 12s4.47 10 10 10 10-4.47 10-10S17.52 2 12 2z")
    private val minus = vector("Remove", "M19 13H5v-2h14v2z")
    private val arrowUp = vector("ArrowUp", "M4 12l1.41 1.41L11 7.83V20h2V7.83l5.58 5.59L20 12l-8-8-8 8z")
    private val arrowDown = vector("ArrowDown", "M20 12l-1.41-1.41L13 16.17V4h-2v12.17l-5.58-5.59L4 12l8 8 8-8z")
    private val error = vector(
        "Error",
        "M11 15h2v2h-2zm0-8h2v6h-2zm.99-5C6.47 2 2 6.48 2 12s4.47 10 9.99 10C17.52 22 22 17.52 22 12S17.52 2 11.99 2zM12 20c-4.42 0-8-3.58-8-8s3.58-8 8-8 8 3.58 8 8-3.58 8-8 8z",
    )
    private val starHalf = vector("StarHalf", "M22 9.24l-7.19-.62L12 2 9.19 8.63 2 9.24l5.46 4.73L5.82 21 12 17.27 18.18 21l-1.63-7.03L22 9.24zM12 15.4V6.1l1.71 4.04 4.38.38-3.32 2.88 1 4.28L12 15.4z")
    private val clock = vector(
        "Clock",
        "M11.99 2C6.47 2 2 6.48 2 12s4.47 10 9.99 10C17.52 22 22 17.52 22 12S17.52 2 11.99 2zM12 20c-4.42 0-8-3.58-8-8s3.58-8 8-8 8 3.58 8 8-3.58 8-8 8zm.5-13H11v6l5.25 3.15.75-1.23-4.5-2.67z",
    )
    private val file = vector("File", "M14 2H6c-1.1 0-1.99.9-1.99 2L4 20c0 1.1.89 2 1.99 2H18c1.1 0 2-.9 2-2V8l-6-6zm2 16H8v-2h8v2zm0-4H8v-2h8v2zm-3-5V3.5L18.5 9H13z")
    private val folder = vector("Folder", "M10 4H4c-1.1 0-1.99.9-1.99 2L2 18c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2V8c0-1.1-.9-2-2-2h-8l-2-2z")
    private val link = vector(
        "Link",
        "M3.9 12c0-1.71 1.39-3.1 3.1-3.1h4V7H7c-2.76 0-5 2.24-5 5s2.24 5 5 5h4v-1.9H7c-1.71 0-3.1-1.39-3.1-3.1zM8 13h8v-2H8v2zm9-6h-4v1.9h4c1.71 0 3.1 1.39 3.1 3.1s-1.39 3.1-3.1 3.1h-4V17h4c2.76 0 5-2.24 5-5s-2.24-5-5-5z",
    )
    private val externalLink = vector(
        "OpenInNew",
        "M19 19H5V5h7V3H5c-1.11 0-2 .9-2 2v14c0 1.1.89 2 2 2h14c1.1 0 2-.9 2-2v-7h-2v7zM14 3v2h3.59l-9.83 9.83 1.41 1.41L19 6.41V10h2V3h-7z",
    )
    private val gitBranch = vector(
        "GitBranch",
        "M17 5c0-1.1-.9-2-2-2s-2 .9-2 2c0 .74.4 1.38 1 1.72V9c0 .55-.45 1-1 1H9c-.55 0-1 .45-1 1v1.28C7.4 12.62 7 13.26 7 14c0 1.1.9 2 2 2s2-.9 2-2c0-.74-.4-1.38-1-1.72V12h4c1.66 0 3-1.34 3-3V6.72c.6-.34 1-.98 1-1.72z",
    )
    private val pause = vector("Pause", "M6 19h4V5H6v14zm8-14v14h4V5h-4z")

    private val icons: Map<String, ImageVector> = mapOf(
        "check" to Icons.Filled.Check,
        "x" to Icons.Filled.Close,
        "plus" to Icons.Filled.Add,
        "minus" to minus,
        "arrow-up" to arrowUp,
        "arrow-down" to arrowDown,
        "arrow-left" to Icons.AutoMirrored.Filled.ArrowBack,
        "arrow-right" to Icons.AutoMirrored.Filled.ArrowForward,
        "chevron-right" to Icons.AutoMirrored.Filled.KeyboardArrowRight,
        "info" to Icons.Filled.Info,
        "warning" to Icons.Filled.Warning,
        "alert-triangle" to Icons.Filled.Warning,
        "error" to error,
        "alert-circle" to error,
        "star" to Icons.Filled.Star,
        "star-half" to starHalf,
        "clock" to clock,
        "calendar" to Icons.Filled.DateRange,
        "user" to Icons.Filled.Person,
        "file" to file,
        "folder" to folder,
        "link" to link,
        "external-link" to externalLink,
        "search" to Icons.Filled.Search,
        "settings" to Icons.Filled.Settings,
        "git-branch" to gitBranch,
        "play" to Icons.Filled.PlayArrow,
        "pause" to pause,
        // A2UI basic-catalog names onto the set above ("help" has no match and stays unknown).
        "arrowBack" to Icons.AutoMirrored.Filled.ArrowBack,
        "arrowForward" to Icons.AutoMirrored.Filled.ArrowForward,
        "close" to Icons.Filled.Close,
        "add" to Icons.Filled.Add,
        "remove" to minus,
        "starHalf" to starHalf,
        "calendarToday" to Icons.Filled.DateRange,
        "person" to Icons.Filled.Person,
    )
}
