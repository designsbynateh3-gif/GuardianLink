package com.guardianlink.parent

import android.Manifest
import android.content.pm.PackageManager
import android.graphics.ImageFormat
import android.graphics.Rect
import android.graphics.YuvImage
import android.media.Image
import android.os.Bundle
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import androidx.camera.core.CameraSelector
import androidx.camera.core.ImageAnalysis
import androidx.camera.lifecycle.ProcessCameraProvider
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat
import java.io.ByteArrayOutputStream
import java.io.DataOutputStream
import java.net.Socket
import java.util.concurrent.Executors

class VideoCallActivity : AppCompatActivity() {

    private lateinit var statusOverlay: TextView
    private var socket: Socket? = null
    private var out: DataOutputStream? = null
    private var inputStream: java.io.DataInputStream? = null
    private val analysisExecutor = Executors.newSingleThreadExecutor()
    private val networkExecutor = Executors.newSingleThreadExecutor()
    @Volatile private var running: Boolean = false
    @Volatile private var remote: Boolean = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_video_call)

        statusOverlay = findViewById(R.id.statusOverlay)
        findViewById<android.widget.ImageButton>(R.id.btnEndCall).setOnClickListener {
            running = false
            finish()
        }

        if (ContextCompat.checkSelfPermission(this, Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) {
            startCamera()
        } else {
            ActivityCompat.requestPermissions(this, arrayOf(Manifest.permission.CAMERA), 200)
        }

        connectToRelay()
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode == 200 && grantResults.isNotEmpty() && grantResults[0] == PackageManager.PERMISSION_GRANTED) {
            startCamera()
        } else {
            Toast.makeText(this, "Camera permission required for video call", Toast.LENGTH_LONG).show()
            finish()
        }
    }

    private fun startCamera() {
        val cameraProviderFuture = ProcessCameraProvider.getInstance(this)
        cameraProviderFuture.addListener({
            try {
                val cameraProvider = cameraProviderFuture.get()
                val preview = androidx.camera.core.Preview.Builder().build()
                val previewView = findViewById<androidx.camera.view.PreviewView>(R.id.localPreview)
                preview.setSurfaceProvider(previewView.surfaceProvider)

                val imageAnalysis = ImageAnalysis.Builder()
                    .setBackpressureStrategy(ImageAnalysis.STRATEGY_KEEP_ONLY_LATEST)
                    .setTargetResolution(android.util.Size(640, 480))
                    .build()

                imageAnalysis.setAnalyzer(analysisExecutor) { imageProxy ->
                    if (running) {
                        try {
                            // Encode the frame as JPEG. The Windows side displays frames with
                            // Image.FromStream, which needs an encoded image (JPEG/PNG) — sending
                            // raw YUV plane bytes made the call show a black box.
                            val image = imageProxy.image ?: run { imageProxy.close(); return@setAnalyzer }
                            val width = imageProxy.width
                            val height = imageProxy.height
                            val nv21 = yuv420ToNv21(image)
                            imageProxy.close()
                            val buffer = ByteArrayOutputStream()
                            val yuv = YuvImage(nv21, ImageFormat.NV21, width, height, null)
                            yuv.compressToJpeg(Rect(0, 0, width, height), 55, buffer)
                            val bytes = buffer.toByteArray()

                            if (remote) {
                                // Cross-network: send the frame through the encrypted relay.
                                ApiClient.getInstance(this).relayClient().sendMedia("video", bytes)
                            } else {
                                val stream = out ?: return@setAnalyzer
                                synchronized(stream) {
                                    // Windows VideoRelay reads a big-endian length prefix.
                                    stream.writeInt(bytes.size)
                                    stream.write(bytes)
                                    stream.flush()
                                }
                            }
                        } catch (e: Exception) {
                            imageProxy.close()
                            onConnectionLost()
                        }
                    } else {
                        imageProxy.close()
                    }
                }

                cameraProvider.unbindAll()
                cameraProvider.bindToLifecycle(this, CameraSelector.DEFAULT_FRONT_CAMERA, preview, imageAnalysis)
            } catch (e: Exception) {
                runOnUiThread { Toast.makeText(this, "Camera error: ${e.message}", Toast.LENGTH_SHORT).show() }
            }
        }, ContextCompat.getMainExecutor(this))
    }

    private fun renderRemoteFrame(bytes: ByteArray) {
        try {
            val bmp = android.graphics.BitmapFactory.decodeByteArray(bytes, 0, bytes.size)
            if (bmp != null) {
                runOnUiThread {
                    findViewById<android.widget.ImageView>(R.id.remoteVideo).setImageBitmap(bmp)
                }
            }
        } catch (_: Exception) {}
    }

    private fun connectToRelay() {
        val api = ApiClient.getInstance(this)
        val computer = Prefs.activeComputer(this)
        remote = computer?.isRemote() == true

        if (remote) {
            api.relayClient().setMediaListener(object : RelayClient.MediaListener {
                override fun onMediaFrame(channel: String, bytes: ByteArray) {
                    if (channel == "video") {
                        renderRemoteFrame(bytes)
                    }
                }
            })

            // Cross-network video: stream frames through the encrypted relay.
            networkExecutor.execute {
                try {
                    api.relayClient().openMedia("video")
                    running = true
                    runOnUiThread {
                        statusOverlay.text = "Connected — your camera is showing on the computer"
                        statusOverlay.setBackgroundColor(0xAA00B377.toInt())
                    }
                } catch (e: Exception) {
                    runOnUiThread {
                        Toast.makeText(this, "Could not connect: ${e.message}", Toast.LENGTH_SHORT).show()
                        finish()
                    }
                }
            }
            return
        }

        api.getVideoPort { port ->
            if (port <= 0) {
                runOnUiThread { Toast.makeText(this, "Video relay unavailable", Toast.LENGTH_SHORT).show(); finish() }
                return@getVideoPort
            }
            val host = Prefs.getHost(this@VideoCallActivity) ?: return@getVideoPort
            networkExecutor.execute {
                try {
                    socket = Socket(host, port)
                    out = DataOutputStream(socket!!.getOutputStream())
                    running = true
                    runOnUiThread {
                        statusOverlay.text = "Connected — your camera is showing on the computer"
                        statusOverlay.setBackgroundColor(0xAA00B377.toInt())
                    }

                    // Start background thread to read incoming webcam frames from TCP connection
                    inputStream = java.io.DataInputStream(socket!!.getInputStream())
                    networkExecutor.execute {
                        try {
                            while (running) {
                                val length = inputStream?.readInt() ?: break
                                if (length <= 0 || length > 10 * 1024 * 1024) break
                                val bytes = ByteArray(length)
                                inputStream?.readFully(bytes)
                                renderRemoteFrame(bytes)
                            }
                        } catch (e: Exception) {
                            onConnectionLost()
                        }
                    }
                } catch (e: Exception) {
                    runOnUiThread {
                        Toast.makeText(this, "Could not connect: ${e.message}", Toast.LENGTH_SHORT).show()
                        finish()
                    }
                }
            }
        }
    }

    private fun onConnectionLost() {
        if (!running) return
        running = false
        runOnUiThread {
            Toast.makeText(this, "Connection lost", Toast.LENGTH_SHORT).show()
            statusOverlay.text = "Connection lost"
            statusOverlay.setBackgroundColor(0xAAFF6B6B.toInt())
        }
    }

    /**
     * Converts a CameraX YUV_420_888 image (planar Y/U/V) into the NV21 byte layout that
     * [YuvImage] can encode to JPEG: a full Y plane followed by interleaved V/U chroma.
     */
    private fun yuv420ToNv21(image: Image): ByteArray {
        val planes = image.planes
        val yPlane = planes[0]
        val uPlane = planes[1]
        val vPlane = planes[2]

        val width = image.width
        val height = image.height

        val yBuffer = yPlane.buffer
        val uBuffer = uPlane.buffer
        val vBuffer = vPlane.buffer

        val yRowStride = yPlane.rowStride
        val uRowStride = uPlane.rowStride
        val vRowStride = vPlane.rowStride
        val uPixelStride = uPlane.pixelStride
        val vPixelStride = vPlane.pixelStride

        val nv21 = ByteArray(width * height * 3 / 2)

        // Copy the Y plane, honoring row padding between rows.
        var yPos = 0
        for (row in 0 until height) {
            yBuffer.position(row * yRowStride)
            yBuffer.get(nv21, yPos, width)
            yPos += width
        }

        // Interleave V and U for each 2x2 chroma block.
        var uvPos = width * height
        val chromaRows = height / 2
        val chromaCols = width / 2
        for (row in 0 until chromaRows) {
            uBuffer.position(row * uRowStride)
            vBuffer.position(row * vRowStride)
            for (col in 0 until chromaCols) {
                val u = uBuffer.get(col * uPixelStride)
                val v = vBuffer.get(col * vPixelStride)
                nv21[uvPos++] = v
                nv21[uvPos++] = u
            }
        }
        return nv21
    }

    override fun onDestroy() {
        super.onDestroy()
        running = false
        if (remote) {
            try { ApiClient.getInstance(this).relayClient().setMediaListener(null) } catch (_: Exception) {}
            try { ApiClient.getInstance(this).relayClient().closeMedia("video") } catch (_: Exception) {}
        }
        try { inputStream?.close() } catch (_: Exception) {}
        try { socket?.close() } catch (_: Exception) {}
        analysisExecutor.shutdownNow()
        networkExecutor.shutdownNow()
    }
}
