package com.guardianlink.parent

import android.content.Context
import okhttp3.Call
import okhttp3.Callback
import okhttp3.ConnectionPool
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import org.json.JSONObject
import java.io.IOException
import java.util.concurrent.TimeUnit

private val JSON = "application/json; charset=utf-8".toMediaType()

/**
 * GuardianLink Gold API client. Operates on the ACTIVE paired computer and transparently chooses a
 * transport: direct LAN HTTP (same WiFi) or the encrypted relay (any network). Keeps the same
 * callback surface the activities already use, so switching a computer or going remote is
 * invisible to the rest of the app.
 */
class ApiClient private constructor(private val appContext: Context) {

    companion object {
        @Volatile
        private var instance: ApiClient? = null

        fun getInstance(context: Context): ApiClient {
            return instance ?: synchronized(this) {
                instance ?: ApiClient(context.applicationContext).also { instance = it }
            }
        }
    }

    private val lanClient = OkHttpClient.Builder()
        .connectTimeout(4, TimeUnit.SECONDS)
        .readTimeout(8, TimeUnit.SECONDS)
        .connectionPool(ConnectionPool(2, 2, TimeUnit.MINUTES))
        .build()

    // Once the direct LAN call fails (e.g. the phone left the WiFi), skip it for a while and
    // go straight to the relay — otherwise every request burns the 4s connect timeout on an
    // unreachable LAN address before falling back, which makes mobile data feel dead.
    @Volatile private var lanHttpLastFailedAt: Long = 0L
    private val LAN_HTTP_RETRY_MS = 45_000L

    private fun shouldTryLanHttp(): Boolean =
        System.currentTimeMillis() - lanHttpLastFailedAt >= LAN_HTTP_RETRY_MS

    private val relay = RelayClient(appContext)

    /** The shared relay client, used by the voice/video activities for cross-network media. */
    fun relayClient(): RelayClient = relay

    /** Receive a callback when the relay switches between LAN and cloud. */
    fun setRelaySwitchListener(listener: RelayClient.RelaySwitchListener?) {
        relay.setRelaySwitchListener(listener)
    }

    private fun activeComputer(): Computer? = Prefs.activeComputer(appContext)

    /** LAN address of the active computer (media relays connect directly; LAN-only). */
    fun getHost(): String = Prefs.getHost(appContext) ?: "0.0.0.0"

    private fun baseUrl(host: String) = "http://$host:58743"

    private fun authHeaders(computer: Computer): Map<String, String> =
        mapOf("X-GuardianLink-Token" to computer.token)

    // ─────────────────────────────────────────────────────────────────────────
    // low-level dispatch
    // ─────────────────────────────────────────────────────────────────────────

