package com.guardianlink.parent

import android.os.Bundle
import android.view.View
import android.view.ViewGroup
import android.widget.BaseAdapter
import android.widget.LinearLayout
import android.widget.ListView
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity

class ActivityLogActivity : AppCompatActivity() {

    private data class EventItem(val icon: String, val type: String, val detail: String, val time: String, val typeColor: Int)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_activity_log)

        val listView = findViewById<ListView>(R.id.activityList)
        val loadingState = findViewById<LinearLayout>(R.id.loadingState)

        val api = ApiClient.getInstance(this)
        api.getActivity { json ->
            // Offline fallback: show the last-known activity from the offline cache.
            val effective = if (json != null) {
                OfflineCache.saveJson(this, OfflineCache.KEY_ACTIVITY, json.toString())
                json
            } else {
                OfflineCache.loadJson(this, OfflineCache.KEY_ACTIVITY)?.let { org.json.JSONObject(it) }
            }

            val items = mutableListOf<EventItem>()
            val events = effective?.optJSONArray("events")
            if (events != null) {
                for (i in 0 until events.length()) {
                    val e = events.getJSONObject(i)
                    val ts = e.optString("timestamp", "")
                    val type = e.optString("type", "")
                    val detail = e.optString("detail", "")
                    val icon = when (type) {
                        "Warning" -> "\u26A0\uFE0F"
                        "Restriction" -> "\uD83D\uDD12"
                        "AppBlocked" -> "\uD83D\uDEAB"
                        "SiteBlocked" -> "\uD83C\uDF10"
                        "AppStarted" -> "\uD83D\uDCF1"
                        "SecurityEvent" -> "\uD83D\uDD11"
                        "ParentAction" -> "\uD83D\uDC64"
                        "SystemEvent" -> "\u2699\uFE0F"
                        else -> "\uD83D\uDCCB"
                    }
                    val timeStr = try {
                        val dt = java.time.OffsetDateTime.parse(ts)
                        dt.withOffsetSameInstant(java.time.ZoneOffset.systemDefault().rules.getOffset(java.time.Instant.now()))
                            .toLocalTime().format(java.time.format.DateTimeFormatter.ofPattern("h:mm a"))
                    } catch (ex: Exception) { "" }
                    val typeColor = when {
                        type.contains("Warning") -> getColor(R.color.status_warning)
                        type.contains("Restriction") -> getColor(R.color.status_offline)
                        type.contains("Blocked") -> getColor(R.color.status_restricted)
                        type.contains("Security") -> getColor(R.color.status_warning)
                        type.contains("Parent") -> getColor(R.color.status_online)
                        else -> getColor(R.color.text_secondary)
                    }
                    items.add(EventItem(icon, type, detail, timeStr, typeColor))
                }
            }
            if (items.isEmpty()) items.add(EventItem("\uD83D\uDCCB", "No activity", "No activity yet, or the computer is offline.", "", getColor(R.color.text_secondary)))

            runOnUiThread {
                loadingState.visibility = View.GONE
                listView.visibility = View.VISIBLE
                listView.adapter = EventAdapter(items)
            }
        }
    }

    private inner class EventAdapter(private val items: List<EventItem>) : BaseAdapter() {
        override fun getCount() = items.size
        override fun getItem(position: Int) = items[position]
        override fun getItemId(position: Int) = position.toLong()

        override fun getView(position: Int, convertView: View?, parent: ViewGroup): View {
            val view = convertView ?: layoutInflater.inflate(R.layout.item_event, parent, false)
            val item = items[position]

            view.findViewById<TextView>(R.id.eventIcon).text = item.icon
            view.findViewById<TextView>(R.id.eventType).text = item.type
            view.findViewById<TextView>(R.id.eventType).setTextColor(item.typeColor)
            view.findViewById<TextView>(R.id.eventDetail).text = item.detail
            view.findViewById<TextView>(R.id.eventTime).text = item.time

            return view
        }
    }
}
