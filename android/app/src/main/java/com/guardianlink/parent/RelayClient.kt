package com.guardianlink.parent

import android.content.Context
import android.util.Log
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import org.json.JSONObject
import java.util.concurrent.CompletableFuture
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong

/**
 * GuardianLink Gold remote access — the phone side of the encrypted relay. This is the
 * "controller": it keeps an outbound WebSocket to the relay for the active computer and issues
 * API requests through it, mirroring the computer's local /status | /command | ... endpoints.
 *
 * Every request/response payload is AES-GCM encrypted with the computer's relay key, so the relay
 * server can only route on the computerId and can never read the data (zero-knowledge). The
 * computer still independently authorizes each request with its bcrypt-verified control token, so
 * even a compromised relay cannot issue commands — it can only shuffle ciphertext.
 */
class RelayClient(private val context: Context) {

    interface MediaListener {
        fun onMediaFrame(channel: String, bytes: ByteArray)
    }

    /** Called when the relay connection switches between LAN and cloud. */
    interface RelaySwitchListener {
        fun onRelayKindChanged(kind: String)  // "lan", "cloud", or "none"
    }

    @Volatile private var mediaListener: MediaListener? = null
    @Volatile private var switchListener: RelaySwitchListener? = null

    fun setMediaListener(listener: MediaListener?) {
        this.mediaListener = listener
    }

    fun setRelaySwitchListener(listener: RelaySwitchListener?) {
        this.switchListener = listener
    }

    data class RelayResponse(val status: Int, val body: ByteArray)

    private val http = OkHttpClient.Builder()
        .connectTimeout(8, TimeUnit.SECONDS)
        .readTimeout(45, TimeUnit.SECONDS)
        .pingInterval(20, TimeUnit.SECONDS)
        .build()

    @Volatile private var ws: WebSocket? = null
    @Volatile private var boundRelayUrl: String = ""
    @Volatile private var currentWsId: Long = 0
    private val reconnectRunning = AtomicBoolean(false)

    private val pending = ConcurrentHashMap<String, CompletableFuture<RelayResponse>>()
    private val counter = AtomicLong(0)

    private fun normalize(url: String): String {
        var u = url.trim().trimEnd('/')
        u = when {
            u.startsWith("ws://") -> u
            u.startsWith("wss://") -> u
            u.startsWith("http://") -> "ws://" + u.removePrefix("http://")
            u.startsWith("https://") -> "wss://" + u.removePrefix("https://")
            else -> "wss://$u"
        }
        return if (u.endsWith("/relay")) u else "$u/relay"
    }

    /** Opens the cloud tunnel proactively, avoiding a LAN timeout when the phone is remote. */
    fun warmConnection(computer: Computer) {
        synchronized(this) {
            val cloud = computer.cloudRelayUrl().trim()
            if (cloud.isNotEmpty()) ensureConnectedToUrl(computer, cloud)
        }
    }

    private fun reconnectCloud(computer: Computer, url: String) {
        if (!reconnectRunning.compareAndSet(false, true)) return
        Thread {
            try {
                var delay = 1000L
                repeat(8) {
                    Thread.sleep(delay)
                    synchronized(this) {
                        if (ws != null && boundRelayUrl == url) return@synchronized
                        if (computer.cloudRelayUrl().trim() != url) return@repeat
                        ensureConnectedToUrl(computer, url)
                    }
                    delay = minOf(delay * 2, 15000L)
                }
            } catch (_: InterruptedException) {
                Thread.currentThread().interrupt()
            } finally {
                reconnectRunning.set(false)
            }
        }.start()
    }

    @Synchronized
    private fun ensureConnected(computer: Computer) {
        // A WebSocket reference can remain non-null after a network loss until OkHttp invokes
        // onFailure. Check its actual state indirectly through the bound URL and connection
        // lifecycle; failed callbacks clear ws and pending requests.
        if (ws != null && boundRelayUrl.isNotEmpty()) return

        val lan = computer.lanRelayUrl.trim()
        val cloud = computer.cloudRelayUrl().trim()

        val target = when {
            // Prefer the LAN relay (low latency) unless it just failed — then use cloud.
            lan.isNotEmpty() && !wasRecentlyTried(lan) -> lan
            cloud.isNotEmpty() && !wasRecentlyTried(cloud) -> cloud
            // Both recently failed (e.g. the cloud relay is flapping): retry cloud as last resort.
            cloud.isNotEmpty() -> cloud
            else -> return
        }
        ensureConnectedToUrl(computer, target)
    }

