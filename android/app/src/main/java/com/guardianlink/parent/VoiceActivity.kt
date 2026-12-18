package com.guardianlink.parent

import android.Manifest
import android.content.pm.PackageManager
import android.media.AudioFormat
import android.media.AudioRecord
import android.media.MediaRecorder
import android.os.Bundle
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat
import com.google.android.material.button.MaterialButton
import java.io.OutputStream
import java.net.Socket
import kotlin.concurrent.thread

class VoiceActivity : AppCompatActivity() {

    private lateinit var api: ApiClient
    private lateinit var talkButton: MaterialButton
    private lateinit var statusText: TextView
    private lateinit var subtitleText: TextView

    @Volatile private var isRecording = false
    private var audioRecord: AudioRecord? = null
    private var socket: Socket? = null
    private var outputStream: OutputStream? = null
    private var recordingThread: Thread? = null

    private val sampleRate = 16000
    private val channelConfig = AudioFormat.CHANNEL_IN_MONO
    private val audioFormat = AudioFormat.ENCODING_PCM_16BIT

    companion object {
        private const val REQUEST_MIC = 1001
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_voice)

        api = ApiClient.getInstance(this)
        talkButton = findViewById(R.id.talkButton)
        statusText = findViewById(R.id.statusText)
        subtitleText = findViewById(R.id.subtitleText)

        talkButton.setOnClickListener {
            if (isRecording) {
                stopTalking()
            } else {
                if (ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO)
                    != PackageManager.PERMISSION_GRANTED) {
                    ActivityCompat.requestPermissions(this,
                        arrayOf(Manifest.permission.RECORD_AUDIO), REQUEST_MIC)
                } else {
                    startTalking()
                }
            }
        }

        findViewById<MaterialButton>(R.id.stopButton).setOnClickListener {
            stopTalking()
        }
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode == REQUEST_MIC && grantResults.isNotEmpty() && grantResults[0] == PackageManager.PERMISSION_GRANTED) {
            startTalking()
        } else {
            Toast.makeText(this, "Microphone permission is required", Toast.LENGTH_SHORT).show()
        }
    }

    private fun startTalking() {
        if (isRecording) return
        val computer = Prefs.activeComputer(this)
        if (computer?.isRemote() == true) startRemoteTalking() else startLanTalking()
    }

    /** Speak through the computer over the local network (direct TCP to the voice relay port). */
    private fun startLanTalking() {
        api.getVoicePort { port ->
            if (port <= 0) {
                runOnUiThread { Toast.makeText(this, "Could not reach computer", Toast.LENGTH_SHORT).show() }
                return@getVoicePort
            }
            val host = api.getHost()
            thread {
                try {
                    socket = Socket(host, port)
                    outputStream = socket?.getOutputStream()
                    startMicAndStream { chunk ->
                        try {
                            outputStream?.write(chunk)
                            outputStream?.flush()
                            true
                        } catch (e: Exception) { false }
                    }
                } catch (e: Exception) {
                    runOnUiThread {
                        Toast.makeText(this, "Connection failed: ${e.message}", Toast.LENGTH_SHORT).show()
                        resetUI()
                    }
                }
            }
        }
    }

    /** Speak through the computer from any network (audio streamed via the encrypted relay). */
    private fun startRemoteTalking() {
        thread {
            try {
                api.relayClient().openMedia("voice")
                startMicAndStream { chunk ->
                    api.relayClient().sendMedia("voice", chunk)
                    true
                }
            } catch (e: Exception) {
                runOnUiThread {
                    Toast.makeText(this, "Connection failed: ${e.message}", Toast.LENGTH_SHORT).show()
                    resetUI()
                }
            }
        }
    }

    /**
     * Opens the microphone, reads PCM chunks, and hands each to [consume]. Kept on a background
     * thread; [consume] returns false to stop (e.g. a dead LAN socket).
     */
    private fun startMicAndStream(consume: (ByteArray) -> Boolean) {
        val bufferSize = AudioRecord.getMinBufferSize(sampleRate, channelConfig, audioFormat)
        audioRecord = AudioRecord(MediaRecorder.AudioSource.MIC, sampleRate, channelConfig, audioFormat, bufferSize)
        audioRecord?.startRecording()
        isRecording = true

        runOnUiThread {
            talkButton.text = "Listening..."
            talkButton.setBackgroundColor(getColor(R.color.guardian_accent))
            statusText.text = "LIVE"
            statusText.setTextColor(getColor(R.color.status_online))
            subtitleText.text = "Your voice is playing on the computer"
        }

        val buffer = ByteArray(4096)
        try {
            while (isRecording) {
                val read = audioRecord?.read(buffer, 0, buffer.size) ?: -1
                if (read > 0) {
                    if (!consume(buffer.copyOf(read))) break
                }
            }
        } finally {
            runOnUiThread { resetUI() }
        }
    }

    private fun stopTalking() {
        isRecording = false
        try {
            audioRecord?.stop()
            audioRecord?.release()
        } catch (_: Exception) {}
        audioRecord = null

        try {
            outputStream?.close()
            socket?.close()
        } catch (_: Exception) {}
        outputStream = null
        socket = null

        // If we were streaming remotely, tell the computer to end the voice stream.
        if (Prefs.activeComputer(this)?.isRemote() == true) {
            try { api.relayClient().closeMedia("voice") } catch (_: Exception) {}
        }

        resetUI()
    }

    private fun resetUI() {
        talkButton.text = "Hold to Talk"
        talkButton.setBackgroundColor(getColor(R.color.guardian_primary))
        statusText.text = "Ready"
        statusText.setTextColor(getColor(R.color.text_secondary))
        subtitleText.text = "Hold the button to speak through the computer's speakers"
    }

    override fun onDestroy() {
        super.onDestroy()
        stopTalking()
    }
}
