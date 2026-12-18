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

class NetworkActivityActivity : AppCompatActivity() {

    private data class NetEvent(val text: String, val meta: String)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_network)

        val listView = findViewById<ListView>(R.id.networkList)
        val emptyState = findViewById<LinearLayout>(R.id.emptyState)
        val loadingState = findViewById<LinearLayout>(R.id.loadingState)
        val statusDot = findViewById<TextView>(R.id.netStatusDot)
        val status = findViewById<TextView>(R.id.netStatus)
        val netName = findViewById<TextView>(R.id.netName)
        val netTraffic = findViewById<TextView>(R.id.netTraffic)
        findViewById<View>(R.id.backButton).setOnClickListener { finish() }

        val api = ApiClient.getInstance(this)
        api.getNetwork { json ->
            val effective = if (json != null) {
                OfflineCache.saveJson(this, OfflineCache.KEY_NETWORK, json.toString())
                json
            } else {
                OfflineCache.loadJson(this, OfflineCache.KEY_NETWORK)?.let { JSONObject(it) }
            }

            val connected = effective?.optBoolean("connected", false) ?: false
            val networkName = effective?.optString("networkName", "") ?: ""
            val bytesSent = effective?.optLong("bytesSent", 0) ?: 0
            val bytesReceived = effective?.optLong("bytesReceived", 0) ?: 0

            val events = mutableListOf<NetEvent>()
            val arr = effective?.optJSONArray("events")
            if (arr != null) {
                for (i in 0 until arr.length()) {
                    val obj = arr.getJSONObject(i)
                    val type = obj.optString("eventType", "")
                    val name = obj.optString("networkName", "")
                    events.add(NetEvent(
                        text = when (type) {
                            "Connected" -> "Connected to $name"
                            "Disconnected" -> "Disconnected from $name"
                            else -> "$type $name"
                        },
                        meta = formatTime(obj.optString("timestamp", ""))
                    ))
                }
            }

            runOnUiThread {
                loadingState.visibility = View.GONE
                if (connected) {
                    status.text = "Connected"
                    statusDot.setBackgroundResource(R.drawable.dot_online)
                } else {
                    status.text = "Offline"
                    statusDot.setBackgroundResource(R.drawable.dot_offline)
                }
                netName.text = if (networkName.isNotEmpty()) "Network: $networkName" else "No network detected"
                netTraffic.text = "Session: ↓ ${formatBytes(bytesReceived)}  ↑ ${formatBytes(bytesSent)}"

                if (events.isEmpty()) {
                    emptyState.visibility = View.VISIBLE
                    listView.visibility = View.GONE
                } else {
                    listView.visibility = View.VISIBLE
                    emptyState.visibility = View.GONE
                    listView.adapter = NetAdapter(events)
                }
            }
        }
    }

    private fun formatTime(ts: String): String {
        return try {
            val dt = java.time.OffsetDateTime.parse(ts)
            dt.withOffsetSameInstant(java.time.ZoneOffset.systemDefault().rules.getOffset(java.time.Instant.now()))
                .toLocalDateTime()
                .format(java.time.format.DateTimeFormatter.ofPattern("MMM d, h:mm a"))
        } catch (e: Exception) { "" }
    }

    private fun formatBytes(bytes: Long): String {
        return when {
            bytes >= 1 shl 30 -> String.format("%.1f GB", bytes.toDouble() / (1 shl 30))
            bytes >= 1 shl 20 -> String.format("%.1f MB", bytes.toDouble() / (1 shl 20))
            bytes >= 1 shl 10 -> String.format("%.1f KB", bytes.toDouble() / (1 shl 10))
            else -> "$bytes B"
        }
    }

    private inner class NetAdapter(private val items: List<NetEvent>) : BaseAdapter() {
        override fun getCount() = items.size
        override fun getItem(position: Int) = items[position]
        override fun getItemId(position: Int) = position.toLong()

        override fun getView(position: Int, convertView: View?, parent: ViewGroup): View {
            val view = convertView ?: layoutInflater.inflate(R.layout.item_network_event, parent, false)
            val item = items[position]
            val isConnected = item.text.startsWith("Connected")
            view.findViewById<TextView>(R.id.netEventIcon).text = if (isConnected) "📶" else "📴"
            view.findViewById<TextView>(R.id.netEventText).text = item.text
            view.findViewById<TextView>(R.id.netEventMeta).text = item.meta
            return view
        }
    }
}
