package me.alpefe.tsuyu

import android.util.Base64
import org.json.JSONObject
import java.io.BufferedReader
import java.io.InputStreamReader
import java.net.HttpURLConnection
import java.net.URI
import java.net.URL

data class HealthInfo(
    val ok: Boolean,
    val storageMode: String,
    val repo: String,
    val authRequired: Boolean,
    val encoderConfigured: Boolean,
)

data class StateSummary(
    val collections: List<TsuyuCollection>,
    val itemCount: Int,
)

data class UploadedAttachment(
    val url: String,
    val filename: String,
    val isImage: Boolean,
)

data class ParsedShareText(
    val url: String,
    val remainder: String,
    val platform: String,
)

object TsuyuApi {
    private val URL_REGEX = Regex("""https?://[^\s<>"]+""", RegexOption.IGNORE_CASE)

    fun extractUrlAndRemainder(rawText: String?): ParsedShareText {
        val text = (rawText ?: "").trim()
        if (text.isEmpty()) return ParsedShareText("", "", "NOTA")
        val match = URL_REGEX.find(text)
        if (match == null) {
            return ParsedShareText("", text, "NOTA")
        }
        val cleanUrl = match.value.trimEnd('.', ',', ')', ']', ';', '!', '?')
        val remainder = text.replace(match.value, "").replace(Regex("""\s+"""), " ").trim()
        return ParsedShareText(cleanUrl, remainder, detectPlatform(cleanUrl))
    }

    fun detectPlatform(url: String): String {
        val host = try {
            URI(url).host?.lowercase()?.removePrefix("www.") ?: ""
        } catch (_: Exception) {
            ""
        }
        return when {
            host == "tiktok.com" || host.endsWith(".tiktok.com") -> "TIKTOK"
            host == "instagram.com" || host.endsWith(".instagram.com") || host == "instagr.am" -> "INSTAGRAM"
            host == "youtube.com" || host.endsWith(".youtube.com") || host == "youtu.be" -> "YOUTUBE"
            host == "x.com" || host == "twitter.com" || host.endsWith(".twitter.com") || host == "t.co" -> "X"
            host == "reddit.com" || host.endsWith(".reddit.com") || host == "redd.it" -> "REDDIT"
            host == "github.com" || host.endsWith(".github.com") -> "GITHUB"
            host.isNotEmpty() -> "WEB"
            else -> "NOTA"
        }
    }

    fun checkHealth(serverUrl: String, apiKey: String): HealthInfo {
        val json = requestJson(serverUrl, "/api/health", "GET", apiKey, null)
        return HealthInfo(
            ok = json.optBoolean("ok", true),
            storageMode = json.optString("storageMode", ""),
            repo = json.optString("repo", ""),
            authRequired = json.optBoolean("authRequired", false),
            encoderConfigured = json.optBoolean("encoderConfigured", false),
        )
    }

    fun fetchState(serverUrl: String, apiKey: String): StateSummary {
        val json = requestJson(serverUrl, "/api/state", "GET", apiKey, null)
        val cols = buildList {
            val arr = json.optJSONArray("collections")
            if (arr != null) {
                for (i in 0 until arr.length()) {
                    val o = arr.optJSONObject(i) ?: continue
                    val id = o.optString("id").trim()
                    val title = o.optString("title").trim()
                    if (id.isNotEmpty() && title.isNotEmpty()) add(TsuyuCollection(id, title))
                }
            }
        }
        val items = json.optJSONArray("items")?.length() ?: 0
        return StateSummary(cols, items)
    }

    fun uploadAttachment(
        serverUrl: String,
        apiKey: String,
        bytes: ByteArray,
        filename: String,
        mimeType: String,
    ): UploadedAttachment {
        val maxBytes = 8 * 1024 * 1024
        if (bytes.isEmpty()) throw IllegalArgumentException("Archivo vacío")
        if (bytes.size > maxBytes) throw IllegalArgumentException("El archivo supera el límite de 8 MB")

        val b64 = Base64.encodeToString(bytes, Base64.NO_WRAP)
        val body = JSONObject()
            .put("dataBase64", b64)
            .put("filename", filename)
            .put("contentType", mimeType)

        val res = requestJson(serverUrl, "/api/attachments", "POST", apiKey, body)
        return UploadedAttachment(
            url = res.getString("url"),
            filename = res.optString("filename", filename),
            isImage = res.optBoolean("isImage", mimeType.startsWith("image/")),
        )
    }

