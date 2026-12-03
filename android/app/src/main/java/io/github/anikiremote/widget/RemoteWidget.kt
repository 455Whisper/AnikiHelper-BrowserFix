package io.github.anikiremote.widget

import android.app.PendingIntent
import android.appwidget.AppWidgetManager
import android.appwidget.AppWidgetProvider
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.graphics.Bitmap
import android.os.Looper
import android.view.View
import android.widget.RemoteViews
import io.github.anikiremote.Images
import io.github.anikiremote.LiveService
import io.github.anikiremote.MainActivity
import io.github.anikiremote.OneShot
import io.github.anikiremote.Prefs
import io.github.anikiremote.R
import io.github.anikiremote.Remote
import io.github.anikiremote.WakeOnLan
import org.json.JSONObject

/**
 * Home-screen widget that follows the PC (via LiveService):
 *  - library / visualizer / Spotify / YouTube: OK in a ring of arrows, Back bottom-left
 *  - game or overlay: the same, plus Guide bottom-right
 *  - web page / desktop: a touchpad (tap an edge to nudge the pointer, the middle to click),
 *    a scroll strip, Back / Left / Right / Exit, and a button that opens the full touchpad.
 * Taps go over the live connection when there is one, otherwise over a short one-off connection.
 */
class RemoteWidget : AppWidgetProvider() {

    override fun onEnabled(context: Context) {
        LiveService.startIfWanted(context)
    }

    override fun onUpdate(context: Context, manager: AppWidgetManager, appWidgetIds: IntArray) {
        draw(context)
        LiveService.startIfWanted(context)
        if (!Remote.isConnected) {
            val pending = goAsync()
            Thread {
                try {
                    oneShot(context, null)
                } finally {
                    pending.finish()
                }
            }.start()
        }
    }

    override fun onReceive(context: Context, intent: Intent) {
        val action = intent.action
        if (action == ACTION_WAKE) {
            val pending = goAsync()
            Thread {
                try {
                    Prefs.mac(context)?.let { WakeOnLan.send(it) }
                    draw(context, message = "Waking ${Prefs.pcName(context)}...")
                } finally {
                    pending.finish()
                }
            }.start()
            return
        }
        if (action != ACTION_CMD) {
            super.onReceive(context, intent)
            return
        }

        val command = intent.getStringExtra(EXTRA_CMD)?.let { runCatching { JSONObject(it) }.getOrNull() } ?: return
        // A widget tap is a good moment to (re)start the live connection.
        LiveService.startIfWanted(context)

        if (Remote.isConnected) {
            Remote.send(command)
            if (command.optString("t") == "spotify") {
                Thread {
                    Thread.sleep(700)
                    Remote.requestStatus()
                }.start()
            }
            return
        }

        val pending = goAsync()
        Thread {
            try {
                oneShot(context, command)
            } finally {
                pending.finish()
            }
        }.start()
    }

    companion object {
        private const val PREFIX = "io.github.anikiremote.widget."
        private const val ACTION_CMD = PREFIX + "CMD"
        private const val ACTION_WAKE = PREFIX + "WAKE"
        private const val EXTRA_CMD = "cmd"
        private const val NUDGE = 60
        private const val NUDGE_DIAG = 45

        @Volatile private var lastCover: Bitmap? = null
        @Volatile private var lastCoverId: String? = null

        private fun btn(name: String) = JSONObject().put("t", "btn").put("b", name).put("s", "tap")
        private fun mouse(dx: Int, dy: Int) = JSONObject().put("t", "mouse").put("dx", dx).put("dy", dy)
        private fun click(right: Boolean) = JSONObject().put("t", "click").put("b", if (right) "right" else "left")
        private fun scroll(dy: Int) = JSONObject().put("t", "scroll").put("dy", dy)
        private fun spotify(a: String) = JSONObject().put("t", "spotify").put("a", a)

        /** No live connection: connect, run the command, read the status, redraw. Blocking. */
        private fun oneShot(context: Context, command: JSONObject?) {
            if (!Prefs.isPaired(context)) {
                draw(context, message = "Open the app to pair with your PC")
                return
            }
            val status = OneShot.run(context, listOfNotNull(command), wantStatus = true)
            if (status == null) {
                draw(context, message = "${Prefs.pcName(context)} is offline", offline = true)
                return
            }
            val cover = Images.decodeBase64(status.optString("coverImg"))
            status.remove("coverImg")
            status.remove("rid")
            render(context, status, cover)
        }

        /** Saves a status from the PC and redraws (called by the app's connection too). Blocking. */
        fun render(context: Context, status: JSONObject, cover: Bitmap?) {
            Prefs.saveWidgetStatus(context, status.toString())
            val id = (status.optJSONObject("game") ?: status.optJSONObject("last"))?.optString("id")
            if (cover != null) {
                lastCover = cover
                lastCoverId = id
            } else if (id != lastCoverId) {
                lastCover = null
                lastCoverId = id
            }
            draw(context)
        }

        /** Redraw from what's saved (the context changed). Blocking. */
        fun redraw(context: Context) = draw(context)

        private fun draw(context: Context, message: String? = null, offline: Boolean = false) {
            val manager = AppWidgetManager.getInstance(context)
            val ids = manager.getAppWidgetIds(ComponentName(context, RemoteWidget::class.java))
            if (ids.isEmpty()) return

            val status = Prefs.lastWidgetStatus(context)?.let { runCatching { JSONObject(it) }.getOrNull() }
            val where = Prefs.widgetContext(context)
            val label = Prefs.widgetLabel(context)
            val mouseLayout = where == "browser" || where == "desktop"
            val views = RemoteViews(context.packageName, if (mouseLayout) R.layout.widget_mouse else R.layout.widget_pad)

            // ---- header: what's playing ----
            val music = status?.optJSONObject("music")
            val game = status?.optJSONObject("game")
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
                    if (art.isNotEmpty() && art != "null") {
                        // No downloads on the main thread (onUpdate); the next background redraw fetches it.
                        picture = Images.cached(art)
                            ?: if (Looper.myLooper() != Looper.getMainLooper()) Images.load(art) else null
                    }
                }
                game != null -> {
                    title = game.optString("name")
                    subtitle = "Playing now"
                    picture = lastCover
                }
                status != null -> {
                    title = Prefs.pcName(context)
                    subtitle = ""
                }
                else -> {
                    title = "Aniki Remote"
                    subtitle = "Tap to open"
                }
            }
            if (label.isNotEmpty() && label != title) {
                subtitle = if (subtitle.isEmpty()) label else "$label · $subtitle"
            }
            if (message != null) subtitle = message

