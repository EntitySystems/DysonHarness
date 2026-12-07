package com.entitysystems.dyson.remote.files

import android.content.Context
import android.media.MediaPlayer
import android.view.SurfaceHolder
import android.view.SurfaceView
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Slider
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.entitysystems.dyson.remote.DysonApp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.protocol.WorkFileDto
import com.entitysystems.dyson.remote.ui.common.CenteredLoading
import java.io.IOException
import java.util.Locale
import kotlinx.coroutines.delay

/** Makes the streaming source for a file (a new one per call: the probe and the player each own theirs). Null = host or token unknown. */
typealias MediaSourceFactory = suspend (WorkFileDto, FilesViewModel) -> RangeDataSource?

/** Test seam; the default builds a [RangeDataSource] from the app container (pinned client, current address, bearer token). */
val LocalMediaSource = staticCompositionLocalOf<MediaSourceFactory?> { null }

private suspend fun appSource(context: Context, vm: FilesViewModel, file: WorkFileDto): RangeDataSource? {
    val container = (context.applicationContext as? DysonApp)?.container ?: return null
    val token = file.mediaToken ?: return null
    return RangeDataSource.create(container.httpClients, container.hostStore, vm.hostId, token) { vm.refreshToken(file.relativePath)?.mediaToken }
}

private enum class Gate { Probing, Play, Unplayable }

/** One platform player plus what it must release. Touched on the main thread only. */
private class PlayerHandle {
    val player = MediaPlayer()
    var source: RangeDataSource? = null
    var display: SurfaceHolder? = null
    var prepared = false
    var released = false

    fun release() {
        if (released) return
        released = true
        runCatching { player.release() }
        runCatching { source?.close() }
    }
}

/**
 * S13.media: streamed, seekable audio / video (plan 464 §5.1). `MediaPlayer` reads through [RangeDataSource] (pinned client, bearer, HTTP Range),
 * never from a URL. The allow-list and the codec probe ([MediaSupport]) run first; a runtime player error ends in the same "Can't play on
 * phone" card. Starts paused; the paused position is kept in [FilesViewModel.mediaPositionMs]. Paused on ON_STOP, released on dispose.
 */
@Composable
fun MediaPlayerView(file: WorkFileDto, vm: FilesViewModel, modifier: Modifier = Modifier) {
    val context = LocalContext.current
    val fallback: MediaSourceFactory = { f, v -> appSource(context, v, f) }
    val make = LocalMediaSource.current ?: fallback
    val path = file.relativePath
    val verdict = remember(path) { MediaSupport.verdict(file) }
    var gate by remember(path) {
        mutableStateOf(
            when {
                verdict == MediaVerdict.Unplayable -> Gate.Unplayable
                MediaSupport.needsProbe(file, verdict) -> Gate.Probing
                else -> Gate.Play
            },
        )
    }
    LaunchedEffect(path) {
        if (gate != Gate.Probing) return@LaunchedEffect
        val source = make(file, vm)
        gate = if (source == null || MediaSupport.probe(source) == MediaVerdict.Unplayable) Gate.Unplayable else Gate.Play
    }
    Box(modifier.fillMaxSize().testTag("S13.media")) {
        when {
            file.mediaToken == null -> FileInfoCard(file, stringResource(R.string.media_error))
            gate == Gate.Unplayable -> FileInfoCard(file, stringResource(R.string.media_unplayable))
            gate == Gate.Probing -> CenteredLoading()
            else -> PlayerBody(file, vm, make) { gate = Gate.Unplayable }
        }
    }
}

