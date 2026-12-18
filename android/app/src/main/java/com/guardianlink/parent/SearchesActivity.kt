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

class SearchesActivity : AppCompatActivity() {

    private data class SearchItem(val term: String, val count: Int, val flagged: Boolean, val category: String, val time: String)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_searches)

        val listView = findViewById<ListView>(R.id.searchesList)
        val emptyState = findViewById<LinearLayout>(R.id.emptyState)
        val loadingState = findViewById<LinearLayout>(R.id.loadingState)
        findViewById<View>(R.id.backButton).setOnClickListener { finish() }

        val api = ApiClient.getInstance(this)
        api.getSearches { json ->
            val effective = if (json != null) {
                OfflineCache.saveJson(this, OfflineCache.KEY_SEARCHES, json.toString())
                json
            } else {
                OfflineCache.loadJson(this, OfflineCache.KEY_SEARCHES)?.let { JSONObject(it) }
            }

            val items = mutableListOf<SearchItem>()
            val arr = effective?.optJSONArray("searches")
            if (arr != null) {
                for (i in 0 until arr.length()) {
                    val obj = arr.getJSONObject(i)
                    items.add(SearchItem(
                        term = obj.optString("term", ""),
                        count = obj.optInt("count", 1),
                        flagged = obj.optBoolean("flagged", false),
                        category = obj.optString("category", ""),
                        time = formatTime(obj.optString("lastVisitTime", ""))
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
                    listView.adapter = SearchAdapter(items)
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

    private inner class SearchAdapter(private val items: List<SearchItem>) : BaseAdapter() {
        override fun getCount() = items.size
        override fun getItem(position: Int) = items[position]
        override fun getItemId(position: Int) = position.toLong()

        override fun getView(position: Int, convertView: View?, parent: ViewGroup): View {
            val view = convertView ?: layoutInflater.inflate(R.layout.item_search, parent, false)
            val item = items[position]

            view.findViewById<TextView>(R.id.searchIcon).text = if (item.flagged) "⚠️" else "🔍"
            view.findViewById<TextView>(R.id.searchTerm).text = "\u201C${item.term}\u201D"
            view.findViewById<TextView>(R.id.searchTerm).setTextColor(
                if (item.flagged) getColor(R.color.status_warning)
                else getColor(R.color.text_primary)
            )
            view.findViewById<TextView>(R.id.searchMeta).text = buildString {
                append("${item.count} time${if (item.count == 1) "" else "s"}")
                if (item.time.isNotEmpty()) append("  •  $item.time")
                if (item.flagged && item.category.isNotEmpty()) append("  •  ${item.category}")
            }
            return view
        }
    }
}
