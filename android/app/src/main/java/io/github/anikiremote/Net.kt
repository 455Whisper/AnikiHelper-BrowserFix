package io.github.anikiremote

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.net.wifi.WifiManager
import android.util.Base64
import android.util.LruCache
import org.json.JSONArray
import org.json.JSONObject
import java.io.BufferedReader
import java.io.BufferedWriter
import java.io.InputStreamReader
import java.io.OutputStreamWriter
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.HttpURLConnection
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.net.SocketTimeoutException
import java.net.URL

data class FoundPc(val name: String, val host: String, val port: Int)

/** Finds PCs running Aniki Helper with a UDP broadcast. Blocking; call off the main thread. */
object Discovery {
    private const val PORT = 47320

    fun scan(context: Context, timeoutMs: Int = 1600): List<FoundPc> {
        val found = LinkedHashMap<String, FoundPc>()
        val wifi = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
        val lock = wifi?.createMulticastLock("aniki-discovery")?.apply { setReferenceCounted(false) }
        try {
            lock?.acquire()
            DatagramSocket().use { socket ->
                socket.broadcast = true
                socket.soTimeout = 300
                val request = "ANIKI_REMOTE_DISCOVER".toByteArray()
                val targets = buildList {
                    add(InetAddress.getByName("255.255.255.255"))
                    subnetBroadcast(wifi)?.let { add(it) }
                }
                val end = System.currentTimeMillis() + timeoutMs
                var nextSend = 0L
                val buffer = ByteArray(2048)
                while (System.currentTimeMillis() < end) {
                    if (System.currentTimeMillis() >= nextSend) {
                        for (t in targets) {
                            runCatching { socket.send(DatagramPacket(request, request.size, t, PORT)) }
                        }
                        nextSend = System.currentTimeMillis() + 500
                    }
                    try {
                        val packet = DatagramPacket(buffer, buffer.size)
                        socket.receive(packet)
                        val text = String(packet.data, 0, packet.length, Charsets.UTF_8)
                        val o = JSONObject(text)
                        if (o.optString("app") == "aniki") {
                            val host = packet.address.hostAddress ?: continue
                            found[host] = FoundPc(o.optString("name", host), host, o.optInt("port", Prefs.DEFAULT_PORT))
                        }
                    } catch (_: SocketTimeoutException) {
                    } catch (_: Exception) {
                    }
                }
            }
        } catch (_: Exception) {
        } finally {
            runCatching { lock?.release() }
        }
        return found.values.toList()
    }

    @Suppress("DEPRECATION")
    private fun subnetBroadcast(wifi: WifiManager?): InetAddress? {
        val dhcp = wifi?.dhcpInfo ?: return null
        if (dhcp.ipAddress == 0) return null
        val broadcast = (dhcp.ipAddress and dhcp.netmask) or dhcp.netmask.inv()
        val bytes = ByteArray(4) { i -> (broadcast shr (i * 8) and 0xFF).toByte() }
        return runCatching { InetAddress.getByAddress(bytes) }.getOrNull()
    }
}

/** A short blocking line-JSON connection: pairing, and the widget's one-off commands. */
class LineConnection(host: String, port: Int, connectTimeoutMs: Int = 2500, readTimeoutMs: Int = 4000) : AutoCloseable {
    private val socket = Socket()
    private val reader: BufferedReader
    private val writer: BufferedWriter

    init {
        socket.connect(InetSocketAddress(host, port), connectTimeoutMs)
        socket.soTimeout = readTimeoutMs
        socket.tcpNoDelay = true
        reader = BufferedReader(InputStreamReader(socket.getInputStream(), Charsets.UTF_8))
        writer = BufferedWriter(OutputStreamWriter(socket.getOutputStream(), Charsets.UTF_8))
    }

    fun send(o: JSONObject) {
        writer.write(o.toString())
        writer.write("\n")
        writer.flush()
    }

    /** Reads until a message of this type arrives (others are skipped). Null on timeout/close. */
    fun await(type: String, rid: String? = null): JSONObject? {
        while (true) {
            val line = try {
                reader.readLine()
            } catch (_: SocketTimeoutException) {
                return null
            } ?: return null
            val o = runCatching { JSONObject(line) }.getOrNull() ?: continue
            if (o.optString("t") == type && (rid == null || o.optString("rid") == rid)) return o
            if (o.optString("t") == "error" && o.optString("error") == "unpaired") return o
        }
    }

    override fun close() {
        runCatching { socket.close() }
    }
}

