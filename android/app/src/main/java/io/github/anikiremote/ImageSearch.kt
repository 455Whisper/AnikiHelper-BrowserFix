package io.github.anikiremote

import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL
import java.net.URLEncoder

/** One picture to choose from. url (web) or token (a picture a Playnite metadata source sent). */
data class ImageResult(
    val url: String?,
    val thumbUrl: String?,
    val thumbData: String? = null,
    val token: String? = null,
    val width: Int = 0,
    val height: Int = 0,
    val label: String = ""
)

data class SgdbGame(val id: Int, val name: String, val year: String)

class SearchException(message: String) : Exception(message)

/** Image searches the phone does itself: SteamGridDB and Google Images. Blocking; call off the main thread. */
object ImageSearch {
    private const val SGDB = "https://www.steamgriddb.com/api/v2"
    private const val DESKTOP_UA =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36"

    // SteamGridDB styles: covers ("grids") and backgrounds ("heroes").
    val coverStyles = listOf("alternate", "blurred", "white_logo", "material", "no_logo")
    val backgroundStyles = listOf("alternate", "blurred", "material")

    private fun get(url: String, headers: Map<String, String>): Pair<Int, String> {
        val c = URL(url).openConnection() as HttpURLConnection
        c.connectTimeout = 8000
        c.readTimeout = 15000
        headers.forEach { (k, v) -> c.setRequestProperty(k, v) }
        val code = c.responseCode
        val stream = if (code in 200..299) c.inputStream else c.errorStream
        val body = stream?.bufferedReader()?.use { it.readText() } ?: ""
        return code to body
    }

    private fun sgdb(key: String, path: String): JSONObject {
        val (code, body) = get("$SGDB$path", mapOf("Authorization" to "Bearer $key", "User-Agent" to "AnikiRemote"))
        if (code == 401 || code == 403) throw SearchException("SteamGridDB didn't accept the API key. Check it in Settings.")
        if (code !in 200..299) throw SearchException("SteamGridDB answered $code.")
        return JSONObject(body)
    }

    fun steamGridGames(key: String, term: String): List<SgdbGame> {
        val o = sgdb(key, "/search/autocomplete/" + URLEncoder.encode(term.trim(), "UTF-8").replace("+", "%20"))
        val data = o.optJSONArray("data") ?: return emptyList()
        return (0 until data.length()).mapNotNull { i ->
            val g = data.optJSONObject(i) ?: return@mapNotNull null
            val release = g.optLong("release_date", 0L)
            val year = if (release > 0) java.util.Calendar.getInstance().apply { timeInMillis = release * 1000 }.get(java.util.Calendar.YEAR).toString() else ""
            SgdbGame(g.optInt("id"), g.optString("name"), year)
        }
    }

    /** style: null = all styles. Static images only (Playnite can't show animated ones). */
    fun steamGrid(key: String, gameId: Int, background: Boolean, style: String?): List<ImageResult> {
        val styles = style ?: (if (background) backgroundStyles else coverStyles).joinToString(",")
        val path = if (background) {
            "/heroes/game/$gameId?styles=$styles&types=static&nsfw=false&humor=any"
        } else {
            "/grids/game/$gameId?dimensions=600x900,342x482,660x930&styles=$styles&types=static&nsfw=false&humor=any"
        }
        val data = sgdb(key, path).optJSONArray("data") ?: return emptyList()
        return (0 until data.length()).mapNotNull { i ->
            val g = data.optJSONObject(i) ?: return@mapNotNull null
            val url = g.optString("url").takeIf { it.isNotEmpty() } ?: return@mapNotNull null
            ImageResult(
                url = url,
                thumbUrl = g.optString("thumb").ifEmpty { url },
                width = g.optInt("width"),
                height = g.optInt("height"),
                label = g.optString("style").replace('_', ' ')
            )
        }
    }

    /**
     * Google Images, with the same kinds of filters as Playnite's "Search on Google":
     * size ("any", "large", "medium"), transparent background, and shape ("any", "tall", "wide").
     */
    fun google(query: String, size: String, transparent: Boolean, shape: String): List<ImageResult> {
        val tbs = buildList {
            when (size) {
                "large" -> add("isz:l")
                "medium" -> add("isz:m")
            }
            if (transparent) add("ic:trans")
            when (shape) {
                "tall" -> add("iar:t")
                "wide" -> add("iar:w")
                "square" -> add("iar:s")
            }
        }.joinToString(",")
        val url = "https://www.google.com/search?tbm=isch&hl=en&safe=active&q=" + URLEncoder.encode(query.trim(), "UTF-8") +
            (if (tbs.isNotEmpty()) "&tbs=" + URLEncoder.encode(tbs, "UTF-8") else "")
        val (code, html) = get(url, mapOf("User-Agent" to DESKTOP_UA, "Accept-Language" to "en-US,en;q=0.9"))
        if (code !in 200..299) throw SearchException("Google answered $code. Try again in a bit or use another tab.")

        // Google's page carries each result as ["thumb",h,w] followed by ["full image",h,w].
        val text = html.replace("\\\\u003d", "=").replace("\\\\u0026", "&").replace("\\u003d", "=").replace("\\u0026", "&")
        val pattern = Regex("\\[\"(https?://[^\"]+?)\",(\\d+),(\\d+)\\]")
        val results = ArrayList<ImageResult>()
        val seen = HashSet<String>()
        var pendingThumb: String? = null
        for (m in pattern.findAll(text)) {
            val link = m.groupValues[1]
            val h = m.groupValues[2].toIntOrNull() ?: 0
            val w = m.groupValues[3].toIntOrNull() ?: 0
            if (link.contains("gstatic.com") || link.contains("encrypted-tbn")) {
                pendingThumb = link
                continue
            }
            if (link.contains("google.com") || !seen.add(link)) continue
            results.add(ImageResult(url = link, thumbUrl = pendingThumb ?: link, width = w, height = h, label = if (w > 0) "${w}×$h" else ""))
            pendingThumb = null
            if (results.size >= 60) break
        }
        if (results.isEmpty()) throw SearchException("Google didn't send any pictures back. It sometimes blocks apps; try again later or use another tab.")
        return results
    }
}
