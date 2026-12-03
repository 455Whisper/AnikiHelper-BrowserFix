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
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import io.github.anikiremote.ConnState
import io.github.anikiremote.GameItem
import io.github.anikiremote.Remote

private enum class Sort(val label: String) { Recent("Recent"), Name("A-Z"), Installed("Installed"), Favorites("Favorites") }

@Composable
fun LibraryScreen(state: ConnState) {
    val library by Remote.library.collectAsState()
    var query by rememberSaveable { mutableStateOf("") }
    var sort by rememberSaveable { mutableStateOf(Sort.Recent) }
    var launching by remember { mutableStateOf<GameItem?>(null) }

    LaunchedEffect(state) {
        if (state == ConnState.Connected) Remote.requestLibrary()
    }

    val shown = remember(library, query, sort) {
        val all = library ?: emptyList()
        val filtered = all.filter { query.isBlank() || it.name.contains(query.trim(), ignoreCase = true) }
        when (sort) {
            Sort.Recent -> filtered.sortedByDescending { it.lastPlayed }
            Sort.Name -> filtered
            Sort.Installed -> filtered.filter { it.installed }
            Sort.Favorites -> filtered.filter { it.favorite }
        }
    }

    Column(Modifier.fillMaxSize().padding(horizontal = 12.dp)) {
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
            modifier = Modifier.fillMaxWidth().padding(top = 8.dp)
        )
        Row(
            Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()).padding(vertical = 6.dp),
            horizontalArrangement = Arrangement.spacedBy(8.dp)
        ) {
            Sort.values().forEach { s ->
                FilterChip(selected = sort == s, onClick = { sort = s }, label = { Text(s.label) })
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