    // Tracks the last URL that had an onFailure and when, so a failed LAN relay is skipped for
    // a while instead of being retried on every request while the phone is on mobile data.
    @Volatile private var lastFailedUrl: String = ""
    @Volatile private var lastFailedAt: Long = 0L
    @Volatile private var lastRelayKind: String = ""  // "lan", "cloud", or ""
    private val LAN_RETRY_MS = 60_000L

    private fun wasRecentlyTried(url: String): Boolean {
        return url.isNotEmpty() && url == lastFailedUrl &&
            (System.currentTimeMillis() - lastFailedAt) < LAN_RETRY_MS
    }

    private fun relayKind(url: String, computer: Computer): String = when (url) {
        computer.lanRelayUrl -> "lan"
        computer.cloudRelayUrl() -> "cloud"
        else -> "unknown"
    }

    @Synchronized
    private fun ensureConnectedToUrl(computer: Computer, targetUrl: String) {
        if (targetUrl.isEmpty()) return

        // If we're already connected to the right relay URL, don't reconnect.
        if (boundRelayUrl == targetUrl && ws != null) return

        // Do not close an existing cloud socket merely because a second warm/status call arrives;
        // that created a reconnect storm on mobile data. Reuse the socket until its callbacks
        // report a real failure.
        if (boundRelayUrl == targetUrl && ws != null) return
        ws = null
        boundRelayUrl = targetUrl

        // Tag this connection with a unique id so onFailure only nulls the current one.
        val thisWsId = ++currentWsId

        val request = Request.Builder().url(normalize(targetUrl)).build()
        ws = http.newWebSocket(request, object : WebSocketListener() {
            override fun onOpen(w: WebSocket, response: Response) {
                Log.i("GuardianLinkRelay", "Cloud relay connected")
                // Connection succeeded — clear the failure tracking so if we disconnect
                // later, ensureConnected can retry this URL (e.g. LAN relay after WiFi returns).
                lastFailedUrl = ""
                lastFailedAt = 0L

                // Detect a relay kind switch (LAN ↔ cloud) and notify the UI.
                val kind = relayKind(targetUrl, computer)
                if (kind != "unknown" && kind != lastRelayKind) {
                    lastRelayKind = kind
                    switchListener?.onRelayKindChanged(kind)
                }

                // Register as a controller targeting this computer so the relay routes to it.
                val reg = JSONObject()
                    .put("type", "controller_register")
                    .put("computerId", computer.id)
                    .toString()
                w.send(reg)
            }

            override fun onMessage(w: WebSocket, text: String) = handleMessage(text)

            override fun onClosing(w: WebSocket, code: Int, reason: String) {
                if (currentWsId == thisWsId) {
                    ws = null
                    boundRelayUrl = ""
                    lastFailedUrl = targetUrl
                    lastFailedAt = System.currentTimeMillis()
                    failPending("relay connection closing")
                    reconnectCloud(computer, computer.cloudRelayUrl().trim())
                }
                w.close(code, reason)
            }

            override fun onFailure(w: WebSocket, t: Throwable, response: Response?) {
                // Only null ws if this is still the active connection — a race with
                // ensureConnected creating a new socket could otherwise kill it.
                if (currentWsId == thisWsId) {
                    Log.e("GuardianLinkRelay", "Cloud relay failed: ${t.message ?: t.javaClass.simpleName}", t)
                    ws = null
                    boundRelayUrl = ""
                    lastFailedUrl = targetUrl
                    lastFailedAt = System.currentTimeMillis()
                    failPending("relay connection lost")
                    reconnectCloud(computer, computer.cloudRelayUrl().trim())
                }
            }
        })
    }

