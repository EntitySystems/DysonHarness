package com.entitysystems.dyson.remote.a2ui

import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import com.entitysystems.dyson.remote.files.FilesViewModel
import com.entitysystems.dyson.remote.files.MediaPlayerView
import com.entitysystems.dyson.remote.files.WorkImage
import com.entitysystems.dyson.remote.files.WorkImageCache
import com.entitysystems.dyson.remote.protocol.A2uiMediaDto
import com.entitysystems.dyson.remote.protocol.WorkFileDto

/**
 * The app's [A2uiMediaHooks]: images go through the shared [WorkImageCache] (phone cache first, then the PC by token), audio and
 * video through the S12 [MediaPlayerView]. A 404 on the token refreshes it once with GetWorkFile (as [FilesViewModel.loadImage] does).
 * The player fills its modifier, so the renderer must give it an explicit height.
 */
class A2uiAppMediaHooks(
    private val workDirectoryId: String,
    private val images: WorkImageCache,
    private val files: FilesViewModel,
) : A2uiMediaHooks {
    override suspend fun loadImage(relativePath: String, media: A2uiMediaDto): WorkImage {
        val etag = media.etag ?: ""
        val first = images.load(workDirectoryId, relativePath, etag, media.token)
        if (first !is WorkImage.Expired) return first
        val fresh = files.refreshToken(relativePath)?.takeIf { it.mediaToken != null } ?: return WorkImage.Failed
        return images.load(workDirectoryId, relativePath, fresh.etag ?: etag, fresh.mediaToken!!)
    }

    @Composable
    override fun Player(relativePath: String, media: A2uiMediaDto, modifier: Modifier) {
        val file = WorkFileDto(
            relativePath = relativePath, fileName = relativePath.substringAfterLast('/'), kind = media.kind, contentType = media.contentType,
            size = media.size, mediaToken = media.token, etag = media.etag, width = media.width, height = media.height,
        )
        MediaPlayerView(file, files, modifier)
    }
}
