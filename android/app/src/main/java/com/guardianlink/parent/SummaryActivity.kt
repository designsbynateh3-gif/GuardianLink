package com.guardianlink.parent

import android.graphics.Typeface
import android.os.Bundle
import android.view.Gravity
import android.view.View
import android.widget.LinearLayout
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.button.MaterialButton
import org.json.JSONObject

/**
 * "What happened while I was away" — a summary for today or the last 7/30/90 days, plus the AI
 * analysis (risk level, plain-language summary, priorities) generated on the computer by the local
 * model. When the model isn't installed the computer falls back to a rule-based analysis, so the
 * screen always shows the same shape.
 */
class SummaryActivity : AppCompatActivity() {

    private lateinit var container: LinearLayout
    private var days = 0 // 0 = today
    private val rangeButtons = mutableListOf<MaterialButton>()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_summary)

        container = findViewById(R.id.summaryContainer)
        findViewById<View>(R.id.backButton).setOnClickListener { finish() }

        buildRangeSelector()
        load(days)
    }

    private fun buildRangeSelector() {
        val row = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            )
        }
        val ranges = listOf("Today" to 0, "7d" to 7, "30d" to 30, "90d" to 90)
        ranges.forEach { (label, value) ->
            val btn = MaterialButton(this, null, com.google.android.material.R.attr.materialButtonOutlinedStyle)
            btn.text = label
            btn.textSize = 12f
            val lp = LinearLayout.LayoutParams(0, dp(42), 1f)
            lp.marginEnd = dp(4)
            btn.layoutParams = lp
            btn.setOnClickListener {
                days = value
                highlightSelection()
                container.removeAllViews()
                buildRangeSelector()
                load(days)
            }
            row.addView(btn)
            rangeButtons.add(btn)
        }
        container.addView(row)
        highlightSelection()
    }

    private fun highlightSelection() {
        rangeButtons.forEach { b ->
            b.setBackgroundColor(if (b.text.toString() == labelFor(days)) 0xFFE3B341.toInt() else 0xFF1A1D35.toInt())
            b.setTextColor(if (b.text.toString() == labelFor(days)) 0xFF1A1405.toInt() else 0xFFF0F2FF.toInt())
        }
    }

    private fun labelFor(d: Int) = when (d) { 7 -> "7d"; 30 -> "30d"; 90 -> "90d"; else -> "Today" }

    private fun load(rangeDays: Int) {
        val loading = textRow("Building your summary...", 13, 0xFF9BA3C7.toInt())
        loading.gravity = Gravity.CENTER
        loading.setPadding(0, dp(30), 0, dp(30))
        container.addView(loading)

        val api = ApiClient.getInstance(this)
        val cacheKey = if (rangeDays > 0) "summary_$rangeDays" else OfflineCache.KEY_SUMMARY
        api.getSummaryWithDays(rangeDays) { json ->
            val effective = if (json != null) {
                OfflineCache.saveJson(this, cacheKey, json.toString())
                json
            } else {
                OfflineCache.loadJson(this, cacheKey)?.let { JSONObject(it) }
            }

            runOnUiThread {
                container.removeView(loading)
                if (effective == null) {
                    container.addView(textRow("Could not reach the computer (no cached summary).", 13, 0xFF9BA3C7.toInt(), top = 12))
                    return@runOnUiThread
                }
                render(container, effective)
            }
        }
    }

    private fun render(root: LinearLayout, json: JSONObject) {
        val data = json.optJSONObject("data") ?: json
        val ai = json.optJSONObject("ai")

        // AI analysis card
        if (ai != null) {
            val aiCard = card()
            aiCard.setBackgroundColor(0xFF241D0C.toInt())
            aiCard.addView(textRow("🤖 AI ANALYSIS", 10, 0xFFFAD67A.toInt(), bold = true, spacing = 0.1f))

            val risk = ai.optString("riskLevel", "low")
            val riskColor = when (risk) {
                "high" -> 0xFFFF6B6B.toInt()
                "moderate" -> 0xFFFFBE4F.toInt()
                else -> 0xFF00D68F.toInt()
            }
            val riskRow = LinearLayout(this).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
                setPadding(0, dp(8), 0, 0)
                addView(TextView(this@SummaryActivity).apply {
                    text = "Risk level: "
                    textSize = 13f
                    setTextColor(0xFF9BA3C7.toInt())
                })
                addView(TextView(this@SummaryActivity).apply {
                    text = risk.uppercase()
                    textSize = 12f
                    typeface = Typeface.DEFAULT_BOLD
                    setTextColor(riskColor)
                })
                if (ai.optBoolean("analyzed", false)) {
                    addView(TextView(this@SummaryActivity).apply {
                        text = "   •  analyzed by local AI"
                        textSize = 11f
                        setTextColor(0xFF8C94B9.toInt())
                    })
                }
            }
            aiCard.addView(riskRow)

            val summary = ai.optString("aiSummary", "")
            if (summary.isNotEmpty()) {
                aiCard.addView(textRow(summary, 13, 0xFFF0F2FF.toInt(), top = 8))
            }
            val priorities = ai.optJSONArray("priorities")
            if (priorities != null && priorities.length() > 0) {
                val list = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
                for (i in 0 until priorities.length()) {
                    list.addView(textRow("•  " + priorities.getString(i), 12, 0xFFFFBE4F.toInt(), top = 4))
                }
                aiCard.addView(list)
            }
            root.addView(aiCard)
        }

        // Summary card
        val card = card()
        card.addView(textRow("SUMMARY", 10, 0xFFFAD67A.toInt(), bold = true, spacing = 0.1f))
        val totalSeconds = data.optLong("screenTimeSeconds", 0)
        card.addView(textRow("Screen time: ${formatDuration(totalSeconds)}", 20, 0xFFF0F2FF.toInt(), bold = true, top = 8))

        val topCats = data.optJSONArray("topCategories")
        if (topCats != null && topCats.length() > 0) {
            val parts = (0 until topCats.length()).map { i ->
                val o = topCats.getJSONObject(i)
                "${o.optString("category", "Other")} ${formatDuration(o.optLong("seconds", 0))}"
            }
            card.addView(textRow("Most time: ${parts.joinToString(" • ")}", 13, 0xFF9BA3C7.toInt(), top = 6))
        }

        val topApps = data.optJSONArray("topApps")
        if (topApps != null && topApps.length() > 0) {
            val parts = (0 until topApps.length()).map { i ->
                val o = topApps.getJSONObject(i)
                "${o.optString("app", "")} ${formatDuration(o.optLong("seconds", 0))}"
            }
            card.addView(textRow("Top apps: ${parts.joinToString(", ")}", 13, 0xFF9BA3C7.toInt(), top = 6))
        }

        val warnings = data.optInt("warnings", 0)
        val blockedApps = data.optInt("blockedApps", 0)
        val blockedSites = data.optInt("blockedSites", 0)
        val downloads = data.optInt("downloadsToday", 0)
        val alerts = data.optJSONArray("alerts")?.length() ?: 0
        card.addView(textRow(
            "$alerts alert${if (alerts == 1) "" else "s"}  •  $warnings warning${if (warnings == 1) "" else "s"}  •  " +
            "$blockedApps app${if (blockedApps == 1) "" else "s"} blocked  •  $blockedSites site${if (blockedSites == 1) "" else "s"} blocked  •  $downloads download${if (downloads == 1) "" else "s"}",
            13, 0xFFFFBE4F.toInt(), top = 10))

        // Safety callouts: mature content, school game blocks, flagged chat — the stuff that
        // used to slip through and now shows up loud and clear.
        val matureEvents = data.optInt("matureEvents", 0)
        val schoolGames = data.optInt("schoolGameBlocks", 0)
        val flaggedChat = data.optInt("flaggedChat", 0)
        val chatCount = data.optInt("chatMessages", 0)
        if (matureEvents > 0) {
            card.addView(textRow("🔞 Mature content detected ($matureEvents event${if (matureEvents == 1) "" else "s"}) — internet suspended & computer locked", 13, 0xFFFF6B6B.toInt(), bold = true, top = 8))
        }
        if (schoolGames > 0) {
            card.addView(textRow("🎮 $schoolGames browser game${if (schoolGames == 1) "" else "s"} blocked during school hours", 13, 0xFFFFBE4F.toInt(), top = 4))
        }
        if (chatCount > 0) {
            card.addView(textRow("💬 $chatCount chat message${if (chatCount == 1) "" else "s"} captured${if (flaggedChat > 0) " — $flaggedChat flagged" else ""}", 13, 0xFF9BA3C7.toInt(), top = 4))
        }

        val searches = data.optJSONArray("searches")
        if (searches != null && searches.length() > 0) {
            val terms = (0 until searches.length()).map { i ->
                val s = searches.getJSONObject(i)
                val flag = if (s.optBoolean("mature", false)) " 🔞" else if (s.optBoolean("flagged", false)) " ⚠️" else ""
                s.optString("term", "") + flag
            }
            card.addView(textRow("Top searches: ${terms.joinToString(", ")}", 13, 0xFF9BA3C7.toInt(), top = 6))
        }

        val topSites = data.optJSONArray("topSites")
        if (topSites != null && topSites.length() > 0) {
            val sites = (0 until topSites.length()).map { i ->
                topSites.getJSONObject(i).optString("domain", "")
            }
            card.addView(textRow("Top sites: ${sites.joinToString(", ")}", 13, 0xFF9BA3C7.toInt(), top = 6))
        }
        root.addView(card)

        // Timeline
        val timeline = data.optJSONArray("timeline")
        if (timeline == null || timeline.length() == 0) {
            root.addView(textRow("Nothing notable happened in this period.", 13, 0xFF9BA3C7.toInt(), top = 16))
            return
        }

        root.addView(textRow("WHILE YOU WERE AWAY", 10, 0xFFFAD67A.toInt(), bold = true, spacing = 0.1f, top = 20))
        for (i in 0 until timeline.length()) {
            val ev = timeline.getJSONObject(i)
            root.addView(timelineRow(
                ev.optString("icon", "•"),
                ev.optString("text", ""),
                formatTime(ev.optString("time", ""))
            ))
        }
    }

    private fun card(): LinearLayout {
        return LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setBackgroundColor(0xFF1A1D35.toInt())
            val pad = dp(14)
            setPadding(pad, pad, pad, pad)
            layoutParams = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            ).apply { bottomMargin = dp(8) }
        }
    }

    private fun textRow(text: String, size: Int, color: Int, bold: Boolean = false, spacing: Float = 0f, top: Int = 0): TextView {
        return TextView(this).apply {
            this.text = text
            textSize = size.toFloat()
            setTextColor(color)
            typeface = if (bold) Typeface.DEFAULT_BOLD else Typeface.DEFAULT
            letterSpacing = spacing
            setPadding(0, top, 0, 0)
        }
    }

    private fun timelineRow(icon: String, text: String, time: String): LinearLayout {
        return LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(dp(6), dp(8), dp(6), dp(8))

            addView(TextView(this@SummaryActivity).apply {
                this.text = icon
                textSize = 16f
                setPadding(0, 0, dp(10), 0)
            })
            addView(TextView(this@SummaryActivity).apply {
                this.text = text
                textSize = 13f
                setTextColor(0xFFF0F2FF.toInt())
                layoutParams = LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f)
            })
            addView(TextView(this@SummaryActivity).apply {
                this.text = time
                textSize = 11f
                setTextColor(0xFF8C94B9.toInt())
            })
        }
    }

    private fun formatTime(ts: String): String {
        return try {
            val dt = java.time.OffsetDateTime.parse(ts)
            dt.withOffsetSameInstant(java.time.ZoneOffset.systemDefault().rules.getOffset(java.time.Instant.now()))
                .toLocalTime().format(java.time.format.DateTimeFormatter.ofPattern("h:mm a"))
        } catch (e: Exception) { "" }
    }

    private fun formatDuration(totalSeconds: Long): String {
        val h = totalSeconds / 3600
        val m = (totalSeconds % 3600) / 60
        return when {
            h > 0 && m > 0 -> "${h}h ${m}m"
            h > 0 -> "${h}h"
            m > 0 -> "${m}m"
            else -> "${totalSeconds}s"
        }
    }

    private fun dp(v: Int): Int = (v * resources.displayMetrics.density).toInt()
}
