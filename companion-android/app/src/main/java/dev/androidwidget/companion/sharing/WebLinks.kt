package dev.androidwidget.companion.sharing

import okhttp3.HttpUrl.Companion.toHttpUrlOrNull

internal data class WebLink(val start: Int, val end: Int, val url: String)

// Only add spans to addresses actually present in the message. Keep punctuation and the
// original text outside the target, including parentheses that wrap a Markdown link.
internal object WebLinks {
    private const val HOST = """(?:[\p{L}\p{N}-]{1,63}\.){1,15}[\p{L}]{2,63}"""
    private val candidate = Regex(
        """(?i)(?<![\p{L}\p{N}_@./\\+\-])(?:https?://|(?<!:)$HOST(?=[:/?#.,;!()\[\]{}\s\p{Z}<>«»"'“”]|$))""" +
            """[^\s\p{Z}\p{Cc}<>"'«»“”]*""",
    )
    private val closers = mapOf(')' to '(', ']' to '[', '}' to '{')

    fun isAddress(text: String): Boolean {
        val value = text.trim()
        if (!value.startsWith("https://", true) && !value.startsWith("http://", true) &&
            !value.startsWith("www.", true)) return false
        val link = find(value).singleOrNull() ?: return false
        return link.start == 0 && link.end == value.length
    }

    fun find(text: String): List<WebLink> = candidate.findAll(text).mapNotNull { match ->
        val raw = match.value
        var end = raw.length
        val excess = closers.mapValues { (right, left) ->
            raw.count { it == right } - raw.count { it == left }
        }.toMutableMap()
        while (end > 0) {
            val last = raw[end - 1]
            val count = excess[last] ?: 0
            if (count > 0) excess[last] = count - 1
            else if (last !in ".,;:!?…") break
            end--
        }
        val value = raw.take(end)
        val hasScheme = value.startsWith("http://", true) || value.startsWith("https://", true)
        val address = if (hasScheme) value else "https://$value"
        if (address.any { it == '\\' || it.category == CharCategory.FORMAT }) return@mapNotNull null
        val authority = address.substringAfter("://").takeWhile { it !in "/?#" }
        if (authority.isBlank() || '@' in authority || '%' in authority) return@mapNotNull null
        val url = address.toHttpUrlOrNull() ?: return@mapNotNull null
        if (url.username.isNotEmpty() || url.password.isNotEmpty()) return@mapNotNull null
        WebLink(match.range.first, match.range.first + end, url.toString())
    }.toList()
}