    private fun handleMessage(text: String) {
        try {
            val msg = JSONObject(text)
            val type = msg.optString("type")
            if (type == "media") {
                val channel = msg.optString("channel")
                val payload = msg.optString("payload")
                val computer = Prefs.activeComputer(context)
                if (computer != null && channel.isNotEmpty() && payload.isNotEmpty()) {
                    try {
                        val bytes = Crypto.decryptBytes(computer.relayKey, payload)
                        mediaListener?.onMediaFrame(channel, bytes)
                    } catch (e: Exception) { }
                }
                return
            }

            if (type != "response") return
            val id = msg.optString("requestId")
            val future = pending.remove(id) ?: return

            val err = msg.optString("error", "")
            if (err.isNotEmpty()) {
                Log.e("GuardianLinkRelay", "Relay request error: $err")
                future.completeExceptionally(RuntimeException(err))
                return
            }

            val computer = Prefs.activeComputer(context)
                ?: run { future.completeExceptionally(RuntimeException("no active computer")); return }
            val clear = Crypto.decrypt(computer.relayKey, msg.optString("payload", ""))
            val envelope = JSONObject(clear)
            future.complete(
                RelayResponse(
                    status = envelope.optInt("status", 500),
                    body = decodeBody(envelope.optString("body", ""))
                )
            )
        } catch (e: Exception) {
            // Malformed/undecryptable frame — ignore; the requesting future will time out.
        }
    }

    private fun decodeBody(b64: String): ByteArray =
        if (b64.isEmpty()) ByteArray(0)
        else android.util.Base64.decode(b64, android.util.Base64.NO_WRAP)

    // ── Cross-network media (voice/video): one-way phone -> computer through the relay ──

    /** Notifies the computer that a media stream (e.g. "voice" or "video") is starting. */
    @Synchronized
    fun openMedia(channel: String) {
        val computer = Prefs.activeComputer(context) ?: return
        try {
            ensureConnected(computer)
            ws?.send(JSONObject().apply {
                put("type", "media_open"); put("computerId", computer.id); put("channel", channel)
            }.toString())
        } catch (_: Exception) { }
    }

    /** Notifies the computer that a media stream has ended. */
    @Synchronized
    fun closeMedia(channel: String) {
        val computer = Prefs.activeComputer(context) ?: return
        try {
            ensureConnected(computer)
            ws?.send(JSONObject().apply {
                put("type", "media_close"); put("computerId", computer.id); put("channel", channel)
            }.toString())
        } catch (_: Exception) { }
    }

    /** Streams one encrypted media chunk (audio PCM / a video JPEG frame) to the computer. */
    @Synchronized
    fun sendMedia(channel: String, payload: ByteArray) {
        val computer = Prefs.activeComputer(context) ?: return
        try {
            ensureConnected(computer)
            val frame = JSONObject().apply {
                put("type", "media")
                put("computerId", computer.id)
                put("channel", channel)
                // Encrypt end-to-end so the relay (which forwards these frames) can never read the
                // audio/video — same zero-knowledge guarantee as command traffic.
                put("payload", Crypto.encryptBytes(computer.relayKey, payload))
            }
            ws?.send(frame.toString())
        } catch (_: Exception) { }
    }

    private fun failPending(reason: String) {
        pending.forEach { (_, f) -> f.completeExceptionally(RuntimeException(reason)) }
        pending.clear()
    }

    /**
     * Executes a single API request through the relay (blocking). Body is sent/received as
     * base64 inside the encrypted envelope so binary payloads (e.g. screenshots) work too.
     * Tries the LAN relay first (low latency), then falls back to the cloud relay (any network).
     * Reconnects once per URL on a stale-socket send failure.
     */
    fun execute(computer: Computer, method: String, path: String, headers: Map<String, String>, body: ByteArray?): RelayResponse {
        // Two connection attempts: the preferred relay (LAN when usable), then the cloud
        // fallback. After a failure the failed URL is remembered so the next attempt skips it.
        var lastError: Exception? = null
        for (attempt in 0 until 2) {
            try {
                return executeOnce(computer, method, path, headers, body)
            } catch (e: Exception) {
                lastError = e
                // Remember which relay just failed so the next attempt falls back
                // (e.g. LAN relay unreachable from mobile data → cloud relay).
                if (boundRelayUrl.isNotEmpty()) {
                    lastFailedUrl = boundRelayUrl
                    lastFailedAt = System.currentTimeMillis()
                }
                ws = null // force reconnect on next attempt
                boundRelayUrl = ""  // allow switching to a different relay URL
            }
        }
        throw lastError ?: RuntimeException("no relay configured")
    }

