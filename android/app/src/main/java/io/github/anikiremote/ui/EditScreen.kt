package io.github.anikiremote.ui

import android.graphics.Bitmap
import android.widget.Toast
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.PickVisualMediaRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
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
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Photo
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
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
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import io.github.anikiremote.ConnState
import io.github.anikiremote.Remote
import kotlinx.coroutines.launch
import org.json.JSONObject

/**
 * Edit a game: name, description, cover and background. Text changes are saved with the
 * Save button; a new cover or background is applied as soon as it's picked.
 */
@Composable
fun EditScreen(id: String, state: ConnState, onBack: () -> Unit, onPick: (kind: String) -> Unit) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val saved = remember(id) { Remote.savedDetails(id) }
    var details by remember(id) { mutableStateOf(saved) }
    var name by rememberSaveable(id) { mutableStateOf(saved?.name ?: "") }
    var description by rememberSaveable(id) { mutableStateOf(saved?.description ?: "") }
    var loaded by rememberSaveable(id) { mutableStateOf(saved != null) }
    var saving by remember { mutableStateOf(false) }
    var cover by remember(id) { mutableStateOf<Bitmap?>(null) }
    var background by remember(id) { mutableStateOf<Bitmap?>(null) }
    val connected = state == ConnState.Connected

    LaunchedEffect(id, state) {
        if (!connected) return@LaunchedEffect
        Remote.details(id)?.let { fresh ->
            details = fresh
            if (!loaded) {
                name = fresh.name
                description = fresh.description
                loaded = true
            }
        }
    }
    val d = details
    LaunchedEffect(id, d?.coverStamp, state) { cover = Remote.bigCover(id, d?.coverStamp) }
    LaunchedEffect(id, d?.bgStamp, state) { background = Remote.background(id, d?.bgStamp) }

    var uploading by remember { mutableStateOf<String?>(null) }
    fun upload(kind: String, uri: android.net.Uri?) {
        if (uri == null) return
        uploading = kind
        scope.launch {
            val problem = Remote.uploadImage(context, id, kind, uri)
            uploading = null
            if (problem == null) {
                Remote.details(id)?.let { details = it }
                Toast.makeText(context, if (kind == "background") "Background updated" else "Cover updated", Toast.LENGTH_SHORT).show()
            } else {
                Toast.makeText(context, problem, Toast.LENGTH_LONG).show()
            }
        }
    }
    val pickCover = rememberLauncherForActivityResult(ActivityResultContracts.PickVisualMedia()) { upload("cover", it) }
    val pickBackground = rememberLauncherForActivityResult(ActivityResultContracts.PickVisualMedia()) { upload("background", it) }
    val photosOnly = PickVisualMediaRequest(ActivityResultContracts.PickVisualMedia.ImageOnly)

    val changed = d != null && (name.trim() != d.name || description.trim() != d.description.trim())

    Column(Modifier.fillMaxSize()) {
        Row(Modifier.fillMaxWidth().padding(horizontal = 8.dp, vertical = 4.dp), verticalAlignment = Alignment.CenterVertically) {
            IconButton(onClick = onBack) { Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "Back") }
            Text("Edit game", fontSize = 22.sp, fontWeight = FontWeight.SemiBold)
            Spacer(Modifier.weight(1f))
            if (saving) {
                CircularProgressIndicator(Modifier.size(24.dp).padding(end = 8.dp), strokeWidth = 2.dp)
            } else {
                Button(
                    enabled = connected && changed && name.isNotBlank(),
                    onClick = {
                        saving = true
                        scope.launch {
                            val reply = Remote.request(
                                JSONObject().put("t", "update").put("id", id).put("name", name.trim()).put("description", description.trim())
                            )
                            saving = false
                            if (reply != null && reply.optBoolean("ok")) {
                                Remote.applyEdit(reply)
                                details = io.github.anikiremote.GameDetails.parse(reply)
                                Toast.makeText(context, "Saved to Playnite", Toast.LENGTH_SHORT).show()
                                onBack()
                            } else {
                                Toast.makeText(context, reply?.optString("error")?.ifEmpty { null } ?: "Couldn't save. Is the PC connected?", Toast.LENGTH_LONG).show()
                            }
                        }
                    }
                ) { Text("Save") }
            }
        }

        Column(
            Modifier
                .fillMaxSize()
                .verticalScroll(rememberScrollState())
                .padding(horizontal = 16.dp)
        ) {
            if (!connected) {
                Text(
                    "Connect to your PC to make changes.",
                    color = AccentPink,
                    fontSize = 13.sp,
                    modifier = Modifier.padding(bottom = 8.dp)
                )
            }

            Text("Cover", fontWeight = FontWeight.SemiBold)
            Spacer(Modifier.height(6.dp))
            Row(verticalAlignment = Alignment.CenterVertically) {
                Picture(cover, Modifier.width(110.dp).height(156.dp)) { if (connected) onPick("cover") }
                Spacer(Modifier.width(14.dp))
                Column {
                    Button(onClick = { onPick("cover") }, enabled = connected && uploading == null) { Text("Search for a cover") }
                    OutlinedButton(onClick = { pickCover.launch(photosOnly) }, enabled = connected && uploading == null) {
                        Text(if (uploading == "cover") "Uploading..." else "Upload from gallery")
                    }
                    Text("Search SteamGridDB, your Playnite sources or Google, or use a photo from this phone.", color = TextDim, fontSize = 12.sp)
                }
            }

            Spacer(Modifier.height(18.dp))
            Text("Background", fontWeight = FontWeight.SemiBold)
            Spacer(Modifier.height(6.dp))
            Picture(background, Modifier.fillMaxWidth().aspectRatio(16f / 9f)) { if (connected) onPick("background") }
            Spacer(Modifier.height(8.dp))
            Row {
                Button(onClick = { onPick("background") }, enabled = connected && uploading == null) { Text("Search") }
                Spacer(Modifier.width(8.dp))
                OutlinedButton(onClick = { pickBackground.launch(photosOnly) }, enabled = connected && uploading == null) {
                    Text(if (uploading == "background") "Uploading..." else "Upload from gallery")
                }
            }

            Spacer(Modifier.height(18.dp))
            OutlinedTextField(
                value = name,
                onValueChange = { name = it },
                label = { Text("Name") },
                singleLine = true,
                enabled = loaded,
                modifier = Modifier.fillMaxWidth()
            )
            Spacer(Modifier.height(12.dp))
            OutlinedTextField(
                value = description,
                onValueChange = { description = it },
                label = { Text("Description") },
                minLines = 6,
                enabled = loaded,
                modifier = Modifier.fillMaxWidth()
            )
            Text(
                "Formatting from Playnite (links, bold, lists) is kept only if you leave the description as it is.",
                color = TextDim,
                fontSize = 12.sp,
                modifier = Modifier.padding(top = 4.dp, bottom = 24.dp)
            )
        }
    }
}

@Composable
private fun Picture(bitmap: Bitmap?, modifier: Modifier, onClick: () -> Unit) {
    Box(
        modifier
            .clip(RoundedCornerShape(12.dp))
            .background(Surface2)
            .clickable(onClick = onClick),
        contentAlignment = Alignment.Center
    ) {
        if (bitmap != null) {
            Image(bitmap.asImageBitmap(), contentDescription = null, contentScale = ContentScale.Crop, modifier = Modifier.fillMaxSize())
        } else {
            Icon(Icons.Filled.Photo, contentDescription = null, tint = TextDim)
        }
    }
}
