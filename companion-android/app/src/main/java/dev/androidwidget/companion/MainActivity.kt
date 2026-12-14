package dev.androidwidget.companion

import android.Manifest
import android.app.AlertDialog
import android.app.NotificationManager
import android.content.BroadcastReceiver
import android.content.ClipData
import android.content.ComponentName
import android.content.ContentResolver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.View
import android.widget.Toast
import dev.androidwidget.companion.connection.CompanionConnectionService
import dev.androidwidget.companion.connection.ConnectionPhase
import dev.androidwidget.companion.notifications.NotificationRelayService
import dev.androidwidget.companion.protocol.PairingConfig
import dev.androidwidget.companion.security.SecurePairingStore
import dev.androidwidget.companion.sharing.InboxActivity
import dev.androidwidget.companion.sharing.ShareActivity
import dev.androidwidget.companion.sharing.ShareConnection
import dev.androidwidget.companion.sharing.SharePayload
import dev.androidwidget.companion.ui.Dialogs
import dev.androidwidget.companion.ui.HomeScreen

class MainActivity : CompanionActivity() {
    private lateinit var screen: HomeScreen
    private val store by lazy { SecurePairingStore(this) }
    private val dialogs by lazy { Dialogs(this) }
    private var dialog: AlertDialog? = null
    private var localError: String? = null
    private val connectionChanged: () -> Unit = { render() }
    private val stateReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            localError = null
            render()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        screen = HomeScreen(
            this, ::settings,
            onInbox = { startActivity(Intent(this, InboxActivity::class.java)) },
            onFiles = ::pickFiles, onPair = ::pairManually, onRetry = ::reconnect,
            onNotifications = { openSettings(Intent(Settings.ACTION_NOTIFICATION_LISTENER_SETTINGS)) },
        )
        showPage(screen.root)
        if (savedInstanceState == null && !handlePairingIntent(intent) && store.hasPairing) reconnect()
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        if (!handlePairingIntent(intent) && store.hasPairing) reconnect()
    }

    override fun onResume() {
        super.onResume()
        render()
    }

    override fun onStart() {
        super.onStart()
        val filter = IntentFilter(CompanionConnectionService.ACTION_STATE_CHANGED)
        if (Build.VERSION.SDK_INT >= 33)
            registerReceiver(stateReceiver, filter, RECEIVER_NOT_EXPORTED)
        else
            @Suppress("UnspecifiedRegisterReceiverFlag") registerReceiver(stateReceiver, filter)
        ShareConnection.observe(connectionChanged)
    }

    override fun onStop() {
        ShareConnection.stop(connectionChanged)
        unregisterReceiver(stateReceiver)
        super.onStop()
    }

    override fun onDestroy() {
        closeDialog()
        super.onDestroy()
    }

    private fun render() {
        val phase = if (localError != null) ConnectionPhase.FAILED else CompanionConnectionService.phase
        screen.render(
            phase, ShareConnection.peer?.computer, store.hasPairing,
            localError ?: CompanionConnectionService.currentState, hasNotificationAccess(),
        )
    }

    private fun closeDialog() {
        dialog?.dismiss()
        dialog = null
    }

    private fun show(content: View, secure: Boolean = false) {
        closeDialog()
        dialog = modal(content, secure).apply {
            setOnDismissListener { if (dialog === it) dialog = null }
        }
    }

    private fun settings() = show(dialogs.options(
        "${BuildConfig.VERSION_NAME} (${BuildConfig.VERSION_CODE})", store.hasPairing,
        ShareConnection.peer?.fingerprint, getSystemService(NotificationManager::class.java).areNotificationsEnabled(),
        ::closeDialog, ::pairManually, ::notificationSettings, ::showOpenSourceLicenses,
    ))

    private fun pairManually() = show(dialogs.pairing(::closeDialog, ::connect), secure = true)

    private fun reconnect() {
        if (ShareConnection.peer != null) return
        localError = null
        runCatching { CompanionConnectionService.startSaved(this) }
            .onFailure { errorMessage("Не удалось запустить службу. Откройте компаньон ещё раз.") }
    }

    private fun connect(value: String) {
        closeDialog()
        localError = null
        runCatching {
            PairingConfig.parse(value)
            CompanionConnectionService.startPairing(this, value)
            requestNotificationPermission()
        }.onFailure { errorMessage("Не удалось подключиться. Проверьте ссылку из виджета.") }
    }

    private fun errorMessage(message: String) {
        if (ShareConnection.peer != null) toast(message)
        localError = message
        render()
    }

    private fun handlePairingIntent(intent: Intent?): Boolean {
        val pairingUri = intent?.data?.toString().orEmpty()
        if (pairingUri.isBlank()) return false
        intent?.data = null
        val config = runCatching { PairingConfig.parse(pairingUri) }.getOrElse {
            errorMessage(it.message ?: "Не удалось открыть ссылку")
            return true
        }
        // Only the protected alias may start loopback pairing without an explicit confirmation.
        if (intent?.component?.className == "$packageName.AdbPairingActivity" && config.host == "127.0.0.1") {
            connect(pairingUri)
            return true
        }
        show(dialogs.confirm(config, ::closeDialog) { connect(pairingUri) }, secure = true)
        return true
    }

    @Suppress("DEPRECATION")
    private fun pickFiles() {
        val picker = Intent(Intent.ACTION_OPEN_DOCUMENT)
            .addCategory(Intent.CATEGORY_OPENABLE)
            .setType("*/*")
            .putExtra(Intent.EXTRA_ALLOW_MULTIPLE, true)
        runCatching { startActivityForResult(picker, PICK_FILES) }
            .onFailure { toast("Не удалось открыть выбор файлов.") }
    }

    @Deprecated("Platform activity result callback")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode != PICK_FILES || resultCode != RESULT_OK || data == null) return
        runCatching {
            val clip = data.clipData
            val count = clip?.itemCount ?: 1
            if (count !in 1..SharePayload.MAX_FILES) {
                toast("Выберите от 1 до ${SharePayload.MAX_FILES} файлов.")
                return
            }
            val files = ArrayList<Uri>()
            for (index in 0 until count) {
                val uri = requireNotNull(if (clip != null) clip.getItemAt(index).uri else data.data)
                require(uri.scheme == ContentResolver.SCHEME_CONTENT)
                files.add(uri)
            }
            // Only the selected URI grants are forwarded. Never persist them or forward nested intents.
            val share = Intent(this, ShareActivity::class.java).apply {
                action = Intent.ACTION_SEND_MULTIPLE
                type = "*/*"
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                putParcelableArrayListExtra(Intent.EXTRA_STREAM, files)
                clipData = ClipData.newRawUri("Файлы", files.first()).apply {
                    files.drop(1).forEach { addItem(ClipData.Item(it)) }
                }
            }
            startActivity(share)
        }.onFailure { toast("Не удалось прочитать выбранные файлы.") }
    }

    private fun notificationSettings() {
        closeDialog()
        openSettings(Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS).putExtra(Settings.EXTRA_APP_PACKAGE, packageName))
    }

    private fun requestNotificationPermission() {
        if (Build.VERSION.SDK_INT < 33 || checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) ==
            PackageManager.PERMISSION_GRANTED) return
        requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), 100)
    }

    private fun hasNotificationAccess(): Boolean {
        val component = ComponentName(this, NotificationRelayService::class.java)
        if (Build.VERSION.SDK_INT >= 27)
            return getSystemService(NotificationManager::class.java).isNotificationListenerAccessGranted(component)
        val enabled = Settings.Secure.getString(contentResolver, "enabled_notification_listeners").orEmpty()
        return enabled.split(':').any { ComponentName.unflattenFromString(it) == component }
    }

    private fun openSettings(intent: Intent) {
        runCatching { startActivity(intent) }.onFailure { toast("Не удалось открыть настройки Android.") }
    }

    private fun showOpenSourceLicenses() {
        val entries = listOf(
            "Лицензия проекта" to R.raw.project_license,
            "Сторонние компоненты" to R.raw.third_party_notices,
            "Исходный код" to R.raw.source_offer,
            "Apache 2.0" to R.raw.apache_2_0,
            "LGPL 2.1" to R.raw.lgpl_2_1,
            "MIT" to R.raw.mit_components,
            "SDL · zlib" to R.raw.sdl_zlib,
            "dav1d · BSD" to R.raw.dav1d_bsd_2_clause,
        )
        show(dialogs.licenses(entries.map { it.first }, ::closeDialog) { index ->
            val (title, resource) = entries[index]
            val content = resources.openRawResource(resource).bufferedReader(Charsets.UTF_8).use { it.readText() }
            show(dialogs.document(title, content, ::showOpenSourceLicenses))
        })
    }

    private fun toast(value: String) = Toast.makeText(this, value, Toast.LENGTH_SHORT).show()

    private companion object {
        const val PICK_FILES = 101
    }
}
