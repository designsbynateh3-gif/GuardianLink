package com.guardianlink.parent

import android.Manifest
import android.animation.ObjectAnimator
import android.animation.ValueAnimator
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.View
import android.view.animation.AccelerateDecelerateInterpolator
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.PopupMenu
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat
import androidx.swiperefreshlayout.widget.SwipeRefreshLayout
import com.google.android.material.button.MaterialButton
import com.google.android.material.materialswitch.MaterialSwitch
import org.json.JSONArray
import org.json.JSONObject

class DashboardActivity : AppCompatActivity() {

    private lateinit var api: ApiClient
    private val handler = Handler(Looper.getMainLooper())
    private val refreshInterval = 8000L

    private lateinit var computerName: TextView
    private lateinit var onlineStatus: TextView
    private lateinit var statusDot: View
    private lateinit var modeText: TextView
    private lateinit var modeSubtext: TextView
    private lateinit var warningsCount: TextView
    private lateinit var restrictionStatus: TextView
    private lateinit var currentAppText: TextView
    private lateinit var restrictionCard: LinearLayout
    private lateinit var restrictionText: TextView
    private lateinit var swipeRefresh: SwipeRefreshLayout
    private var pulseAnimator: ValueAnimator? = null

    private companion object {
        const val REQ_NOTIFICATIONS = 1001
    }

