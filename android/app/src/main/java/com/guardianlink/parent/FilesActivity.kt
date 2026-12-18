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

class FilesActivity : AppCompatActivity() {

    private data class FileItem(val name: String, val path: String, val event: String, val sizeKB: Long, val time: String)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_files)

        val listView = findViewById<ListView>(R.id.filesList)
        val emptyState = findViewById<LinearLayout>(R.id.emptyState)
        val loadingState = findViewById<LinearLayout>(R.id.loadingState)
        findViewById<View>(R.id.backButton).setOnClickListener { finish() }

        val api = ApiClient.getInstance(this)
        api.getFiles { json ->
            val effective = if (json != null) {
                OfflineCache.saveJson(this, OfflineCache.KEY_FILES, json.toString())
                json
            } else {
                OfflineCache.loadJson(this, OfflineCache.KEY_FILES)?.let { JSONObject(it) }
            }

            val items = mutableListOf<FileItem>()
            val arr = effective?.optJSONArray("files")
            if (arr != null) {
                for (i in 0 until arr.length()) {
                    val obj = arr.getJSONObject(i)
                    items.add(FileItem(
                        name = obj.optString("fileName", ""),
                        path = obj.optString("filePath", ""),
                        event = obj.optString("eventType", "Created"),
                        sizeKB = obj.optLong("sizeBytes", 0) / 1024,
                        time = formatTime(obj.optString("timestamp", ""))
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
                    listView.adapter = FileAdapter(items)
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

    private inner class FileAdapter(private val items: List<FileItem>) : BaseAdapter() {
        override fun getCount() = items.size
        override fun getItem(position: Int) = items[position]
        override fun getItemId(position: Int) = position.toLong()

        override fun getView(position: Int, convertView: View?, parent: ViewGroup): View {
            val view = convertView ?: layoutInflater.inflate(R.layout.item_file, parent, false)
            val item = items[position]
            val isExe = item.name.substringAfterLast('.', "").lowercase() in
                    setOf("exe", "msi", "apk", "bat", "cmd", "ps1", "vbs", "jar", "scr")
            view.findViewById<TextView>(R.id.fileIcon).text = when {
                isExe -> "⚠️"
                item.event == "Created" -> "⬇️"
                else -> "🗑️"
            }
            view.findViewById<TextView>(R.id.fileName).text = item.name
            view.findViewById<TextView>(R.id.filePath).text =
                "${if (item.event == "Created") "Downloaded" else "Deleted"} • ${item.path}"
            view.findViewById<TextView>(R.id.fileTime).text = item.time
            return view
        }
    }
}
