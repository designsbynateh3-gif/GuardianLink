package com.guardianlink.parent

import android.content.Context
import androidx.security.crypto.EncryptedSharedPreferences
import androidx.security.crypto.MasterKey
import org.json.JSONArray
import org.json.JSONObject

/**
 * GuardianLink Gold manages more than one child computer from a single phone, and can reach each
 * from any network (remote via the encrypted relay). Instead of storing a single host/token like
 * the old build, it keeps a list of paired computers plus the active one.
 *
 * Every computer is stored in EncryptedSharedPreferences (backed by the Android Keystore) because
 * each holds a control token and the E2E relay key — both are real credentials.
 */
data class Computer(
    val id: String,
    val name: String,
    val host: String,       // LAN address, e.g. 192.168.1.42 (used for same-WiFi control)
    val token: String,      // bcrypt-verified control token issued at pairing
    val relayKey: String,   // shared E2E secret for remote (relay) traffic
    val relayUrl: String,   // "" = remote not configured; else the relay server base URL
    val lanRelayUrl: String = "" // optional LAN-local relay for low-latency same-WiFi access
) {
    fun isRemote() = relayUrl.isNotBlank() || lanRelayUrl.isNotBlank()

    /**
     * The cloud relay used for remote access: the one supplied at pairing when it is actually
     * reachable from any network, otherwise the default GuardianLink relay. Some older builds
     * stored the local (LAN-only) relay URL here, which made remote access fail from mobile
     * data — this filters those out so the phone always has a usable cloud relay.
     */
    fun cloudRelayUrl(): String {
        val url = relayUrl.trim()
        return if (url.isNotEmpty() && !isLanOnlyUrl(url) && !isDeadLegacyDomain(url)) {
            url
        } else {
            DEFAULT_CLOUD_RELAY_URL
        }
    }

    /** Legacy domains that were used before the real cloud relay existed and no longer resolve. */
    private fun isDeadLegacyDomain(url: String): Boolean {
        val host = try {
            java.net.URI(if (url.contains("://")) url else "http://$url").host?.lowercase()
        } catch (_: Exception) { null } ?: return false
        return host == "relay.guardianlink.gold" || host == "guardianlink.gold"
    }

    /** Prefer LAN relay (low latency), fall back to cloud relay (any network). */
    fun bestRelayUrl(): String = lanRelayUrl.ifBlank { cloudRelayUrl() }

    fun toJson(): JSONObject = JSONObject().apply {
        put("id", id); put("name", name); put("host", host)
        put("token", token); put("relayKey", relayKey); put("relayUrl", relayUrl)
        put("lanRelayUrl", lanRelayUrl)
    }

    companion object {
        /** The central GuardianLink relay — reachable from any network. Used whenever the relay
         *  URL supplied at pairing is missing or only usable on the local network. */
        const val DEFAULT_CLOUD_RELAY_URL = "https://guardianlink-relay.designsbynateh3.workers.dev"

        /** True when [url] is only reachable from the local network (loopback, link-local, or a
         *  private IPv4 address) and therefore can never serve as the remote-access relay. */
        fun isLanOnlyUrl(url: String): Boolean {
            val u = url.trim()
            if (u.isEmpty()) return false
            val host = try {
                java.net.URI(if (u.contains("://")) u else "http://$u").host
            } catch (_: Exception) { null } ?: return false
            val h = host.lowercase().trim('[', ']')
            if (h == "localhost" || h == "127.0.0.1" || h == "::1") return true
            val parts = h.split('.')
            if (parts.size != 4) return false
            val nums = parts.mapNotNull { it.toIntOrNull() }
            if (nums.size != 4) return false
            return nums[0] == 10 ||
                (nums[0] == 172 && nums[1] in 16..31) ||
                (nums[0] == 192 && nums[1] == 168) ||
                (nums[0] == 169 && nums[1] == 254)
        }

        fun fromJson(o: JSONObject): Computer = Computer(
            id = o.optString("id", ""),
            name = o.optString("name", "Child Computer"),
            host = o.optString("host", ""),
            token = o.optString("token", ""),
            relayKey = o.optString("relayKey", ""),
            relayUrl = o.optString("relayUrl", ""),
            lanRelayUrl = o.optString("lanRelayUrl", "")
        )
    }
}

object Prefs {
    private const val FILE_NAME = "guardianlink_secure_prefs"
    private const val KEY_COMPUTERS = "computers"
    private const val KEY_ACTIVE = "active_computer_id"

    private const val KEY_PUSH_ENABLED = "push_enabled"
    // Per-computer cursor of the last alert id the push service notified for, stored as a JSON
    // object {computerId: lastAlertId}. Kept in the same encrypted prefs as everything else.
    private const val KEY_ALERT_CURSOR = "alert_cursor"

    // Legacy single-computer keys (migrated to the list on first access).
    private const val KEY_TOKEN = "auth_token"
    private const val KEY_HOST = "computer_host"
    private const val KEY_DEVICE_NAME = "computer_name"

