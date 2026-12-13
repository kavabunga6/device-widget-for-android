package dev.androidwidget.companion

import android.Manifest
import android.app.Activity
import android.app.AlertDialog
import android.app.NotificationManager
import android.content.BroadcastReceiver
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.graphics.Color
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.WindowInsets
import android.view.ViewGroup
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import dev.androidwidget.companion.connection.CompanionConnectionService
import dev.androidwidget.companion.protocol.PairingConfig
import dev.androidwidget.companion.security.SecurePairingStore

class MainActivity : Activity() {
    private lateinit var pairingInput: EditText
    private lateinit var statusText: TextView
    private lateinit var notificationAccessText: TextView
    private lateinit var store: SecurePairingStore
    private var pairingConfirmation: AlertDialog? = null

    private val stateReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            statusText.text = intent?.getStringExtra(CompanionConnectionService.EXTRA_STATE).orEmpty()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        store = SecurePairingStore(this)
        val content = createContent()
        setContentView(content)
        configureSafeAreas(content)
        val pairingRequested = savedInstanceState == null && handlePairingIntent(intent)
        if (pairingConfirmation == null) requestNotificationPermission()
        if (!pairingRequested && savedInstanceState == null && store.loadAuthenticated() != null) {
            statusText.text = "Найдено сохранённое сопряжение"
            reconnect()
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        if (!handlePairingIntent(intent) && store.loadAuthenticated() != null) reconnect()
    }

    override fun onDestroy() {
        pairingConfirmation?.dismiss()
        pairingConfirmation = null
        super.onDestroy()
    }

    override fun onResume() {
        super.onResume()
        notificationAccessText.text = if (hasNotificationAccess())
            "Доступ к уведомлениям включён"
        else
            "Доступ к уведомлениям выключен"
    }

    override fun onStart() {
        super.onStart()
        val filter = IntentFilter(CompanionConnectionService.ACTION_STATE_CHANGED)
        if (Build.VERSION.SDK_INT >= 33)
            registerReceiver(stateReceiver, filter, RECEIVER_NOT_EXPORTED)
        else
            @Suppress("UnspecifiedRegisterReceiverFlag") registerReceiver(stateReceiver, filter)
        CompanionConnectionService.currentState?.let { statusText.text = it }
    }

    override fun onStop() {
        unregisterReceiver(stateReceiver)
        super.onStop()
    }

