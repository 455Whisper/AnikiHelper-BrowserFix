package io.github.anikiremote.ui

import android.content.Intent
import android.net.Uri
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Slider
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import io.github.anikiremote.AppUpdate
import io.github.anikiremote.BuildConfig
import io.github.anikiremote.ConnState
import io.github.anikiremote.LiveService
import io.github.anikiremote.Prefs
import io.github.anikiremote.Store
import io.github.anikiremote.UpdateCheck
import io.github.anikiremote.WakeOnLan
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

@Composable
fun SettingsScreen(state: ConnState, onBack: () -> Unit, onForget: () -> Unit) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    var updateText by remember { mutableStateOf<String?>(null) }
    var update by remember { mutableStateOf<AppUpdate?>(null) }
    var checking by remember { mutableStateOf(false) }
    var wakeText by remember { mutableStateOf<String?>(null) }
    var confirmForget by remember { mutableStateOf(false) }

    Column(
        Modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(horizontal = 20.dp, vertical = 8.dp)
    ) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            IconButton(onClick = onBack) {
                Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "Back to the controller")
            }
            Text("Settings", fontSize = 22.sp, fontWeight = FontWeight.SemiBold)
        }
        Spacer(Modifier.height(8.dp))
        Section("PC") {
            Text(Prefs.pcName(context), fontWeight = FontWeight.SemiBold, fontSize = 18.sp)
            Text(
                "${Prefs.host(context) ?: "-"} · " + when (state) {
                    ConnState.Connected -> "connected"
                    ConnState.Connecting -> "connecting..."
                    ConnState.Unpaired -> "not paired"
                    ConnState.Off -> "offline"
                },
                color = TextDim
            )
            Spacer(Modifier.height(12.dp))
            val mac = Prefs.mac(context)
            OutlinedButton(
                enabled = mac != null,
                onClick = {
                    scope.launch {
                        val ok = withContext(Dispatchers.IO) { mac != null && WakeOnLan.send(mac) }
                        wakeText = if (ok) "Wake signal sent." else "Couldn't send the wake signal."
                    }
                }
            ) { Text("Wake PC") }
            Text(
                wakeText ?: "Turns the PC on if Wake-on-LAN is enabled in its BIOS and network settings.",
                color = TextDim,
                fontSize = 13.sp
            )
            Spacer(Modifier.height(12.dp))
            TextButton(onClick = { confirmForget = true }) { Text("Forget this PC", color = AccentPink) }
        }

        Spacer(Modifier.height(16.dp))
        Section("Touchpad") {
            var speed by remember { mutableFloatStateOf(Prefs.touchpadSpeed(context)) }
            Text("Pointer speed", color = TextDim, fontSize = 13.sp)
            Slider(
                value = speed,
                onValueChange = { speed = it },
                onValueChangeFinished = { Prefs.setTouchpadSpeed(context, speed) },
                valueRange = 0.4f..2.5f
            )
        }

        Spacer(Modifier.height(16.dp))
        Section("Library on this phone") {
            var used by remember { mutableStateOf(Store.size(context)) }
            var key by remember { mutableStateOf(Prefs.sgdbKey(context)) }
            Text(
                "Your game list and covers are saved here so the library works offline. A game's details and background are only fetched when you open that game, then kept for offline. Everything refreshes while the PC is connected. Using ${"%.1f".format(used / 1_048_576.0)} MB.",
                color = TextDim,
                fontSize = 13.sp
            )
            TextButton(onClick = {
                Store.clear(context)
                used = Store.size(context)
            }) { Text("Clear saved library", color = AccentPink) }
            Spacer(Modifier.height(8.dp))
            OutlinedTextField(
                value = key,
                onValueChange = {
                    key = it.trim()
                    Prefs.setSgdbKey(context, key)
                },
                singleLine = true,
                label = { Text("SteamGridDB API key") },
                modifier = Modifier.fillMaxWidth()
            )
            Text("Used to search covers and backgrounds. Free at steamgriddb.com → Preferences → API.", color = TextDim, fontSize = 12.sp)
        }

        Spacer(Modifier.height(16.dp))
        Section("Widget") {
            var live by remember { mutableStateOf(Prefs.liveWidget(context)) }
            Row(verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text("Live widget", fontWeight = FontWeight.SemiBold)
                    Text(
                        "The widget follows your PC: D-pad in the library, touchpad in the web browser, Guide in games. Shows a quiet notification while on.",
                        color = TextDim,
                        fontSize = 13.sp
                    )
                }
                Spacer(Modifier.width(12.dp))
                Switch(checked = live, onCheckedChange = { on ->
                    live = on
                    Prefs.setLiveWidget(context, on)
                    if (on) LiveService.startIfWanted(context) else LiveService.stop(context)
                })
            }
        }

        Spacer(Modifier.height(16.dp))
        Section("App") {
            Text("Aniki Remote ${BuildConfig.VERSION_NAME}", color = TextDim)
            Spacer(Modifier.height(8.dp))
            val found = update
            if (found != null) {
                Button(onClick = {
                    context.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(found.url)).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
                }) { Text("Download version 1.${found.version}") }
            } else {
                OutlinedButton(enabled = !checking, onClick = {
                    checking = true
                    scope.launch {
                        val result = withContext(Dispatchers.IO) { UpdateCheck.find(BuildConfig.VERSION_CODE) }
                        checking = false
                        update = result
                        updateText = if (result == null) "You have the latest version." else null
                    }
                }) { Text(if (checking) "Checking..." else "Check for updates") }
            }
            updateText?.let { Text(it, color = TextDim, fontSize = 13.sp) }
        }

        Spacer(Modifier.height(16.dp))
        Section("Tips") {
            Text(
                "Back: tap for B, hold for Select (closes the web browser).\n" +
                    "Home button (in games): opens or closes the overlay.\n" +
                    "The controls follow the PC: D-pad in the library, touchpad in the web browser. The mouse / gamepad button at the top swaps them by hand.\n" +
                    "Long-press your home screen and add the Aniki Remote widget. With the live widget on it changes with what's on the PC.",
                color = TextDim,
                fontSize = 14.sp
            )
        }
    }

    if (confirmForget) {
        AlertDialog(
            onDismissRequest = { confirmForget = false },
            title = { Text("Forget this PC?") },
            text = { Text("You'll need to pair again with a code from the TV.") },
            confirmButton = {
                TextButton(onClick = {
                    confirmForget = false
                    onForget()
                }) { Text("Forget") }
            },
            dismissButton = { TextButton(onClick = { confirmForget = false }) { Text("Cancel") } }
        )
    }
}

@Composable
private fun Section(title: String, content: @Composable () -> Unit) {
    Column(
        Modifier
            .fillMaxWidth()
            .background(Surface1, RoundedCornerShape(20.dp))
            .padding(16.dp)
    ) {
        Text(title.uppercase(), color = Accent, fontSize = 12.sp, fontWeight = FontWeight.Bold)
        Spacer(Modifier.height(8.dp))
        content()
    }
}
