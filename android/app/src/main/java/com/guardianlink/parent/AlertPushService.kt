package com.guardianlink.parent

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import org.json.JSONObject
import java.util.concurrent.CompletableFuture
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import kotlin.concurrent.thread

/**
 * GuardianLink Gold alert push — a fully self-hosted notification service.
 *
 * The parent is alerted the moment something important happens on a paired computer, with NO
 * third-party push provider (no Firebase/APNs). While this foreground service runs it polls every
 * paired computer's `/alerts?since_id=` endpoint (over the same LAN or end-to-end-encrypted relay
 * channel the rest of the app uses — the zero-knowledge model is untouched) and posts a system
 * notification per genuinely new alert, keeping a per-computer cursor so nothing is ever re-shown.
 *
 * It runs as a foreground service (disclosed, with an always-visible "monitoring active"
 * notification — consistent with the product's honest-monitoring philosophy), is START_STICKY so
 * the system restarts it, and is restarted on device reboot by [BootReceiver]. Polls every 10s.
 */
class AlertPushService : Service() {

    companion object {
        private const val CHANNEL_SERVICE = "guardianlink_service"
        private const val CHANNEL_ALERTS = "guardianlink_alerts"
        private const val NOTIFICATION_ID_SERVICE = 1
        private const val POLL_INTERVAL_MS = 10_000L

        @Volatile private var running = false
        @Volatile private var worker: Thread? = null

        fun start(context: Context) {
            ContextCompat.startForegroundService(context, Intent(context, AlertPushService::class.java))
        }

        fun stop(context: Context) {
            running = false
            context.stopService(Intent(context, AlertPushService::class.java))
        }

        fun isRunning(): Boolean = running
    }