    private fun prefs(context: Context) = EncryptedSharedPreferences.create(
        context,
        FILE_NAME,
        MasterKey.Builder(context).setKeyScheme(MasterKey.KeyScheme.AES256_GCM).build(),
        EncryptedSharedPreferences.PrefKeyEncryptionScheme.AES256_SIV,
        EncryptedSharedPreferences.PrefValueEncryptionScheme.AES256_GCM
    )

    private fun migrateLegacy(context: Context) {
        val p = prefs(context)
        val token = p.getString(KEY_TOKEN, null)
        val host = p.getString(KEY_HOST, null)
        if (!token.isNullOrEmpty() && !host.isNullOrEmpty()) {
            // NOTE: must NOT call getComputers() here — getComputers() calls migrateLegacy(), so
            // that would recurse forever. Read the raw list directly instead.
            val list = readComputers(context).toMutableList()
            list.add(
                Computer(
                    id = java.util.UUID.randomUUID().toString(),
                    name = p.getString(KEY_DEVICE_NAME, null) ?: "Child Computer",
                    host = host,
                    token = token,
                    relayKey = "",
                    relayUrl = "",
                    lanRelayUrl = ""
                )
            )
            saveComputers(context, list)
            p.edit().remove(KEY_TOKEN).remove(KEY_HOST).remove(KEY_DEVICE_NAME).apply()
        }
    }

    /** Returns true when at least one computer is paired. */
    fun isPaired(context: Context): Boolean = activeComputer(context) != null

    /** Raw list read — never calls migrateLegacy(), so it is safe to call from it. */
    private fun readComputers(context: Context): List<Computer> {
        val raw = prefs(context).getString(KEY_COMPUTERS, "[]")
        val list = mutableListOf<Computer>()
        try {
            val arr = JSONArray(raw ?: "[]")
            for (i in 0 until arr.length()) list.add(Computer.fromJson(arr.getJSONObject(i)))
        } catch (_: Exception) { }
        return list
    }

    fun getComputers(context: Context): List<Computer> {
        migrateLegacy(context)
        return readComputers(context)
    }

    fun activeComputer(context: Context): Computer? {
        val list = getComputers(context)
        if (list.isEmpty()) return null
        val activeId = prefs(context).getString(KEY_ACTIVE, null)
        return list.firstOrNull { it.id == activeId } ?: list.first()
    }

    fun setActive(context: Context, id: String) {
        prefs(context).edit().putString(KEY_ACTIVE, id).apply()
    }

    fun addComputer(context: Context, computer: Computer) {
        val list = getComputers(context).toMutableList()
        val idx = list.indexOfFirst { it.id == computer.id }
        if (idx >= 0) list[idx] = computer else list.add(computer)
        saveComputers(context, list)
        prefs(context).edit().putString(KEY_ACTIVE, computer.id).apply()
    }

    fun removeComputer(context: Context, id: String) {
        val list = getComputers(context).toMutableList()
        val idx = list.indexOfFirst { it.id == id }
        if (idx >= 0) {
            list.removeAt(idx)
            saveComputers(context, list)
            if (prefs(context).getString(KEY_ACTIVE, null) == id) {
                // Promote a remaining computer, or clear active if none left.
                prefs(context).edit().putString(KEY_ACTIVE, list.firstOrNull()?.id).apply()
            }
        }
    }

    private fun saveComputers(context: Context, list: List<Computer>) {
        val arr = JSONArray()
        list.forEach { arr.put(it.toJson()) }
        prefs(context).edit().putString(KEY_COMPUTERS, arr.toString()).apply()
    }

    // Retained for minimal call-site compatibility (screenshots activity builds image URLs).
    fun getHost(context: Context): String? = activeComputer(context)?.host
    fun getToken(context: Context): String? = activeComputer(context)?.token
    fun getDeviceName(context: Context): String? = activeComputer(context)?.name
    fun getRelayKey(context: Context): String? = activeComputer(context)?.relayKey
    fun getRelayUrl(context: Context): String? = activeComputer(context)?.relayUrl

    // ── Alert push (self-hosted notification service) ─────────────────────

    /** Push is ON by default — parents want to be alerted the moment something happens. */
    fun isPushEnabled(context: Context): Boolean =
        prefs(context).getBoolean(KEY_PUSH_ENABLED, true)

    fun setPushEnabled(context: Context, enabled: Boolean) {
        prefs(context).edit().putBoolean(KEY_PUSH_ENABLED, enabled).apply()
    }

    /** Last alert id the push service has already notified for on this computer. */
    fun getAlertCursor(context: Context, computerId: String): Long {
        val raw = prefs(context).getString(KEY_ALERT_CURSOR, "{}") ?: "{}"
        return try { JSONObject(raw).optLong(computerId, 0L) } catch (_: Exception) { 0L }
    }

    fun setAlertCursor(context: Context, computerId: String, lastId: Long) {
        val raw = prefs(context).getString(KEY_ALERT_CURSOR, "{}") ?: "{}"
        try {
            val o = JSONObject(raw)
            o.put(computerId, lastId)
            prefs(context).edit().putString(KEY_ALERT_CURSOR, o.toString()).apply()
        } catch (_: Exception) { }
    }

    fun clear(context: Context) {
        prefs(context).edit().clear().apply()
    }
}
