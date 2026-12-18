package com.guardianlink.parent

import android.graphics.BitmapFactory
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.View
import android.widget.ImageView
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import com.google.android.material.button.MaterialButton
import com.google.android.material.switchmaterial.SwitchMaterial
import kotlin.concurrent.thread

/**
 * Live screen viewing: polls /live_screen for a fresh JPEG of the computer's screen every 2.5s
 * (works over LAN and through the encrypted relay). Auto-refresh can be paused, a manual refresh
 * forces a new frame, and "Screenshot" saves the current view to the computer's screenshot
 * history. When the computer is unreachable the last received frame is kept on screen.
 */
class LiveScreenActivity : AppCompatActivity() {

    private lateinit var api: ApiClient
    private lateinit var imageView: ImageView
    private lateinit var statusText: TextView
    private lateinit var autoSwitch: SwitchMaterial
    private val handler = Handler(Looper.getMainLooper())
    private val refreshInterval = 2500L
    private var live = true

    private val refreshRunnable = object : Runnable {
        override fun run() {
            if (live) {
                fetchFrame()
                handler.postDelayed(this, refreshInterval)
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_live_screen)

        api = ApiClient.getInstance(this)
        imageView = findViewById(R.id.liveImage)
        statusText = findViewById(R.id.statusText)
        autoSwitch = findViewById(R.id.autoRefreshSwitch)

        findViewById<View>(R.id.backButton).setOnClickListener { finish() }

        findViewById<MaterialButton>(R.id.btnRefresh).setOnClickListener { fetchFrame() }
        findViewById<MaterialButton>(R.id.btnScreenshot).setOnClickListener {
            api.captureScreenshot { success ->
                runOnUiThread {
                    Toast.makeText(this,
                        if (success) "Screenshot saved to history" else "Could not reach computer",
                        Toast.LENGTH_SHORT).show()
                }
            }
        }

        autoSwitch.isChecked = true
        autoSwitch.setOnCheckedChangeListener { _, checked ->
            live = checked
            statusText.text = if (checked) "Streaming every 2.5s" else "Live stream paused"
            if (checked) handler.post(refreshRunnable)
            else handler.removeCallbacks(refreshRunnable)
        }

        fetchFrame()
    }

    override fun onResume() {
        super.onResume()
        handler.post(refreshRunnable)
    }

    override fun onPause() {
        super.onPause()
        handler.removeCallbacks(refreshRunnable)
    }

    private fun fetchFrame() {
        thread {
            api.getLiveScreen { bytes ->
                if (bytes != null) {
                    OfflineCache.saveBytes(this, OfflineCache.KEY_LIVE_SCREEN, bytes)
                    val bitmap = BitmapFactory.decodeByteArray(bytes, 0, bytes.size)
                    runOnUiThread {
                        imageView.setImageBitmap(bitmap)
                        statusText.text = "Live — updated ${android.text.format.DateFormat.getTimeFormat(this).format(java.util.Date())}"
                    }
                } else {
                    val cached = OfflineCache.loadBytes(this, OfflineCache.KEY_LIVE_SCREEN)
                    runOnUiThread {
                        if (cached != null && imageView.drawable == null) {
                            val bitmap = BitmapFactory.decodeByteArray(cached, 0, cached.size)
                            imageView.setImageBitmap(bitmap)
                            statusText.text = "Offline — showing last received frame"
                        } else if (cached == null) {
                            statusText.text = "Could not reach the computer (no cached frame)"
                        }
                    }
                }
            }
        }
    }
}
