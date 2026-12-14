package dev.androidwidget.companion.connection

import android.annotation.SuppressLint
import android.app.KeyguardManager
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.ComponentName
import android.content.pm.ServiceInfo
import android.os.BatteryManager
import android.os.Build
import android.os.IBinder
import android.os.Handler
import android.os.Looper
import android.os.PowerManager
import android.provider.Settings
import dev.androidwidget.companion.MainActivity
import dev.androidwidget.companion.R
import dev.androidwidget.companion.notifications.NotificationRelayService
import dev.androidwidget.companion.protocol.PairingConfig
import dev.androidwidget.companion.security.SecurePairingStore
import dev.androidwidget.companion.sharing.ShareConnection
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okio.ByteString
import org.json.JSONObject
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLContext
import javax.net.ssl.TrustManager
import javax.net.ssl.X509TrustManager

internal enum class ConnectionPhase { IDLE, CONNECTING, CONNECTED, FAILED }

class CompanionConnectionService : Service() {
    private lateinit var store: SecurePairingStore
    private var client: OkHttpClient? = null
    private var socket: WebSocket? = null
    private var activeConfig: PairingConfig? = null
    private var authenticated = false
    private var destroyed = false
    private var reconnectDelay = RECONNECT_DELAY_MILLIS
    private val reconnect = Runnable {
        if (!destroyed && socket == null) activeConfig?.takeIf { it.authToken != null }?.let(::connect)
    }
    private val helloTimeout = Runnable {
        if (!destroyed && !authenticated) socket?.let {
            handleDisconnect(it, "Компьютер не ответил вовремя")
            it.cancel()
        }
    }
    private val mainHandler = Handler(Looper.getMainLooper())
    private val statusUpdate = object : Runnable {
        override fun run() {
            if (!authenticated)
                return
            sendStatus()
            mainHandler.postDelayed(this, STATUS_UPDATE_INTERVAL_MILLIS)
        }
    }

    override fun onCreate() {
        super.onCreate()
        store = SecurePairingStore(this)
        createNotificationChannel()
        promoteToForeground("Ожидаю подключение")
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val pairingUri = intent?.getStringExtra(EXTRA_PAIRING_URI)
        val config = if (pairingUri.isNullOrBlank()) store.loadAuthenticated() else runCatching {
            PairingConfig.parse(pairingUri)
        }.getOrElse {
            publishState("Ошибка ссылки: ${it.message}")
            null
        }
        if (config != null) {
            // An activity recreated during pairing must not replace its socket with a saved one.
            if (pairingUri.isNullOrBlank() && socket != null && (activeConfig?.pairingCode != null || activeConfig == config)) {
                if (authenticated) publishConnected() else publishState("Идёт подключение…", ConnectionPhase.CONNECTING)
            } else {
                reconnectDelay = RECONNECT_DELAY_MILLIS
                connect(config)
            }
        } else if (socket == null) {
            publishState("Создайте код на компьютере и вставьте ссылку")
        }
        return START_STICKY
    }

