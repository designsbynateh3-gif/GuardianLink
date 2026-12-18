package com.guardianlink.parent

import android.os.Bundle
import android.view.View
import android.view.ViewGroup
import android.widget.BaseAdapter
import android.widget.LinearLayout
import android.widget.ListView
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.button.MaterialButton
import org.json.JSONObject

/**
 * The child's access requests (bedtime extensions, lock-screen "Ask Parent"). Pending requests
 * show Approve (30 minutes) / Deny buttons; responding on the phone is the only way to lift the
 * bedtime lockdown, and every decision is recorded on the computer.
 */
class AccessRequestsActivity : AppCompatActivity() {

    private data class RequestItem(
        val id: Int,
        val target: String,
        val reason: String,
        val time: String,
        val status: String
    )

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_access_requests)

        val listView = findViewById<ListView>(R.id.requestList)
        val emptyState = findViewById<LinearLayout>(R.id.emptyState)
        val loadingState = findViewById<LinearLayout>(R.id.loadingState)

        load(listView, emptyState, loadingState)
    }

    private fun load(listView: ListView, emptyState: LinearLayout, loadingState: LinearLayout) {
        loadingState.visibility = View.VISIBLE
        listView.visibility = View.GONE
        emptyState.visibility = View.GONE

        val api = ApiClient.getInstance(this)
        api.getAccessRequestHistory { json ->
            val items = mutableListOf<RequestItem>()
            val requests = json?.optJSONArray("requests")
            if (requests != null) {
                for (i in 0 until requests.length()) {
                    val obj = requests.getJSONObject(i)
                    items.add(RequestItem(
                        obj.optInt("id", 0),
                        obj.optString("targetItem", "Computer"),
                        obj.optString("reason", ""),
                        formatTime(obj.optString("timestamp", "")),
                        obj.optString("status", "Pending")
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
                    listView.adapter = RequestAdapter(items) {
                        load(listView, emptyState, loadingState)
                    }
                }
            }
        }
    }

    private fun formatTime(ts: String): String {
        return try {
            val dt = java.time.OffsetDateTime.parse(ts)
            dt.withOffsetSameInstant(java.time.ZoneOffset.systemDefault().rules.getOffset(java.time.Instant.now()))
                .toLocalTime().format(java.time.format.DateTimeFormatter.ofPattern("h:mm a"))
        } catch (e: Exception) { "" }
    }

    private inner class RequestAdapter(
        private val items: List<RequestItem>,
        private val onChanged: () -> Unit
    ) : BaseAdapter() {
        override fun getCount() = items.size
        override fun getItem(position: Int) = items[position]
        override fun getItemId(position: Int) = position.toLong()

        override fun getView(position: Int, convertView: View?, parent: ViewGroup): View {
            val view = convertView ?: layoutInflater.inflate(R.layout.item_access_request, parent, false)
            val item = items[position]

            view.findViewById<TextView>(R.id.requestIcon).text = "🙋"
            view.findViewById<TextView>(R.id.requestTarget).text = item.target
            view.findViewById<TextView>(R.id.requestTime).text = item.time
            view.findViewById<TextView>(R.id.requestReason).text =
                if (item.reason.isEmpty()) "No reason given" else "\"${item.reason}\""

            val statusView = view.findViewById<TextView>(R.id.requestStatus)
            val actions = view.findViewById<LinearLayout>(R.id.requestActions)
            when (item.status) {
                "Pending" -> {
                    statusView.text = "PENDING"
                    statusView.setTextColor(getColor(R.color.status_warning))
                    actions.visibility = View.VISIBLE
                }
                "Approved" -> {
                    statusView.text = "✓ APPROVED"
                    statusView.setTextColor(getColor(R.color.status_online))
                    actions.visibility = View.GONE
                }
                else -> {
                    statusView.text = "✕ DENIED"
                    statusView.setTextColor(getColor(R.color.status_offline))
                    actions.visibility = View.GONE
                }
            }

            view.findViewById<MaterialButton>(R.id.buttonApproveRequest).setOnClickListener {
                val api = ApiClient.getInstance(this@AccessRequestsActivity)
                api.respondAccessRequest(item.id, approve = true, minutes = 30) { success ->
                    runOnUiThread {
                        Toast.makeText(
                            this@AccessRequestsActivity,
                            if (success) "Approved — computer unlocked for 30 minutes" else "Could not reach the computer.",
                            Toast.LENGTH_LONG
                        ).show()
                        onChanged()
                    }
                }
            }
            view.findViewById<MaterialButton>(R.id.buttonDenyRequest).setOnClickListener {
                val api = ApiClient.getInstance(this@AccessRequestsActivity)
                api.respondAccessRequest(item.id, approve = false) { success ->
                    runOnUiThread {
                        Toast.makeText(
                            this@AccessRequestsActivity,
                            if (success) "Denied — the computer stays locked" else "Could not reach the computer.",
                            Toast.LENGTH_LONG
                        ).show()
                        onChanged()
                    }
                }
            }
            return view
        }
    }
}