    fun saveBookmark(
        serverUrl: String,
        apiKey: String,
        url: String,
        title: String,
        note: String,
        collectionId: String?,
        favorite: Boolean,
        type: String? = null,
    ): JSONObject {
        val hasUrl = url.isNotBlank()
        val body = JSONObject()
            .put("url", url.trim())
            .put("title", title.trim())
            .put("note", note.trim())
            .put("favorite", favorite)
            .put("autoOrganize", collectionId.isNullOrBlank())
            .put("fetchMetadata", hasUrl)
            .put("saveSnapshot", hasUrl)
            .put("captureThumbnail", hasUrl)
            .put("async", true)

        if (!collectionId.isNullOrBlank()) {
            body.put("collectionId", collectionId)
        }
        if (!type.isNullOrBlank()) {
            body.put("type", type)
        } else if (!hasUrl) {
            body.put("type", "note")
        }

        return requestJson(serverUrl, "/api/bookmarks", "POST", apiKey, body)
    }

    /**
     * Enforces HTTPS for all public internet hosts while still allowing HTTP on local LAN/loopback
     * (localhost, 127.0.0.1, ::1, *.local, *.lan, and RFC1918 private IPs).
     */
    fun validateServerUrl(serverUrl: String) {
        val uri = try {
            URI(serverUrl.trim())
        } catch (_: Exception) {
            throw IllegalArgumentException("URL de servidor inválida")
        }
        val scheme = uri.scheme?.lowercase() ?: ""
        val host = uri.host?.lowercase() ?: ""
        if (scheme != "https" && scheme != "http") {
            throw IllegalArgumentException("La URL debe empezar por https:// o http://")
        }
        if (host.isEmpty()) throw IllegalArgumentException("Falta el host del servidor")
        if (scheme == "http" && !isPrivateOrLocalHost(host)) {
            throw IllegalArgumentException("Usa https:// para servidores fuera de tu red local (http:// solo está permitido en LAN/localhost).")
        }
    }

    private fun isPrivateOrLocalHost(host: String): Boolean {
        if (host == "localhost" || host == "127.0.0.1" || host == "::1" || host == "10.0.2.2") return true
        if (host.endsWith(".local") || host.endsWith(".lan") || host.endsWith(".internal")) return true
        val parts = host.split('.')
        if (parts.size == 4) {
            val nums = parts.map { it.toIntOrNull() }
            if (nums.all { it != null && it in 0..255 }) {
                val a = nums[0]!!
                val b = nums[1]!!
                if (a == 10 || a == 127) return true
                if (a == 192 && b == 168) return true
                if (a == 172 && b in 16..31) return true
            }
        }
        return false
    }

    private fun requestJson(
        serverUrl: String,
        path: String,
        method: String,
        apiKey: String,
        body: JSONObject?,
    ): JSONObject {
        val base = serverUrl.trim().trimEnd('/')
        if (base.isEmpty()) throw IllegalStateException("Servidor no configurado")
        validateServerUrl(base)

        val conn = (URL("$base$path").openConnection() as HttpURLConnection).apply {
            requestMethod = method
            connectTimeout = 12_000
            readTimeout = 20_000
            useCaches = false
            setRequestProperty("Accept", "application/json")
            if (apiKey.isNotBlank()) {
                setRequestProperty("Authorization", "Bearer ${apiKey.trim()}")
            }
            if (body != null) {
                doOutput = true
                setRequestProperty("Content-Type", "application/json; charset=utf-8")
            }
        }

        try {
            if (body != null) {
                conn.outputStream.use { os ->
                    os.write(body.toString().toByteArray(Charsets.UTF_8))
                }
            }
            val code = conn.responseCode
            val stream = if (code in 200..299) conn.inputStream else conn.errorStream
            val text = if (stream != null) {
                BufferedReader(InputStreamReader(stream, Charsets.UTF_8)).use { it.readText() }
            } else {
                ""
            }
            if (code !in 200..299) {
                val errMsg = try {
                    JSONObject(text).optString("error").ifBlank { "HTTP $code" }
                } catch (_: Exception) {
                    text.ifBlank { "HTTP $code" }
                }
                throw RuntimeException(errMsg)
            }
            return if (text.isBlank()) JSONObject() else JSONObject(text)
        } finally {
            conn.disconnect()
        }
    }
}
