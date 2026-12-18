package com.guardianlink.parent

import android.os.Bundle
import android.view.View
import android.view.ViewGroup
import android.widget.BaseAdapter
import android.widget.LinearLayout
import android.widget.ListView
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import org.json.JSONObject

class AlertsActivity : AppCompatActivity() {

    private data class AlertItem(
        val icon: String,
        val type: String,
        val detail: String,
        val time: String,
        val ts: String,
        val typeColor: Int
    )

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_alerts)

        val listView = findViewById<ListView>(R.id.alertList)
        val emptyState = findViewById<LinearLayout>(R.id.emptyState)
        val loadingState = findViewById<LinearLayout>(R.id.loadingState)

        val api = ApiClient.getInstance(this)
        val allItems = mutableListOf<AlertItem>()

        // The Windows side records two kinds of alerts: warning/restriction/block events in the
        // activity log, and structured alert entries (e.g. permanent-block attempts) in the
        // Alerts table. Fetch both and merge, newest first.
        var activityDone = false
        var alertsDone = false

        fun renderWhenDone() {
            if (!activityDone || !alertsDone) return
            val items = allItems.sortedByDescending { it.ts }
            runOnUiThread {
                loadingState.visibility = View.GONE
                if (items.isEmpty()) {
                    emptyState.visibility = View.VISIBLE
                    listView.visibility = View.GONE
                } else {
                    listView.visibility = View.VISIBLE
                    emptyState.visibility = View.GONE
                    listView.adapter = AlertAdapter(items)
                }
            }
        }

        api.getAlerts { json ->
            // Offline fallback per fetch: merge the cached copy when the computer is unreachable.
            val alertsEffective = if (json != null) {
                OfflineCache.saveJson(this, OfflineCache.KEY_ALERTS, json.toString())
                json
            } else {
                OfflineCache.loadJson(this, OfflineCache.KEY_ALERTS)?.let { JSONObject(it) }
            }
            val arr = alertsEffective?.optJSONArray("alerts")
            var maxAlertId = 0L
            if (arr != null) {
                for (i in 0 until arr.length()) {
                    val obj = arr.getJSONObject(i)
                    val type = obj.optString("type", "Alert")
                    val ts = obj.optString("timestamp", "")
                    val icon = when (type) {
                        "RobloxBlocked" -> "\uD83D\uDEAB"
                        "SiteBlocked" -> "\uD83C\uDF10"
                        else -> "\uD83D\uDD14"
                    }
                    val typeColor = when (type) {
                        "RobloxBlocked" -> getColor(R.color.status_restricted)
                        "SiteBlocked" -> getColor(R.color.status_restricted)
                        else -> getColor(R.color.status_warning)
                    }
                    val alertId = obj.optLong("id", 0L)
                    if (alertId > maxAlertId) maxAlertId = alertId
                    allItems.add(AlertItem(icon, type, obj.optString("message", ""), formatTime(ts), ts, typeColor))
                }
            }
            // The parent is looking at the alerts right now — advance the push cursor so the
            // notification service doesn't re-alert about alerts that were already seen here.
            if (json != null && maxAlertId > 0) {
                val active = Prefs.activeComputer(this)
                if (active != null && maxAlertId > Prefs.getAlertCursor(this, active.id)) {
                    Prefs.setAlertCursor(this, active.id, maxAlertId)
                }
            }
            activityDone = true
            renderWhenDone()
        }

        api.getActivity { json ->
            val activityEffective = if (json != null) {
                OfflineCache.saveJson(this, OfflineCache.KEY_ACTIVITY, json.toString())
                json
            } else {
                OfflineCache.loadJson(this, OfflineCache.KEY_ACTIVITY)?.let { JSONObject(it) }
            }
            val events = activityEffective?.optJSONArray("events")
            if (events != null) {
                for (i in 0 until events.length()) {
                    val obj = events.getJSONObject(i)
                    val type = obj.optString("type")
                    if (type == "Warning" || type == "Restriction" || type == "AppBlocked" || type == "SiteBlocked" || type == "Alert") {
                        val ts = obj.optString("timestamp", "")
                        val detail = obj.optString("detail", "")
                        val icon = when (type) {
                            "Warning" -> "\u26A0\uFE0F"
                            "Restriction" -> "\uD83D\uDD12"
                            "AppBlocked", "Alert" -> "\uD83D\uDEAB"
                            "SiteBlocked" -> "\uD83C\uDF10"
                            else -> "\uD83D\uDCCB"
                        }
                        val typeColor = when (type) {
                            "Warning" -> getColor(R.color.status_warning)
                            "Restriction" -> getColor(R.color.status_offline)
                            "AppBlocked", "Alert" -> getColor(R.color.status_restricted)
                            "SiteBlocked" -> getColor(R.color.status_restricted)
                            else -> getColor(R.color.text_secondary)
                        }
                        allItems.add(AlertItem(icon, type, detail, formatTime(ts), ts, typeColor))
                    }
                }
            }
            alertsDone = true
            renderWhenDone()
        }
    }

    private fun formatTime(ts: String): String {
        return try {
            val dt = java.time.OffsetDateTime.parse(ts)
            dt.withOffsetSameInstant(java.time.ZoneOffset.systemDefault().rules.getOffset(java.time.Instant.now()))
                .toLocalTime().format(java.time.format.DateTimeFormatter.ofPattern("h:mm a"))
        } catch (e: Exception) { "" }
    }

    private inner class AlertAdapter(private val items: List<AlertItem>) : BaseAdapter() {
        override fun getCount() = items.size
        override fun getItem(position: Int) = items[position]
        override fun getItemId(position: Int) = position.toLong()

        override fun getView(position: Int, convertView: View?, parent: ViewGroup): View {
            val view = convertView ?: layoutInflater.inflate(R.layout.item_alert, parent, false)
            val item = items[position]

            view.findViewById<TextView>(R.id.alertIcon).text = item.icon
            view.findViewById<TextView>(R.id.alertType).text = item.type
            view.findViewById<TextView>(R.id.alertType).setTextColor(item.typeColor)
            view.findViewById<TextView>(R.id.alertDetail).text = item.detail
            view.findViewById<TextView>(R.id.alertTime).text = item.time

            return view
        }
    }
}
