package com.guardianlink.parent

import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.BaseAdapter
import android.widget.ListView
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import org.json.JSONObject

class ChatHistoryActivity : AppCompatActivity() {

    private lateinit var api: ApiClient
    private val handler = Handler(Looper.getMainLooper())
    private lateinit var listView: ListView
    private lateinit var emptyText: TextView
    private val messages = mutableListOf<ChatMessage>()

    private val refreshRunnable = object : Runnable {
        override fun run() {
            loadMessages()
            handler.postDelayed(this, 15000L)
        }
    }

    data class ChatMessage(
        val app: String,
        val channelId: String,
        val sender: String,
        val message: String,
        val timestamp: String,
        val flagged: Boolean
    )

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_chat_history)

        api = ApiClient.getInstance(this)
        listView = findViewById(R.id.chatList)
        emptyText = findViewById(R.id.emptyText)

        findViewById<View>(R.id.backButton).setOnClickListener { finish() }
        listView.adapter = ChatAdapter()
        loadMessages()
    }

    override fun onResume() {
        super.onResume()
        handler.post(refreshRunnable)
    }

    override fun onPause() {
        super.onPause()
        handler.removeCallbacks(refreshRunnable)
    }

    private fun loadMessages() {
        api.getChatHistory { json ->
            runOnUiThread {
                // Offline fallback: show the last-known messages from the offline cache.
                val effective = if (json != null) {
                    OfflineCache.saveJson(this, OfflineCache.KEY_CHAT_HISTORY, json.toString())
                    json
                } else {
                    OfflineCache.loadJson(this, OfflineCache.KEY_CHAT_HISTORY)?.let { JSONObject(it) }
                }

                if (effective == null) {
                    emptyText.text = "Could not reach the computer (no cached messages)"
                    emptyText.visibility = View.VISIBLE
                    listView.visibility = View.GONE
                    return@runOnUiThread
                }

                val arr = effective.optJSONArray("messages")
                messages.clear()
                if (arr != null) {
                    for (i in 0 until arr.length()) {
                        val obj = arr.getJSONObject(i)
                        messages.add(ChatMessage(
                            app = obj.optString("app", ""),
                            channelId = obj.optString("channelId", ""),
                            sender = obj.optString("sender", ""),
                            message = obj.optString("message", ""),
                            timestamp = obj.optString("timestamp", ""),
                            flagged = obj.optBoolean("flagged", false)
                        ))
                    }
                }

                if (messages.isEmpty()) {
                    emptyText.text = "No chat messages captured yet.\nMessages appear here a few minutes after they're sent."
                    emptyText.visibility = View.VISIBLE
                    listView.visibility = View.GONE
                } else {
                    emptyText.visibility = View.GONE
                    listView.visibility = View.VISIBLE
                    (listView.adapter as ChatAdapter).notifyDataSetChanged()
                }
            }
        }
    }

    inner class ChatAdapter : BaseAdapter() {
        override fun getCount() = messages.size
        override fun getItem(position: Int) = messages[position]
        override fun getItemId(position: Int) = position.toLong()

        override fun getView(position: Int, convertView: View?, parent: ViewGroup): View {
            val view = convertView ?: LayoutInflater.from(this@ChatHistoryActivity)
                .inflate(R.layout.item_chat_message, parent, false)
            val msg = messages[position]

            view.findViewById<TextView>(R.id.chatApp).text = msg.app.uppercase()

            val flaggedView = view.findViewById<TextView>(R.id.chatFlagged)
            if (msg.flagged) {
                flaggedView.visibility = View.VISIBLE
                flaggedView.text = "⚠ FLAGGED"
            } else {
                flaggedView.visibility = View.GONE
            }

            view.findViewById<TextView>(R.id.chatSender).text = msg.sender.ifEmpty { "Unknown" }
            view.findViewById<TextView>(R.id.chatMessage).text = msg.message

            val timeStr = try {
                if (msg.timestamp.isEmpty()) {
                    ""
                } else {
                    val dt = java.time.OffsetDateTime.parse(msg.timestamp)
                    dt.withOffsetSameInstant(java.time.ZoneOffset.systemDefault()
                        .rules.getOffset(java.time.Instant.now()))
                        .toLocalDateTime()
                        .format(java.time.format.DateTimeFormatter.ofPattern("MMM d, h:mm a"))
                }
            } catch (_: Exception) { msg.timestamp }
            view.findViewById<TextView>(R.id.chatTime).text = timeStr

            return view
        }
    }
}