    private fun createContent(): ScrollView {
        val content = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(24), dp(28), dp(24), dp(28))
            setBackgroundColor(Color.rgb(32, 33, 36))
        }
        content.addView(text("Device Widget Companion", 26f, Color.WHITE, true))
        content.addView(text(
            "Локальная защищённая связь с Windows, macOS и Linux",
            14f,
            Color.rgb(197, 199, 206),
        ).withTopMargin(6))

        content.addView(text("Сопряжение", 18f, Color.WHITE, true).withTopMargin(30))
        content.addView(text(
            "Откройте «Компаньон» в виджете на компьютере. Ссылка придёт автоматически. Если этого не произошло, вставьте её сюда.",
            13f,
            Color.rgb(197, 199, 206),
        ).withTopMargin(6))
        pairingInput = EditText(this).apply {
            hint = "awidget://pair?host=…"
            setHintTextColor(Color.rgb(120, 124, 134))
            setTextColor(Color.WHITE)
            setBackgroundColor(Color.rgb(43, 45, 49))
            isSaveEnabled = false
            minLines = 2
            maxLines = 4
            setPadding(dp(14), dp(12), dp(14), dp(12))
        }
        content.addView(pairingInput.withTopMargin(12))

        content.addView(button("Подключить по ссылке") { connect(pairingInput.text.toString()) }.withTopMargin(12))
        if (store.loadAuthenticated() != null)
            content.addView(button("Восстановить связь") { reconnect() }.withTopMargin(8))

        statusText = text("Ожидаю ссылку сопряжения", 14f, Color.rgb(179, 167, 255))
        statusText.accessibilityLiveRegion = android.view.View.ACCESSIBILITY_LIVE_REGION_POLITE
        content.addView(statusText.withTopMargin(12))

        content.addView(text("Уведомления", 18f, Color.WHITE, true).withTopMargin(30))
        notificationAccessText = text("Проверяю доступ…", 13f, Color.rgb(197, 199, 206))
        content.addView(notificationAccessText.withTopMargin(7))
        content.addView(button("Открыть доступ к уведомлениям") {
                runCatching { startActivity(Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS)) }
        }.withTopMargin(10))

        content.addView(button("Лицензии и сторонние компоненты") {
            showOpenSourceLicenses()
        }.withTopMargin(10))

        content.addView(text(
            "Приложение не запрашивает READ_SMS, журнал звонков или контакты. На компьютер передаются только уведомления, доступ к которым вы явно разрешили.",
            12f,
            Color.rgb(150, 154, 164),
        ).withTopMargin(28))
        content.addView(text(
            "Версия ${BuildConfig.VERSION_NAME} (${BuildConfig.VERSION_CODE})",
            11f,
            Color.rgb(120, 124, 134),
        ).withTopMargin(18))

        return ScrollView(this).apply {
            isFillViewport = true
            setBackgroundColor(Color.rgb(32, 33, 36))
            addView(content, ViewGroup.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT))
        }
    }

    @Suppress("DEPRECATION")
    private fun configureSafeAreas(root: ScrollView) {
        if (Build.VERSION.SDK_INT < 30) {
            root.fitsSystemWindows = true
            return
        }
        window.setDecorFitsSystemWindows(false)
        root.setOnApplyWindowInsetsListener { view, insets ->
            val safe = insets.getInsets(
                WindowInsets.Type.systemBars() or WindowInsets.Type.displayCutout(),
            )
            val gestures = insets.getInsets(WindowInsets.Type.systemGestures())
            val keyboard = insets.getInsets(WindowInsets.Type.ime())
            view.setPadding(
                maxOf(safe.left, gestures.left),
                safe.top,
                maxOf(safe.right, gestures.right),
                maxOf(safe.bottom, keyboard.bottom),
            )
            insets
        }
        root.requestApplyInsets()
    }

    private fun reconnect() {
        runCatching { CompanionConnectionService.startSaved(this) }
            .onFailure { statusText.text = "Не удалось запустить службу. Откройте компаньон ещё раз." }
    }

    private fun connect(value: String) {
        runCatching {
            PairingConfig.parse(value)
            statusText.text = "Подключаюсь к компьютеру…"
            CompanionConnectionService.startPairing(this, value)
            pairingInput.text.clear()
        }.onFailure { statusText.text = it.message ?: "Не удалось открыть ссылку" }
    }

    private fun handlePairingIntent(intent: Intent?): Boolean {
        val pairingUri = intent?.data?.toString().orEmpty()
        if (pairingUri.isBlank()) return false
        intent?.data = null
        val config = runCatching { PairingConfig.parse(pairingUri) }.getOrElse {
            statusText.text = it.message ?: "Не удалось открыть ссылку"
            return true
        }

        // An ordinary VIEW intent can come from any browser or app. Only the protected
        // alias used by the desktop may automatically start a loopback pairing.
        if (intent?.component?.className == "$packageName.AdbPairingActivity" && config.host == "127.0.0.1") {
            pairingConfirmation?.dismiss()
            connect(pairingUri)
            return true
        }
        if (pairingConfirmation != null) return true
        val code = config.pairingCode.orEmpty().chunked(3).joinToString(" ")
        pairingConfirmation = AlertDialog.Builder(this)
            .setTitle("Подключить компьютер?")
            .setMessage(
                "Сверьте код $code с кодом в виджете на компьютере.\n\n" +
                    "Адрес ${config.host}:${config.port}\n\n" +
                    "После подключения компьютер сможет получать уведомления, если вы разрешили к ним доступ. " +
                    "Если вы не начинали сопряжение, нажмите «Отмена».",
            )
            .setNegativeButton("Отмена", null)
            .setPositiveButton("Код совпадает") { _, _ ->
                connect(pairingUri)
                requestNotificationPermission()
            }
            .setOnDismissListener { pairingConfirmation = null }
            .show()
        return true
    }

    private fun requestNotificationPermission() {
        if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) !=
            android.content.pm.PackageManager.PERMISSION_GRANTED
        ) requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), 100)
    }

    private fun hasNotificationAccess(): Boolean {
        val component = ComponentName(
            this,
            dev.androidwidget.companion.notifications.NotificationRelayService::class.java,
        )
        if (Build.VERSION.SDK_INT >= 27)
            return getSystemService(NotificationManager::class.java)
                .isNotificationListenerAccessGranted(component)
        val enabled = Settings.Secure.getString(contentResolver, "enabled_notification_listeners").orEmpty()
        return enabled.split(':').any { ComponentName.unflattenFromString(it) == component }
    }

    private fun showOpenSourceLicenses() {
        val notice = resources.openRawResource(R.raw.third_party_notices)
            .bufferedReader(Charsets.UTF_8)
            .use { it.readText() }
        AlertDialog.Builder(this)
            .setTitle("Лицензии")
            .setMessage(notice)
            .setPositiveButton("Готово", null)
            .show()
    }

    private fun text(value: String, size: Float, color: Int, bold: Boolean = false) = TextView(this).apply {
        text = value
        textSize = size
        setTextColor(color)
        if (bold) setTypeface(typeface, android.graphics.Typeface.BOLD)
    }

    private fun button(label: String, action: () -> Unit) = Button(this).apply {
        text = label
        isAllCaps = false
        minHeight = dp(48)
        setPadding(dp(14), dp(10), dp(14), dp(10))
        setOnClickListener { action() }
    }

    private fun <T : android.view.View> T.withTopMargin(value: Int): T = apply {
        layoutParams = LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            ViewGroup.LayoutParams.WRAP_CONTENT,
        ).also { it.topMargin = dp(value) }
    }

    private fun dp(value: Int): Int = (value * resources.displayMetrics.density).toInt()
}
