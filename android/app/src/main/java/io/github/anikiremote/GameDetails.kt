package io.github.anikiremote

import org.json.JSONArray
import org.json.JSONObject

/** A game's page: stats and info from Playnite. */
data class GameDetails(
    val id: String,
    val name: String,
    val description: String,
    val installed: Boolean,
    val favorite: Boolean,
    val playtimeSeconds: Long,
    val playCount: Long,
    val lastPlayed: Long,
    val added: Long,
    val release: String,
    val completion: String,
    val source: String,
    val installDir: String,
    val platforms: List<String>,
    val genres: List<String>,
    val developers: List<String>,
    val publishers: List<String>,
    val series: List<String>,
    val criticScore: Int,
    val communityScore: Int,
    val userScore: Int,
    val coverStamp: String,
    val bgStamp: String
) {
    companion object {
        private fun list(a: JSONArray?): List<String> =
            if (a == null) emptyList() else (0 until a.length()).map { a.optString(it) }.filter { it.isNotEmpty() }

        fun parse(o: JSONObject) = GameDetails(
            id = o.optString("id"),
            name = o.optString("name"),
            description = o.optString("description"),
            installed = o.optBoolean("installed"),
            favorite = o.optBoolean("fav"),
            playtimeSeconds = o.optLong("playtime"),
            playCount = o.optLong("playCount"),
            lastPlayed = o.optLong("last"),
            added = o.optLong("added"),
            release = o.optString("release"),
            completion = o.optString("completion"),
            source = o.optString("source"),
            installDir = o.optString("installDir"),
            platforms = list(o.optJSONArray("platforms")),
            genres = list(o.optJSONArray("genres")),
            developers = list(o.optJSONArray("developers")),
            publishers = list(o.optJSONArray("publishers")),
            series = list(o.optJSONArray("series")),
            criticScore = o.optInt("critic", -1),
            communityScore = o.optInt("community", -1),
            userScore = o.optInt("user", -1),
            coverStamp = o.optString("cs"),
            bgStamp = o.optString("bs")
        )
    }
}

/** "12 h 30 min", "45 min", "Never". */
fun formatPlaytime(seconds: Long): String {
    if (seconds <= 0) return "Not played"
    val hours = seconds / 3600
    val minutes = (seconds % 3600) / 60
    return when {
        hours > 0 && minutes > 0 -> "$hours h $minutes min"
        hours > 0 -> "$hours h"
        minutes > 0 -> "$minutes min"
        else -> "< 1 min"
    }
}

/** "Today", "Yesterday", "5 days ago", or a date. */
fun formatWhen(epochMs: Long): String {
    if (epochMs <= 0) return "Never"
    val days = ((System.currentTimeMillis() - epochMs) / 86_400_000L).toInt()
    return when {
        days <= 0 -> "Today"
        days == 1 -> "Yesterday"
        days < 30 -> "$days days ago"
        else -> java.text.DateFormat.getDateInstance(java.text.DateFormat.MEDIUM).format(java.util.Date(epochMs))
    }
}
