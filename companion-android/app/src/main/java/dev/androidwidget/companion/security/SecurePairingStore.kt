package dev.androidwidget.companion.security

import android.content.Context
import dev.androidwidget.companion.protocol.PairingConfig
import java.util.UUID

class SecurePairingStore(context: Context) {
    private val cipher = KeystoreCipher("android_widget_companion_auth")
    private val preferences = context.getSharedPreferences("companion_pairing", Context.MODE_PRIVATE)

    val hasPairing: Boolean get() = preferences.contains("token") && preferences.contains("host") &&
        preferences.contains("fingerprint")

    val installationId: String
        get() = preferences.getString("installation_id", null) ?: UUID.randomUUID().toString().also {
            preferences.edit().putString("installation_id", it).apply()
        }

    fun saveAuthenticated(config: PairingConfig, token: String) {
        val encrypted = cipher.encrypt(token)
        preferences.edit()
            .putString("host", config.host)
            .putInt("port", config.port)
            .putString("fingerprint", config.fingerprint)
            .putString("token", encrypted)
            .apply()
    }

    fun loadAuthenticated(): PairingConfig? {
        val host = preferences.getString("host", null) ?: return null
        val fingerprint = preferences.getString("fingerprint", null) ?: return null
        val encrypted = preferences.getString("token", null) ?: return null
        return runCatching {
            PairingConfig(host, preferences.getInt("port", 39817), fingerprint, authToken = cipher.decrypt(encrypted))
        }.getOrNull()
    }

    fun clear() = preferences.edit().remove("host").remove("port").remove("fingerprint").remove("token").apply()
}
