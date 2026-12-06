package com.entitysystems.dyson.remote.conversation

import androidx.compose.runtime.Composable
import androidx.compose.ui.res.stringResource
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.protocol.SessionDto

/**
 * S6.a title. A Meta Agent root reads "Meta - {workDirName}" ([metaTitle] formats it), or [metaShort] while the name is
 * not known; every other session keeps its title (fallback agentMode). Empty until the session row is known.
 * Pure, so it is tested without Android resources.
 */
internal fun conversationTitle(
    session: SessionDto?,
    workDirName: String?,
    metaTitle: (String) -> String,
    metaShort: String,
): String = when {
    session == null -> ""
    session.isMetaAgent -> workDirName?.takeIf { it.isNotBlank() }?.let(metaTitle) ?: metaShort
    else -> session.title?.takeIf { it.isNotBlank() } ?: session.agentMode
}

@Composable
internal fun conversationTitleText(session: SessionDto?, workDirName: String?): String {
    val titled = stringResource(R.string.conv_meta_title, workDirName.orEmpty())
    val short = stringResource(R.string.conv_meta_title_short)
    return conversationTitle(session, workDirName, { titled }, short)
}