    private val refreshRunnable = object : Runnable {
        override fun run() {
            refreshStatus()
            handler.postDelayed(this, refreshInterval)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_dashboard)

        api = ApiClient.getInstance(this)

        computerName = findViewById<android.widget.TextView>(R.id.computerName)
        onlineStatus = findViewById<android.widget.TextView>(R.id.onlineStatus)
        statusDot = findViewById<View>(R.id.statusDot)
        modeText = findViewById<android.widget.TextView>(R.id.modeText)
        modeSubtext = findViewById<android.widget.TextView>(R.id.modeSubtext)
        warningsCount = findViewById<android.widget.TextView>(R.id.warningsCount)
        restrictionStatus = findViewById<android.widget.TextView>(R.id.restrictionStatus)
        currentAppText = findViewById<android.widget.TextView>(R.id.currentAppText)
        restrictionCard = findViewById<LinearLayout>(R.id.restrictionCard)
        restrictionText = findViewById<android.widget.TextView>(R.id.restrictionText)
        swipeRefresh = findViewById(R.id.swipeRefresh)

        // Start the cloud controller tunnel immediately. Waiting until the first feature request
        // made remote mobile-data status appear offline even when the PC tunnel was connected.
        Prefs.activeComputer(this)?.let { computer ->
            Thread { api.relayClient().warmConnection(computer) }.start()
        }

        computerName.text = Prefs.getDeviceName(this) ?: "Child Computer"

        // Self-hosted alert push: the switch starts/stops the foreground service that notifies
        // the moment something important happens on any paired computer.
        val pushSwitch = findViewById<MaterialSwitch>(R.id.pushSwitch)
        pushSwitch.isChecked = Prefs.isPushEnabled(this)
        pushSwitch.setOnCheckedChangeListener { _, checked ->
            Prefs.setPushEnabled(this, checked)
            if (checked) {
                // Android 13+ needs a runtime permission before notifications can be shown.
                if (Build.VERSION.SDK_INT >= 33 &&
                    ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
                    ActivityCompat.requestPermissions(this, arrayOf(Manifest.permission.POST_NOTIFICATIONS), REQ_NOTIFICATIONS)
                }
                AlertPushService.start(this)
            } else {
                AlertPushService.stop(this)
            }
        }

        // Relay connection notifications: show a brief toast when the phone switches between
        // LAN relay (same Wi-Fi, fast) and cloud relay (mobile data / remote, still works).
        api.setRelaySwitchListener(object : RelayClient.RelaySwitchListener {
            override fun onRelayKindChanged(kind: String) {
                handler.post {
                    val msg = when (kind) {
                        "lan" -> "📶 Using local relay — low latency, same Wi-Fi"
                        "cloud" -> "☁️ Switched to cloud relay — remote access active"
                        else -> return@post
                    }
                    Toast.makeText(this@DashboardActivity, msg, Toast.LENGTH_SHORT).show()
                }
            }
        })

        // Tapping the computer name opens a fast switch menu right here — pick another paired
        // computer (or jump to the full manager) without leaving the dashboard.
        computerName.setOnClickListener { showComputerSwitcher(it) }
        findViewById<View>(R.id.computerNameRow).setOnClickListener { showComputerSwitcher(it) }

        swipeRefresh.setColorSchemeResources(R.color.guardian_primary, R.color.guardian_accent)
        swipeRefresh.setProgressBackgroundColorSchemeResource(R.color.surface_card)
        swipeRefresh.setOnRefreshListener { refreshStatus() }

        findViewById<MaterialButton>(R.id.buttonLockComputer).setOnClickListener {
            confirmAndSend("Immediately lock the child's computer screen?", "lock_computer")
        }
        findViewById<MaterialButton>(R.id.buttonUnlockRestriction).setOnClickListener {
            confirmAndSend("Lift the current restriction on this computer?", "unlock_restriction")
        }
        findViewById<MaterialButton>(R.id.buttonResetWarnings).setOnClickListener {
            confirmAndSend("Reset the warning counter back to zero?", "reset_warnings")
        }
        findViewById<MaterialButton>(R.id.buttonViewActivity).setOnClickListener {
            startActivity(Intent(this, ActivityLogActivity::class.java))
        }
        findViewById<MaterialButton>(R.id.buttonViewRules).setOnClickListener {
            startActivity(Intent(this, RulesActivity::class.java))
        }
        findViewById<MaterialButton>(R.id.buttonViewAlerts).setOnClickListener {
            startActivity(Intent(this, AlertsActivity::class.java))
        }
        findViewById<MaterialButton>(R.id.buttonScreenTime).setOnClickListener {
            startActivity(Intent(this, ScreenTimeActivity::class.java))
        }
        findViewById<MaterialButton>(R.id.buttonTaskManager).setOnClickListener {
            startActivity(Intent(this, TaskManagerActivity::class.java))
        }
        findViewById<MaterialButton>(R.id.buttonSendMessage).setOnClickListener {
            startActivity(Intent(this, MessagesActivity::class.java))
        }
        findViewById<MaterialButton>(R.id.buttonScreenshots).setOnClickListener {
            startActivity(Intent(this, ScreenshotsActivity::class.java))
        }
        findViewById<MaterialButton>(R.id.buttonVoiceRelay).setOnClickListener {
            startActivity(Intent(this, VoiceActivity::class.java))
        }
        findViewById<MaterialButton>(R.id.buttonYouTube).setOnClickListener {
            val isBlocked = it.tag as? Boolean ?: false
            if (isBlocked) {
                api.unblockYouTube { success ->
                    runOnUiThread {
                        if (success) {
                            it.tag = false
                            (it as MaterialButton).text = "Block YouTube"
                            Toast.makeText(this, "YouTube unblocked", Toast.LENGTH_SHORT).show()
                        }
                    }
                }
            } else {
                api.blockYouTube { success ->
                    runOnUiThread {
                        if (success) {
                            it.tag = true
                            (it as MaterialButton).text = "Unblock YouTube"
                            Toast.makeText(this, "YouTube blocked", Toast.LENGTH_SHORT).show()
                        }
                    }
                }
            }
        }
        findViewById<MaterialButton>(R.id.buttonVideoCall).setOnClickListener {
            startActivity(Intent(this, VideoCallActivity::class.java))
        }
        findViewById<MaterialButton>(R.id.buttonBrowserHistory).setOnClickListener {
            startActivity(Intent(this, BrowserHistoryActivity::class.java))
        }
        findViewById<MaterialButton>(R.id.buttonChatHistory).setOnClickListener {
            startActivity(Intent(this, ChatHistoryActivity::class.java))
        }

        // Live & Insights
        findViewById<MaterialButton>(R.id.buttonLiveScreen).setOnClickListener {
            startActivity(Intent(this, LiveScreenActivity::class.java))
        }
        findViewById<MaterialButton>(R.id.buttonSummary).setOnClickListener {
            startActivity(Intent(this, SummaryActivity::class.java))
        }
        findViewById<MaterialButton>(R.id.buttonAccessRequests).setOnClickListener {
            startActivity(Intent(this, AccessRequestsActivity::class.java))
        }
        findViewById<MaterialButton>(R.id.buttonFiles).setOnClickListener {
            startActivity(Intent(this, FilesActivity::class.java))
        }
        findViewById<MaterialButton>(R.id.buttonDevices).setOnClickListener {
            startActivity(Intent(this, DevicesActivity::class.java))
        }
        findViewById<MaterialButton>(R.id.buttonSearches).setOnClickListener {
            startActivity(Intent(this, SearchesActivity::class.java))
        }
        findViewById<MaterialButton>(R.id.buttonDeviceAccess).setOnClickListener {
            startActivity(Intent(this, DeviceAccessActivity::class.java))
        }
        findViewById<MaterialButton>(R.id.buttonNetwork).setOnClickListener {
            startActivity(Intent(this, NetworkActivityActivity::class.java))
        }

        // Power controls
        findViewById<MaterialButton>(R.id.buttonPowerOff).setOnClickListener {
            confirmAndSend("Shut down the child's computer?", "power_off")
        }
        findViewById<MaterialButton>(R.id.buttonRestart).setOnClickListener {
            confirmAndSend("Restart the child's computer?", "restart")
        }
        findViewById<MaterialButton>(R.id.buttonLogOut).setOnClickListener {
            confirmAndSend("Log out of the child's computer session?", "log_out")
        }
        findViewById<MaterialButton>(R.id.buttonBlockInternet).setOnClickListener {
            val blocked = it.tag as? Boolean ?: false
            if (blocked) {
                confirmAndSend("Restore internet access to this computer?", "unblock_internet")
            } else {
                confirmAndSend("Block all internet access on this computer? DNS and the relay stay reachable so you can unblock.", "block_internet")
            }
        }
        findViewById<TextView>(R.id.unpairLink).setOnClickListener {
            val active = Prefs.activeComputer(this)
            AlertDialog.Builder(this)
                .setTitle("Disconnect this computer?")
                .setMessage("Remove ${active?.name ?: "this computer"} from this phone? You'll need to pair again from the computer to reconnect.")
                .setPositiveButton("Disconnect") { _, _ ->
                    Prefs.removeComputer(this, active?.id ?: "")
                    if (Prefs.isPaired(this)) {
                        recreate()
                    } else {
                        startActivity(Intent(this, PairingActivity::class.java))
                        finish()
                    }
                }
                .setNegativeButton("Cancel", null)
                .show()
        }

        val heroCard = findViewById<android.view.View>(R.id.heroCard)
        heroCard.alpha = 0f
        heroCard.translationY = 40f
        heroCard.animate().alpha(1f).translationY(0f).setDuration(450).setStartDelay(120).setInterpolator(AccelerateDecelerateInterpolator()).start()
    }