    private fun executeOnce(computer: Computer, method: String, path: String, headers: Map<String, String>, body: ByteArray?): RelayResponse {
        ensureConnected(computer)
        val socket = ws ?: throw RuntimeException("relay not connected")

        val requestId = "r" + counter.incrementAndGet() + "-" + System.nanoTime()

        val plain = JSONObject().apply {
            put("method", method)
            put("path", path)
            put("headers", JSONObject(headers))
            put("body", if (body == null || body.isEmpty()) "" else android.util.Base64.encodeToString(body, android.util.Base64.NO_WRAP))
        }

        val ciphertext = Crypto.encrypt(computer.relayKey, plain.toString())
        val frame = JSONObject().apply {
            put("type", "request")
            put("requestId", requestId)
            put("computerId", computer.id)
            put("payload", ciphertext)
        }

        val future = CompletableFuture<RelayResponse>()
        pending[requestId] = future

        val sent = socket.send(frame.toString())
        if (!sent) {
            pending.remove(requestId)
            throw RuntimeException("relay not connected")
        }

        return try {
            future.get(30, TimeUnit.SECONDS)
        } catch (e: Exception) {
            pending.remove(requestId)
            throw RuntimeException("relay request timed out", e)
        }
    }

    fun pairOverRelay(
        relayUrl: String,
        computerId: String,
        pairingCode: String,
        deviceName: String,
        callback: (success: Boolean, responseJson: JSONObject?, errorMsg: String?) -> Unit
    ) {
        val client = OkHttpClient.Builder()
            .connectTimeout(10, TimeUnit.SECONDS)
            .readTimeout(10, TimeUnit.SECONDS)
            .build()

        val request = Request.Builder().url(normalize(relayUrl)).build()
        val future = java.util.concurrent.CompletableFuture<String>()

        val tempWs = client.newWebSocket(request, object : WebSocketListener() {
            override fun onOpen(w: WebSocket, response: Response) {
                val reg = JSONObject()
                    .put("type", "controller_register")
                    .put("computerId", computerId)
                    .toString()
                w.send(reg)

                val bodyJson = JSONObject().apply {
                    put("code", pairingCode)
                    put("deviceName", deviceName)
                }
                val bodyBytes = bodyJson.toString().toByteArray(Charsets.UTF_8)
                val plain = JSONObject().apply {
                    put("method", "POST")
                    put("path", "/pair")
                    put("headers", JSONObject())
                    put("body", android.util.Base64.encodeToString(bodyBytes, android.util.Base64.NO_WRAP))
                }

                try {
                    val ciphertext = Crypto.encrypt(pairingCode, plain.toString())
                    val frame = JSONObject().apply {
                        put("type", "request")
                        put("requestId", "pair-req")
                        put("computerId", computerId)
                        put("payload", ciphertext)
                    }
                    w.send(frame.toString())
                } catch (e: Exception) {
                    future.completeExceptionally(e)
                }
            }

            override fun onMessage(w: WebSocket, text: String) {
                try {
                    val msg = JSONObject(text)
                    if (msg.optString("type") == "response" && msg.optString("requestId") == "pair-req") {
                        val err = msg.optString("error", "")
                        if (err.isNotEmpty()) {
                            future.completeExceptionally(RuntimeException(err))
                        } else {
                            future.complete(msg.optString("payload", ""))
                        }
                    }
                } catch (e: Exception) {
                    future.completeExceptionally(e)
                }
            }

            override fun onFailure(w: WebSocket, t: Throwable, response: Response?) {
                future.completeExceptionally(t)
            }
        })

        Thread {
            try {
                val payloadB64 = future.get(15, TimeUnit.SECONDS)
                tempWs.close(1000, null)

                val decrypted = Crypto.decrypt(pairingCode, payloadB64)
                val envelope = JSONObject(decrypted)
                val status = envelope.optInt("status", 500)
                val bodyB64 = envelope.optString("body", "")
                val bodyBytes = android.util.Base64.decode(bodyB64, android.util.Base64.NO_WRAP)
                val bodyStr = String(bodyBytes, Charsets.UTF_8)
                val responseJson = JSONObject(bodyStr)

                if (status in 200..299 && responseJson.has("token")) {
                    callback(true, responseJson, null)
                } else {
                    callback(false, null, responseJson.optString("error", "Pairing failed. Check the code."))
                }
            } catch (e: Exception) {
                try { tempWs.close(1000, null) } catch (_: Exception) {}
                callback(false, null, e.cause?.message ?: e.message ?: "Connection timed out or failed.")
            }
        }.start()
    }
}
