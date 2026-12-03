package io.github.anikiremote.ui

import android.content.Intent
import org.json.JSONArray
import kotlinx.coroutines.delay
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.key
import androidx.compose.ui.viewinterop.AndroidView
import android.webkit.WebViewClient
import android.webkit.WebView
import android.net.Uri
import android.widget.Toast
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Search
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.FilterChip
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Tab
import androidx.compose.material3.TabRow
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import io.github.anikiremote.ImageResult
import io.github.anikiremote.ImageSearch
import io.github.anikiremote.Prefs
import io.github.anikiremote.Remote
import io.github.anikiremote.SgdbGame
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.json.JSONObject

/**
 * Choose a new cover or background: SteamGridDB, the PC's Playnite metadata sources, or Google
 * Images (searched in a hidden browser, since Google needs JavaScript), each with its own filters. Picking one sends it to Playnite (the PC downloads it).
 */
@Composable
fun ImagePickerScreen(id: String, kind: String, gameName: String, onDone: () -> Unit) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val background = kind == "background"
    var tab by rememberSaveable { mutableStateOf(0) }
    var chosen by remember { mutableStateOf<ImageResult?>(null) }
    var applying by remember { mutableStateOf(false) }

    Column(Modifier.fillMaxSize()) {
        Row(Modifier.fillMaxWidth().padding(horizontal = 8.dp, vertical = 4.dp), verticalAlignment = Alignment.CenterVertically) {
            IconButton(onClick = onDone) { Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "Back") }
            Text(if (background) "Choose a background" else "Choose a cover", fontSize = 20.sp, fontWeight = FontWeight.SemiBold)
        }
        TabRow(selectedTabIndex = tab, containerColor = Bg) {
            listOf("SteamGridDB", "Playnite", "Google").forEachIndexed { i, label ->
                Tab(selected = tab == i, onClick = { tab = i }, text = { Text(label) })
            }
        }
        Box(Modifier.fillMaxSize().padding(horizontal = 12.dp)) {
            when (tab) {
                0 -> SteamGridTab(gameName, background) { chosen = it }
                1 -> PlayniteTab(id, kind) { chosen = it }
                else -> GoogleTab(gameName, background) { chosen = it }
            }
        }
    }

    chosen?.let { pick ->
        AlertDialog(
            onDismissRequest = { if (!applying) chosen = null },
            title = { Text(if (background) "Use this background?" else "Use this cover?") },
            text = {
                Column {
                    NetImage(
                        url = pick.url ?: pick.thumbUrl,
                        data = if (pick.url == null) pick.thumbData else null,
                        maxSize = 1080,
                        contentScale = ContentScale.Fit,
                        modifier = Modifier
                            .fillMaxWidth()
                            .aspectRatio(if (background) 16f / 9f else 2f / 3f)
                            .clip(RoundedCornerShape(12.dp))
                    )
                    if (pick.label.isNotEmpty()) Text(pick.label, color = TextDim, fontSize = 12.sp, modifier = Modifier.padding(top = 6.dp))
                    if (applying) {
                        Spacer(Modifier.height(10.dp))
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            CircularProgressIndicator(Modifier.size(20.dp), strokeWidth = 2.dp)
                            Spacer(Modifier.width(10.dp))
                            Text("Sending it to Playnite...", color = TextDim)
                        }
                    }
                }
            },
            confirmButton = {
                TextButton(enabled = !applying, onClick = {
                    applying = true
                    scope.launch {
                        val message = JSONObject().put("t", "setImage").put("id", id).put("kind", kind)
                        if (pick.token != null) message.put("token", pick.token) else message.put("url", pick.url)
                        val reply = Remote.request(message, 90_000)
                        applying = false
                        if (reply != null && reply.optBoolean("ok")) {
                            Remote.applyEdit(reply)
                            Toast.makeText(context, if (background) "Background updated" else "Cover updated", Toast.LENGTH_SHORT).show()
                            chosen = null
                            onDone()
                        } else {
                            Toast.makeText(
                                context,
                                reply?.optString("error")?.ifEmpty { null } ?: "No answer from the PC. Try again.",
                                Toast.LENGTH_LONG
                            ).show()
                        }
                    }
                }) { Text("Use it") }
            },
            dismissButton = { TextButton(enabled = !applying, onClick = { chosen = null }) { Text("Cancel") } }
        )
    }
}

