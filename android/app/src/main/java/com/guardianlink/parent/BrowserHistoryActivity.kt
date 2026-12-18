package com.guardianlink.parent

import android.os.Bundle
import android.view.View
import android.view.ViewGroup
import android.widget.BaseAdapter
import android.widget.LinearLayout
import android.widget.ListView
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import org.json.JSONObject

/**
 * Browser history on the child's computer. Long-press any entry to block its site — the domain
 * is added straight to the computer's website blocklist (hosts file), so the child can't get
 * back to it. This is the quickest way to shut down a site that slipped past the category lists.
 */
class BrowserHistoryActivity : AppCompatActivity() {

    private data class HistoryItem(val browser: String, val url: String, val title: String, val visitTime: String)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_browser_history)

        val listView = findViewById<ListView>(R.id.historyList)
        val emptyState = findViewById<LinearLayout>(R.id.emptyState)
        val loadingState = findViewById<LinearLayout>(R.id.loadingState)

        val api = ApiClient.getInstance(this)
        api.getBrowserHistory { json ->
            // Offline fallback: show the last-known history from the offline cache.
            val effective = if (json != null) {
                OfflineCache.saveJson(this, OfflineCache.KEY_BROWSER_HISTORY, json.toString())
                json
            } else {
                OfflineCache.loadJson(this, OfflineCache.KEY_BROWSER_HISTORY)?.let { JSONObject(it) }
            }

            val items = mutableListOf<HistoryItem>()
            val entries = effective?.optJSONArray("entries")
            if (entries != null) {
                for (i in 0 until entries.length()) {
                    val obj = entries.getJSONObject(i)
                    val timeStr = try {
                        val dt = java.time.OffsetDateTime.parse(obj.optString("capturedAt", ""))
                        dt.withOffsetSameInstant(java.time.ZoneOffset.systemDefault().rules.getOffset(java.time.Instant.now()))
                            .toLocalTime().format(java.time.format.DateTimeFormatter.ofPattern("h:mm a"))
                    } catch (e: Exception) { "" }
                    items.add(HistoryItem(
                        obj.optString("browser", ""),
                        obj.optString("url", ""),
                        obj.optString("title", ""),
                        timeStr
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
                    listView.adapter = HistoryAdapter(items)
                }
            }
        }
    }

    private inner class HistoryAdapter(private val items: List<HistoryItem>) : BaseAdapter() {
        override fun getCount() = items.size
        override fun getItem(position: Int) = items[position]
        override fun getItemId(position: Int) = position.toLong()

        override fun getView(position: Int, convertView: View?, parent: ViewGroup): View {
            val view = convertView ?: layoutInflater.inflate(R.layout.item_browser_history, parent, false)
            val item = items[position]
            val browserIcon = when {
                item.browser.contains("Chrome", true) -> "🌐"
                item.browser.contains("Edge", true) -> "🔷"
                item.browser.contains("Firefox", true) -> "🦊"
                else -> "🌍"
            }
            view.findViewById<TextView>(R.id.browserIcon).text = browserIcon
            view.findViewById<TextView>(R.id.historyTitle).text = item.title.ifEmpty { item.url }
            view.findViewById<TextView>(R.id.historyUrl).text = item.url
            view.findViewById<TextView>(R.id.historyTime).text = item.visitTime

            // Long-press any entry to block its site (adds the domain to the blocklist).
            view.setOnLongClickListener {
                val domain = extractDomain(item.url)
                if (domain == null) {
                    Toast.makeText(this@BrowserHistoryActivity, "Couldn't read the site from this entry.", Toast.LENGTH_SHORT).show()
                    return@setOnLongClickListener true
                }
                AlertDialog.Builder(this@BrowserHistoryActivity)
                    .setTitle("Block this site?")
                    .setMessage("Add $domain to the website blocklist? It will be blocked immediately on the child's computer.")
                    .setPositiveButton("Block site") { _, _ ->
                        val api = ApiClient.getInstance(this@BrowserHistoryActivity)
                        api.blockSite(domain) { success ->
                            runOnUiThread {
                                Toast.makeText(
                                    this@BrowserHistoryActivity,
                                    if (success) "Blocked $domain" else "Could not reach the computer.",
                                    Toast.LENGTH_SHORT
                                ).show()
                            }
                        }
                    }
                    .setNegativeButton("Cancel", null)
                    .show()
                true
            }
            return view
        }
    }

    /** Pulls the bare domain (no scheme, no www., no path) out of a URL. */
    private fun extractDomain(url: String): String? {
        return try {
            val u = java.net.URI(url)
            val host = u.host ?: return null
            var d = host.removePrefix("www.").trim()
            if (d.isEmpty()) null else d
        } catch (e: Exception) { null }
    }
}
