package com.guardianlink.parent

import android.content.Intent
import android.os.Bundle
import androidx.appcompat.app.AppCompatActivity

class MainActivity : AppCompatActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)

        // Keep alert push running whenever the app is opened (covers fresh installs and the
        // first launch after an Android force-stop, where the boot receiver can't run).
        if (Prefs.isPushEnabled(this) && Prefs.isPaired(this)) {
            try { AlertPushService.start(this) } catch (_: Exception) { }
        }

        val next = if (Prefs.isPaired(this)) DashboardActivity::class.java else PairingActivity::class.java
        startActivity(Intent(this, next))
        finish()
    }
}
