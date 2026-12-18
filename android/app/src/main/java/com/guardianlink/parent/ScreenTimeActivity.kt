package com.guardianlink.parent

import android.os.Bundle
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.button.MaterialButton
import org.json.JSONObject
import java.time.LocalDate
import java.time.OffsetDateTime
import java.time.ZoneId
import java.time.format.DateTimeFormatter

class ScreenTimeActivity : AppCompatActivity() {

    private data class DayEntry(
        val label: String,
        val totalSeconds: Int,
        val categories: List<Pair<String, Int>>
    )

    private lateinit var api: ApiClient
    private lateinit var chartView: ScreenTimeChartView
    private lateinit var dailyLimitInput: EditText
    private lateinit var weeklyLimitInput: EditText
    private lateinit var limitProgressToday: ProgressBar
    private lateinit var limitProgressWeek: ProgressBar
    private lateinit var limitStatusToday: TextView
    private lateinit var limitStatusWeek: TextView
    private lateinit var limitsStatus: TextView

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_screen_time)

        api = ApiClient.getInstance(this)
        chartView = findViewById(R.id.chartView)
        dailyLimitInput = findViewById(R.id.dailyLimitInput)
        weeklyLimitInput = findViewById(R.id.weeklyLimitInput)
        limitProgressToday = findViewById(R.id.limitProgressToday)
        limitProgressWeek = findViewById(R.id.limitProgressWeek)
        limitStatusToday = findViewById(R.id.limitStatusToday)
        limitStatusWeek = findViewById(R.id.limitStatusWeek)
        limitsStatus = findViewById(R.id.limitsStatus)

        findViewById<MaterialButton>(R.id.saveLimitsButton).setOnClickListener {
            val daily = dailyLimitInput.text.toString().toIntOrNull() ?: 0
            val weekly = weeklyLimitInput.text.toString().toIntOrNull() ?: 0
            api.setScreenTimeLimits(daily, weekly) { success ->
                runOnUiThread {
                    Toast.makeText(this,
                        if (success) "Limits saved" else "Could not reach the computer",
                        Toast.LENGTH_SHORT).show()
                    if (success) load()
                }
            }
        }

        load()
    }

    private fun load() {
        val headerSubtitle = findViewById<TextView>(R.id.headerSubtitle)
        val chartSubtitle = findViewById<TextView>(R.id.chartSubtitle)
        val loadingState = findViewById<LinearLayout>(R.id.loadingState)
        val emptyState = findViewById<LinearLayout>(R.id.emptyState)
        val daysContainer = findViewById<LinearLayout>(R.id.daysContainer)
        val categoryContainer = findViewById<LinearLayout>(R.id.categoryContainer)

        loadingState.visibility = View.VISIBLE
        emptyState.visibility = View.GONE
        daysContainer.removeAllViews()
        categoryContainer.removeAllViews()

        api.getScreenTime { json ->
            // Offline fallback: show the last-known screen time (chart, limits and all) from cache.
            val effective = if (json != null) {
                OfflineCache.saveJson(this, OfflineCache.KEY_SCREEN_TIME, json.toString())
                json
            } else {
                OfflineCache.loadJson(this, OfflineCache.KEY_SCREEN_TIME)?.let { JSONObject(it) }
            }
            if (effective == null) {
                runOnUiThread {
                    loadingState.visibility = View.GONE
                    emptyState.visibility = View.VISIBLE
                }
                return@getScreenTime
            }

            // date → (category → seconds)
            val byDay = LinkedHashMap<String, MutableMap<String, Int>>()
            val entries = effective.optJSONArray("screenTime")
            if (entries != null) {
                for (i in 0 until entries.length()) {
                    val o = entries.getJSONObject(i)
                    val date = o.optString("date", "")
                    if (date.isEmpty()) continue
                    byDay.getOrPut(date) { LinkedHashMap() }
                        .merge(o.optString("category", "Other"), o.optInt("seconds", 0), Int::plus)
                }
            }

            // Last 7 calendar days ascending, filling gaps with zero so the chart always has 7 bars.
            val today = LocalDate.now()
            val chartBars = mutableListOf<ScreenTimeChartView.Bar>()
            for (offset in 6 downTo 0) {
                val d = today.minusDays(offset.toLong())
                val total = byDay[d.toString()]?.values?.sum() ?: 0
                chartBars.add(ScreenTimeChartView.Bar(
                    label = if (d == today) "Today" else d.format(DateTimeFormatter.ofPattern("EEE")),
                    seconds = total.toLong(),
                    isToday = d == today
                ))
            }
            val weekTotal = chartBars.sumOf { it.seconds }
            val maxDay = chartBars.maxOf { it.seconds }

            // Per-category totals for the same 7 days (legend).
            val categoryTotals = LinkedHashMap<String, Int>()
            byDay.values.forEach { cats -> cats.forEach { (c, s) -> categoryTotals.merge(c, s, Int::plus) } }

            // Daily/weekly limits + live usage from the computer.
            val limits = effective.optJSONObject("limits")
            val dailyMinutes = limits?.optInt("dailyMinutes", 0) ?: 0
            val weeklyMinutes = limits?.optInt("weeklyMinutes", 0) ?: 0
            val todaySeconds = limits?.optInt("todaySeconds", 0) ?: 0
            val weekSeconds = limits?.optInt("weekSeconds", 0) ?: 0
            val limitedUntil = limits?.optString("limitedUntil", "") ?: ""
            val limitReason = limits?.optString("limitReason", "") ?: ""

            // Today's top apps (from the per-app breakdown the computer also returns).
            val todayKey = today.toString()
            val todayApps = mutableListOf<Pair<String, Int>>()
            val appsArr = effective.optJSONArray("apps")
            if (appsArr != null) {
                for (i in 0 until appsArr.length()) {
                    val o = appsArr.getJSONObject(i)
                    if (o.optString("date", "") == todayKey) {
                        todayApps.add(o.optString("app", "Other") to o.optInt("seconds", 0))
                    }
                }
                todayApps.sortByDescending { it.second }
            }

            val items = byDay.map { (date, cats) ->
                val sorted = cats.entries.sortedByDescending { it.value }
                DayEntry(dayLabel(date), sorted.sumOf { it.value }, sorted.map { it.key to it.value })
            }

            runOnUiThread {
                loadingState.visibility = View.GONE
                val total = items.sumOf { it.totalSeconds }
                headerSubtitle.text = "Last 7 days · ${formatDuration(total)} total"
                chartSubtitle.text = "This week: ${formatDuration(weekTotal.toInt())} · Busiest day: ${formatDuration(maxDay.toInt())}"
                if (todayApps.isNotEmpty()) {
                    chartSubtitle.append(" · Top today: ${todayApps.first().first}")
                }

                chartView.setBars(chartBars)

                if (categoryTotals.isEmpty()) {
                    categoryContainer.addView(TextView(this).apply {
                        text = "No category data yet"
                        setTextColor(getColor(R.color.text_secondary))
                        textSize = 12f
                    })
                } else {
                    categoryTotals.entries.sortedByDescending { it.value }.forEach { (cat, sec) ->
                        categoryContainer.addView(buildCategoryRow(cat, sec))
                    }
                }

                // Limits: blank input = 0 (no limit).
                dailyLimitInput.setText(if (dailyMinutes > 0) dailyMinutes.toString() else "")
                weeklyLimitInput.setText(if (weeklyMinutes > 0) weeklyMinutes.toString() else "")
                renderLimit("Today", todaySeconds, dailyMinutes * 60, limitStatusToday, limitProgressToday)
                renderLimit("This week", weekSeconds, weeklyMinutes * 60, limitStatusWeek, limitProgressWeek)
                if (limitReason.isNotEmpty() && limitedUntil.isNotEmpty()) {
                    limitsStatus.visibility = View.VISIBLE
                    limitsStatus.text = "⚠ ${limitReason.replaceFirstChar { it.uppercase() }} limit reached — computer locked until ${formatTime(limitedUntil)}. Use 'Lift Lock' on the dashboard to extend."
                } else {
                    limitsStatus.visibility = View.GONE
                }

                if (items.isEmpty()) {
                    emptyState.visibility = View.VISIBLE
                } else {
                    items.forEach { item -> daysContainer.addView(buildDayRow(item)) }
                }
            }
        }
    }

    private fun renderLimit(period: String, usedSeconds: Int, limitSeconds: Int, status: TextView, bar: ProgressBar) {
        if (limitSeconds <= 0) {
            status.text = "$period: ${formatDuration(usedSeconds)} · no limit set"
            bar.visibility = View.GONE
        } else {
            val pct = ((usedSeconds.toDouble() / limitSeconds) * 100).toInt().coerceIn(0, 100)
            bar.visibility = View.VISIBLE
            bar.progress = pct
            status.text = "$period: ${formatDuration(usedSeconds)} of ${formatDuration(limitSeconds)}"
        }
    }

    private fun buildDayRow(item: DayEntry): View {
        val view = layoutInflater.inflate(R.layout.item_screen_time, daysContainer(), false)
        val breakdown = item.categories.joinToString("  ") { (cat, sec) ->
            val (emoji, label) = categoryMeta(cat)
            "$emoji $label ${formatDuration(sec)}"
        }
        view.findViewById<TextView>(R.id.itemDayIcon).text =
            categoryMeta(item.categories.firstOrNull()?.first ?: "Other").first
        view.findViewById<TextView>(R.id.itemDayLabel).text = item.label
        view.findViewById<TextView>(R.id.itemCategories).text = breakdown
        view.findViewById<TextView>(R.id.itemTotalTime).text = formatDuration(item.totalSeconds)

        val lp = LinearLayout.LayoutParams(
            LinearLayout.LayoutParams.MATCH_PARENT,
            LinearLayout.LayoutParams.WRAP_CONTENT)
        lp.bottomMargin = (8 * resources.displayMetrics.density).toInt()
        view.layoutParams = lp
        return view
    }

    private fun daysContainer(): LinearLayout = findViewById(R.id.daysContainer)

    private fun buildCategoryRow(category: String, seconds: Int): View {
        val row = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(0, 5.dp(), 0, 5.dp())
        }
        val dot = TextView(this).apply {
            text = "●"
            textSize = 14f
            setTextColor(categoryColor(category))
        }
        val label = TextView(this).apply {
            text = categoryMeta(category).second
            textSize = 13f
            setTextColor(getColor(R.color.text_primary))
            setPadding(10.dp(), 0, 0, 0)
            layoutParams = LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f)
        }
        val time = TextView(this).apply {
            text = formatDuration(seconds)
            textSize = 13f
            setTextColor(getColor(R.color.guardian_primary_light))
        }
        row.addView(dot)
        row.addView(label)
        row.addView(time)
        return row
    }

    private fun Int.dp(): Int = (this * resources.displayMetrics.density).toInt()

    private fun categoryColor(category: String): Int = when (category) {
        "Game" -> 0xFFE3B341.toInt()
        "Video" -> 0xFFFF7B54.toInt()
        "Social" -> 0xFF00B4D8.toInt()
        "Browser" -> 0xFF7B68EE.toInt()
        "Education" -> 0xFF5CB85C.toInt()
        else -> 0xFF9BA3C7.toInt()
    }

    private fun dayLabel(date: String): String {
        return try {
            val d = LocalDate.parse(date) // "yyyy-MM-dd"
            val today = LocalDate.now()
            when (d) {
                today -> "Today"
                today.minusDays(1) -> "Yesterday"
                else -> d.format(DateTimeFormatter.ofPattern("EEE, MMM d"))
            }
        } catch (e: Exception) { date }
    }

    private fun formatDuration(totalSeconds: Int): String {
        val h = totalSeconds / 3600
        val m = (totalSeconds % 3600) / 60
        return when {
            h > 0 && m > 0 -> "${h}h ${m}m"
            h > 0 -> "${h}h"
            m > 0 -> "${m}m"
            else -> "${totalSeconds}s"
        }
    }

    private fun formatTime(iso: String): String {
        return try {
            OffsetDateTime.parse(iso)
                .atZoneSameInstant(ZoneId.systemDefault())
                .format(DateTimeFormatter.ofPattern("MMM d, h:mm a"))
        } catch (e: Exception) { iso }
    }

    private fun categoryMeta(category: String): Pair<String, String> = when (category) {
        "Game" -> "🎮" to "Games"
        "Video" -> "🎬" to "Video"
        "Social" -> "💬" to "Social"
        "Browser" -> "🌐" to "Browser"
        "Education" -> "📚" to "Education"
        else -> "⚙️" to "Other"
    }
}