    override fun onResume() {
        super.onResume()
        handler.post(refreshRunnable)
    }

    override fun onPause() {
        super.onPause()
        handler.removeCallbacks(refreshRunnable)
        pulseAnimator?.cancel()
    }

    @Suppress("DEPRECATION")
    override fun onBackPressed() {
        // The dashboard is the home screen — pressing Back should minimize the app to the
        // background (like pressing Home) instead of finishing the activity and disconnecting.
        moveTaskToBack(true)
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        // Notifications permission granted (or denied) — keep the push service running either
        // way; without the permission it simply can't display notifications, which is the user's
        // OS-level choice.
        if (requestCode == REQ_NOTIFICATIONS && Prefs.isPushEnabled(this)) {
            AlertPushService.start(this)
        }
    }

    private fun startPulse() {

        pulseAnimator?.cancel()
        pulseAnimator = ValueAnimator.ofFloat(1f, 0.35f, 1f).apply {
            duration = 1400
            interpolator = AccelerateDecelerateInterpolator()
            repeatCount = ValueAnimator.INFINITE
            repeatMode = ValueAnimator.RESTART
            addUpdateListener { animation ->
                statusDot.alpha = animation.animatedValue as Float
            }
            start()
        }
    }

    private fun stopPulse() {
        pulseAnimator?.cancel()
        statusDot.alpha = 1f
    }

    private fun confirmAndSend(message: String, action: String) {
        AlertDialog.Builder(this)
            .setMessage(message)
            .setPositiveButton("Confirm") { _, _ ->
                api.sendCommand(action) { success ->
                    runOnUiThread {
                        Toast.makeText(this, if (success) "Done." else "Could not reach the computer.", Toast.LENGTH_SHORT).show()
                        refreshStatus()
                    }
                }
            }
            .setNegativeButton("Cancel", null)
            .show()
    }

    /**
     * In-place computer switch control on the dashboard header: lists every paired computer and
     * switches the active one immediately (no navigation). Also offers a link to the full manager.
     */
    private fun showComputerSwitcher(anchor: View) {
        val computers = Prefs.getComputers(this)
        if (computers.isEmpty()) return
        val activeId = Prefs.activeComputer(this)?.id

        val popup = PopupMenu(this, anchor)
        computers.forEach { c ->
            val prefix = if (c.id == activeId) "✓ " else "   "
            val item = popup.menu.add("$prefix${c.name}")
            item.setOnMenuItemClickListener {
                if (c.id != activeId) {
                    Prefs.setActive(this, c.id)
                    // Rebuild the dashboard so everything repolls for the newly active computer.
                    Toast.makeText(this, "Now viewing ${c.name}", Toast.LENGTH_SHORT).show()
                    recreate()
                }
                true
            }
        }
        popup.menu.add("Manage computers…").setOnMenuItemClickListener {
            startActivity(Intent(this, ComputersActivity::class.java))
            true
        }
        popup.show()
    }

