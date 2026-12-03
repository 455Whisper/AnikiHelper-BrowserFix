package io.github.anikiremote.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Home
import androidx.compose.material.icons.filled.Keyboard
import androidx.compose.material.icons.filled.KeyboardArrowUp
import androidx.compose.material.icons.filled.Menu
import androidx.compose.material.icons.filled.Pause
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material.icons.filled.PowerSettingsNew
import androidx.compose.material.icons.filled.SkipNext
import androidx.compose.material.icons.filled.SkipPrevious
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Icon
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.rotate
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import io.github.anikiremote.ConnState
import io.github.anikiremote.Prefs
import io.github.anikiremote.Remote
import io.github.anikiremote.WakeOnLan
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

@Composable
fun RemoteScreen(state: ConnState) {
    val status by Remote.status.collectAsState()
    var keyboardOpen by remember { mutableStateOf(false) }
    var confirmQuit by remember { mutableStateOf(false) }

    Column(
        Modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(horizontal = 20.dp, vertical = 12.dp),
        horizontalAlignment = Alignment.CenterHorizontally
    ) {
        ConnectionBanner(state)
        NowPlayingCard(status)
        Spacer(Modifier.height(18.dp))

        // Shoulders and the Guide button (opens / closes the overlay)
        Row(
            Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically
        ) {
            PressBox(Modifier.width(84.dp).height(44.dp), shape = RoundedCornerShape(14.dp), onPress = { Remote.tap("lb") }) {
                Text("LB", fontWeight = FontWeight.Bold)
            }
            PressBox(Modifier.size(60.dp), color = Accent.copy(alpha = 0.35f), onPress = { Remote.tap("guide") }) {
                Icon(Icons.Filled.Home, contentDescription = "Guide (overlay)", modifier = Modifier.size(30.dp))
            }
            PressBox(Modifier.width(84.dp).height(44.dp), shape = RoundedCornerShape(14.dp), onPress = { Remote.tap("rb") }) {
                Text("RB", fontWeight = FontWeight.Bold)
            }
        }

        Spacer(Modifier.height(14.dp))
        DPad()
        Spacer(Modifier.height(18.dp))

        // Back (tap = B, hold = Select), Menu, X, Y
        Row(
            Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceEvenly,
            verticalAlignment = Alignment.CenterVertically
        ) {
            PressBox(
                Modifier.width(110.dp).height(56.dp),
                shape = RoundedCornerShape(28.dp),
                onHold = { Remote.tap("select") },
                onPress = { Remote.tap("back") }
            ) {
                Column(horizontalAlignment = Alignment.CenterHorizontally) {
                    Text("BACK", fontWeight = FontWeight.Bold, fontSize = 16.sp)
                    Text("hold: Select", color = TextDim, fontSize = 10.sp)
                }
            }
            PressBox(Modifier.size(56.dp), onPress = { Remote.tap("menu") }) {
                Icon(Icons.Filled.Menu, contentDescription = "Menu")
            }
            LabelButton("X", color = Color3, onPress = { Remote.tap("x") })
            LabelButton("Y", color = Color4, onPress = { Remote.tap("y") })
        }

        Spacer(Modifier.height(18.dp))

        // Spotify and keyboard
        val playing = status?.music?.playing == true
        Row(
            Modifier
                .fillMaxWidth()
                .background(Surface1, RoundedCornerShape(28.dp))
                .padding(8.dp),
            horizontalArrangement = Arrangement.SpaceEvenly,
            verticalAlignment = Alignment.CenterVertically
        ) {
            PressBox(Modifier.size(48.dp), color = Surface1, onPress = { Remote.spotify("prev") }) {
                Icon(Icons.Filled.SkipPrevious, contentDescription = "Previous")
            }
            PressBox(Modifier.size(56.dp), color = AccentPink.copy(alpha = 0.35f), onPress = { Remote.spotify("toggle") }) {
                Icon(if (playing) Icons.Filled.Pause else Icons.Filled.PlayArrow, contentDescription = "Play or pause")
            }
            PressBox(Modifier.size(48.dp), color = Surface1, onPress = { Remote.spotify("next") }) {
                Icon(Icons.Filled.SkipNext, contentDescription = "Next")
            }
            PressBox(Modifier.size(48.dp), color = if (keyboardOpen) Accent.copy(alpha = 0.4f) else Surface1, onPress = { keyboardOpen = !keyboardOpen }) {
                Icon(Icons.Filled.Keyboard, contentDescription = "Keyboard")
            }
        }

        if (keyboardOpen) {
            Spacer(Modifier.height(12.dp))
            LiveKeyboard()
        }

        val game = status?.game
        if (game != null) {
            Spacer(Modifier.height(18.dp))
            OutlinedButton(onClick = { confirmQuit = true }) {
                Text("Quit ${game.name}", maxLines = 1)
            }
        }
        Spacer(Modifier.height(12.dp))
    }

    if (confirmQuit) {
        val name = status?.game?.name ?: "the game"
        AlertDialog(
            onDismissRequest = { confirmQuit = false },
            title = { Text("Quit game?") },
            text = { Text("Close $name on the PC?") },
            confirmButton = {
                TextButton(onClick = {
                    confirmQuit = false
                    Remote.quit()
                }) { Text("Quit") }
            },
            dismissButton = { TextButton(onClick = { confirmQuit = false }) { Text("Cancel") } }
        )
    }
}

