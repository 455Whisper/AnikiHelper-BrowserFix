package io.github.anikiremote

import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder
import android.os.PowerManager
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import androidx.core.content.ContextCompat
import io.github.anikiremote.widget.RemoteWidget
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

/**
 * Keeps a connection to the PC so the widget follows what's on screen (D-pad in the library,
 * touchpad in the browser, Guide in games). Shows a quiet notification while it runs.
 */
class LiveService : Service() {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        if (!goForeground()) {
            stopSelf()
            return
        }
        Remote.acquire(this, HOLDER)
        scope.launch {
            val power = getSystemService(Context.POWER_SERVICE) as PowerManager
            while (true) {
                // Song / game info for the widget; skipped while the phone screen is off.
                if (Remote.isConnected && power.isInteractive) Remote.requestStatus()
                delay(10_000)
            }
        }
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP) {
            Prefs.setLiveWidget(this, false)
            stopSelf()
            return START_NOT_STICKY
        }
        return START_STICKY
    }

    override fun onDestroy() {
        scope.cancel()
        Remote.release(HOLDER)
        Thread { RemoteWidget.redraw(applicationContext) }.start()
        super.onDestroy()
    }

    private fun goForeground(): Boolean {
        val manager = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            manager.createNotificationChannel(
                NotificationChannel(CHANNEL, "Live widget", NotificationManager.IMPORTANCE_MIN).apply {
                    description = "Keeps the Aniki Remote widget in step with your PC"
                    setShowBadge(false)
                }
            )
        }
        val open = PendingIntent.getActivity(
            this, 10, Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val stop = PendingIntent.getService(
            this, 11, Intent(this, LiveService::class.java).setAction(ACTION_STOP),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val notification = NotificationCompat.Builder(this, CHANNEL)
            .setSmallIcon(R.drawable.ic_w_overlay)
            .setContentTitle("Live widget")
            .setContentText("Following ${Prefs.pcName(this)}")
            .setOngoing(true)
            .setSilent(true)
            .setPriority(NotificationCompat.PRIORITY_MIN)
            .setContentIntent(open)
            .addAction(0, "Turn off", stop)
            .build()
        return try {
            val type = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE else 0
            ServiceCompat.startForeground(this, NOTIFICATION_ID, notification, type)
            true
        } catch (_: Exception) {
            false
        }
    }

    companion object {
        private const val CHANNEL = "live_widget"
        private const val NOTIFICATION_ID = 1
        private const val HOLDER = "live"
        private const val ACTION_STOP = "io.github.anikiremote.STOP_LIVE"

        /** Starts it if the live widget is on and a PC is paired. Safe to call anywhere. */
        fun startIfWanted(context: Context) {
            if (!Prefs.liveWidget(context) || !Prefs.isPaired(context)) return
            try {
                ContextCompat.startForegroundService(context, Intent(context, LiveService::class.java))
            } catch (_: Exception) {
                // Android can refuse from the background; the next app open or widget tap retries.
            }
        }

        fun stop(context: Context) {
            context.stopService(Intent(context, LiveService::class.java))
        }
    }
}

/** Brings the live widget back after a phone restart. */
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action == Intent.ACTION_BOOT_COMPLETED || intent.action == Intent.ACTION_MY_PACKAGE_REPLACED) {
            LiveService.startIfWanted(context)
        }
    }
}
