package com.entitysystems.dyson.remote.share

import android.content.Intent
import android.graphics.Color
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.SystemBarStyle
import androidx.activity.compose.BackHandler
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.viewModels
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.initializer
import androidx.lifecycle.viewmodel.viewModelFactory
import com.entitysystems.dyson.remote.DysonApp
import com.entitysystems.dyson.remote.MainActivity
import com.entitysystems.dyson.remote.background.Notifications
import com.entitysystems.dyson.remote.ui.theme.DysonTheme
import java.io.File
import java.util.UUID
import kotlinx.coroutines.flow.first

/** Cache folder of the copies of shared files; wiped on app start (DysonApp) and when a share finishes or is cancelled. */
const val SHARE_CACHE_DIR = "share"

/**
 * The Android share target (ACTION_SEND / ACTION_SEND_MULTIPLE, plan 465). Sends to the chosen work directory's Meta root, then opens
 * that conversation in [MainActivity] through the notification-tap extras (Topics.Notifications, no topic of its own).
 */
class ShareActivity : ComponentActivity() {
    private val vm: ShareViewModel by viewModels {
        val container = (application as DysonApp).container
        viewModelFactory {
            initializer {
                ShareViewModel(
                    loadHosts = { container.hostStore.hosts.first() },
                    lastHostId = { container.settingsStore.data.first().lastActiveHostId },
                    selectHost = { container.hubManager.setEndpoint(it.endpoint) },
                    connState = container.hubManager.state,
                    connectedEpoch = container.hubManager.connectedEpoch,
                    hub = container.hub.asShareHub(),
                    uploader = ShareUploader(container.httpClients, container.hostStore),
                    workDir = File(File(cacheDir, SHARE_CACHE_DIR), UUID.randomUUID().toString()),
                )
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge(
            statusBarStyle = SystemBarStyle.dark(Color.TRANSPARENT),
            navigationBarStyle = SystemBarStyle.dark(Color.TRANSPARENT),
        )
        val shared = ShareIntentReader.read(intent)
        // Copies the files before anything else: the read grant can end with this activity.
        val resolver = applicationContext.contentResolver // not the Activity's: the lambda outlives it in viewModelScope
        vm.read { dir -> ShareIntentReader.load(resolver, shared, dir) }
        val container = (application as DysonApp).container
        setContent {
            DysonTheme {
                val state by vm.state.collectAsStateWithLifecycle()
                LaunchedEffect(state.target) {
                    state.target?.let { openConversation(it) }
                }
                BackHandler { cancel() }
                ShareScreen(
                    state = state,
                    onHost = vm::onHost,
                    onDir = vm::onDir,
                    onText = vm::onText,
                    onRemove = vm::onRemove,
                    onSend = vm::onSend,
                    onRetryDirs = vm::onRetryDirs,
                    onRetryNow = container.hubManager::retryNow,
                    onCancel = ::cancel,
                    onOpenApp = {
                        startActivity(Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
                        finish()
                    },
                )
            }
        }
    }

    private fun cancel() {
        vm.onCancel()
        finish()
    }

    private fun openConversation(t: ShareTarget) {
        startActivity(
            Intent(this, MainActivity::class.java)
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                .putExtra(Notifications.EXTRA_HOST_ID, t.hostId)
                .putExtra(Notifications.EXTRA_WORK_DIR_ID, t.workDirId)
                .putExtra(Notifications.EXTRA_SESSION_ID, t.sessionId),
        )
        finish()
    }
}