    override fun onDestroy() {
        destroyed = true
        currentState = null
        phase = ConnectionPhase.IDLE
        activeConfig = null
        authenticated = false
        CompanionBus.detach()
        ShareConnection.detach()
        mainHandler.removeCallbacksAndMessages(null)
        val closingSocket = socket
        socket = null
        closingSocket?.cancel()
        releaseClient()
        super.onDestroy()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    private fun releaseClient() {
        client?.connectionPool?.evictAll()
        client?.dispatcher?.executorService?.shutdown()
        client = null
    }

    private fun connect(config: PairingConfig) {
        if (destroyed) return
        mainHandler.removeCallbacks(reconnect)
        mainHandler.removeCallbacks(statusUpdate)
        mainHandler.removeCallbacks(helloTimeout)
        activeConfig = config
        authenticated = false
        CompanionBus.detach()
        ShareConnection.detach()
        val previous = socket
        socket = null
        previous?.cancel()
        releaseClient()
        publishState("Подключение к компьютеру…", ConnectionPhase.CONNECTING)

        runCatching { openSocket(config) }.onFailure {
            releaseClient()
            publishState("Не удалось открыть соединение. Проверьте ссылку сопряжения.")
        }
    }

    private fun openSocket(config: PairingConfig) {
        val trustManager = FingerprintTrustManager(config.fingerprint)
        val sslContext = SSLContext.getInstance("TLS").apply {
            init(null, arrayOf<TrustManager>(trustManager), SecureRandom())
        }
        client = OkHttpClient.Builder()
            .sslSocketFactory(sslContext.socketFactory, trustManager)
            .hostnameVerifier { _, _ -> true }
            .connectTimeout(12, TimeUnit.SECONDS)
            .readTimeout(0, TimeUnit.MILLISECONDS)
            .pingInterval(25, TimeUnit.SECONDS)
            .build()
        val request = Request.Builder().url(config.socketUrl).build()
        socket = client!!.newWebSocket(request, Listener(config))
        mainHandler.postDelayed(helloTimeout, 20_000L)
    }

    // OkHttp callbacks may arrive after cancel(). Check ownership on the same thread that switches sessions.
    private inline fun forCurrent(webSocket: WebSocket, crossinline action: () -> Unit) {
        mainHandler.post {
            if (!destroyed && socket === webSocket) action()
        }
    }

    private inner class Listener(private val config: PairingConfig) : WebSocketListener() {
        override fun onOpen(webSocket: WebSocket, response: Response) = forCurrent(webSocket) {
            val credential = config.pairingCode ?: config.authToken.orEmpty()
            val mode = if (config.pairingCode != null) "pair" else "auth"
            webSocket.send(buildHello(mode, credential).toString())
        }

        override fun onMessage(webSocket: WebSocket, text: String) = forCurrent(webSocket) {
            if (text.length > 64 * 1024) {
                webSocket.cancel()
                return@forCurrent
            }
            val response = runCatching { JSONObject(text) }.getOrNull()
            if (authenticated) {
                response?.let { ShareConnection.receive(this@CompanionConnectionService, it) }
                return@forCurrent
            }
            if (response == null || !response.optBoolean("accepted")) {
                reject(webSocket, if (config.pairingCode != null)
                    "Код не принят или истёк. Создайте новый код на компьютере."
                else "Сопряжение отклонено. Откройте «Новый код» в виджете.")
                return@forCurrent
            }

            if (config.pairingCode != null) {
                val token = response.optString("authToken").takeUnless { response.isNull("authToken") || it.isBlank() }
                if (token == null || runCatching { store.saveAuthenticated(config, token) }.isFailure) {
                    reject(webSocket, "Не удалось сохранить сопряжение. Создайте новый код на компьютере.")
                    return@forCurrent
                }
                activeConfig = config.copy(pairingCode = null, authToken = token)
            }
            mainHandler.removeCallbacks(helloTimeout)
            reconnectDelay = RECONNECT_DELAY_MILLIS
            authenticated = true
            CompanionBus.attach { payload -> webSocket.send(payload) }
            ShareConnection.attach(
                response.optString("computerName", "Компьютер"), config.fingerprint,
                response.optBoolean("supportsSharing", false),
            ) { payload -> webSocket.send(payload) }
            publishConnected()
            mainHandler.removeCallbacks(statusUpdate)
            mainHandler.post(statusUpdate)
        }

        override fun onMessage(webSocket: WebSocket, bytes: ByteString) = Unit

        override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
            webSocket.close(1000, "Closing")
        }

        override fun onClosed(webSocket: WebSocket, code: Int, reason: String) = forCurrent(webSocket) {
            handleDisconnect(webSocket, "Соединение закрыто")
        }

        override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) = forCurrent(webSocket) {
            handleDisconnect(webSocket, "Нет связи с компьютером")
        }
    }

    private fun reject(webSocket: WebSocket, message: String) {
        activeConfig = null
        handleDisconnect(webSocket, message)
        webSocket.cancel()
    }

    private fun handleDisconnect(disconnectedSocket: WebSocket, message: String) {
        if (destroyed || socket !== disconnectedSocket) return
        socket = null
        authenticated = false
        CompanionBus.detach()
        ShareConnection.detach()
        mainHandler.removeCallbacks(statusUpdate)
        mainHandler.removeCallbacks(helloTimeout)
        mainHandler.removeCallbacks(reconnect)
        releaseClient()
        if (activeConfig?.authToken.isNullOrBlank()) {
            publishState(if (activeConfig?.pairingCode != null)
                "$message. Проверьте подключение в виджете и запросите новый код."
            else message)
            return
        }
        publishState("$message. Повтор через ${reconnectDelay / 1000} с.")
        mainHandler.postDelayed(reconnect, reconnectDelay)
        reconnectDelay = (reconnectDelay * 2).coerceAtMost(60_000L)
    }

    private fun buildHello(mode: String, credential: String): JSONObject {
        val deviceName = runCatching { Settings.Global.getString(contentResolver, "device_name") }
            .getOrNull().orEmpty().ifBlank { Build.MODEL }
        val device = JSONObject()
            .put("installationId", store.installationId)
            .put("displayName", deviceName)
            .put("manufacturer", Build.MANUFACTURER)
            .put("model", Build.MODEL)
            .put("androidVersion", Build.VERSION.RELEASE)
            .put("apiLevel", Build.VERSION.SDK_INT)
        return JSONObject()
            .put("protocolVersion", 1)
            .put("supportsSharing", true)
            .put("mode", mode)
            .put("device", device)
            .put("credential", credential)
    }

    private fun sendStatus() {
        val batteryManager = getSystemService(BatteryManager::class.java)
        val battery = batteryManager.getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY).takeIf { it >= 0 }
        val batteryIntent = registerReceiver(null, IntentFilter(Intent.ACTION_BATTERY_CHANGED))
        val batteryStatus = batteryIntent?.getIntExtra(BatteryManager.EXTRA_STATUS, -1)
        val charging = batteryStatus == BatteryManager.BATTERY_STATUS_CHARGING ||
            batteryStatus == BatteryManager.BATTERY_STATUS_FULL
        val power = getSystemService(PowerManager::class.java)
        val keyguard = getSystemService(KeyguardManager::class.java)
        CompanionBus.send(
            JSONObject()
                .put("type", "status")
                .put("batteryPercent", battery)
                .put("isCharging", charging)
                .put("isScreenOn", power.isInteractive)
                .put("isLocked", keyguard.isDeviceLocked)
                .put("sentAtUnixMilliseconds", System.currentTimeMillis())
                .put("hasNotificationAccess", hasNotificationAccess())
                .toString(),
        )
    }

    private fun hasNotificationAccess(): Boolean {
        val component = ComponentName(this, NotificationRelayService::class.java)
        if (Build.VERSION.SDK_INT >= 27)
            return getSystemService(NotificationManager::class.java)
                .isNotificationListenerAccessGranted(component)
        val enabled = Settings.Secure.getString(contentResolver, "enabled_notification_listeners").orEmpty()
        return enabled.split(':').any { ComponentName.unflattenFromString(it) == component }
    }

    private fun publishConnected() {
        val computer = ShareConnection.peer?.computer
        publishState(if (computer == null) "Подключено" else "Подключено · $computer", ConnectionPhase.CONNECTED)
    }

    private fun publishState(message: String, state: ConnectionPhase = ConnectionPhase.FAILED) {
        phase = state
        currentState = message
        promoteToForeground(message)
        sendBroadcast(Intent(ACTION_STATE_CHANGED).setPackage(packageName).putExtra(EXTRA_STATE, message))
    }

    private fun promoteToForeground(message: String) {
        val openIntent = PendingIntent.getActivity(
            this,
            0,
            Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )
        val notification = android.app.Notification.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_companion)
            .setContentTitle(getString(R.string.app_name))
            .setContentText(message)
            .setContentIntent(openIntent)
            .setOngoing(true)
            .build()
        if (Build.VERSION.SDK_INT >= 34)
            startForeground(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_REMOTE_MESSAGING)
        else
            startForeground(NOTIFICATION_ID, notification)
    }

    private fun createNotificationChannel() {
        val channel = NotificationChannel(
            CHANNEL_ID,
            getString(R.string.connection_channel),
            NotificationManager.IMPORTANCE_LOW,
        )
        getSystemService(NotificationManager::class.java).createNotificationChannel(channel)
    }

    @SuppressLint("CustomX509TrustManager")
    private class FingerprintTrustManager(expected: String) : X509TrustManager {
        private val expectedBytes = expected.chunked(2).map { it.toInt(16).toByte() }.toByteArray()

        override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) = Unit

        override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
            val certificate = chain?.firstOrNull() ?: throw CertificateException("Сертификат отсутствует")
            val actual = MessageDigest.getInstance("SHA-256").digest(certificate.encoded)
            if (!MessageDigest.isEqual(actual, expectedBytes))
                throw CertificateException("Fingerprint компьютера не совпадает")
        }

        override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
    }

    companion object {
        internal var phase = ConnectionPhase.IDLE
            private set
        @Volatile
        var currentState: String? = null
            private set
        const val ACTION_STATE_CHANGED = "dev.androidwidget.companion.STATE_CHANGED"
        const val EXTRA_STATE = "state"
        private const val EXTRA_PAIRING_URI = "pairing_uri"
        private const val CHANNEL_ID = "companion_connection"
        private const val NOTIFICATION_ID = 4101
        private const val RECONNECT_DELAY_MILLIS = 5_000L
        private const val STATUS_UPDATE_INTERVAL_MILLIS = 15_000L

        fun startPairing(context: Context, pairingUri: String) {
            val intent = Intent(context, CompanionConnectionService::class.java)
                .putExtra(EXTRA_PAIRING_URI, pairingUri)
            context.startForegroundService(intent)
        }

        fun startSaved(context: Context) {
            context.startForegroundService(Intent(context, CompanionConnectionService::class.java))
        }
    }
}
