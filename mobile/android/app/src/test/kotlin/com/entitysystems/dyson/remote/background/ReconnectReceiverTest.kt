package com.entitysystems.dyson.remote.background

import android.app.AlarmManager
import android.app.Application
import android.content.Intent
import androidx.test.core.app.ApplicationProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.DysonApp
import com.entitysystems.dyson.remote.storage.AppSettings
import kotlinx.coroutines.flow.flowOf
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config
import org.robolectric.shadows.ShadowAlarmManager

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35], application = DysonApp::class)
class ReconnectReceiverTest {
    private val app get() = ApplicationProvider.getApplicationContext<Application>() as DysonApp
    private val alarms get() = shadowOf(app.getSystemService(AlarmManager::class.java))

    private fun settings(host: String? = "h1", keep: Boolean = true, auto: Boolean = true) =
        runBlocking { app.container.settingsStore.update { AppSettings(keepConnected = keep, autoReconnect = auto, lastActiveHostId = host) } }

    private fun fire(action: String?) = ReconnectReceiver().onReceive(app, Intent(action))

    /** The receiver works on appScope (Dispatchers.Default); wait for its alarm. */
    private fun awaitAlarm(): ShadowAlarmManager.ScheduledAlarm? {
        repeat(100) { alarms.peekNextScheduledAlarm()?.let { return it }; Thread.sleep(50) }
        return null
    }

    private fun exactExtra(a: ShadowAlarmManager.ScheduledAlarm) =
        shadowOf(a.operation).savedIntent.getBooleanExtra(AlarmReconnectScheduler.EXTRA_EXACT, false)

    @Test
    fun bootRearmsWhenSettingsAndLastHostAllow() {
        ShadowAlarmManager.setCanScheduleExactAlarms(true)
        settings()
        fire(Intent.ACTION_BOOT_COMPLETED)
        assertNotNull(awaitAlarm())
    }

    @Test
    fun packageReplacedAndPermissionChangedRearmToo() {
        settings()
        fire(Intent.ACTION_MY_PACKAGE_REPLACED)
        assertNotNull(awaitAlarm())
        app.getSystemService(AlarmManager::class.java).cancel(alarms.peekNextScheduledAlarm()!!.operation!!)
        assertNull(alarms.peekNextScheduledAlarm())
        fire(ReconnectReceiver.ACTION_EXACT_ALARM_PERMISSION_CHANGED)
        assertNotNull(awaitAlarm())
    }

    @Test
    fun rearmNeedsKeepConnectedAutoReconnectAndALastHost() {
        val scheduler = AlarmReconnectScheduler(app)
        for ((host, keep, auto) in listOf(Triple(null, true, true), Triple("h1", false, true), Triple("h1", true, false))) {
            val s = AppSettings(keepConnected = keep, autoReconnect = auto, lastActiveHostId = host)
            runBlocking { rearmFromSettings(flowOf(s), scheduler) }
            assertNull("$host $keep $auto", alarms.peekNextScheduledAlarm())
        }
        runBlocking { rearmFromSettings(flowOf(AppSettings(lastActiveHostId = "h1")), scheduler) }
        assertNotNull(alarms.peekNextScheduledAlarm())
    }

    @Test
    fun exactAlarmWhenPermittedAndInexactOtherwise() {
        ShadowAlarmManager.setCanScheduleExactAlarms(true)
        val scheduler = AlarmReconnectScheduler(app)
        scheduler.arm(5, 0)
        val exact = checkNotNull(alarms.peekNextScheduledAlarm())
        assertTrue(exactExtra(exact))
        assertTrue(exact.allowWhileIdle)
        scheduler.cancel()
        assertNull(alarms.peekNextScheduledAlarm())

        ShadowAlarmManager.setCanScheduleExactAlarms(false)
        scheduler.arm(5, 0)
        val inexact = checkNotNull(alarms.peekNextScheduledAlarm())
        assertFalse(exactExtra(inexact))
        assertTrue(inexact.allowWhileIdle)
        assertEquals(AlarmManager.ELAPSED_REALTIME_WAKEUP, inexact.type)
    }

    @Test
    fun rearmingReplacesTheSingleAlarm() {
        val scheduler = AlarmReconnectScheduler(app)
        scheduler.arm(5, 0)
        scheduler.arm(10, 0)
        assertEquals(1, alarms.scheduledAlarms.size)
    }

    @Test
    fun unknownOrMissingActionsAreIgnored() {
        settings()
        fire("com.example.EVIL")
        fire(null)
        fire(Intent.ACTION_BATTERY_LOW)
        Thread.sleep(300)
        assertNull(alarms.peekNextScheduledAlarm())
    }
}
