package dev.androidwidget.companion.sharing

import android.app.Activity
import android.content.ContentResolver
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.CancellationSignal
import android.os.Process
import android.provider.OpenableColumns
import org.json.JSONArray
import org.json.JSONObject

internal class InvalidShare(val explanation: String) : Exception()

internal class SharedFile(val uri: Uri, val name: String, val size: Long?)

internal class SharePayload(val text: String?, val files: List<SharedFile>) {
    val totalSize = if (files.isEmpty() || files.any { it.size == null }) null else files.sumOf { it.size!! }

    fun offer(id: String): String {
        val message = JSONObject().put("type", "shareOffer").put("id", id)
        if (text != null) return message.put("text", text).toString()
        val entries = JSONArray()
        for (file in files) entries.put(JSONObject().put("name", file.name).put("size", file.size))
        return message.put("files", entries).toString()
    }

    companion object {
        const val MAX_TEXT = 8192
        const val MAX_BYTES = 2L * 1024 * 1024 * 1024
        const val MAX_FILES = 20

        fun callerGrants(activity: Activity): (Uri) -> Boolean {
            if (Build.VERSION.SDK_INT < 35) return { true }
            val caller = activity.caller
            return { uri ->
                caller?.checkContentUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION) ==
                    PackageManager.PERMISSION_GRANTED
            }
        }

        // A browser may place the link and a thumbnail in separate ClipData items. Only read
        // literal text and web URIs. coerceToText() could open an unrelated content provider.
        private fun sharedText(intent: Intent): String? {
            fun web(uri: Uri?) = uri?.takeIf {
                it.scheme.equals("https", true) || it.scheme.equals("http", true)
            }?.toString()
            web(intent.data)?.let { return it }
            val clip = intent.clipData ?: return null
            if (clip.itemCount > MAX_FILES) throw InvalidShare("Слишком много объектов. Выберите ссылку отдельно.")
            var text: String? = null
            for (index in 0 until clip.itemCount) {
                val item = clip.getItemAt(index)
                val value = web(item.uri) ?: item.text?.toString()?.takeIf { it.isNotBlank() } ?: continue
                if (text != null && text != value) throw InvalidShare("Выберите одну ссылку или один фрагмент текста.")
                text = value
            }
            return text
        }

        // Parse only explicitly shared values. Never resolve a raw path, URI embedded in text,
        // nested intent or network URL as a file, and never broaden a temporary permission.
        @Suppress("DEPRECATION")
        fun read(
            activity: Activity,
            intent: Intent,
            callerGrants: (Uri) -> Boolean,
            signal: CancellationSignal,
        ): SharePayload {
            signal.throwIfCanceled()
            val multiple = when (intent.action) {
                Intent.ACTION_SEND -> false
                Intent.ACTION_SEND_MULTIPLE -> true
                else -> throw InvalidShare("Воспользуйтесь меню «Поделиться».")
            }
            val clip = intent.clipData
            // Browsers often attach a content:// thumbnail to a text/plain share. Do not query
            // that provider or prefer a leftover stream over the text the user just selected.
            val hasStream = intent.hasExtra(Intent.EXTRA_STREAM)
            val textMime = intent.type?.startsWith("text/", ignoreCase = true) == true
            val explicit = if (multiple) null else
                intent.getCharSequenceExtra(Intent.EXTRA_TEXT)?.toString()?.takeIf { it.isNotBlank() }
            val shared = when {
                multiple && !hasStream -> {
                    val parts = intent.getCharSequenceArrayListExtra(Intent.EXTRA_TEXT).orEmpty()
                    if (parts.sumOf { it.length.toLong() + 1 } > MAX_TEXT + 1)
                        throw InvalidShare("Можно отправить до 8192 символов.")
                    parts.joinToString("\n").ifBlank { null }
                }
                multiple -> null
                explicit != null -> explicit
                else -> sharedText(intent)
            }
            // With a real stream, a file name or caption is not a request to send a URL.
            // A standalone URL may come with a preview image even when the MIME type is generic.
            if (shared != null && (textMime || !hasStream || shared.length <= MAX_TEXT && WebLinks.isAddress(shared))) {
                if (shared.length > MAX_TEXT) throw InvalidShare("Можно отправить до 8192 символов.")
                return SharePayload(shared, emptyList())
            }
            if (textMime && !hasStream) throw InvalidShare("Выберите текст или ссылку заново.")

            val clipUris = mutableListOf<Uri>()
            if (clip != null) {
                if (clip.itemCount > MAX_FILES) throw InvalidShare("Можно отправить до 20 файлов сразу.")
                for (i in 0 until clip.itemCount) clip.getItemAt(i).uri?.let(clipUris::add)
            }
            val uris = if (multiple) {
                if (Build.VERSION.SDK_INT >= 33)
                    intent.getParcelableArrayListExtra(Intent.EXTRA_STREAM, Uri::class.java).orEmpty()
                else intent.getParcelableArrayListExtra<Uri>(Intent.EXTRA_STREAM).orEmpty()
            } else {
                val stream = if (Build.VERSION.SDK_INT >= 33)
                    intent.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java)
                else intent.getParcelableExtra<Uri>(Intent.EXTRA_STREAM)
                listOfNotNull(stream)
            }.ifEmpty {
                if (hasStream) throw InvalidShare("Не удалось прочитать список файлов.")
                clipUris
            }
            if (uris.isEmpty()) throw InvalidShare("Выберите текст, ссылку или файлы.")
            if (uris.size > MAX_FILES || (!multiple && uris.size != 1))
                throw InvalidShare("Выберите от 1 до 20 файлов.")
            val permission = Intent.FLAG_GRANT_READ_URI_PERMISSION
            require(intent.flags and permission != 0)
            val resolver = activity.contentResolver
            var total = 0L
            val files = uris.mapIndexed { index, uri ->
                signal.throwIfCanceled()
                require(uri.scheme == ContentResolver.SCHEME_CONTENT && !uri.authority.isNullOrBlank())
                require(uri in clipUris && uri.authority?.contains('@') == false)
                require(activity.checkUriPermission(uri, Process.myPid(), Process.myUid(), permission) == PackageManager.PERMISSION_GRANTED)
                require(callerGrants(uri))
                val columns = arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE)
                var name: String? = null
                var size: Long? = null
                resolver.query(uri, columns, null, null, null, signal)?.use { cursor ->
                    if (cursor.moveToFirst()) {
                        val nameColumn = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                        val sizeColumn = cursor.getColumnIndex(OpenableColumns.SIZE)
                        if (nameColumn >= 0) name = cursor.getString(nameColumn)
                        if (sizeColumn >= 0 && !cursor.isNull(sizeColumn))
                            size = cursor.getLong(sizeColumn).takeIf { it >= 0 }
                    }
                }
                if ((size ?: 0) > MAX_BYTES - total) throw InvalidShare("Общий размер файлов превышает 2 ГиБ.")
                total += size ?: 0
                val original = name.orEmpty()
                if (original.length > 255) throw InvalidShare("Сократите имя файла и повторите отправку.")
                val safe = original.map { character ->
                    if (character.isISOControl() || character.category == CharCategory.FORMAT ||
                        character in "<>:\"/\\|?*") '_' else character
                }.joinToString("").trim(' ', '.').ifBlank { "Android-" + (index + 1) }
                SharedFile(uri, safe, size)
            }
            return SharePayload(null, files)
        }
    }
}
