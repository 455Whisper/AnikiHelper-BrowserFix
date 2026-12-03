package io.github.anikiremote.widget

import android.app.PendingIntent
import android.appwidget.AppWidgetManager
import android.appwidget.AppWidgetProvider
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.graphics.Bitmap
import android.widget.RemoteViews
import io.github.anikiremote.Images
import io.github.anikiremote.MainActivity
import io.github.anikiremote.OneShot
import io.github.anikiremote.Prefs
import io.github.anikiremote.R
import io.github.anikiremote.WakeOnLan
import org.json.JSONObject

/**
 * Home-screen widget: what's playing (song or game) and buttons for wake PC, overlay,
 * Spotify previous / play-pause / next and "play last game". Each button opens a short
 * connection to the PC, does its thing, then refreshes the widget.
 */
class RemoteWidget : AppWidgetProvider() {

    override fun onUpdate(context: Context, manager: AppWidgetManager, appWidgetIds: IntArray) {
        // Draw what we know right away, then ask the PC.
        val cached = Prefs.lastWidgetStatus(context)?.let { runCatching { JSONObject(it) }.getOrNull() }
        draw(context, cached, null)
        val pending = goAsync()
        Thread {
            try {
                refresh(context, emptyList())
            } finally {
                pending.finish()
            }
        }.start()
    }

    override fun onReceive(context: Context, intent: Intent) {
        val action = intent.action ?: return super.onReceive(context, intent)
        if (!action.startsWith(PREFIX)) {
            super.onReceive(context, intent)
            return
        }

        val pending = goAsync()
        Thread {
            try {
                when (action) {
                    ACTION_WAKE -> {
                        Prefs.mac(context)?.let { WakeOnLan.send(it) }
                        drawMessage(context, "Waking ${Prefs.pcName(context)}...")
                    }
                    ACTION_OVERLAY -> refresh(context, listOf(button("guide")))
                    ACTION_PREV -> refresh(context, listOf(spotify("prev")))
                    ACTION_PLAY -> refresh(context, listOf(spotify("toggle")))
                    ACTION_NEXT -> refresh(context, listOf(spotify("next")))
                    ACTION_LAUNCH -> {
                        val last = Prefs.lastWidgetStatus(context)?.let { runCatching { JSONObject(it) }.getOrNull() }
                        val running = last?.optJSONObject("game")
                        val id = last?.optJSONObject("last")?.optString("id")
                        if (running == null && !id.isNullOrEmpty()) {
                            refresh(context, listOf(JSONObject().put("t", "launch").put("id", id)))
                        } else {
                            refresh(context, emptyList())
                        }
                    }
                    ACTION_REFRESH -> refresh(context, emptyList())
                }
            } finally {
                pending.finish()
            }
        }.start()
    }

