package com.guardianlink.parent

import android.content.Context
import java.io.File

/**
 * Tiny offline cache so the parent phone keeps showing the last-known data when the computer is
 * unreachable (off, on a different network, or mid-relay). JSON API responses are stored as-is
 * under stable keys; screenshot bytes are stored per filename. Everything lives in app-private
 * storage, so no permissions are needed and the data survives app restarts.
 *
 * Usage pattern in the activities: on a successful fetch, render AND cache; when the fetch fails
 * (callback receives null), fall back to the cached copy and keep the screen useful.
 */
object OfflineCache {
    private const val DIR = "offline_cache"

    // Stable keys for the JSON endpoints the screens cache.
    const val KEY_STATUS = "status"
    const val KEY_SCREENSHOTS = "screenshots"
    const val KEY_BROWSER_HISTORY = "browser_history"
    const val KEY_ACTIVITY = "activity"
    const val KEY_ALERTS = "alerts"
    const val KEY_SCREEN_TIME = "screen_time"
    const val KEY_CHAT_HISTORY = "chat_history"
    const val KEY_FILES = "files"
    const val KEY_DEVICES = "devices"
    const val KEY_DEVICE_ACCESS = "device_access"
    const val KEY_NETWORK = "network"
    const val KEY_SEARCHES = "searches"
    const val KEY_SUMMARY = "summary"
    const val KEY_LIVE_SCREEN = "live_screen"

    fun screenshotKey(filename: String) = "shot_${filename}"

    private fun dir(context: Context): File =
        File(context.filesDir, DIR).apply { if (!exists()) mkdirs() }

    fun saveJson(context: Context, key: String, json: String) {
        try { dir(context).resolve("$key.json").writeText(json) } catch (_: Exception) { }
    }

    fun loadJson(context: Context, key: String): String? =
        try {
            dir(context).resolve("$key.json").takeIf { it.exists() }?.readText()
        } catch (_: Exception) { null }

    fun saveBytes(context: Context, key: String, bytes: ByteArray) {
        try { dir(context).resolve(key).writeBytes(bytes) } catch (_: Exception) { }
    }

    fun loadBytes(context: Context, key: String): ByteArray? =
        try {
            dir(context).resolve(key).takeIf { it.exists() }?.readBytes()
        } catch (_: Exception) { null }

    /** True when a cached copy exists for the key. */
    fun has(context: Context, key: String): Boolean =
        File(context.filesDir, "$DIR/$key").exists()

    fun clear(context: Context) {
        try { dir(context).listFiles()?.forEach { it.delete() } } catch (_: Exception) { }
    }
}
