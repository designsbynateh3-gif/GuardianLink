package com.guardianlink.parent

import android.content.Intent
import android.os.Bundle
import android.widget.EditText
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.button.MaterialButton

class PairingActivity : AppCompatActivity() {

    private lateinit var api: ApiClient
    private var discovery: NsdDiscoveryManager? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_pairing)

        api = ApiClient.getInstance(this)

        val hostInput = findViewById<EditText>(R.id.inputHost)
        val codeInput = findViewById<EditText>(R.id.inputCode)
        val status = findViewById<TextView>(R.id.statusText)
        val connectButton = findViewById<MaterialButton>(R.id.buttonConnect)

        val buttonScanQr = findViewById<MaterialButton>(R.id.buttonScanQr)

        buttonScanQr.setOnClickListener {
            startActivity(Intent(this, QRScannerActivity::class.java))
        }

        // Start local network auto-discovery
        discovery = NsdDiscoveryManager(this)
        discovery?.startDiscovery { ip, _ ->
            runOnUiThread {
                if (hostInput.text.isEmpty()) {
                    hostInput.setText(ip)
                    status.text = "GuardianLink detected at $ip"
                    status.setTextColor(getColor(R.color.status_online))
                    status.setCompoundDrawablesWithIntrinsicBounds(R.drawable.ic_check_circle, 0, 0, 0)
                    status.compoundDrawablePadding = 8
                }
            }
        }

        connectButton.setOnClickListener {
            discovery?.stopDiscovery()
            val host = hostInput.text.toString().trim()
            val code = codeInput.text.toString().trim()

            if (host.isEmpty() || code.length != 6) {
                status.text = "Enter the computer address and the 6-digit code."
                status.setTextColor(getColor(R.color.status_warning))
                return@setOnClickListener
            }

            connectButton.isEnabled = false
            status.text = "Connecting..."
            status.setTextColor(getColor(R.color.text_secondary))

            if (host.contains("@")) {
                val parts = host.split("@", limit = 2)
                val computerId = parts[0].trim()
                val relayUrl = parts[1].trim()
                api.pair(host = computerId, code = code, computerId = computerId, relayUrl = relayUrl) { success, message ->
                    runOnUiThread {
                        connectButton.isEnabled = true
                        status.text = message
                        if (success) {
                            status.setTextColor(getColor(R.color.status_online))
                            startActivity(Intent(this, DashboardActivity::class.java))
                            finish()
                        } else {
                            status.setTextColor(getColor(R.color.status_offline))
                        }
                    }
                }
            } else if (host.length == 32 || host.length == 36) {
                val computerId = host
                val relayUrl = Computer.DEFAULT_CLOUD_RELAY_URL
                api.pair(host = computerId, code = code, computerId = computerId, relayUrl = relayUrl) { success, message ->
                    runOnUiThread {
                        connectButton.isEnabled = true
                        status.text = message
                        if (success) {
                            status.setTextColor(getColor(R.color.status_online))
                            startActivity(Intent(this, DashboardActivity::class.java))
                            finish()
                        } else {
                            status.setTextColor(getColor(R.color.status_offline))
                        }
                    }
                }
            } else {
                api.pair(host = host, code = code) { success, message ->
                    runOnUiThread {
                        connectButton.isEnabled = true
                        status.text = message
                        if (success) {
                            status.setTextColor(getColor(R.color.status_online))
                            startActivity(Intent(this, DashboardActivity::class.java))
                            finish()
                        } else {
                            status.setTextColor(getColor(R.color.status_offline))
                        }
                    }
                }
            }
        }
    }

    override fun onDestroy() {
        super.onDestroy()
        discovery?.stopDiscovery()
        discovery = null
    }
}