    companion object {
        private const val PREFIX = "io.github.anikiremote.widget."
        private const val ACTION_WAKE = PREFIX + "WAKE"
        private const val ACTION_OVERLAY = PREFIX + "OVERLAY"
        private const val ACTION_PREV = PREFIX + "PREV"
        private const val ACTION_PLAY = PREFIX + "PLAY"
        private const val ACTION_NEXT = PREFIX + "NEXT"
        private const val ACTION_LAUNCH = PREFIX + "LAUNCH"
        private const val ACTION_REFRESH = PREFIX + "REFRESH"

        private fun button(name: String) = JSONObject().put("t", "btn").put("b", name).put("s", "tap")
        private fun spotify(action: String) = JSONObject().put("t", "spotify").put("a", action)

        /** Runs the commands on the PC and redraws with its answer. Blocking. */
        private fun refresh(context: Context, commands: List<JSONObject>) {
            if (!Prefs.isPaired(context)) {
                drawMessage(context, "Open the app to pair with your PC")
                return
            }
            val status = OneShot.run(context, commands, wantStatus = true)
            if (status == null) {
                drawMessage(context, "${Prefs.pcName(context)} is offline")
                return
            }
            val cover = Images.decodeBase64(status.optString("coverImg"))
            status.remove("coverImg")
            status.remove("rid")
            render(context, status, cover)
        }

        /** Saves and draws a status from the PC (also called by the app). Blocking (may download art). */
        fun render(context: Context, status: JSONObject, cover: Bitmap?) {
            Prefs.saveWidgetStatus(context, status.toString())
            draw(context, status, cover)
        }

        private fun drawMessage(context: Context, message: String) {
            val cached = Prefs.lastWidgetStatus(context)?.let { runCatching { JSONObject(it) }.getOrNull() }
            draw(context, cached, null, message)
        }

        private fun draw(context: Context, status: JSONObject?, cover: Bitmap?, message: String? = null) {
            val manager = AppWidgetManager.getInstance(context)
            val ids = manager.getAppWidgetIds(ComponentName(context, RemoteWidget::class.java))
            if (ids.isEmpty()) return

            val views = RemoteViews(context.packageName, R.layout.widget_remote)
            val music = status?.optJSONObject("music")
            val game = status?.optJSONObject("game")
            val last = status?.optJSONObject("last")
            val songPlaying = music != null && music.optBoolean("playing")
            val showMusic = music != null && music.optString("title").isNotEmpty() && (songPlaying || game == null)

            var title: String
            var subtitle: String
            var picture: Bitmap? = null
            when {
                showMusic && music != null -> {
                    title = music.optString("title")
                    subtitle = music.optString("artist") + if (songPlaying) "" else "  (paused)"
                    val art = music.optString("art")
                    if (art.isNotEmpty() && art != "null") picture = Images.cached(art) ?: Images.load(art)
                }
                game != null -> {
                    title = game.optString("name")
                    subtitle = "Playing now"
                    picture = cover
                }
                last != null -> {
                    title = last.optString("name")
                    subtitle = "Last played · tap ▶ to play"
                    picture = cover
                }
                status != null -> {
                    title = "Playnite"
                    subtitle = "Nothing playing"
                }
                else -> {
                    title = "Aniki Remote"
                    subtitle = "Tap to open"
                }
            }
            if (message != null) subtitle = message

            views.setTextViewText(R.id.widget_title, title)
            views.setTextViewText(R.id.widget_subtitle, subtitle)
            if (picture != null) {
                views.setImageViewBitmap(R.id.widget_art, scaled(picture))
            } else {
                views.setImageViewResource(R.id.widget_art, R.drawable.ic_w_overlay)
            }
            views.setImageViewResource(R.id.widget_play, if (songPlaying) R.drawable.ic_w_pause else R.drawable.ic_w_play)

            val open = PendingIntent.getActivity(
                context, 0,
                Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK),
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )
            views.setOnClickPendingIntent(R.id.widget_info, open)
            views.setOnClickPendingIntent(R.id.widget_refresh, action(context, ACTION_REFRESH, 1))
            views.setOnClickPendingIntent(R.id.widget_wake, action(context, ACTION_WAKE, 2))
            views.setOnClickPendingIntent(R.id.widget_overlay, action(context, ACTION_OVERLAY, 3))
            views.setOnClickPendingIntent(R.id.widget_prev, action(context, ACTION_PREV, 4))
            views.setOnClickPendingIntent(R.id.widget_play, action(context, ACTION_PLAY, 5))
            views.setOnClickPendingIntent(R.id.widget_next, action(context, ACTION_NEXT, 6))
            views.setOnClickPendingIntent(R.id.widget_launch, action(context, ACTION_LAUNCH, 7))

            manager.updateAppWidget(ids, views)
        }

        private fun scaled(bitmap: Bitmap): Bitmap {
            val max = 192
            if (bitmap.width <= max && bitmap.height <= max) return bitmap
            val ratio = max.toFloat() / maxOf(bitmap.width, bitmap.height)
            return Bitmap.createScaledBitmap(bitmap, (bitmap.width * ratio).toInt().coerceAtLeast(1), (bitmap.height * ratio).toInt().coerceAtLeast(1), true)
        }

        private fun action(context: Context, action: String, code: Int): PendingIntent =
            PendingIntent.getBroadcast(
                context, code,
                Intent(context, RemoteWidget::class.java).setAction(action),
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )
    }
}
