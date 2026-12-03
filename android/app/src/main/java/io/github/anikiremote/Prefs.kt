package io.github.anikiremote

import android.content.Context
import android.content.SharedPreferences
import android.os.Build

/** The paired PC and a few settings. */
object Prefs {
    const val DEFAULT_PORT = 47321

    private fun sp(context: Context): SharedPreferences =
        context.applicationContext.getSharedPreferences("aniki_remote", Context.MODE_PRIVATE)

    fun host(context: Context): String? = sp(context).getString("host", null)
    fun port(context: Context): Int = sp(context).getInt("port", DEFAULT_PORT)
    fun token(context: Context): String? = sp(context).getString("token", null)
    fun pcName(context: Context): String = sp(context).getString("pcName", null) ?: "PC"
    fun mac(context: Context): String? = sp(context).getString("mac", null)
    fun lastWidgetStatus(context: Context): String? = sp(context).getString("widgetStatus", null)
    fun touchpadSpeed(context: Context): Float = sp(context).getFloat("touchpadSpeed", 1.0f)

    fun liveWidget(context: Context): Boolean = sp(context).getBoolean("liveWidget", true)
    fun setLiveWidget(context: Context, on: Boolean) = sp(context).edit().putBoolean("liveWidget", on).apply()
    fun widgetContext(context: Context): String = sp(context).getString("ctx", null) ?: "hub"
    fun widgetLabel(context: Context): String = sp(context).getString("ctxLabel", null) ?: ""
    fun saveContext(context: Context, c: String, label: String) {
        sp(context).edit().putString("ctx", c).putString("ctxLabel", label).apply()
    }
    fun askedNotifications(context: Context): Boolean = sp(context).getBoolean("askedNotif", false)
    fun setAskedNotifications(context: Context) = sp(context).edit().putBoolean("askedNotif", true).apply()

    fun sgdbKey(context: Context): String = sp(context).getString("sgdbKey", null) ?: ""
    fun setSgdbKey(context: Context, key: String) = sp(context).edit().putString("sgdbKey", key.trim()).apply()

    fun isPaired(context: Context): Boolean = host(context) != null && token(context) != null

    fun savePairing(context: Context, host: String, port: Int, token: String, pcName: String?, mac: String?) {
        val e = sp(context).edit()
            .putString("host", host)
            .putInt("port", port)
            .putString("token", token)
            .putString("pcName", pcName ?: "PC")
        if (!mac.isNullOrBlank()) e.putString("mac", mac)
        e.apply()
    }

    fun saveInfo(context: Context, pcName: String?, mac: String?) {
        val e = sp(context).edit()
        if (!pcName.isNullOrBlank()) e.putString("pcName", pcName)
        if (!mac.isNullOrBlank()) e.putString("mac", mac)
        e.apply()
    }

    fun saveWidgetStatus(context: Context, json: String) {
        sp(context).edit().putString("widgetStatus", json).apply()
    }

    fun setTouchpadSpeed(context: Context, value: Float) {
        sp(context).edit().putFloat("touchpadSpeed", value).apply()
    }

    fun forget(context: Context) {
        sp(context).edit()
            .remove("host").remove("token").remove("pcName").remove("widgetStatus")
            .apply()
    }

    val deviceName: String
        get() {
            val maker = Build.MANUFACTURER?.replaceFirstChar { it.uppercase() } ?: ""
            val model = Build.MODEL ?: "phone"
            return if (model.startsWith(maker, ignoreCase = true)) model else "$maker $model".trim()
        }
}
