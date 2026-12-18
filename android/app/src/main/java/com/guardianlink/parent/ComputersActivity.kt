package com.guardianlink.parent

import android.annotation.SuppressLint
import android.content.Intent
import android.os.Bundle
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

/**
 * GuardianLink Gold multi-computer manager: list every paired computer, switch the active one,
 * remove one, and pair another. Total control for parents managing several children's machines
 * from a single phone.
 */
class ComputersActivity : AppCompatActivity() {

    private lateinit var listView: ListView
    private lateinit var emptyText: TextView
    private lateinit var adapter: ComputerAdapter

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_computers)

        listView = findViewById(R.id.computerList)
        emptyText = findViewById(R.id.emptyText)
        adapter = ComputerAdapter()

        findViewById<View>(R.id.backButton).setOnClickListener { finish() }
        findViewById<MaterialButton>(R.id.buttonPairAnother).setOnClickListener {
            startActivity(Intent(this, PairingActivity::class.java))
        }

        listView.adapter = adapter

        listView.setOnItemClickListener { _, _, position, _ ->
            val computer = adapter.item(position) ?: return@setOnItemClickListener
            Prefs.setActive(this, computer.id)
            Toast.makeText(this, "Now viewing ${computer.name}", Toast.LENGTH_SHORT).show()
            refresh()
        }

        listView.setOnItemLongClickListener { _, _, position, _ ->
            val computer = adapter.item(position) ?: return@setOnItemLongClickListener false
            AlertDialog.Builder(this)
                .setTitle("Remove this computer?")
                .setMessage("${computer.name}\nYou'll need to pair again from the computer to reconnect.")
                .setPositiveButton("Remove") { _, _ ->
                    Prefs.removeComputer(this, computer.id)
                    Toast.makeText(this, "Computer removed", Toast.LENGTH_SHORT).show()
                    refresh()
                }
                .setNegativeButton("Cancel", null)
                .show()
            true
        }
    }

    override fun onResume() {
        super.onResume()
        refresh()
    }

    @SuppressLint("NotifyDataSetChanged")
    private fun refresh() {
        val computers = Prefs.getComputers(this)
        val active = Prefs.activeComputer(this)
        if (computers.isEmpty()) {
            emptyText.visibility = View.VISIBLE
            listView.visibility = View.GONE
        } else {
            emptyText.visibility = View.GONE
            listView.visibility = View.VISIBLE
        }
        adapter.update(computers, active?.id)
        adapter.notifyDataSetChanged()
    }

    inner class ComputerAdapter : BaseAdapter() {
        private var items: List<Computer> = emptyList()
        private var activeId: String? = null

        fun update(computers: List<Computer>, activeId: String?) {
            items = computers
            this.activeId = activeId
        }

        fun item(pos: Int): Computer? = if (pos in items.indices) items[pos] else null

        override fun getCount() = items.size
        override fun getItem(pos: Int) = items[pos]
        override fun getItemId(pos: Int) = pos.toLong()

        override fun getView(pos: Int, convertView: View?, parent: ViewGroup): View {
            val view = convertView ?: LayoutInflater.from(this@ComputersActivity)
                .inflate(R.layout.item_computer, parent, false)
            val c = items[pos]
            view.findViewById<TextView>(R.id.computerItemName).text = c.name

            val hostText = view.findViewById<TextView>(R.id.computerItemHost)
            hostText.text = if (c.isRemote())
                "${c.host}  ·  remote-ready"
            else
                "${c.host}  ·  same Wi-Fi only"

            val activeBadge = view.findViewById<TextView>(R.id.computerItemActive)
            activeBadge.visibility = if (c.id == activeId) View.VISIBLE else View.GONE
            return view
        }
    }
}
