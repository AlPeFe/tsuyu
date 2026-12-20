package me.alpefe.tsuyu

import android.content.Context
import org.json.JSONArray
import org.json.JSONObject

data class TsuyuCollection(val id: String, val title: String)

object TsuyuPrefs {
    private const val PREF_NAME = "tsuyu_prefs"
    private const val KEY_SERVER_URL = "server_url"
    private const val KEY_API_KEY = "api_key"
    private const val KEY_QUICK_SHARE = "quick_share"
    private const val KEY_COLLECTIONS = "collections_json"

    private fun prefs(ctx: Context) = ctx.getSharedPreferences(PREF_NAME, Context.MODE_PRIVATE)

    fun getServerUrl(ctx: Context): String =
        prefs(ctx).getString(KEY_SERVER_URL, "")?.trim()?.trimEnd('/') ?: ""

    fun getApiKey(ctx: Context): String =
        prefs(ctx).getString(KEY_API_KEY, "")?.trim() ?: ""

    fun isQuickShare(ctx: Context): Boolean =
        prefs(ctx).getBoolean(KEY_QUICK_SHARE, false)

    fun saveConnection(ctx: Context, serverUrl: String, apiKey: String, quickShare: Boolean) {
        prefs(ctx).edit()
            .putString(KEY_SERVER_URL, serverUrl.trim().trimEnd('/'))
            .putString(KEY_API_KEY, apiKey.trim())
            .putBoolean(KEY_QUICK_SHARE, quickShare)
            .apply()
    }

    fun saveCollections(ctx: Context, collections: List<TsuyuCollection>) {
        val arr = JSONArray()
        for (c in collections) {
            arr.put(JSONObject().put("id", c.id).put("title", c.title))
        }
        prefs(ctx).edit().putString(KEY_COLLECTIONS, arr.toString()).apply()
    }

    fun getCollections(ctx: Context): List<TsuyuCollection> {
        val raw = prefs(ctx).getString(KEY_COLLECTIONS, null) ?: return emptyList()
        return try {
            val arr = JSONArray(raw)
            buildList {
                for (i in 0 until arr.length()) {
                    val o = arr.optJSONObject(i) ?: continue
                    val id = o.optString("id").trim()
                    val title = o.optString("title").trim()
                    if (id.isNotEmpty() && title.isNotEmpty()) add(TsuyuCollection(id, title))
                }
            }
        } catch (_: Exception) {
            emptyList()
        }
    }
}