    private fun refreshYouTubeState() {
        api.getRules { json ->
            runOnUiThread {
                if (json != null) {
                    val blockedSites = json.optJSONArray("blockedSites") ?: JSONArray()
                    var isBlocked = false
                    for (i in 0 until blockedSites.length()) {
                        val domain = blockedSites.getString(i).toLowerCase()
                        if (listOf("youtube.com", "www.youtube.com", "youtu.be").any { domain.startsWith(it) }) {
                            isBlocked = true
                            break
                        }
                    }
                    val youtubeBtn = findViewById<MaterialButton>(R.id.buttonYouTube)
                    if (isBlocked) {
                        youtubeBtn.tag = true
                        youtubeBtn.text = "Unblock YouTube"
                    } else {
                        youtubeBtn.tag = false
                        youtubeBtn.text = "Block YouTube"
                    }
                }
            }
        }
    }

    private fun refreshStatus() {
        refreshYouTubeState()
        api.getStatus { json ->
            runOnUiThread {
                swipeRefresh.isRefreshing = false

                // Offline fallback: keep showing the last-known status from the offline cache
                // instead of dropping to a blank dashboard.
                val effective = if (json != null) {
                    OfflineCache.saveJson(this, OfflineCache.KEY_STATUS, json.toString())
                    json
                } else {
                    OfflineCache.loadJson(this, OfflineCache.KEY_STATUS)?.let { JSONObject(it) }
                }

                if (effective == null) {
                    onlineStatus.text = "Offline"
                    onlineStatus.setTextColor(ContextCompat.getColor(this, R.color.status_offline))
                    statusDot.setBackgroundResource(R.drawable.dot_offline)
                    stopPulse()
                    modeSubtext.text = "Can't reach the computer right now"
                    return@runOnUiThread
                }

                if (json == null) {
                    onlineStatus.text = "Offline • cached"
                    onlineStatus.setTextColor(ContextCompat.getColor(this, R.color.status_warning))
                    statusDot.setBackgroundResource(R.drawable.dot_offline)
                    stopPulse()
                } else {
                    onlineStatus.text = "Online"
                    onlineStatus.setTextColor(ContextCompat.getColor(this, R.color.status_online))
                    statusDot.setBackgroundResource(R.drawable.dot_online)
                    startPulse()
                }

                val json = effective

                computerName.text = json.optString("computerName", "Child Computer")

                val (modeName, modeDescription, modeIcon) = when {
                    json.optBoolean("schoolModeActive") -> Triple("School Mode", "Games, videos & social media restricted", R.drawable.ic_users)
                    json.optBoolean("bedtimeActive") -> Triple("Bedtime Mode", "Screen time is limited", R.drawable.ic_moon)
                    else -> Triple("Normal Mode", "All systems active and monitoring", R.drawable.ic_check_circle)
                }
                modeText.text = modeName
                modeSubtext.text = modeDescription
                findViewById<ImageView>(R.id.modeIcon).setImageResource(modeIcon)

                val warnings = json.optInt("warnings", 0)
                warningsCount.text = warnings.toString()
                currentAppText.text = json.optString("currentApplication", "-")

                val restricted = json.optBoolean("restricted", false)
                val longLock = json.optBoolean("longLockActive", false)

                val internetBlocked = json.optBoolean("internetBlocked", false)
                val internetBtn = findViewById<MaterialButton>(R.id.buttonBlockInternet)
                if (internetBlocked) {
                    internetBtn.tag = true
                    internetBtn.text = "Unblock Internet"
                } else {
                    internetBtn.tag = false
                    internetBtn.text = "Block Internet"
                }

                if (restricted) {
                    restrictionStatus.text = "Yes"
                    restrictionCard.visibility = View.VISIBLE
                    restrictionText.text = if (longLock) {
                        "24-hour lock active. Use 'Lift Lock' to remove."
                    } else {
                        "Restricted until ${json.optString("restrictedUntil", "")}"
                    }
                } else {
                    restrictionStatus.text = "No"
                    restrictionCard.visibility = View.GONE
                }
            }
        }
    }
}