/** For the widget: connect, say hello, run some commands, optionally read the status, close. */
object OneShot {
    fun run(context: Context, commands: List<JSONObject>, wantStatus: Boolean): JSONObject? {
        val host = Prefs.host(context) ?: return null
        val token = Prefs.token(context) ?: return null
        return try {
            LineConnection(host, Prefs.port(context)).use { c ->
                c.send(JSONObject().put("t", "hello").put("token", token).put("device", Prefs.deviceName))
                val hello = c.await("hello") ?: return null
                if (!hello.optBoolean("ok")) return null
                Prefs.saveInfo(context, hello.optString("name", ""), hello.optString("mac", ""))
                commands.forEachIndexed { i, cmd ->
                    val rid = "w$i"
                    cmd.put("rid", rid)
                    c.send(cmd)
                    when (cmd.optString("t")) {
                        "spotify" -> c.await("spotify", rid)
                        "launch", "quit" -> c.await(cmd.optString("t"), rid)
                    }
                }
                if (!wantStatus) return JSONObject()
                c.send(JSONObject().put("t", "status").put("rid", "ws"))
                val status = c.await("status", "ws") ?: return null
                // Cover for the game shown on the widget, when no song art.
                val gameId = (status.optJSONObject("game") ?: status.optJSONObject("last"))?.optString("id")
                if (!gameId.isNullOrEmpty()) {
                    c.send(JSONObject().put("t", "cover").put("id", gameId).put("w", 160).put("rid", "wc"))
                    c.await("cover", "wc")?.optString("img")?.takeIf { it.isNotEmpty() && it != "null" }?.let {
                        status.put("coverImg", it)
                    }
                }
                status
            }
        } catch (_: Exception) {
            null
        }
    }
}

object WakeOnLan {
    /** Sends the magic packet for this MAC to the local broadcast address. Blocking. */
    fun send(mac: String): Boolean {
        val hex = mac.replace(":", "").replace("-", "")
        if (hex.length != 12) return false
        val macBytes = ByteArray(6) { i -> hex.substring(i * 2, i * 2 + 2).toInt(16).toByte() }
        val packet = ByteArray(6 + 16 * 6)
        for (i in 0 until 6) packet[i] = 0xFF.toByte()
        for (i in 6 until packet.size step 6) System.arraycopy(macBytes, 0, packet, i, 6)
        return try {
            DatagramSocket().use { s ->
                s.broadcast = true
                val address = InetAddress.getByName("255.255.255.255")
                s.send(DatagramPacket(packet, packet.size, address, 9))
                s.send(DatagramPacket(packet, packet.size, address, 7))
            }
            true
        } catch (_: Exception) {
            false
        }
    }
}

object Images {
    private val cache = object : LruCache<String, Bitmap>(48 * 1024 * 1024) {
        override fun sizeOf(key: String, value: Bitmap) = value.byteCount
    }

    fun cached(url: String): Bitmap? = cache.get(url)

    /** Downloads an image (album art, search results), shrunk to about maxSize px. Blocking. */
    fun load(url: String, maxSize: Int = 640): Bitmap? {
        val key = "$maxSize|$url"
        cache.get(key)?.let { return it }
        cache.get(url)?.let { return it }
        return try {
            val connection = URL(url).openConnection() as HttpURLConnection
            connection.connectTimeout = 6000
            connection.readTimeout = 12000
            connection.instanceFollowRedirects = true
            connection.setRequestProperty("User-Agent", "Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Mobile Safari/537.36")
            val bytes = connection.inputStream.use { it.readBytes() }
            decodeSampled(bytes, maxSize)?.also {
                cache.put(key, it)
                if (maxSize >= 640) cache.put(url, it)
            }
        } catch (_: Exception) {
            null
        }
    }

    fun decodeSampled(bytes: ByteArray, maxSize: Int): Bitmap? {
        val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeByteArray(bytes, 0, bytes.size, bounds)
        if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return null
        var sample = 1
        while (maxOf(bounds.outWidth, bounds.outHeight) / (sample * 2) >= maxSize) sample *= 2
        return BitmapFactory.decodeByteArray(bytes, 0, bytes.size, BitmapFactory.Options().apply { inSampleSize = sample })
    }

    fun decodeBase64(data: String?): Bitmap? {
        if (data.isNullOrEmpty() || data == "null") return null
        return try {
            val bytes = Base64.decode(data, Base64.DEFAULT)
            BitmapFactory.decodeByteArray(bytes, 0, bytes.size)
        } catch (_: Exception) {
            null
        }
    }
}

data class AppUpdate(val version: Int, val url: String)

object UpdateCheck {
    private const val RELEASES = "https://api.github.com/repos/455Whisper/AnikiHelper-BrowserFix/releases?per_page=40"

    /** The newest app-N release above this build, if any. Blocking. */
    fun find(currentVersion: Int): AppUpdate? {
        return try {
            val connection = URL(RELEASES).openConnection() as HttpURLConnection
            connection.connectTimeout = 6000
            connection.readTimeout = 10000
            connection.setRequestProperty("Accept", "application/vnd.github+json")
            connection.setRequestProperty("User-Agent", "AnikiRemote")
            val text = connection.inputStream.bufferedReader().use { it.readText() }
            val releases = JSONArray(text)
            var best: AppUpdate? = null
            for (i in 0 until releases.length()) {
                val r = releases.getJSONObject(i)
                val tag = r.optString("tag_name")
                if (!tag.startsWith("app-")) continue
                val n = tag.removePrefix("app-").toIntOrNull() ?: continue
                if (n <= currentVersion || (best != null && n <= best.version)) continue
                val assets = r.optJSONArray("assets") ?: continue
                for (j in 0 until assets.length()) {
                    val a = assets.getJSONObject(j)
                    if (a.optString("name").endsWith(".apk")) {
                        best = AppUpdate(n, a.optString("browser_download_url"))
                        break
                    }
                }
            }
            best
        } catch (_: Exception) {
            null
        }
    }
}