    /** Sends an API request to a computer, delivering status + raw body bytes.
     *  Tries LAN first (fast path when on same WiFi), then falls back to the
     *  encrypted relay (any network). Transparent to callers. */
    private fun dispatch(
        computer: Computer,
        method: String,
        path: String,
        jsonBody: String?,
        onResponse: (status: Int, body: ByteArray) -> Unit,
        onFail: () -> Unit
    ) {
        // Same-WiFi fast path: direct LAN HTTP. Skipped for a while after it fails so a phone
        // on mobile data doesn't wait out the connect timeout on every single request.
        if (computer.host.isNotBlank() && shouldTryLanHttp()) {
            val builder = Request.Builder().url("${baseUrl(computer.host)}$path")
                .addHeader("X-GuardianLink-Token", computer.token)
            val req = when (method) {
                "POST", "PUT" -> {
                    val body: RequestBody =
                        (jsonBody ?: "{}").toRequestBody(JSON)
                    if (method == "POST") builder.post(body)
                    else builder.put(body)
                }
                else -> builder.get()
            }.build()

            lanClient.newCall(req).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    // LAN unreachable — remember that and fall back to the encrypted relay.
                    lanHttpLastFailedAt = System.currentTimeMillis()
                    if (computer.isRemote()) {
                        dispatchViaRelay(computer, method, path, jsonBody, onResponse, onFail)
                    } else {
                        onFail()
                    }
                }
                override fun onResponse(call: Call, response: Response) {
                    val bytes = try { response.body?.bytes() } catch (e: Exception) { null }
                    if (bytes != null) {
                        lanHttpLastFailedAt = 0L  // LAN works again — keep using the fast path
                        onResponse(response.code, bytes)
                    } else if (computer.isRemote()) {
                        // Got a broken response on LAN — try relay.
                        dispatchViaRelay(computer, method, path, jsonBody, onResponse, onFail)
                    } else {
                        onFail()
                    }
                }
            })
        } else if (computer.isRemote()) {
            // LAN unavailable or recently failed — go straight to the relay (works on mobile data).
            dispatchViaRelay(computer, method, path, jsonBody, onResponse, onFail)
        } else {
            onFail()
        }
    }

    private fun dispatchViaRelay(
        computer: Computer,
        method: String,
        path: String,
        jsonBody: String?,
        onResponse: (status: Int, body: ByteArray) -> Unit,
        onFail: () -> Unit
    ) {
        Thread {
            try {
                val body =
                    if (jsonBody == null) null else jsonBody.toByteArray(Charsets.UTF_8)
                val r = relay.execute(computer, method, path, authHeaders(computer), body)
                onResponse(r.status, r.body)
            } catch (e: Exception) {
                onFail()
            }
        }.start()
    }

    /** GET returning a JSONObject (or null -> onFail). */
    private fun getJson(path: String, callback: (JSONObject?) -> Unit) {
        val computer = activeComputer() ?: return callback(null)
        dispatch(computer, "GET", path, null,
            { _, body -> try { callback(JSONObject(String(body, Charsets.UTF_8))) } catch (e: Exception) { callback(null) } },
            { callback(null) })
    }

    /** POST /command with {action, ...} and reports success via the callback. */
    private fun command(action: String, body: JSONObject, callback: (Boolean) -> Unit) {
        val computer = activeComputer() ?: return callback(false)
        body.put("action", action)
        dispatch(computer, "POST", "/command", body.toString(),
            { status, responseBody -> callback(commandApplied(status, responseBody)) },
            { callback(false) })
    }

    /**
     * A command counts as applied only when the computer answered 2xx AND its JSON body did not
     * report a refusal.
     *
     * This is the companion half of the "Remove Website Block does nothing" bug: the computer used
     * to answer HTTP 200 for everything - including {"error":"unknown_action"} for commands an
     * older build did not implement and {"error":"unauthorized"} for a rejected token - so
     * trusting the status code alone made the app show a change that was never applied. Anything
     * it cannot positively confirm is reported as a failure instead.
     */
    private fun commandApplied(status: Int, body: ByteArray): Boolean {
        if (status !in 200..299) return false
        val json = try {
            JSONObject(String(body, Charsets.UTF_8))
        } catch (e: Exception) {
            // A 2xx we cannot parse is not proof the change was applied.
            return false
        }
        if (json.has("error") && !json.isNull("error")) return false
        return !json.has("ok") || json.optBoolean("ok", true)
    }

    // ─────────────────────────────────────────────────────────────────────────
    // pairing (supports LAN or zero-knowledge relay for remote networks)
    // ─────────────────────────────────────────────────────────────────────────

    fun pair(
        host: String,
        code: String,
        computerId: String? = null,
        relayUrl: String? = null,
        lanRelayUrl: String? = null,
        callback: (success: Boolean, message: String) -> Unit
    ) {
        val deviceName = android.os.Build.MODEL ?: "Parent Phone"

        val isLanHost = relayUrl.isNullOrEmpty() || (host.isNotEmpty() && (host.contains(".") || host.lowercase() == "localhost"))

        if (isLanHost) {
            val body = JSONObject().apply {
                put("code", code)
                put("deviceName", deviceName)
            }.toString().toRequestBody(JSON)

            val request = Request.Builder().url("${baseUrl(host)}/pair").post(body).build()

            lanClient.newCall(request).enqueue(object : Callback {
                override fun onFailure(call: Call, e: IOException) {
                    if (!relayUrl.isNullOrEmpty() && !computerId.isNullOrEmpty()) {
                        pairViaRelay(relayUrl, computerId, code, deviceName, lanRelayUrl ?: "", callback)
                    } else {
                        callback(false, "Could not reach the computer. Check the address and that both devices can see each other.")
                    }
                }

                override fun onResponse(call: Call, response: Response) {
                    try {
                        val json = JSONObject(response.body?.string() ?: "{}")
                        if (json.has("token")) {
                            // Merge: prefer the server's relayUrl, fall back to QR-provided one.
                            val serverRelayUrl = json.optString("relayUrl", "").trim()
                            val qrRelayUrl = relayUrl?.trim() ?: ""
                            val finalRelayUrl = serverRelayUrl.ifEmpty { qrRelayUrl }

                            // Merge LAN relay URL from server response (fresh) or QR code.
                            val serverLanRelayUrl = json.optString("lanRelayUrl", "").trim()
                            val qrLanRelayUrl = lanRelayUrl?.trim() ?: ""
                            val finalLanRelayUrl = serverLanRelayUrl.ifEmpty { qrLanRelayUrl }

                            val computer = Computer(
                                id = json.optString("computerId", java.util.UUID.randomUUID().toString()),
                                name = json.optString("deviceName", "Child Computer"),
                                host = host,
                                token = json.getString("token"),
                                relayKey = json.optString("relayKey", ""),
                                relayUrl = finalRelayUrl,
                                lanRelayUrl = finalLanRelayUrl
                            )
                            Prefs.addComputer(appContext, computer)
                            val remoteMsg = if (computer.isRemote()) " Remote access is ready." else ""
                            callback(true, "Paired successfully.$remoteMsg")
                        } else {
                            callback(false, json.optString("error", "Pairing failed. Check the code and try again."))
                        }
                    } catch (e: Exception) {
                        callback(false, "The computer returned an unexpected response. Make sure GuardianLink Gold is running.")
                    }
                }
            })
        } else if (!relayUrl.isNullOrEmpty() && !computerId.isNullOrEmpty()) {
            pairViaRelay(relayUrl, computerId, code, deviceName, lanRelayUrl ?: "", callback)
        } else {
            callback(false, "Invalid host address and no remote connection details available.")
        }
    }

    private fun pairViaRelay(
        relayUrl: String,
        computerId: String,
        code: String,
        deviceName: String,
        lanRelayUrl: String,
        callback: (success: Boolean, message: String) -> Unit
    ) {
        relay.pairOverRelay(relayUrl, computerId, code, deviceName) { success, json, errorMsg ->
            if (success && json != null) {
                try {
                    val serverLanRelayUrl = json.optString("lanRelayUrl", "").trim()
                    val finalLanRelayUrl = serverLanRelayUrl.ifEmpty { lanRelayUrl }

                    val computer = Computer(
                        id = json.optString("computerId", computerId),
                        name = json.optString("deviceName", "Child Computer"),
                        host = hostFromRelayUrl(relayUrl),
                        token = json.getString("token"),
                        relayKey = json.optString("relayKey", ""),
                        relayUrl = relayUrl.trim(),
                        lanRelayUrl = finalLanRelayUrl
                    )
                    Prefs.addComputer(appContext, computer)
                    callback(true, "Paired successfully via remote relay. Remote access is ready.")
                } catch (e: Exception) {
                    callback(false, "Failed to parse pairing response from relay.")
                }
            } else {
                callback(false, errorMsg ?: "Pairing over relay failed. Check the code.")
            }
        }
    }

    private fun hostFromRelayUrl(url: String): String {
        return try {
            val u = java.net.URI(url)
            u.host ?: "0.0.0.0"
        } catch (_: Exception) {
            "0.0.0.0"
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // public API used by the activities
    // ─────────────────────────────────────────────────────────────────────────

    /**
     * Fetches alerts newer than [sinceId] for a SPECIFIC computer (the push service polls every
     * paired computer, not just the active one). Uses the same dispatch as everything else, so it
     * transparently works over LAN or the encrypted relay.
     */
    fun getAlertsSince(computer: Computer, sinceId: Long, callback: (JSONObject?) -> Unit) {
        dispatch(computer, "GET", "/alerts?since_id=$sinceId", null,
            { _, body -> try { callback(JSONObject(String(body, Charsets.UTF_8))) } catch (e: Exception) { callback(null) } },
            { callback(null) })
    }

    fun getStatus(callback: (JSONObject?) -> Unit) = getJson("/status", callback)
    fun getActivity(callback: (JSONObject?) -> Unit) = getJson("/activity", callback)
    fun getRules(callback: (JSONObject?) -> Unit) = getJson("/rules", callback)
    fun getProcesses(callback: (JSONObject?) -> Unit) = getJson("/processes", callback)
    fun getScreenshots(callback: (JSONObject?) -> Unit) = getJson("/screenshots", callback)
    fun getAlerts(callback: (JSONObject?) -> Unit) = getJson("/alerts", callback)
    fun getScreenTime(callback: (JSONObject?) -> Unit) = getJson("/screen_time", callback)
    fun getBrowserHistory(callback: (JSONObject?) -> Unit) = getJson("/browser_history", callback)
    fun getChatHistory(callback: (JSONObject?) -> Unit) = getJson("/chat_history", callback)
    fun getFiles(callback: (JSONObject?) -> Unit) = getJson("/files", callback)
    fun getDevices(callback: (JSONObject?) -> Unit) = getJson("/devices", callback)
    fun getDeviceAccess(callback: (JSONObject?) -> Unit) = getJson("/device_access", callback)
    fun getNetwork(callback: (JSONObject?) -> Unit) = getJson("/network", callback)
    fun getSearches(callback: (JSONObject?) -> Unit) = getJson("/searches", callback)
    fun getSummary(callback: (JSONObject?) -> Unit) = getJson("/summary", callback)
    fun getSummaryWithDays(days: Int, callback: (JSONObject?) -> Unit) =
        getJson(if (days > 0) "/summary?days=$days" else "/summary", callback)
    fun getAccessRequests(callback: (JSONObject?) -> Unit) = getJson("/access_requests", callback)
    fun getAccessRequestHistory(callback: (JSONObject?) -> Unit) = getJson("/access_requests?all=1", callback)
    fun getRelayStatus(callback: (JSONObject?) -> Unit) = getJson("/relay_status", callback)

    fun captureScreenshot(callback: (Boolean) -> Unit) = command("capture_screenshot", JSONObject(), callback)
    fun setScreenshotInterval(minutes: Int, callback: (Boolean) -> Unit) =
        command("set_screenshot_interval", JSONObject().put("minutes", minutes), callback)
    fun setScreenshotEnabled(enabled: Boolean, callback: (Boolean) -> Unit) =
        command("set_screenshot_enabled", JSONObject().put("enabled", enabled), callback)
    fun allowInstall(minutes: Int, callback: (Boolean) -> Unit) =
        command("allow_install", JSONObject().put("minutes", minutes), callback)
    fun blockYouTube(callback: (Boolean) -> Unit) = command("block_youtube", JSONObject(), callback)
    fun unblockYouTube(callback: (Boolean) -> Unit) = command("unblock_youtube", JSONObject(), callback)
    fun setActivityScreenshotsEnabled(enabled: Boolean, callback: (Boolean) -> Unit) =
        command("set_activity_screenshot_enabled", JSONObject().put("enabled", enabled), callback)
    fun blockSite(domain: String, callback: (Boolean) -> Unit) =
        command("block_site", JSONObject().put("domain", domain), callback)
    fun unblockSite(domain: String, callback: (Boolean) -> Unit) =
        command("unblock_site", JSONObject().put("domain", domain), callback)
    fun killProcess(pid: Int, callback: (Boolean) -> Unit) =
        command("kill_process", JSONObject().put("pid", pid), callback)

    /** Sets daily/weekly screen-time limits in minutes (0 = no limit). */
    fun setScreenTimeLimits(dailyMinutes: Int, weeklyMinutes: Int, callback: (Boolean) -> Unit) =
        command("set_limits", JSONObject().put("dailyMinutes", dailyMinutes).put("weeklyMinutes", weeklyMinutes), callback)

    /** Kills the process AND permanently blocks the app so it can't be opened again. */
    fun killAndBlock(pid: Int, callback: (Boolean) -> Unit) =
        command("kill_and_block", JSONObject().put("pid", pid), callback)

    /** Toggles the permanent AlwaysBlocked flag for a process name (with .exe). */
    fun setAppBlocked(processName: String, blocked: Boolean, callback: (Boolean) -> Unit) =
        command("set_app_blocked", JSONObject().put("processName", processName).put("blocked", blocked), callback)

    /** Approve/deny a child's access request; approving grants a 30-min pass (default). */
    fun respondAccessRequest(id: Int, approve: Boolean, minutes: Int = 30, callback: (Boolean) -> Unit) =
        command("respond_access_request",
            JSONObject().put("id", id).put("approve", approve).put("minutes", minutes), callback)

    /** Grants a bedtime pass directly (lifts the bedtime lock for [minutes]). */
    fun grantBedtimePass(minutes: Int = 30, callback: (Boolean) -> Unit) =
        command("grant_bedtime_pass", JSONObject().put("minutes", minutes), callback)

    /** Revokes an active bedtime pass (re-locks immediately if bedtime is active). */
    fun revokeBedtimePass(callback: (Boolean) -> Unit) =
        command("revoke_bedtime_pass", JSONObject(), callback)

    /** Toggles game-chat keystroke capture (Minecraft logs always captured; this gates the hook). */
    fun setChatCapture(enabled: Boolean, callback: (Boolean) -> Unit) =
        command("set_chat_capture", JSONObject().put("enabled", enabled), callback)

    fun sendCommand(action: String, extra: Map<String, Any> = emptyMap(), callback: (Boolean) -> Unit) {
        val body = JSONObject().apply { extra.forEach { (k, v) -> put(k, v) } }
        command(action, body, callback)
    }

    fun sendCommand(action: String, body: JSONObject, callback: (Boolean) -> Unit) =
        command(action, body, callback)

    /** Fetches a screenshot's JPEG bytes (works over LAN and relay). */
    fun getScreenshotBytes(filename: String, callback: (ByteArray?) -> Unit) {
        val computer = activeComputer() ?: return callback(null)
        dispatch(computer, "GET", "/screenshot/${filename}", null,
            { status, body -> callback(if (status == 200) body else null) },
            { callback(null) })
    }

    /** Fetches a fresh JPEG frame of the computer's screen (live view; works over LAN and relay). */
    fun getLiveScreen(callback: (ByteArray?) -> Unit) {
        val computer = activeComputer() ?: return callback(null)
        dispatch(computer, "GET", "/live_screen", null,
            { status, body -> callback(if (status == 200) body else null) },
            { callback(null) })
    }

    /** Reports the media relay ports; these remain LAN-only (see README note on voice/video). */
    fun getVoicePort(callback: (Int) -> Unit) = getPort("/voice_port", callback)
    fun getVideoPort(callback: (Int) -> Unit) = getPort("/video_port", callback)

    private fun getPort(path: String, callback: (Int) -> Unit) {
        val computer = activeComputer() ?: return callback(0)
        // Media relays are LAN-only; if remote, report 0 so the activity shows it's unavailable.
        if (computer.isRemote()) { callback(0); return }
        getJson(path) { json -> callback(json?.optInt("port", 0) ?: 0) }
    }
}