            views.setTextViewText(R.id.widget_title, title)
            views.setTextViewText(R.id.widget_subtitle, subtitle)
            if (picture != null) views.setImageViewBitmap(R.id.widget_art, scaled(picture))
            else views.setImageViewResource(R.id.widget_art, R.drawable.ic_w_overlay)
            views.setImageViewResource(R.id.widget_play, if (songPlaying) R.drawable.ic_w_pause else R.drawable.ic_w_play)
            views.setViewVisibility(R.id.widget_wake, if (offline && Prefs.mac(context) != null) View.VISIBLE else View.GONE)

            views.setOnClickPendingIntent(R.id.widget_info, openApp(context, 0))
            views.setOnClickPendingIntent(R.id.widget_play, cmd(context, 1, spotify("toggle")))
            views.setOnClickPendingIntent(
                R.id.widget_wake,
                PendingIntent.getBroadcast(
                    context, 2, Intent(context, RemoteWidget::class.java).setAction(ACTION_WAKE),
                    PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
                )
            )
            views.setOnClickPendingIntent(R.id.w_back, cmd(context, 3, btn("back")))

            if (mouseLayout) {
                views.setOnClickPendingIntent(R.id.m_ul, cmd(context, 20, mouse(-NUDGE_DIAG, -NUDGE_DIAG)))
                views.setOnClickPendingIntent(R.id.m_u, cmd(context, 21, mouse(0, -NUDGE)))
                views.setOnClickPendingIntent(R.id.m_ur, cmd(context, 22, mouse(NUDGE_DIAG, -NUDGE_DIAG)))
                views.setOnClickPendingIntent(R.id.m_l, cmd(context, 23, mouse(-NUDGE, 0)))
                views.setOnClickPendingIntent(R.id.m_click, cmd(context, 24, click(false)))
                views.setOnClickPendingIntent(R.id.m_r, cmd(context, 25, mouse(NUDGE, 0)))
                views.setOnClickPendingIntent(R.id.m_dl, cmd(context, 26, mouse(-NUDGE_DIAG, NUDGE_DIAG)))
                views.setOnClickPendingIntent(R.id.m_d, cmd(context, 27, mouse(0, NUDGE)))
                views.setOnClickPendingIntent(R.id.m_dr, cmd(context, 28, mouse(NUDGE_DIAG, NUDGE_DIAG)))
                views.setOnClickPendingIntent(R.id.m_scroll_up, cmd(context, 29, scroll(240)))
                views.setOnClickPendingIntent(R.id.m_scroll_down, cmd(context, 30, scroll(-240)))
                views.setOnClickPendingIntent(R.id.m_left, cmd(context, 31, click(false)))
                views.setOnClickPendingIntent(R.id.m_right, cmd(context, 32, click(true)))
                views.setOnClickPendingIntent(R.id.m_exit, cmd(context, 33, btn("select")))
                views.setOnClickPendingIntent(R.id.m_open, openApp(context, 1))
            } else {
                views.setOnClickPendingIntent(R.id.w_up, cmd(context, 10, btn("up")))
                views.setOnClickPendingIntent(R.id.w_down, cmd(context, 11, btn("down")))
                views.setOnClickPendingIntent(R.id.w_left, cmd(context, 12, btn("left")))
                views.setOnClickPendingIntent(R.id.w_right, cmd(context, 13, btn("right")))
                views.setOnClickPendingIntent(R.id.w_ok, cmd(context, 14, btn("ok")))
                views.setOnClickPendingIntent(R.id.w_guide, cmd(context, 15, btn("guide")))
                views.setViewVisibility(R.id.w_guide, if (where == "game") View.VISIBLE else View.GONE)
            }

            manager.updateAppWidget(ids, views)
        }

        private fun scaled(bitmap: Bitmap): Bitmap {
            val max = 128
            if (bitmap.width <= max && bitmap.height <= max) return bitmap
            val ratio = max.toFloat() / maxOf(bitmap.width, bitmap.height)
            return Bitmap.createScaledBitmap(
                bitmap,
                (bitmap.width * ratio).toInt().coerceAtLeast(1),
                (bitmap.height * ratio).toInt().coerceAtLeast(1),
                true
            )
        }

        private fun cmd(context: Context, code: Int, command: JSONObject): PendingIntent =
            PendingIntent.getBroadcast(
                context, 100 + code,
                Intent(context, RemoteWidget::class.java).setAction(ACTION_CMD).putExtra(EXTRA_CMD, command.toString()),
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )

        private fun openApp(context: Context, tab: Int): PendingIntent =
            PendingIntent.getActivity(
                context, 50 + tab,
                Intent(context, MainActivity::class.java)
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                    .putExtra(MainActivity.EXTRA_TAB, tab),
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )
    }
}