@Composable
private fun ResultsGrid(results: List<ImageResult>, background: Boolean, onPick: (ImageResult) -> Unit) {
    LazyVerticalGrid(
        columns = GridCells.Adaptive(if (background) 160.dp else 104.dp),
        horizontalArrangement = Arrangement.spacedBy(8.dp),
        verticalArrangement = Arrangement.spacedBy(10.dp),
        modifier = Modifier.fillMaxSize()
    ) {
        items(results) { r ->
            Column(Modifier.clickable { onPick(r) }) {
                NetImage(
                    url = r.thumbUrl,
                    data = r.thumbData,
                    maxSize = 360,
                    modifier = Modifier
                        .fillMaxWidth()
                        .aspectRatio(if (background) 16f / 9f else 2f / 3f)
                        .clip(RoundedCornerShape(10.dp))
                )
                if (r.label.isNotEmpty()) {
                    Text(r.label, color = TextDim, fontSize = 11.sp, maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.padding(top = 2.dp))
                }
            }
        }
    }
}

@Composable
private fun Message(text: String, busy: Boolean = false) {
    Column(Modifier.fillMaxSize().padding(top = 40.dp), horizontalAlignment = Alignment.CenterHorizontally) {
        if (busy) {
            CircularProgressIndicator()
            Spacer(Modifier.height(12.dp))
        }
        Text(text, color = TextDim, textAlign = TextAlign.Center)
    }
}

@Composable
private fun SearchField(value: String, onChange: (String) -> Unit, onSearch: () -> Unit) {
    OutlinedTextField(
        value = value,
        onValueChange = onChange,
        singleLine = true,
        leadingIcon = { Icon(Icons.Filled.Search, contentDescription = null) },
        keyboardOptions = KeyboardOptions(imeAction = ImeAction.Search),
        keyboardActions = KeyboardActions(onSearch = { onSearch() }),
        modifier = Modifier.fillMaxWidth().padding(top = 10.dp)
    )
}

@Composable
private fun Chips(options: List<Pair<String, String>>, selected: String, onSelect: (String) -> Unit) {
    Row(
        Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()).padding(vertical = 4.dp),
        horizontalArrangement = Arrangement.spacedBy(8.dp)
    ) {
        options.forEach { (value, label) ->
            FilterChip(selected = selected == value, onClick = { onSelect(value) }, label = { Text(label) })
        }
    }
}

// ======================= SteamGridDB =======================