private val Color3 = androidx.compose.ui.graphics.Color(0xFF2B4D8F)
private val Color4 = androidx.compose.ui.graphics.Color(0xFF8F7A2B)

@Composable
private fun DPad() {
    Box(
        Modifier
            .size(270.dp)
            .background(Surface1, CircleShape),
        contentAlignment = Alignment.Center
    ) {
        val arrow = Modifier.size(84.dp)
        PressBox(arrow.align(Alignment.TopCenter), color = Surface1, repeat = true, onPress = { Remote.tap("up") }) {
            Icon(Icons.Filled.KeyboardArrowUp, contentDescription = "Up", modifier = Modifier.size(44.dp))
        }
        PressBox(arrow.align(Alignment.BottomCenter), color = Surface1, repeat = true, onPress = { Remote.tap("down") }) {
            Icon(Icons.Filled.KeyboardArrowUp, contentDescription = "Down", modifier = Modifier.size(44.dp).rotate(180f))
        }
        PressBox(arrow.align(Alignment.CenterStart), color = Surface1, repeat = true, onPress = { Remote.tap("left") }) {
            Icon(Icons.Filled.KeyboardArrowUp, contentDescription = "Left", modifier = Modifier.size(44.dp).rotate(270f))
        }
        PressBox(arrow.align(Alignment.CenterEnd), color = Surface1, repeat = true, onPress = { Remote.tap("right") }) {
            Icon(Icons.Filled.KeyboardArrowUp, contentDescription = "Right", modifier = Modifier.size(44.dp).rotate(90f))
        }
        PressBox(Modifier.size(104.dp), color = Accent, onPress = { Remote.tap("ok") }) {
            Text("OK", fontWeight = FontWeight.Bold, fontSize = 26.sp)
        }
    }
}

/** Typing here types on the PC, letter by letter; Enter on the phone keyboard presses Enter. */
@Composable
fun LiveKeyboard() {
    var text by remember { mutableStateOf("") }
    val focus = remember { FocusRequester() }
    LaunchedEffect(Unit) { runCatching { focus.requestFocus() } }

    Column(Modifier.fillMaxWidth()) {
        OutlinedTextField(
            value = text,
            onValueChange = { new ->
                val old = text
                val common = old.commonPrefixWith(new).length
                repeat(old.length - common) { Remote.key("backspace") }
                val added = new.substring(common)
                if (added.isNotEmpty()) Remote.text(added)
                text = new
            },
            placeholder = { Text("Type here to type on the PC") },
            singleLine = true,
            keyboardOptions = KeyboardOptions(imeAction = ImeAction.Send),
            keyboardActions = KeyboardActions(onSend = {
                Remote.key("enter")
                text = ""
            }),
            modifier = Modifier
                .fillMaxWidth()
                .focusRequester(focus)
        )
        Spacer(Modifier.height(8.dp))
        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            OutlinedButton(onClick = { Remote.key("backspace"); if (text.isNotEmpty()) text = text.dropLast(1) }, modifier = Modifier.weight(1f)) {
                Text("⌫ Delete")
            }
            OutlinedButton(onClick = { Remote.key("space") }, modifier = Modifier.weight(1f)) { Text("Space") }
            OutlinedButton(onClick = { Remote.key("enter"); text = "" }, modifier = Modifier.weight(1f)) { Text("Enter") }
        }
    }
}

@Composable
private fun ConnectionBanner(state: ConnState) {
    if (state == ConnState.Connected) return
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    var sent by remember { mutableStateOf(false) }
    val mac = Prefs.mac(context)

    Row(
        Modifier
            .fillMaxWidth()
            .padding(bottom = 12.dp)
            .background(Surface2, RoundedCornerShape(16.dp))
            .padding(horizontal = 16.dp, vertical = 10.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        Text(
            if (sent) "Wake signal sent. Waiting for ${Prefs.pcName(context)}..." else "Connecting to ${Prefs.pcName(context)}...",
            color = TextDim,
            modifier = Modifier.weight(1f)
        )
        if (mac != null) {
            TextButton(onClick = {
                scope.launch {
                    sent = withContext(Dispatchers.IO) { WakeOnLan.send(mac) }
                }
            }) {
                Icon(Icons.Filled.PowerSettingsNew, contentDescription = null, modifier = Modifier.size(18.dp))
                Spacer(Modifier.width(6.dp))
                Text("Wake PC")
            }
        }
    }
}
