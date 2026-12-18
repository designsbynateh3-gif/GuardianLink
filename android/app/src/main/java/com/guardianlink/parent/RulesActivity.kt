package com.guardianlink.parent

import android.os.Bundle
import android.view.Gravity
import android.view.LayoutInflater
import android.view.View
import android.widget.ArrayAdapter
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ListView
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.button.MaterialButton
import com.google.android.material.materialswitch.MaterialSwitch
import org.json.JSONArray

class RulesActivity : AppCompatActivity() {

    private lateinit var api: ApiClient
    private lateinit var domainList: ListView
    private val domains = mutableListOf<String>()
    private lateinit var adapter: ArrayAdapter<String>

    private lateinit var adultSwitch: MaterialSwitch
    private lateinit var gamblingSwitch: MaterialSwitch
    private lateinit var channelsContainer: LinearLayout
    private var loadingRules = true

    private lateinit var textSchoolHours: TextView
    private lateinit var textBedtimeHours: TextView
    private lateinit var textGamingPassStatus: TextView
    private lateinit var buttonEditSchool: MaterialButton
    private lateinit var buttonEditBedtime: MaterialButton
    private lateinit var buttonGamingPass: MaterialButton

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_rules)

        api = ApiClient.getInstance(this)
        domainList = findViewById(R.id.domainList)

        // The category/channel controls live in a list header so they scroll with the site list.
        val header = layoutInflater.inflate(R.layout.header_rules_controls, domainList, false)
        adultSwitch = header.findViewById(R.id.adultSwitch)
        gamblingSwitch = header.findViewById(R.id.gamblingSwitch)
        channelsContainer = header.findViewById(R.id.channelsContainer)

        textSchoolHours = header.findViewById(R.id.textSchoolHours)
        textBedtimeHours = header.findViewById(R.id.textBedtimeHours)
        textGamingPassStatus = header.findViewById(R.id.textGamingPassStatus)
        buttonEditSchool = header.findViewById(R.id.buttonEditSchool)
        buttonEditBedtime = header.findViewById(R.id.buttonEditBedtime)
        buttonGamingPass = header.findViewById(R.id.buttonGamingPass)

        domainList.addHeaderView(header)

        adapter = ArrayAdapter(this, R.layout.item_list_styled, android.R.id.text1, domains)
        domainList.adapter = adapter

        adultSwitch.setOnCheckedChangeListener { _, checked ->
            if (!loadingRules) setCategory("Adult", checked)
        }
        gamblingSwitch.setOnCheckedChangeListener { _, checked ->
            if (!loadingRules) setCategory("Gambling", checked)
        }

        findViewById<MaterialButton>(R.id.buttonAddChannel).setOnClickListener {
            val input = findViewById<EditText>(R.id.inputChannel)
            val channel = input.text.toString().trim()
            if (channel.isEmpty()) return@setOnClickListener
            api.sendCommand("add_channel", mapOf("channel" to channel)) { success ->
                runOnUiThread {
                    if (success) {
                        input.text.clear()
                        loadRules()
                    } else {
                        Toast.makeText(this, "The computer did not apply that change.", Toast.LENGTH_SHORT).show()
                    }
                }
            }
        }

        findViewById<MaterialButton>(R.id.buttonAddDomain).setOnClickListener {
            val input = findViewById<EditText>(R.id.inputDomain)
            val domain = input.text.toString().trim().lowercase()
            if (domain.isEmpty()) return@setOnClickListener

            api.sendCommand("block_site", mapOf("domain" to domain)) { success ->
                runOnUiThread {
                    if (success) {
                        input.text.clear()
                        loadRules()
                    } else {
                        Toast.makeText(this, "The computer did not apply that change.", Toast.LENGTH_SHORT).show()
                    }
                }
            }
        }

        domainList.setOnItemClickListener { _, _, position, _ ->
            val item = position - domainList.headerViewsCount
            if (item < 0 || item >= domains.size) return@setOnItemClickListener
            val domain = domains[item]
            AlertDialog.Builder(this, R.style.ThemeOverlay_GuardianLink_MaterialAlertDialog)
                .setMessage("Unblock $domain?")
                .setPositiveButton("Unblock") { _, _ ->
                    api.sendCommand("unblock_site", mapOf("domain" to domain)) { success ->
                        runOnUiThread {
                            if (success) loadRules()
                            else Toast.makeText(this, "The computer did not apply that change.", Toast.LENGTH_SHORT).show()
                        }
                    }
                }
                .setNegativeButton("Cancel", null)
                .show()
        }

        loadRules()
    }

    private fun setCategory(category: String, blocked: Boolean) {
        api.sendCommand("set_category_action",
            mapOf("category" to category, "action" to if (blocked) "Block" else "Allow")) { success ->
            runOnUiThread {
                if (!success) {
                    Toast.makeText(this, "The computer did not apply that change.", Toast.LENGTH_SHORT).show()
                    loadRules() // revert the switch to the server's actual state
                } else {
                    Toast.makeText(this,
                        if (blocked) "$category websites blocked" else "$category websites allowed",
                        Toast.LENGTH_SHORT).show()
                }
            }
        }
    }

    private fun removeChannel(channel: String) {
        api.sendCommand("remove_channel", mapOf("channel" to channel)) { success ->
            runOnUiThread {
                if (success) loadRules()
                else Toast.makeText(this, "The computer did not apply that change.", Toast.LENGTH_SHORT).show()
            }
        }
    }

    private fun showTimeEditDialog(scheduleName: String, currentStart: String, currentEnd: String) {
        val context = this
        val layout = LinearLayout(context).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(24.dp(), 16.dp(), 24.dp(), 16.dp())
        }

        val startInput = EditText(context).apply {
            hint = "Start Time (e.g. 8:00 AM)"
            setText(formatTimeForDisplay(currentStart))
            inputType = android.text.InputType.TYPE_CLASS_DATETIME or android.text.InputType.TYPE_DATETIME_VARIATION_TIME
        }
        val endInput = EditText(context).apply {
            hint = "End Time (e.g. 3:00 PM)"
            setText(formatTimeForDisplay(currentEnd))
            inputType = android.text.InputType.TYPE_CLASS_DATETIME or android.text.InputType.TYPE_DATETIME_VARIATION_TIME
        }

        layout.addView(TextView(context).apply {
            text = "Start Time (e.g. 8:00 AM)"
            textSize = 12f
            setTextColor(getColor(R.color.text_secondary))
        })
        layout.addView(startInput)
        layout.addView(TextView(context).apply {
            text = "End Time (e.g. 3:00 PM)"
            textSize = 12f
            setTextColor(getColor(R.color.text_secondary))
            setPadding(0, 12.dp(), 0, 0)
        })
        layout.addView(endInput)

        AlertDialog.Builder(context, R.style.ThemeOverlay_GuardianLink_MaterialAlertDialog)
            .setTitle("Edit $scheduleName Hours")
            .setView(layout)
            .setPositiveButton("Save") { _, _ ->
                val start = parseTimeInput(startInput.text.toString().trim())
                val end = parseTimeInput(endInput.text.toString().trim())
                if (start.isNotEmpty() && end.isNotEmpty()) {
                    api.sendCommand("set_schedule_hours", mapOf(
                        "name" to scheduleName,
                        "start" to start,
                        "end" to end
                    )) { success ->
                        runOnUiThread {
                            if (success) {
                                Toast.makeText(context, "$scheduleName hours updated.", Toast.LENGTH_SHORT).show()
                                loadRules()
                            } else {
                                Toast.makeText(context, "The computer did not apply that change.", Toast.LENGTH_SHORT).show()
                            }
                        }
                    }
                }
            }
            .setNegativeButton("Cancel", null)
            .show()
    }

    private fun showGamingPassDialog(currentPassActive: Boolean) {
        val view = LayoutInflater.from(this).inflate(R.layout.dialog_gaming_pass, null)
        val dialog = AlertDialog.Builder(this, R.style.ThemeOverlay_GuardianLink_MaterialAlertDialog)
            .setTitle("Allow Gaming During School Hours")
            .setView(view)
            .create()

        fun grant(minutes: Int) {
            api.sendCommand("allow_gaming", mapOf("duration" to minutes)) { success ->
                runOnUiThread {
                    if (success) {
                        Toast.makeText(this,
                            if (minutes == 0) "Gaming pass revoked."
                            else "Gaming allowed for $minutes minutes.",
                            Toast.LENGTH_SHORT).show()
                        loadRules()
                    } else {
                        Toast.makeText(this, "The computer did not apply that change.", Toast.LENGTH_SHORT).show()
                    }
                }
            }
        }

        view.findViewById<MaterialButton>(R.id.btnPass30).setOnClickListener { dialog.dismiss(); grant(30) }
        view.findViewById<MaterialButton>(R.id.btnPass1h).setOnClickListener { dialog.dismiss(); grant(60) }
        view.findViewById<MaterialButton>(R.id.btnPass2h).setOnClickListener { dialog.dismiss(); grant(120) }
        view.findViewById<MaterialButton>(R.id.btnPassRevoke).apply {
            if (currentPassActive) {
                visibility = View.VISIBLE
                setOnClickListener { dialog.dismiss(); grant(0) }
            }
        }
        dialog.show()
    }

    private fun loadRules() {
        api.getRules { json ->
            runOnUiThread {
                loadingRules = true
                domains.clear()

                // Parsing schedules & gaming pass from json response
                val schedules = json?.optJSONArray("schedules")
                var schoolStart = "08:00:00"
                var schoolEnd = "15:00:00"
                var bedStart = "22:00:00"
                var bedEnd = "07:00:00"
                if (schedules != null) {
                    for (i in 0 until schedules.length()) {
                        val s = schedules.getJSONObject(i)
                        val name = s.optString("Name", s.optString("name", ""))
                        val start = s.optString("start", "")
                        val end = s.optString("end", "")
                        if (name == "School") {
                            schoolStart = start
                            schoolEnd = end
                        }
                        if (name == "Bedtime") {
                            bedStart = start
                            bedEnd = end
                        }
                    }
                }
                textSchoolHours.text = "${formatTimeForDisplay(schoolStart)} - ${formatTimeForDisplay(schoolEnd)}"
                textBedtimeHours.text = "${formatTimeForDisplay(bedStart)} - ${formatTimeForDisplay(bedEnd)}"

                buttonEditSchool.setOnClickListener { showTimeEditDialog("School", schoolStart, schoolEnd) }
                buttonEditBedtime.setOnClickListener { showTimeEditDialog("Bedtime", bedStart, bedEnd) }

                // Gaming pass parsing
                val passUntilStr = json?.optString("gamingPassUntil", "")
                var passActive = false
                if (!passUntilStr.isNullOrEmpty()) {
                    try {
                        val localTime = java.time.OffsetDateTime.parse(passUntilStr)
                            .withOffsetSameInstant(java.time.ZoneOffset.systemDefault().rules.getOffset(java.time.Instant.now()))
                        if (localTime.toInstant().isAfter(java.time.Instant.now())) {
                            passActive = true
                            val formatter = java.time.format.DateTimeFormatter.ofPattern("h:mm a")
                            textGamingPassStatus.text = "Active until ${localTime.format(formatter)}"
                            textGamingPassStatus.setTextColor(getColor(R.color.status_online))
                            buttonGamingPass.text = "Manage Pass"
                        }
                    } catch (_: Exception) {}
                }
                if (!passActive) {
                    textGamingPassStatus.text = "No pass active"
                    textGamingPassStatus.setTextColor(getColor(R.color.text_secondary))
                    buttonGamingPass.text = "Grant Pass"
                }

                buttonGamingPass.setOnClickListener { showGamingPassDialog(passActive) }

                // Category toggles (Adult / Gambling).
                val categoryRules = json?.optJSONArray("categoryRules")
                var adultBlocked = false
                var gamblingBlocked = false
                if (categoryRules != null) {
                    for (i in 0 until categoryRules.length()) {
                        val o = categoryRules.getJSONObject(i)
                        val name = o.optString("category", "")
                        val blocked = o.optString("action", "Allow") == "Block"
                        if (name == "Adult") adultBlocked = blocked
                        if (name == "Gambling") gamblingBlocked = blocked
                    }
                }
                adultSwitch.isChecked = adultBlocked
                gamblingSwitch.isChecked = gamblingBlocked

                // Blocked YouTube channels.
                renderChannels(json?.optJSONArray("blockedChannels") ?: JSONArray())

                // Blocked sites list.
                val arr = json?.optJSONArray("blockedSites")
                if (arr != null) {
                    for (i in 0 until arr.length()) domains.add("🌐  " + arr.getString(i))
                }
                adapter.notifyDataSetChanged()
                loadingRules = false
            }
        }
    }

    private fun renderChannels(channels: JSONArray) {
        channelsContainer.removeAllViews()
        if (channels.length() == 0) {
            channelsContainer.addView(TextView(this).apply {
                text = "No channels blocked yet"
                setTextColor(getColor(R.color.text_hint))
                textSize = 12f
                setPadding(4, 6, 4, 6)
            })
            return
        }
        for (i in 0 until channels.length()) {
            val name = channels.getString(i)
            val row = LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
                background = getDrawable(R.drawable.bg_surface_card)
                setPadding(14.dp(), 12.dp(), 14.dp(), 12.dp())
                isClickable = true
                isFocusable = true
                setOnClickListener {
                    AlertDialog.Builder(this@RulesActivity, R.style.ThemeOverlay_GuardianLink_MaterialAlertDialog)
                        .setMessage("Unblock the YouTube channel $name?")
                        .setPositiveButton("Unblock") { _, _ -> removeChannel(name) }
                        .setNegativeButton("Cancel", null)
                        .show()
                }
            }
            row.addView(TextView(this).apply {
                text = "⛔  $name"
                setTextColor(getColor(R.color.text_primary))
                textSize = 14f
            })
            val lp = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT)
            lp.bottomMargin = 8.dp()
            channelsContainer.addView(row, lp)
        }
    }

    private fun formatTimeForDisplay(militaryTime: String): String {
        if (militaryTime.isBlank()) return militaryTime
        return try {
            val parts = militaryTime.split(":")
            val hour = parts[0].toInt()
            val minute = parts.getOrNull(1) ?: "00"
            val amPm = if (hour < 12) "AM" else "PM"
            val hour12 = if (hour == 0) 12 else if (hour > 12) hour - 12 else hour
            "$hour12:${minute.take(2).padStart(2, '0')} $amPm"
        } catch (_: Exception) { militaryTime }
    }

    /** Accepts 12h ("8:00 AM"), 24h ("08:00"), or just the time and returns "HH:mm:00". */
    private fun parseTimeInput(input: String): String {
        if (input.isBlank()) return ""
        return try {
            val lower = input.lowercase().trim()
            val (timePart, amPm) = when {
                lower.endsWith("am") -> lower.removeSuffix("am").trim() to "am"
                lower.endsWith("pm") -> lower.removeSuffix("pm").trim() to "pm"
                else -> lower to ""
            }
            val parts = timePart.split(":")
            var hour = parts[0].toInt()
            val minute = parts.getOrNull(1)?.toIntOrNull() ?: 0
            if (amPm == "pm" && hour != 12) hour += 12
            if (amPm == "am" && hour == 12) hour = 0
            if (hour !in 0..23 || minute !in 0..59) return ""
            "${hour.toString().padStart(2, '0')}:${minute.toString().padStart(2, '0')}:00"
        } catch (_: Exception) { "" }
    }

    private fun Int.dp(): Int = (this * resources.displayMetrics.density).toInt()
}
