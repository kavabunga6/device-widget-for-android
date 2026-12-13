package dev.androidwidget.companion.protocol

import android.net.Uri

data class PairingConfig(
    val host: String,
    val port: Int,
    val fingerprint: String,
    val pairingCode: String? = null,
    val authToken: String? = null,
) {
    val socketUrl: String get() = "wss://$host:$port/companion"

    companion object {
        fun parse(value: String): PairingConfig {
            require(value.length <= 2048) { "Слишком длинная ссылка сопряжения" }
            val uri = Uri.parse(value.trim())
            require(uri.scheme == "awidget" && uri.host == "pair") { "Некорректная ссылка сопряжения" }
            val host = uri.getQueryParameter("host").orEmpty()
            val port = (uri.getQueryParameter("port") ?: "39817").toIntOrNull()
            val fingerprint = uri.getQueryParameter("fingerprint").orEmpty().lowercase()
            val code = uri.getQueryParameter("code").orEmpty()
            require(host.length in 1..253 && host.split('.').all {
                it.matches(Regex("[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?"))
            }) { "Некорректный адрес компьютера" }
            require(port != null && port in 1..65535) { "Некорректный порт компьютера" }
            require(fingerprint.matches(Regex("[0-9a-f]{64}"))) { "Некорректный fingerprint компьютера" }
            require(code.matches(Regex("[0-9]{6}"))) { "Некорректный код сопряжения" }
            return PairingConfig(host, port, fingerprint, pairingCode = code)
        }
    }
}
