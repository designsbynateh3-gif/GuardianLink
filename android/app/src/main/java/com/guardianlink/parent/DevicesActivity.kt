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

class DevicesActivity : AppCompatActivity() {

    private data class DeviceItem(val name: String, val manufacturer: String, val event: String, val time: String)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_devices)

        val listView = findViewById<ListView>(R.id.devicesList)
        val emptyState = findViewById<LinearLayout>(R.id.emptyState)
        val loadingState = findViewById<LinearLayout>(R.id.loadingState)
        val connectedText = findViewById<TextView>(R.id.connectedText)
        findViewById<View>(R.id.backButton).setOnClickListener { finish() }

        val api = ApiClient.getInstance(this)
        api.getDevices { json ->
            val effective = if (json != null) {
                OfflineCache.saveJson(this, OfflineCache.KEY_DEVICES, json.toString())
                json
            } else {
                OfflineCache.loadJson(this, OfflineCache.KEY_DEVICES)?.let { JSONObject(it) }
            }

            val items = mutableListOf<DeviceItem>()
            val arr = effective?.optJSONArray("events")
            if (arr != null) {
                for (i in 0 until arr.length()) {
                    val obj = arr.getJSONObject(i)
                    items.add(DeviceItem(
                        name = obj.optString("deviceName", "USB Device"),
                        manufacturer = obj.optString("manufacturer", ""),
                        event = obj.optString("eventType", "Connected"),
                        time = formatTime(obj.optString("timestamp", ""))
                    ))
                }
            }

            val connected = effective?.optJSONArray("connected")
            val connectedNames = (0 until (connected?.length() ?: 0)).map { i ->
                connected!!.getJSONObject(i).optString("deviceName", "USB Device")
            }

            runOnUiThread {
                loadingState.visibility = View.GONE
                connectedText.text = if (connectedNames.isEmpty())
                    "No USB storage devices currently connected"
                else
                    "🟢 Connected now: ${connectedNames.joinToString(", ")}"

                if (items.isEmpty()) {
                    emptyState.visibility = View.VISIBLE
                    listView.visibility = View.GONE
                } else {
                    listView.visibility = View.VISIBLE
                    emptyState.visibility = View.GONE
                    listView.adapter = DeviceAdapter(items)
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

    private inner class DeviceAdapter(private val items: List<DeviceItem>) : BaseAdapter() {
        override fun getCount() = items.size
        override fun getItem(position: Int) = items[position]
        override fun getItemId(position: Int) = position.toLong()

        override fun getView(position: Int, convertView: View?, parent: ViewGroup): View {
            val view = convertView ?: layoutInflater.inflate(R.layout.item_device, parent, false)
            val item = items[position]
            val connected = item.event.equals("Connected", true)
            view.findViewById<TextView>(R.id.deviceIcon).text = if (connected) "🔌" else "🔌"
            view.findViewById<TextView>(R.id.deviceName).text = item.name
            view.findViewById<TextView>(R.id.deviceMeta).text =
                "${if (connected) "Connected" else "Disconnected"}${if (item.manufacturer.isNotEmpty()) " • ${item.manufacturer}" else ""}"
            view.findViewById<TextView>(R.id.deviceTime).text = item.time
            return view
        }
    }
}
