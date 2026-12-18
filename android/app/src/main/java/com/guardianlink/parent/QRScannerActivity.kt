package com.guardianlink.parent

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Bundle
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import androidx.camera.core.CameraSelector
import androidx.camera.core.ImageAnalysis
import androidx.camera.core.ImageProxy
import androidx.camera.core.Preview
import androidx.camera.lifecycle.ProcessCameraProvider
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat
import com.google.mlkit.vision.barcode.BarcodeScanning
import com.google.mlkit.vision.barcode.common.Barcode
import com.google.mlkit.vision.common.InputImage
import com.google.android.material.button.MaterialButton
import org.json.JSONObject
import java.util.concurrent.Executors

class QRScannerActivity : AppCompatActivity() {

    private val barcodeScanner = BarcodeScanning.getClient(
        com.google.mlkit.vision.barcode.BarcodeScannerOptions.Builder()
            .setBarcodeFormats(Barcode.FORMAT_QR_CODE)
            .build()
    )
    private val analysisExecutor = Executors.newSingleThreadExecutor()
    private var scanned = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_qr_scanner)

        findViewById<MaterialButton>(R.id.btnCancel).setOnClickListener {
            finish()
        }

        if (ContextCompat.checkSelfPermission(this, Manifest.permission.CAMERA)
            == PackageManager.PERMISSION_GRANTED
        ) {
            startCamera()
        } else {
            ActivityCompat.requestPermissions(
                this, arrayOf(Manifest.permission.CAMERA), 100
            )
        }
    }

    override fun onRequestPermissionsResult(
        requestCode: Int, permissions: Array<String>, grantResults: IntArray
    ) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode == 100 && grantResults.isNotEmpty()
            && grantResults[0] == PackageManager.PERMISSION_GRANTED
        ) {
            startCamera()
        } else {
            Toast.makeText(this, "Camera permission is required to scan QR codes", Toast.LENGTH_LONG).show()
            finish()
        }
    }

    private fun startCamera() {
        val cameraProviderFuture = ProcessCameraProvider.getInstance(this)
        cameraProviderFuture.addListener({
            try {
                val cameraProvider = cameraProviderFuture.get()

                val preview = Preview.Builder().build()
                val previewView = findViewById<androidx.camera.view.PreviewView>(R.id.previewView)
                preview.setSurfaceProvider(previewView.surfaceProvider)

                val imageAnalysis = ImageAnalysis.Builder()
                    .setBackpressureStrategy(ImageAnalysis.STRATEGY_KEEP_ONLY_LATEST)
                    .build()

                imageAnalysis.setAnalyzer(analysisExecutor) { imageProxy ->
                    processImage(imageProxy)
                }

                cameraProvider.unbindAll()
                cameraProvider.bindToLifecycle(
                    this, CameraSelector.DEFAULT_BACK_CAMERA, preview, imageAnalysis
                )
            } catch (e: Exception) {
                runOnUiThread {
                    Toast.makeText(this, "Camera error: ${e.message}", Toast.LENGTH_SHORT).show()
                    finish()
                }
            }
        }, ContextCompat.getMainExecutor(this))
    }

    private fun processImage(imageProxy: ImageProxy) {
        if (scanned) { imageProxy.close(); return }

        val mediaImage = imageProxy.image
        if (mediaImage == null) { imageProxy.close(); return }

        val image = InputImage.fromMediaImage(mediaImage, imageProxy.imageInfo.rotationDegrees)

        barcodeScanner.process(image)
            .addOnSuccessListener { barcodes ->
                for (barcode in barcodes) {
                    val value = barcode.rawValue ?: continue
                    if (!scanned) {
                        scanned = true
                        parseAndPair(value)
                        break
                    }
                }
            }
            .addOnCompleteListener {
                imageProxy.close()
            }
    }

    private fun parseAndPair(jsonStr: String) {
        try {
            val json = JSONObject(jsonStr)
            val ip = json.optString("IpAddress")
            val code = json.optString("PairingCode")
            val computerId = json.optString("ComputerId", "")
            val relayUrl = json.optString("RelayUrl", "")
            val lanRelayUrl = json.optString("LanRelayUrl", "")

            if (code.isNotEmpty() && (ip.isNotEmpty() || (computerId.isNotEmpty() && relayUrl.isNotEmpty()))) {
                val hasRemote = relayUrl.isNotEmpty()
                runOnUiThread {
                    val target = if (ip.isNotEmpty()) ip else "remote computer"
                    val msg = if (hasRemote) "Connecting to $target + setting up remote access..."
                              else "Connecting to $target..."
                    Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
                }
                val api = ApiClient.getInstance(this)
                api.pair(host = ip.ifEmpty { computerId }, code = code, computerId = computerId.ifEmpty { null }, relayUrl = relayUrl.ifEmpty { null }, lanRelayUrl = lanRelayUrl.ifEmpty { null }) { success, msg ->
                    runOnUiThread {
                        if (success) {
                            Toast.makeText(this, "Paired! Remote access ready.", Toast.LENGTH_SHORT).show()
                            startActivity(Intent(this, DashboardActivity::class.java))
                            finish()
                        } else {
                            Toast.makeText(this, msg, Toast.LENGTH_LONG).show()
                            scanned = false
                        }
                    }
                }
            } else {
                runOnUiThread {
                    Toast.makeText(this, "Invalid QR code.", Toast.LENGTH_SHORT).show()
                    finish()
                }
            }
        } catch (e: Exception) {
            runOnUiThread {
                Toast.makeText(this, "Could not read QR code.", Toast.LENGTH_SHORT).show()
                scanned = false
            }
        }
    }

    override fun onDestroy() {
        super.onDestroy()
        analysisExecutor.shutdown()
        barcodeScanner.close()
    }
}
