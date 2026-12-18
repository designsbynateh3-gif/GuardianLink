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
import android.widget.Toast
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.button.MaterialButton
import org.json.JSONObject

class TaskManagerActivity : AppCompatActivity() {

    private lateinit var api: ApiClient
    private val handler = Handler(Looper.getMainLooper())
    private lateinit var listView: ListView
    private lateinit var emptyText: TextView
    private lateinit var loadingText: TextView
    private lateinit var refreshBtn: MaterialButton
    private var processList = mutableListOf<ProcessInfo>()

    private val refreshRunnable = object : Runnable {
        override fun run() {
            loadProcesses()
            handler.postDelayed(this, 5000L)
        }
    }

    data class ProcessInfo(
        val pid: Int,
        val name: String,
        val title: String,
        val memoryMB: Double,
        val cpuMs: Int,
        val category: String,
        val blocked: Boolean
    )

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_task_manager)

        api = ApiClient.getInstance(this)
        listView = findViewById(R.id.processList)
        emptyText = findViewById(R.id.emptyText)
        loadingText = findViewById(R.id.loadingText)
        refreshBtn = findViewById(R.id.refreshButton)

        listView.adapter = ProcessAdapter()

        refreshBtn.setOnClickListener { loadProcesses() }

        listView.setOnItemLongClickListener { _, _, position, _ ->
            if (position < processList.size) {
                showProcessActions(processList[position])
            }
            true
        }

        loadProcesses()
    }

    override fun onResume() {
        super.onResume()
        handler.post(refreshRunnable)
    }

    override fun onPause() {
        super.onPause()
        handler.removeCallbacks(refreshRunnable)
    }

    private fun loadProcesses() {
        loadingText.visibility = View.VISIBLE
        api.getProcesses { json ->
            runOnUiThread {
                loadingText.visibility = View.GONE
                if (json == null) {
                    emptyText.visibility = View.VISIBLE
                    emptyText.text = "Could not reach the computer"
                    listView.visibility = View.GONE
                    return@runOnUiThread
                }

                val arr = json.optJSONArray("processes")
                processList.clear()
                if (arr != null) {
                    for (i in 0 until arr.length()) {
                        val obj = arr.getJSONObject(i)
                        processList.add(ProcessInfo(
                            pid = obj.getInt("pid"),
                            name = obj.getString("name"),
                            title = obj.optString("title", ""),
                            memoryMB = obj.optDouble("memoryMB", 0.0),
                            cpuMs = obj.optInt("cpuMs", 0),
                            category = obj.optString("category", ""),
                            blocked = obj.optBoolean("blocked", false)
                        ))
                    }
                    // Biggest memory consumers first — the stuff you actually want to close,
                    // and usually the games.
                    processList.sortByDescending { it.memoryMB }
                }

                if (processList.isEmpty()) {
                    emptyText.visibility = View.VISIBLE
                    emptyText.text = "No processes found"
                    listView.visibility = View.GONE
                } else {
                    emptyText.visibility = View.GONE
                    listView.visibility = View.VISIBLE
                    (listView.adapter as ProcessAdapter).notifyDataSetChanged()
                }
            }
        }
    }

    private fun killProcess(pid: Int) {
        api.killProcess(pid) { success ->
            runOnUiThread {
                Toast.makeText(this,
                    if (success) "Process closed" else "Could not reach the computer",
                    Toast.LENGTH_SHORT).show()
                loadProcesses()
            }
        }
    }

    /** Long-press menu: close only, close + permanently block, or unblock a blocked app. */
    private fun showProcessActions(proc: ProcessInfo) {
        val title = if (proc.blocked) "${proc.name} is blocked" else "Close or block ${proc.name}?"
        val message = if (proc.blocked)
            "This app is currently blocked. Unblock it so it can run again."
        else
            "Close only stops it right now. Close & Block also prevents it from being opened again until you unblock it."

        // Real, clearly-visible buttons (the old list-item dialog rendered invisible on some
        // devices). Each option is a large tappable button.
        val view = LayoutInflater.from(this).inflate(R.layout.dialog_process_actions, null)
        val dialog = AlertDialog.Builder(this, R.style.ThemeOverlay_GuardianLink_MaterialAlertDialog)
            .setTitle(title)
            .setMessage(message)
            .setView(view)
            .create()

        view.findViewById<MaterialButton>(R.id.btnUnblock).apply {
            if (proc.blocked) {
                visibility = View.VISIBLE
                setOnClickListener { dialog.dismiss(); unblockProcess(proc) }
            }
        }
        view.findViewById<MaterialButton>(R.id.btnClose).setOnClickListener {
            dialog.dismiss(); killProcess(proc.pid)
        }
        view.findViewById<MaterialButton>(R.id.btnCloseBlock).setOnClickListener {
            dialog.dismiss(); killAndBlock(proc.pid)
        }
        view.findViewById<MaterialButton>(R.id.btnCancel).setOnClickListener { dialog.dismiss() }

        dialog.show()
    }

    private fun killAndBlock(pid: Int) {
        api.killAndBlock(pid) { success ->
            runOnUiThread {
                Toast.makeText(this,
                    if (success) "Process closed and blocked" else "Could not reach the computer",
                    Toast.LENGTH_SHORT).show()
                loadProcesses()
            }
        }
    }

    private fun unblockProcess(proc: ProcessInfo) {
        api.setAppBlocked("${proc.name}.exe", false) { success ->
            runOnUiThread {
                Toast.makeText(this,
                    if (success) "App unblocked" else "Could not reach the computer",
                    Toast.LENGTH_SHORT).show()
                loadProcesses()
            }
        }
    }

    inner class ProcessAdapter : BaseAdapter() {
        override fun getCount() = processList.size
        override fun getItem(position: Int) = processList[position]
        override fun getItemId(position: Int) = position.toLong()

        override fun getView(position: Int, convertView: View?, parent: ViewGroup): View {
            val view = convertView ?: LayoutInflater.from(this@TaskManagerActivity)
                .inflate(R.layout.item_process, parent, false)
            val proc = processList[position]

            view.findViewById<TextView>(R.id.processName).text = proc.name
            view.findViewById<TextView>(R.id.processTitle).text =
                proc.title.ifEmpty { "PID ${proc.pid}" }
            val memoryText = view.findViewById<TextView>(R.id.processMemory)
            val badge = view.findViewById<TextView>(R.id.processMemoryBadge)
            val gameBadge = view.findViewById<TextView>(R.id.processGameBadge)
            val blockedBadge = view.findViewById<TextView>(R.id.processBlockedBadge)
            memoryText.text = "${proc.memoryMB.toLong()} MB"

            // Permanently blocked app (closed & blocked from the phone, or Roblox defaults) —
            // badge it so it's obvious the block is still active.
            if (proc.blocked) {
                blockedBadge.visibility = View.VISIBLE
                blockedBadge.text = "⛔ BLOCKED"
            } else {
                blockedBadge.visibility = View.GONE
            }

            // Known game from the PC's app rules — badge it so it stands out from high-memory
            // apps that aren't games (and from the memory warnings below).
            if (proc.category == "Game") {
                gameBadge.visibility = View.VISIBLE
                gameBadge.text = "🎮 GAME"
            } else {
                gameBadge.visibility = View.GONE
            }

            // Highlight heavy memory users so it's obvious what to close (usually games).
            // >= 1 GB is critical (red), >= 400 MB is high (amber).
            val mem = proc.memoryMB
            if (mem >= 1000) {
                view.setBackgroundColor(resources.getColor(R.color.memory_critical_bg, null))
                memoryText.setTextColor(resources.getColor(R.color.memory_critical_text, null))
                badge.visibility = View.VISIBLE
                badge.setTextColor(resources.getColor(R.color.memory_critical_text, null))
                badge.text = "⚠ CRITICAL MEMORY"
            } else if (mem >= 400) {
                view.setBackgroundColor(resources.getColor(R.color.memory_high_bg, null))
                memoryText.setTextColor(resources.getColor(R.color.memory_high_text, null))
                badge.visibility = View.VISIBLE
                badge.setTextColor(resources.getColor(R.color.memory_high_text, null))
                badge.text = "⚠ HIGH MEMORY"
            } else {
                view.setBackgroundColor(resources.getColor(R.color.surface_card, null))
                memoryText.setTextColor(resources.getColor(R.color.guardian_accent, null))
                badge.visibility = View.GONE
            }
            return view
        }
    }
}