@Composable
private fun PlayerBody(file: WorkFileDto, vm: FilesViewModel, make: MediaSourceFactory, onFailed: () -> Unit) {
    val path = file.relativePath
    val isVideo = file.kind == "video"
    val handle = remember(path) { PlayerHandle() }
    var prepared by remember(path) { mutableStateOf(false) }
    var playing by remember(path) { mutableStateOf(false) }
    var buffering by remember(path) { mutableStateOf(false) }
    var duration by remember(path) { mutableIntStateOf(0) }
    var position by remember(path) { mutableIntStateOf(0) }
    var aspect by remember(path) { mutableFloatStateOf(16f / 9f) }
    var dragging by remember(path) { mutableStateOf<Float?>(null) }
    val failed by rememberUpdatedState(onFailed)
    fun save() {
        if (handle.prepared && !handle.released) vm.mediaPositionMs[path] = runCatching { handle.player.currentPosition }.getOrDefault(0)
    }

    val owner = LocalLifecycleOwner.current
    DisposableEffect(owner, handle) {
        val observer = LifecycleEventObserver { _, event ->
            if (event == Lifecycle.Event.ON_STOP && handle.prepared && !handle.released) {
                runCatching { if (handle.player.isPlaying) handle.player.pause() }
                playing = false
                save()
            }
        }
        owner.lifecycle.addObserver(observer)
        onDispose { owner.lifecycle.removeObserver(observer) }
    }
    DisposableEffect(handle) {
        onDispose {
            save()
            handle.release()
        }
    }

    LaunchedEffect(handle) {
        val source = make(file, vm)
        if (handle.released) {
            source?.close()
            return@LaunchedEffect
        }
        if (source == null) {
            failed()
            return@LaunchedEffect
        }
        handle.source = source
        val mp = handle.player
        mp.setOnPreparedListener {
            handle.prepared = true
            prepared = true
            duration = it.duration.coerceAtLeast(0)
            val at = vm.mediaPositionMs[path] ?: 0
            if (at > 0) {
                it.seekTo(at.toLong(), MediaPlayer.SEEK_PREVIOUS_SYNC)
                position = at
            }
        }
        mp.setOnErrorListener { _, _, _ ->
            failed() // any what/extra: the card replaces the player, no retry
            true
        }
        mp.setOnCompletionListener {
            playing = false
            position = duration
            vm.mediaPositionMs.remove(path)
        }
        mp.setOnInfoListener { _, what, _ ->
            when (what) {
                MediaPlayer.MEDIA_INFO_BUFFERING_START -> buffering = true
                MediaPlayer.MEDIA_INFO_BUFFERING_END -> buffering = false
            }
            false
        }
        mp.setOnSeekCompleteListener {
            buffering = false
            position = it.currentPosition
        }
        mp.setOnVideoSizeChangedListener { _, w, h -> if (w > 0 && h > 0) aspect = w.toFloat() / h }
        try {
            mp.setDataSource(source)
            handle.display?.let { mp.setDisplay(it) }
            mp.prepareAsync()
        } catch (_: IOException) {
            failed()
        } catch (_: RuntimeException) {
            failed()
        }
    }

    LaunchedEffect(handle, playing) {
        while (playing && !handle.released) {
            position = runCatching { handle.player.currentPosition }.getOrDefault(position)
            delay(250)
        }
    }

    val seekLabel = stringResource(R.string.media_seek)
    val bufferingLabel = stringResource(R.string.media_buffering)
    Column(Modifier.fillMaxSize(), verticalArrangement = Arrangement.SpaceBetween) {
        Box(Modifier.weight(1f).fillMaxWidth(), contentAlignment = Alignment.Center) {
            if (isVideo) {
                AndroidView(
                    factory = { ctx ->
                        SurfaceView(ctx).apply {
                            holder.addCallback(object : SurfaceHolder.Callback {
                                override fun surfaceCreated(holder: SurfaceHolder) {
                                    handle.display = holder
                                    if (!handle.released) runCatching { handle.player.setDisplay(holder) }
                                }

                                override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) = Unit

                                override fun surfaceDestroyed(holder: SurfaceHolder) {
                                    handle.display = null
                                    if (!handle.released) runCatching { handle.player.setDisplay(null) }
                                }
                            })
                        }
                    },
                    modifier = Modifier.fillMaxWidth().aspectRatio(aspect).testTag("S13.media.video"),
                )
            } else {
                Text(
                    file.fileName.ifBlank { path.substringAfterLast('/') },
                    style = MaterialTheme.typography.titleMedium,
                    textAlign = TextAlign.Center,
                    modifier = Modifier.padding(24.dp).testTag("S13.media.name"),
                )
            }
            if (!prepared || buffering) {
                CircularProgressIndicator(
                    modifier = Modifier.size(40.dp).semantics { contentDescription = bufferingLabel }.testTag("S13.media.buffering"),
                )
            }
        }
        Column(Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 8.dp)) {
            val max = duration.coerceAtLeast(1).toFloat()
            Slider(
                value = (dragging ?: position.toFloat()).coerceIn(0f, max),
                onValueChange = { dragging = it },
                onValueChangeFinished = {
                    val to = dragging?.toInt()
                    dragging = null
                    if (to != null && handle.prepared && !handle.released) {
                        position = to
                        buffering = true // cleared by the seek-complete listener
                        runCatching { handle.player.seekTo(to.toLong(), MediaPlayer.SEEK_PREVIOUS_SYNC) }
                    }
                },
                valueRange = 0f..max,
                enabled = prepared && duration > 0,
                modifier = Modifier.semantics { contentDescription = seekLabel }.testTag("S13.media.seek"),
            )
            Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.SpaceBetween) {
                Text(
                    clock(dragging?.toInt() ?: position) + " / " + clock(duration),
                    style = MaterialTheme.typography.labelMedium,
                    modifier = Modifier.testTag("S13.media.time"),
                )
                Button(
                    onClick = {
                        val mp = handle.player
                        try {
                            if (playing) {
                                mp.pause()
                                playing = false
                                save()
                            } else {
                                if (duration > 0 && position >= duration) {
                                    mp.seekTo(0L, MediaPlayer.SEEK_PREVIOUS_SYNC)
                                    position = 0
                                }
                                mp.start()
                                playing = true
                            }
                        } catch (_: IllegalStateException) {
                            failed()
                        }
                    },
                    enabled = prepared,
                    modifier = Modifier.testTag("S13.media.play"),
                ) { Text(stringResource(if (playing) R.string.media_pause else R.string.media_play)) }
            }
        }
    }
}

internal fun clock(ms: Int): String {
    val s = ms.coerceAtLeast(0) / 1000
    val h = s / 3600
    val m = s % 3600 / 60
    val sec = s % 60
    return if (h > 0) String.format(Locale.ROOT, "%d:%02d:%02d", h, m, sec) else String.format(Locale.ROOT, "%d:%02d", m, sec)
}