    // One thread per computer per poll cycle, so a slow/unreachable computer never stalls the
    // others; each fetch is also bounded by a timeout below.
    private val executor: ExecutorService = Executors.newCachedThreadPool()

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        createChannels()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        startForeground(NOTIFICATION_ID_SERVICE, buildServiceNotification())
        running = true
        if (worker == null || worker?.isAlive != true) {
            worker = thread(name = "guardianlink-push") { pollLoop() }
        }
        return START_STICKY
    }

    override fun onDestroy() {
        running = false
        executor.shutdownNow()
        super.onDestroy()
    }

    private fun pollLoop() {
        while (running) {
            try {
                val computers = Prefs.getComputers(this)
                if (!Prefs.isPushEnabled(this) || computers.isEmpty()) {
                    // Nothing to watch (push switched off or no computers) — idle briefly and
                    // re-check; the dashboard toggling push calls stop() which ends the loop.
                    Thread.sleep(POLL_INTERVAL_MS)
                    continue
                }
                val tasks = computers.map { c -> executor.submit { pollComputer(c) } }
                // Bound the whole cycle so a dead computer (e.g. a relay host that accepts the
                // TCP connect but never answers) can't pile up slow tasks forever.
                tasks.forEach { t -> runCatching { t.get(25, TimeUnit.SECONDS) } }
            } catch (_: InterruptedException) {
                break
            } catch (_: Exception) { }
            try { Thread.sleep(POLL_INTERVAL_MS) } catch (_: InterruptedException) { break }
        }
    }

    private fun pollComputer(computer: Computer) {
        if (!running) return
        val api = ApiClient.getInstance(applicationContext)
        val since = Prefs.getAlertCursor(this, computer.id)

        val future = CompletableFuture<JSONObject?>()
        api.getAlertsSince(computer, since) { future.complete(it) }
        val json = try { future.get(20, TimeUnit.SECONDS) } catch (_: Exception) { null } ?: return

        val arr = json.optJSONArray("alerts") ?: return
        var maxId = since
        for (i in 0 until arr.length()) {
            val alert = arr.getJSONObject(i)
            val id = alert.optLong("id", 0L)
            if (id > since) notifyAlert(computer, alert)
            if (id > maxId) maxId = id
        }
        // Advance the cursor even for alerts above `since` that we didn't notify (defensive; the
        // endpoint only returns Id > since anyway) so the next poll starts where this one ended.
        if (maxId > since) Prefs.setAlertCursor(this, computer.id, maxId)
    }

    private fun notifyAlert(computer: Computer, alert: JSONObject) {
        val id = alert.optLong("id", 0L)
        val message = alert.optString("message", "New alert on ${computer.name}")

        val openAlerts = Intent(this, AlertsActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP
        }
        val contentIntent = PendingIntent.getActivity(
            this, (id and 0x7fffffff).toInt(), openAlerts,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)

        val notification = NotificationCompat.Builder(this, CHANNEL_ALERTS)
            .setSmallIcon(R.drawable.ic_bell)
            .setContentTitle("${friendlyType(alert.optString("type", "Alert"))} · ${computer.name}")
            .setContentText(message)
            .setStyle(NotificationCompat.BigTextStyle().bigText(message))
            .setContentIntent(contentIntent)
            .setAutoCancel(true)
            .setPriority(NotificationCompat.PRIORITY_HIGH)
            .build()

        val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        // Unique notification id per (computer, alert) so an alert is shown exactly once and a
        // new alert on the same computer doesn't replace an older one.
        val notifId = ((computer.id.hashCode() and 0x7fffffff) * 31 + (id and 0x7fffffff).toInt()) and 0x7fffffff
        try { nm.notify(notifId, notification) } catch (_: SecurityException) { }
    }

    private fun friendlyType(type: String): String = when (type.lowercase()) {
        "robloxblocked" -> "⛔ App Blocked"
        "appblocked" -> "⛔ App Blocked"
        "downloadable" -> "⬇️ File Downloaded"
        "downloadexecutable" -> "⚠️ Executable Downloaded"
        "usbconnected" -> "🔌 USB Device Connected"
        "chatflagged" -> "💬 Message Flagged"
        "websiteblocked" -> "🚫 Website Blocked"
        "screentimelimit" -> "⏱ Screen-Time Limit Reached"
        "tamper" -> "🛡️ Monitoring Alert"
        "maturecontent" -> "🔞 Mature Content Detected"
        "schoolgameblocked" -> "🎮 Game Blocked — School Hours"
        "bedtimelock" -> "🌙 Bedtime Lockdown"
        "bedtimepass" -> "✅ Bedtime Pass Approved"
        "accessrequest" -> "🙋 Access Request"
        else -> "🔔 GuardianLink Alert"
    }

    private fun buildServiceNotification(): Notification {
        val openDashboard = Intent(this, DashboardActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP
        }
        val contentIntent = PendingIntent.getActivity(
            this, 0, openDashboard,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)

        val count = Prefs.getComputers(this).size
        return NotificationCompat.Builder(this, CHANNEL_SERVICE)
            .setSmallIcon(R.drawable.ic_shield_logo)
            .setContentTitle("GuardianLink monitoring")
            .setContentText(if (count == 1) "Watching 1 computer for alerts"
                else "Watching $count computers for alerts")
            .setContentIntent(contentIntent)
            .setOngoing(true)
            .setPriority(NotificationCompat.PRIORITY_LOW)
            .build()
    }

    private fun createChannels() {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) return
        val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        nm.createNotificationChannel(
            NotificationChannel(CHANNEL_SERVICE, "Monitoring status", NotificationManager.IMPORTANCE_LOW).apply {
                description = "Shows that GuardianLink is actively watching your computers for alerts"
                setShowBadge(false)
            })
        nm.createNotificationChannel(
            NotificationChannel(CHANNEL_ALERTS, "Computer alerts", NotificationManager.IMPORTANCE_HIGH).apply {
                description = "Alerted the moment something important happens on a paired computer"
            })
    }
}
