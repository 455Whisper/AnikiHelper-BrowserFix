package io.github.anikiremote

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import io.github.anikiremote.widget.RemoteWidget
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import org.json.JSONObject
import java.io.BufferedReader
import java.io.BufferedWriter
import java.io.File
import java.io.InputStreamReader
import java.io.OutputStreamWriter
import java.net.InetSocketAddress
import java.net.Socket
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors

enum class ConnState { Off, Connecting, Connected, Unpaired }

data class GameItem(
    val id: String,
    val name: String,
    val installed: Boolean,
    val favorite: Boolean,
    val lastPlayed: Long,
    val playtime: Long
)

/** A fullscreen quick-selection filter preset from Playnite, with its games in order. */
data class LibraryFilter(val id: String, val name: String, val ids: List<String>)

/** What's in front on the PC: "hub", "game", "browser" or "desktop". */
data class PcContext(val kind: String, val label: String)

data class Music(
    val title: String,
    val artist: String,
    val art: String?,
    val playing: Boolean
)

data class Status(
    val game: GameItem?,
    val last: GameItem?,
    val overlay: Boolean,
    val music: Music?
)

/** The app's live connection to the PC: kept open while the app is on screen. */
object Remote {
    private val _state = MutableStateFlow(ConnState.Off)
    val state: StateFlow<ConnState> = _state

    private val _status = MutableStateFlow<Status?>(null)
    val status: StateFlow<Status?> = _status

    private val _library = MutableStateFlow<List<GameItem>?>(null)
    val library: StateFlow<List<GameItem>?> = _library

    private val _filters = MutableStateFlow<List<LibraryFilter>>(emptyList())
    val filters: StateFlow<List<LibraryFilter>> = _filters

    private val _context = MutableStateFlow(PcContext("hub", ""))
    val context: StateFlow<PcContext> = _context

    /** Bumped whenever a cover arrives, so the grid redraws. */
    private val _coverVersion = MutableStateFlow(0)
    val coverVersion: StateFlow<Int> = _coverVersion

    private val covers = ConcurrentHashMap<String, Bitmap>()
    private val coverRequested = ConcurrentHashMap.newKeySet<String>()

    private val writer = Executors.newSingleThreadExecutor()
    @Volatile private var running = false
    @Volatile private var generation = 0
    @Volatile private var socket: Socket? = null
    @Volatile private var out: BufferedWriter? = null
    private var thread: Thread? = null
    private lateinit var app: Context
    private var lastWidgetUpdate = 0L
    private var lastWidgetJson: String? = null

    private val holders = HashSet<String>()

    /** Keeps the connection open while someone (the app screen, the live widget) needs it. */
    @Synchronized
    fun acquire(context: Context, who: String) {
        holders.add(who)
        start(context)
    }

    @Synchronized
    fun release(who: String) {
        holders.remove(who)
        if (holders.isEmpty()) stop()
    }

    val isConnected: Boolean get() = _state.value == ConnState.Connected

    fun start(context: Context) {
        app = context.applicationContext
        if (_context.value.label.isEmpty()) {
            _context.value = PcContext(Prefs.widgetContext(app), Prefs.widgetLabel(app))
        }
        if (running) return
        running = true
        val g = ++generation
        thread = Thread({ loop(g) }, "AnikiRemote").apply { isDaemon = true; start() }
    }

    fun stop() {
        running = false
        generation++
        runCatching { socket?.close() }
        socket = null
        out = null
        _state.value = ConnState.Off
    }

    /** Drop the live connection and connect again (after pairing / changing PC). */
    fun restart(context: Context) {
        stop()
        start(context)
    }

    private fun loop(g: Int) {
        fun alive() = running && g == generation
        var delayMs = 500L
        while (alive()) {
            val host = Prefs.host(app)
            val token = Prefs.token(app)
            if (host == null || token == null) {
                _state.value = ConnState.Unpaired
                Thread.sleep(800)
                continue
            }

            _state.value = ConnState.Connecting
            var s: Socket? = null
            try {
                s = Socket()
                s.connect(InetSocketAddress(host, Prefs.port(app)), 3000)
                s.tcpNoDelay = true
                s.soTimeout = 0
                socket = s
                val reader = BufferedReader(InputStreamReader(s.getInputStream(), Charsets.UTF_8))
                out = BufferedWriter(OutputStreamWriter(s.getOutputStream(), Charsets.UTF_8))
                send(JSONObject().put("t", "hello").put("token", token).put("device", Prefs.deviceName))
                delayMs = 500L
                while (alive()) {
                    val line = reader.readLine() ?: break
                    val o = runCatching { JSONObject(line) }.getOrNull() ?: continue
                    handle(o)
                }
            } catch (_: Exception) {
            } finally {
                runCatching { s?.close() }
                if (socket === s) {
                    socket = null
                    out = null
                }
            }

            if (!alive()) break
            if (_state.value != ConnState.Unpaired) _state.value = ConnState.Connecting
            Thread.sleep(delayMs)
            delayMs = (delayMs * 2).coerceAtMost(4000L)
        }
    }

