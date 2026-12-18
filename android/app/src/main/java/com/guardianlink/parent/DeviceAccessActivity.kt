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

class DeviceAccessActivity : AppCompatActivity() {

    private data class AccessItem(val device: String, val app: String, val time: String)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_device_access)

        val listView = findViewById<ListView>(R.id.accessList)
        val emptyState = findViewById<LinearLayout>(R.id.emptyState)
        val loadingState = findViewById<LinearLayout>(R.id.loadingState)
        findViewById<View>(R.id.backButton).setOnClickListener { finish() }

        val api = ApiClient.getInstance(this)
        api.getDeviceAccess { json ->
            val effective = if (json != null) {
                OfflineCache.saveJson(this, OfflineCache.KEY_DEVICE_ACCESS, json.toString())
                json
            } else {
                OfflineCache.loadJson(this, OfflineCache.KEY_DEVICE_ACCESS)?.let { JSONObject(it) }
            }

            val items = mutableListOf<AccessItem>()
            val arr = effective?.optJSONArray("entries")
            if (arr != null) {
                for (i in 0 until arr.length()) {
                    val obj = arr.getJSONObject(i)
                    items.add(AccessItem(
                        device = obj.optString("device", "device"),
                        app = obj.optString("appName", "Unknown app"),
                        time = formatTime(obj.optString("lastUsedAt", ""))
                    ))
                }
            }

            runOnUiThread {
                loadingState.visibility = View.GONE
                if (items.isEmpty()) {
                    emptyState.visibility = View.VISIBLE
                    listView.visibility = View.GONE
                } else {
                    listView.visibility = View.VISIBLE
                    emptyState.visibility = View.GONE
                    listView.adapter = AccessAdapter(items)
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

    private inner class AccessAdapter(private val items: List<AccessItem>) : BaseAdapter() {
        override fun getCount() = items.size
        override fun getItem(position: Int) = items[position]
        override fun getItemId(position: Int) = position.toLong()

        override fun getView(position: Int, convertView: View?, parent: ViewGroup): View {
            val view = convertView ?: layoutInflater.inflate(R.layout.item_device_access, parent, false)
            val item = items[position]
            val isMic = item.device.equals("microphone", true)
            view.findViewById<TextView>(R.id.accessIcon).text = if (isMic) "🎤" else "📷"
            view.findViewById<TextView>(R.id.accessApp).text = item.app
            view.findViewById<TextView>(R.id.accessMeta).text =
                if (isMic) "Microphone" else "Webcam"
            view.findViewById<TextView>(R.id.accessTime).text = item.time
            return view
        }
    }
}