@Composable
private fun SteamGridTab(gameName: String, background: Boolean, onPick: (ImageResult) -> Unit) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    var key by remember { mutableStateOf(Prefs.sgdbKey(context)) }
    var keyInput by remember { mutableStateOf("") }
    var query by rememberSaveable { mutableStateOf(gameName) }
    var games by remember { mutableStateOf<List<SgdbGame>>(emptyList()) }
    var game by remember { mutableStateOf<SgdbGame?>(null) }
    var style by rememberSaveable { mutableStateOf("") }
    var results by remember { mutableStateOf<List<ImageResult>?>(null) }
    var busy by remember { mutableStateOf(false) }
    var error by remember { mutableStateOf<String?>(null) }

    if (key.isEmpty()) {
        Column(Modifier.fillMaxSize().padding(top = 16.dp)) {
            Text("SteamGridDB needs a free API key", fontWeight = FontWeight.SemiBold)
            Text(
                "Sign in at steamgriddb.com, open Preferences → API, copy your key and paste it here. You only do this once.",
                color = TextDim,
                fontSize = 14.sp,
                modifier = Modifier.padding(vertical = 8.dp)
            )
            TextButton(onClick = {
                context.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse("https://www.steamgriddb.com/profile/preferences/api")))
            }) { Text("Open steamgriddb.com") }
            OutlinedTextField(
                value = keyInput,
                onValueChange = { keyInput = it.trim() },
                singleLine = true,
                label = { Text("API key") },
                modifier = Modifier.fillMaxWidth()
            )
            Spacer(Modifier.height(8.dp))
            Button(enabled = keyInput.length >= 16, onClick = {
                Prefs.setSgdbKey(context, keyInput)
                key = keyInput
            }) { Text("Save key") }
        }
        return
    }

    fun loadImages(g: SgdbGame) {
        busy = true
        error = null
        scope.launch {
            val r = withContext(Dispatchers.IO) {
                runCatching { ImageSearch.steamGrid(key, g.id, background, style.ifEmpty { null }) }
            }
            busy = false
            r.onSuccess { results = it }.onFailure { error = it.message ?: "Search failed." }
        }
    }

    fun search() {
        if (query.isBlank()) return
        busy = true
        error = null
        results = null
        scope.launch {
            val r = withContext(Dispatchers.IO) { runCatching { ImageSearch.steamGridGames(key, query) } }
            r.onSuccess { found ->
                games = found
                game = found.firstOrNull()
                val first = found.firstOrNull()
                if (first == null) {
                    busy = false
                    error = "SteamGridDB has no game called \"$query\". Try a shorter name."
                } else {
                    loadImages(first)
                }
            }.onFailure {
                busy = false
                error = it.message ?: "Search failed."
            }
        }
    }

    LaunchedEffect(Unit) { if (results == null) search() }

    Column(Modifier.fillMaxSize()) {
        SearchField(query, { query = it }) { search() }
        if (games.size > 1) {
            Chips(games.take(8).map { it.id.toString() to (it.name + if (it.year.isNotEmpty()) " (${it.year})" else "") }, game?.id?.toString() ?: "") { picked ->
                games.firstOrNull { it.id.toString() == picked }?.let { g ->
                    game = g
                    loadImages(g)
                }
            }
        }
        val styles = listOf("" to "All styles") + (if (background) ImageSearch.backgroundStyles else ImageSearch.coverStyles)
            .map { it to it.replace('_', ' ').replaceFirstChar { c -> c.uppercase() } }
        Chips(styles, style) { picked ->
            style = picked
            game?.let { loadImages(it) }
        }
        when {
            busy -> Message("Searching SteamGridDB...", busy = true)
            error != null -> Message(error ?: "")
            results?.isEmpty() == true -> Message("No pictures in this style. Try \"All styles\".")
            results != null -> ResultsGrid(results ?: emptyList(), background, onPick)
        }
    }
}

// ======================= Playnite metadata sources =======================

@Composable
private fun PlayniteTab(id: String, kind: String, onPick: (ImageResult) -> Unit) {
    var results by remember { mutableStateOf<List<ImageResult>?>(null) }
    var sources by remember { mutableStateOf<List<String>>(emptyList()) }
    var failed by remember { mutableStateOf(false) }

    LaunchedEffect(id, kind) {
        val reply = Remote.request(JSONObject().put("t", "metaImages").put("id", id).put("kind", kind), 120_000)
        if (reply == null || reply.optString("t") != "metaImages") {
            failed = true
            return@LaunchedEffect
        }
        val src = reply.optJSONArray("sources")
        sources = if (src == null) emptyList() else (0 until src.length()).map { src.optString(it) }
        val arr = reply.optJSONArray("results")
        results = if (arr == null) emptyList() else (0 until arr.length()).mapNotNull { i ->
            val r = arr.optJSONObject(i) ?: return@mapNotNull null
            val url = r.optString("url").takeIf { it.isNotEmpty() }
            val token = r.optString("token").takeIf { it.isNotEmpty() }
            if (url == null && token == null) return@mapNotNull null
            ImageResult(
                url = url,
                thumbUrl = url,
                thumbData = r.optString("thumb").takeIf { it.isNotEmpty() },
                token = token,
                label = r.optString("source")
            )
        }
    }

    val r = results
    when {
        failed -> Message("The PC didn't answer. Check it's connected and try again.")
        r == null -> Message("Asking your Playnite metadata sources...\nThis can take a little while.", busy = true)
        r.isEmpty() -> Message(
            if (sources.isEmpty()) "No installed metadata source offers this kind of picture."
            else "None of your sources (${sources.joinToString(", ")}) had one for this game."
        )
        else -> Column {
            Text("One pick from each of your Playnite metadata sources.", color = TextDim, fontSize = 13.sp, modifier = Modifier.padding(vertical = 10.dp))
            ResultsGrid(r, kind == "background", onPick)
        }
    }
}