    private fun handle(o: JSONObject) {
        when (o.optString("t")) {
            "hello" -> {
                if (o.optBoolean("ok")) {
                    Prefs.saveInfo(app, o.optString("name", ""), o.optString("mac", ""))
                    _state.value = ConnState.Connected
                    send(JSONObject().put("t", "watch"))
                    requestStatus()
                } else {
                    _state.value = ConnState.Unpaired
                    running = false
                }
            }
            "status" -> {
                _status.value = parseStatus(o)
                maybeUpdateWidget(o)
            }
            "library" -> {
                val arr = o.optJSONArray("games")
                val list = ArrayList<GameItem>()
                if (arr != null) {
                    for (i in 0 until arr.length()) {
                        parseGame(arr.optJSONObject(i))?.let { list.add(it) }
                    }
                }
                val filterList = ArrayList<LibraryFilter>()
                val fa = o.optJSONArray("filters")
                if (fa != null) {
                    for (i in 0 until fa.length()) {
                        val f = fa.optJSONObject(i) ?: continue
                        val ids = f.optJSONArray("ids")
                        val idList = ArrayList<String>()
                        if (ids != null) for (j in 0 until ids.length()) idList.add(ids.optString(j))
                        filterList.add(LibraryFilter(f.optString("id"), f.optString("name"), idList))
                    }
                }
                _filters.value = filterList
                _library.value = list
            }
            "cover" -> {
                val id = o.optString("id")
                val bitmap = Images.decodeBase64(o.optString("img"))
                if (id.isNotEmpty() && bitmap != null) {
                    covers[id] = bitmap
                    runCatching {
                        coverFile(id).apply { parentFile?.mkdirs() }.outputStream().use {
                            bitmap.compress(Bitmap.CompressFormat.JPEG, 85, it)
                        }
                    }
                    _coverVersion.value = _coverVersion.value + 1
                }
            }
            "context" -> {
                val c = o.optString("c", "hub")
                val label = o.optString("label", "")
                _context.value = PcContext(c, label)
                val changed = c != Prefs.widgetContext(app) || label != Prefs.widgetLabel(app)
                Prefs.saveContext(app, c, label)
                if (changed) {
                    Thread { RemoteWidget.redraw(app) }.start()
                    requestStatus()
                }
            }
            "error" -> if (o.optString("error") == "unpaired") {
                _state.value = ConnState.Unpaired
                running = false
            }
        }
    }

    fun send(o: JSONObject) {
        val w = out ?: return
        val text = o.toString()
        writer.execute {
            try {
                w.write(text)
                w.write("\n")
                w.flush()
            } catch (_: Exception) {
                runCatching { socket?.close() }
            }
        }
    }

    // ---- commands ----

    fun tap(button: String) = send(JSONObject().put("t", "btn").put("b", button).put("s", "tap"))
    fun text(s: String) = send(JSONObject().put("t", "text").put("s", s))
    fun key(k: String) = send(JSONObject().put("t", "key").put("k", k))
    fun mouse(dx: Int, dy: Int) = send(JSONObject().put("t", "mouse").put("dx", dx).put("dy", dy))
    fun click(right: Boolean) = send(JSONObject().put("t", "click").put("b", if (right) "right" else "left"))
    fun mouseButton(right: Boolean, down: Boolean) =
        send(JSONObject().put("t", "click").put("b", if (right) "right" else "left").put("s", if (down) "down" else "up"))
    fun scroll(dy: Int, dx: Int = 0) = send(JSONObject().put("t", "scroll").put("dy", dy).put("dx", dx))
    fun spotify(action: String) = send(JSONObject().put("t", "spotify").put("a", action))
    fun launch(id: String) = send(JSONObject().put("t", "launch").put("id", id))
    fun quit() = send(JSONObject().put("t", "quit"))
    fun requestStatus() = send(JSONObject().put("t", "status"))
    fun requestLibrary() = send(JSONObject().put("t", "library"))

    fun cover(id: String): Bitmap? {
        covers[id]?.let { return it }
        val file = coverFile(id)
        if (file.exists()) {
            BitmapFactory.decodeFile(file.absolutePath)?.let {
                covers[id] = it
                return it
            }
        }
        if (_state.value == ConnState.Connected && coverRequested.add(id)) {
            send(JSONObject().put("t", "cover").put("id", id).put("w", 300))
        }
        return null
    }

    private fun coverFile(id: String) = File(File(app.cacheDir, "covers"), "$id.jpg")

    // ---- parsing ----

    private fun parseGame(o: JSONObject?): GameItem? {
        if (o == null) return null
        val id = o.optString("id")
        if (id.isEmpty()) return null
        return GameItem(
            id = id,
            name = o.optString("name"),
            installed = o.optBoolean("installed"),
            favorite = o.optBoolean("fav"),
            lastPlayed = o.optLong("last"),
            playtime = o.optLong("playtime")
        )
    }

    fun parseStatus(o: JSONObject): Status {
        val m = o.optJSONObject("music")
        val music = if (m != null && m.optString("title").isNotEmpty()) {
            Music(
                title = m.optString("title"),
                artist = m.optString("artist"),
                art = m.optString("art").takeIf { it.isNotEmpty() && it != "null" },
                playing = m.optBoolean("playing")
            )
        } else null
        return Status(
            game = parseGame(o.optJSONObject("game")),
            last = parseGame(o.optJSONObject("last")),
            overlay = o.optBoolean("overlay"),
            music = music
        )
    }

    /** Keeps the home-screen widget in step with what the app sees (at most every 15 s, or on change). */
    private fun maybeUpdateWidget(o: JSONObject) {
        val copy = JSONObject(o.toString())
        copy.remove("rid")
        val m = copy.optJSONObject("music")
        m?.remove("progress")
        val json = copy.toString()
        val now = System.currentTimeMillis()
        if (json == lastWidgetJson && now - lastWidgetUpdate < 15000) return
        lastWidgetJson = json
        lastWidgetUpdate = now
        val gameId = (copy.optJSONObject("game") ?: copy.optJSONObject("last"))?.optString("id")
        val cover = gameId?.let { covers[it] ?: cover(it) }
        Thread {
            RemoteWidget.render(app, copy, cover)
        }.start()
    }
}
