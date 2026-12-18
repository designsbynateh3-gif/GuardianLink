package com.guardianlink.parent

import android.content.Intent
import android.graphics.BitmapFactory
import android.os.Bundle
import android.util.Base64
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.BaseAdapter
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ListView
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.button.MaterialButton
import com.google.android.material.switchmaterial.SwitchMaterial
import com.google.android.material.tabs.TabLayout
import kotlin.concurrent.thread

class ScreenshotsActivity : AppCompatActivity() {

    private lateinit var api: ApiClient
    private lateinit var listView: ListView
    private lateinit var emptyText: TextView
    private lateinit var tabLabel: TextView
    private lateinit var intervalText: TextView
    private lateinit var switchAuto: SwitchMaterial
    private lateinit var tabs: TabLayout
    private val screenshots = mutableListOf<ScreenshotItem>()
    private val filteredScreenshots = mutableListOf<ScreenshotItem>()
    private var activeFilter: String = "all"

    data class ScreenshotItem(
        val filename: String,
        val capturedAt: String,
        val type: String,
        val sizeKB: Long
    )

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_screenshots)

        api = ApiClient.getInstance(this)
        listView = findViewById(R.id.screenshotList)
        emptyText = findViewById(R.id.emptyText)
        tabLabel = findViewById(R.id.tabLabel)
        intervalText = findViewById(R.id.intervalText)
        switchAuto = findViewById(R.id.switchAutoCapture)
        tabs = findViewById(R.id.screenshotTabs)

        // Tabs: who took the screenshot — student (floating button on the PC), parent (this
        // app), or auto (timer). Keeps long lists findable.
        tabs.addTab(tabs.newTab().setText("All"))
        tabs.addTab(tabs.newTab().setText("Student"))
        tabs.addTab(tabs.newTab().setText("Parent"))
        tabs.addTab(tabs.newTab().setText("Auto"))
        tabs.addTab(tabs.newTab().setText("Schedule"))
        tabs.addOnTabSelectedListener(object : TabLayout.OnTabSelectedListener {
            override fun onTabSelected(tab: TabLayout.Tab) {
                activeFilter = when (tab.position) {
                    1 -> "student"
                    2 -> "parent"
                    3 -> "auto"
                    4 -> "schedule"
                    else -> "all"
                }
                applyFilter()
            }
            override fun onTabUnselected(tab: TabLayout.Tab) {}
            override fun onTabReselected(tab: TabLayout.Tab) {}
        })

        findViewById<View>(R.id.backButton).setOnClickListener { finish() }

        listView.adapter = ScreenshotAdapter()

        listView.setOnItemLongClickListener { _, _, pos, _ ->
            if (pos < filteredScreenshots.size) {
                val item = filteredScreenshots[pos]
                AlertDialog.Builder(this, R.style.ThemeOverlay_GuardianLink_MaterialAlertDialog)
                    .setTitle("Delete screenshot?")
                    .setMessage(item.filename)
                    .setPositiveButton("Delete") { _, _ -> deleteScreenshot(item) }
                    .setNegativeButton("Cancel", null)
                    .show()
            }
            true
        }

        // Interval buttons
        findViewById<MaterialButton>(R.id.btnInterval3).setOnClickListener { setInterval(3) }
        findViewById<MaterialButton>(R.id.btnInterval5).setOnClickListener { setInterval(5) }
        findViewById<MaterialButton>(R.id.btnInterval10).setOnClickListener { setInterval(10) }

        // Auto capture toggle
        switchAuto.setOnCheckedChangeListener { _, isChecked ->
            api.sendCommand("set_screenshot_enabled",
                org.json.JSONObject().put("enabled", isChecked)) { }
        }

        // Manual capture
        findViewById<MaterialButton>(R.id.btnManualCapture).setOnClickListener {
            it.isEnabled = false
            api.captureScreenshot { success ->
                runOnUiThread {
                    it.isEnabled = true
                    Toast.makeText(this,
                        if (success) "Screenshot captured" else "Could not reach computer",
                        Toast.LENGTH_SHORT).show()
                    if (success) loadScreenshots()
                }
            }
        }

        loadScreenshots()
    }

    private fun loadScreenshots() {
        api.getScreenshots { json ->
            // Offline fallback: list the last-known screenshots from the offline cache. Their
            // images may still be cached locally too, so the gallery stays usable offline.
            val effective = if (json != null) {
                OfflineCache.saveJson(this, OfflineCache.KEY_SCREENSHOTS, json.toString())
                json
            } else {
                OfflineCache.loadJson(this, OfflineCache.KEY_SCREENSHOTS)?.let { org.json.JSONObject(it) }
            }

            screenshots.clear()
            val arr = effective?.optJSONArray("screenshots")
            if (arr != null) {
                for (i in 0 until arr.length()) {
                    val obj = arr.getJSONObject(i)
                    screenshots.add(ScreenshotItem(
                        filename = obj.getString("filename"),
                        capturedAt = obj.optString("capturedAt", ""),
                        type = obj.optString("type", "auto"),
                        sizeKB = obj.optLong("sizeKB", 0)
                    ))
                }
            }
            runOnUiThread { applyFilter() }
        }
    }

    private fun applyFilter() {
        filteredScreenshots.clear()
        if (activeFilter == "all") {
            filteredScreenshots.addAll(screenshots)
        } else if (activeFilter == "auto") {
            // Auto captures include the timer plus the memory-spike / game-launch triggers.
            filteredScreenshots.addAll(screenshots.filter { it.type in setOf("auto", "memory", "game") })
        } else {
            filteredScreenshots.addAll(screenshots.filter { it.type == activeFilter })
        }

        if (filteredScreenshots.isEmpty()) {
            emptyText.text = when (activeFilter) {
                "student" -> "No student screenshots yet"
                "parent" -> "No parent screenshots yet"
                "auto" -> "No auto captures yet"
                "schedule" -> "No schedule captures yet"
                else -> "No screenshots yet"
            }
            emptyText.visibility = View.VISIBLE
            listView.visibility = View.GONE
        } else {
            emptyText.visibility = View.GONE
            listView.visibility = View.VISIBLE
        }
        tabLabel.text = when (activeFilter) {
            "student" -> "STUDENT SCREENSHOTS"
            "parent" -> "PARENT SCREENSHOTS"
            "auto" -> "AUTO CAPTURES"
            "schedule" -> "SCHEDULE SCREENSHOTS"
            else -> "ALL CAPTURED SCREENSHOTS"
        }
        (listView.adapter as ScreenshotAdapter).notifyDataSetChanged()
    }

    private fun setInterval(minutes: Int) {
        intervalText.text = "$minutes min"
        api.sendCommand("set_screenshot_interval",
            org.json.JSONObject().put("minutes", minutes)) { success ->
            runOnUiThread {
                Toast.makeText(this,
                    if (success) "Interval set to $minutes min" else "Could not reach computer",
                    Toast.LENGTH_SHORT).show()
            }
        }
    }

    private fun deleteScreenshot(item: ScreenshotItem) {
        api.sendCommand("delete_screenshot",
            org.json.JSONObject().put("filename", item.filename)) {
            loadScreenshots()
        }
    }

    private fun loadScreenshotImage(filename: String, imageView: ImageView) {
        thread {
            // Works on the local network (direct) and remotely (through the encrypted relay):
            // ApiClient picks the right transport for the active computer. Fresh bytes are cached
            // offline so previously viewed screenshots still render when the computer is unreachable.
            api.getScreenshotBytes(filename) { bytes ->
                if (bytes != null) {
                    OfflineCache.saveBytes(this, OfflineCache.screenshotKey(filename), bytes)
                    val bitmap = BitmapFactory.decodeByteArray(bytes, 0, bytes.size)
                    runOnUiThread { imageView.setImageBitmap(bitmap) }
                } else {
                    val cached = OfflineCache.loadBytes(this, OfflineCache.screenshotKey(filename))
                    if (cached != null) {
                        val bitmap = BitmapFactory.decodeByteArray(cached, 0, cached.size)
                        runOnUiThread { imageView.setImageBitmap(bitmap) }
                    }
                }
            }
        }
    }

    inner class ScreenshotAdapter : BaseAdapter() {
        override fun getCount() = filteredScreenshots.size
        override fun getItem(pos: Int) = filteredScreenshots[pos]
        override fun getItemId(pos: Int) = pos.toLong()

        override fun getView(pos: Int, convertView: View?, parent: ViewGroup): View {
            val view = convertView ?: LayoutInflater.from(this@ScreenshotsActivity)
                .inflate(R.layout.item_screenshot, parent, false)
            val item = filteredScreenshots[pos]

            view.findViewById<TextView>(R.id.screenshotType).text = when (item.type) {
                "student", "manual" -> "Student screenshot"
                "parent" -> "Parent screenshot"
                "schedule" -> "Daily schedule"
                "memory" -> "Memory spike"
                "game" -> "Game launch"
                else -> "Auto capture"
            }

            val timeStr = try {
                val dt = java.time.OffsetDateTime.parse(item.capturedAt)
                dt.withOffsetSameInstant(java.time.ZoneOffset.systemDefault()
                    .rules.getOffset(java.time.Instant.now()))
                    .toLocalDateTime()
                    .format(java.time.format.DateTimeFormatter.ofPattern("MMM d, h:mm a"))
            } catch (_: Exception) { item.filename }
            view.findViewById<TextView>(R.id.screenshotDate).text = timeStr

            val imageView = view.findViewById<ImageView>(R.id.screenshotImage)
            imageView.setImageBitmap(null)
            loadScreenshotImage(item.filename, imageView)

            return view
        }
    }
}
