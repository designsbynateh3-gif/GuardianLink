package com.guardianlink.parent

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

/**
 * Restarts the alert-push service after a device reboot when push is enabled and at least one
 * computer is paired. dataSync foreground services may be started from BOOT_COMPLETED while the
 * app targets SDK 34 (the Android 15+ restriction on that combination doesn't apply yet); the
 * start is wrapped defensively anyway so a strict OEM build can never crash the boot receiver —
 * the service also restarts the next time the parent simply opens the app.
 */
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != Intent.ACTION_BOOT_COMPLETED) return
        if (!Prefs.isPushEnabled(context) || !Prefs.isPaired(context)) return
        try {
            AlertPushService.start(context)
        } catch (_: Exception) {
            // ForegroundServiceStartNotAllowedException on strict builds — the app start path
            // (MainActivity) brings the service up the next time GuardianLink is opened.
        }
    }
}