// ======================= Google Images =======================

@Composable
private fun GoogleTab(gameName: String, background: Boolean, onPick: (ImageResult) -> Unit) {
    var query by rememberSaveable { mutableStateOf(gameName + if (background) " wallpaper" else " cover") }
    var size by rememberSaveable { mutableStateOf("large") }
    var shape by rememberSaveable { mutableStateOf(if (background) "wide" else "tall") }
    var transparent by rememberSaveable { mutableStateOf(false) }
    var results by remember { mutableStateOf<List<ImageResult>?>(null) }
    var error by remember { mutableStateOf<String?>(null) }
    // The search page being loaded in the hidden browser (null = idle).
    var loading by remember { mutableStateOf<String?>(null) }

    fun search() {
        if (query.isBlank()) return
        error = null
        loading = ImageSearch.googleUrl(query, size, transparent, shape)
    }

    LaunchedEffect(Unit) { if (results == null) search() }

    Column(Modifier.fillMaxSize()) {
        SearchField(query, { query = it }) { search() }
        Chips(listOf("any" to "Any size", "large" to "Large", "medium" to "Medium"), size) {
            size = it
            search()
        }
        Chips(listOf("any" to "Any shape", "tall" to "Tall", "wide" to "Wide", "square" to "Square"), shape) {
            shape = it
            search()
        }
        Chips(listOf("off" to "Any background", "on" to "Transparent"), if (transparent) "on" else "off") {
            transparent = it == "on"
            search()
        }

        loading?.let { url ->
            key(url) {
                HiddenPageReader(url) { html ->
                    val found = html?.let { ImageSearch.parseGoogle(it) } ?: emptyList()
                    when {
                        found.isNotEmpty() -> {
                            results = found
                            loading = null
                            true
                        }
                        html == null -> {
                            error = "Google didn't load. Check your connection and try again."
                            loading = null
                            true
                        }
                        else -> false // not there yet (redirect or still building); look again
                    }
                }
            }
        }

        when {
            loading != null -> Message("Searching Google Images...", busy = true)
            error != null -> Message(error ?: "")
            results?.isEmpty() == true -> Message("No pictures found. Try other words or filters.")
            results != null -> ResultsGrid(results ?: emptyList(), background, onPick)
        }
    }
}

/**
 * Loads a page in an invisible browser (Google only answers browsers that run JavaScript) and
 * passes its finished HTML to onHtml. onHtml returns true when it got what it needed; otherwise
 * the page is read again a moment later. After ~25 s it gives up with null.
 */
@Composable
private fun HiddenPageReader(url: String, onHtml: (String?) -> Boolean) {
    val handle by rememberUpdatedState(onHtml)
    val done = remember(url) { booleanArrayOf(false) }

    LaunchedEffect(url) {
        delay(25_000)
        if (!done[0]) {
            done[0] = true
            handle(null)
        }
    }

    AndroidView(
        modifier = Modifier.size(1.dp),
        factory = { context ->
            WebView(context).apply {
                settings.javaScriptEnabled = true
                settings.domStorageEnabled = true
                settings.userAgentString = ImageSearch.DESKTOP_UA
                settings.blockNetworkImage = true
                settings.useWideViewPort = true
                settings.loadWithOverviewMode = true
                var attempts = 0
                fun read(view: WebView, delayMs: Long) {
                    view.postDelayed({
                        if (done[0]) return@postDelayed
                        view.evaluateJavascript("document.documentElement.outerHTML") { result ->
                            if (done[0]) return@evaluateJavascript
                            val html = runCatching { JSONArray("[$result]").getString(0) }.getOrNull() ?: ""
                            if (handle(html)) {
                                done[0] = true
                            } else if (++attempts < 6) {
                                read(view, 1500)
                            }
                        }
                    }, delayMs)
                }
                webViewClient = object : WebViewClient() {
                    override fun onPageFinished(view: WebView, loadedUrl: String?) {
                        attempts = 0
                        read(view, 1200)
                    }
                }
                loadUrl(url)
            }
        },
        onRelease = { web ->
            web.stopLoading()
            web.destroy()
        }
    )
}
