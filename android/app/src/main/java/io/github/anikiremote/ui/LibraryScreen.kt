package io.github.anikiremote.ui

import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.rememberScrollState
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
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.Search
import androidx.compose.material.icons.filled.SportsEsports
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.FilterChip
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import io.github.anikiremote.ConnState
import io.github.anikiremote.GameItem
import io.github.anikiremote.Remote

/** Used only when the PC sends no quick-selection presets. */
private val fallbackFilters = listOf("Recent", "All", "Installed", "Favorites")

/**
 * The PC's library, grouped by the same quick-selection filter presets as Playnite fullscreen
 * (each in the preset's own order), with search. Tap a game to launch it.
 */
@Composable
fun LibraryScreen(state: ConnState, onBack: () -> Unit) {
    val library by Remote.library.collectAsState()
    val presets by Remote.filters.collectAsState()
    var query by rememberSaveable { mutableStateOf("") }
    var selected by rememberSaveable { mutableStateOf<String?>(null) }
    var launching by remember { mutableStateOf<GameItem?>(null) }

    LaunchedEffect(state) {
        if (state == ConnState.Connected) Remote.requestLibrary()
    }

    // Chip ids: a preset's id, or one of the fallback names.
    val chips: List<Pair<String, String>> = remember(presets) {
        if (presets.isNotEmpty()) listOf("all" to "All") + presets.map { it.id to it.name }
        else fallbackFilters.map { it to it }
    }
    val current = selected?.takeIf { id -> chips.any { it.first == id } } ?: chips.first().first

    val shown = remember(library, presets, query, current) {
        val all = library ?: emptyList()
        val byId = all.associateBy { it.id }
        val preset = presets.firstOrNull { it.id == current }
        val base = when {
            preset != null -> preset.ids.mapNotNull { byId[it] }
            current == "Recent" -> all.filter { it.lastPlayed > 0 }.sortedByDescending { it.lastPlayed }
            current == "Installed" -> all.filter { it.installed }
            current == "Favorites" -> all.filter { it.favorite }
            else -> all
        }
        val q = query.trim()
        // Search looks through the whole library, not just the selected group.
        if (q.isEmpty()) base else all.filter { it.name.contains(q, ignoreCase = true) }
    }

    Column(Modifier.fillMaxSize().padding(horizontal = 12.dp)) {
        Row(Modifier.fillMaxWidth().padding(top = 4.dp), verticalAlignment = Alignment.CenterVertically) {
            IconButton(onClick = onBack) {
                Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "Back to the controller")
            }
            Text("Library", fontSize = 22.sp, fontWeight = FontWeight.SemiBold)
            Spacer(Modifier.weight(1f))
            library?.let { Text("${it.size} games", color = TextDim, fontSize = 13.sp, modifier = Modifier.padding(end = 8.dp)) }
        }
        OutlinedTextField(
            value = query,
            onValueChange = { query = it },
            singleLine = true,
            leadingIcon = { Icon(Icons.Filled.Search, contentDescription = null) },
            trailingIcon = {
                if (query.isNotEmpty()) {
                    IconButton(onClick = { query = "" }) { Icon(Icons.Filled.Close, contentDescription = "Clear") }
                }
            },
            placeholder = { Text("Search your library") },
            modifier = Modifier.fillMaxWidth()
        )
        Row(
            Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()).padding(vertical = 6.dp),
            horizontalArrangement = Arrangement.spacedBy(8.dp)
        ) {
            chips.forEach { (id, name) ->
                FilterChip(
                    selected = query.isBlank() && current == id,
                    onClick = { selected = id; query = "" },
                    label = { Text(name) }
                )
            }
        }

        when {
            library == null -> Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                if (state == ConnState.Connected) CircularProgressIndicator() else Text("Connecting...", color = TextDim)
            }
            shown.isEmpty() -> Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                Text("No games here.", color = TextDim)
            }
            else -> LazyVerticalGrid(
                columns = GridCells.Adaptive(108.dp),
                horizontalArrangement = Arrangement.spacedBy(10.dp),
                verticalArrangement = Arrangement.spacedBy(12.dp),
                modifier = Modifier.fillMaxSize()
            ) {
                items(shown, key = { it.id }) { game ->
                    GameTile(game) { launching = game }
                }
            }
        }
    }

    launching?.let { game ->
        AlertDialog(
            onDismissRequest = { launching = null },
            title = { Text(game.name) },
            text = { Text(if (game.installed) "Start this game on the PC?" else "This game isn't installed. Ask Playnite to install it?") },
            confirmButton = {
                TextButton(onClick = {
                    Remote.launch(game.id)
                    launching = null
                }) { Text(if (game.installed) "Play" else "Install") }
            },
            dismissButton = { TextButton(onClick = { launching = null }) { Text("Cancel") } }
        )
    }
}

@Composable
private fun GameTile(game: GameItem, onClick: () -> Unit) {
    val coverVersion by Remote.coverVersion.collectAsState()
    val cover = remember(game.id, coverVersion) { Remote.cover(game.id) }
    Column(Modifier.clickable(onClick = onClick)) {
        Box(
            Modifier
                .fillMaxWidth()
                .aspectRatio(0.7f)
                .clip(RoundedCornerShape(12.dp))
                .background(Surface2),
            contentAlignment = Alignment.Center
        ) {
            if (cover != null) {
                Image(
                    bitmap = cover.asImageBitmap(),
                    contentDescription = game.name,
                    contentScale = ContentScale.Crop,
                    modifier = Modifier.fillMaxSize()
                )
            } else {
                Column(horizontalAlignment = Alignment.CenterHorizontally, modifier = Modifier.padding(8.dp)) {
                    Icon(Icons.Filled.SportsEsports, contentDescription = null, tint = Accent)
                    Spacer(Modifier.height(6.dp))
                    Text(game.name, fontSize = 12.sp, textAlign = TextAlign.Center, maxLines = 3, overflow = TextOverflow.Ellipsis)
                }
            }
        }
        Text(
            game.name,
            fontSize = 12.sp,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis,
            color = if (game.installed) androidx.compose.ui.graphics.Color.White else TextDim,
            modifier = Modifier.padding(top = 4.dp)
        )
    }
}
