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
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.GridView
import androidx.compose.material.icons.filled.Home
import androidx.compose.material.icons.filled.Keyboard
import androidx.compose.material.icons.filled.KeyboardArrowUp
import androidx.compose.material.icons.filled.Mouse
import androidx.compose.material.icons.filled.Pause
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material.icons.filled.PowerSettingsNew
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material.icons.filled.SportsEsports
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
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

/**
 * The app's home: the same control scheme as the widget, following what's on the PC.
 * Library / visualizer / Spotify: OK in a ring of arrows, Back bottom-left.
 * Game / overlay: the same plus Guide bottom-right. Web page / desktop: the touchpad.
 * The top bar opens the library and settings; the mouse / D-pad button swaps schemes by hand.
 */
@Composable
fun ControllerScreen(state: ConnState, onLibrary: () -> Unit, onSettings: () -> Unit) {
    val status by Remote.status.collectAsState()
    val pc by Remote.context.collectAsState()
    var keyboardOpen by remember { mutableStateOf(false) }
    var confirmQuit by remember { mutableStateOf(false) }
    // null = follow the PC; true/false = touchpad / D-pad picked by hand until the PC's screen changes.
    var manualTouchpad by remember { mutableStateOf<Boolean?>(null) }
    LaunchedEffect(pc) { manualTouchpad = null }

    val pcWantsTouchpad = pc.kind == "browser" || pc.kind == "desktop"
    val touchpad = manualTouchpad ?: pcWantsTouchpad
    val inGame = pc.kind == "game"

    Column(Modifier.fillMaxSize().padding(horizontal = 16.dp)) {
        // ---- top bar ----
        Row(
            Modifier
                .fillMaxWidth()
                .padding(vertical = 8.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            PressBox(
                Modifier.height(44.dp).width(132.dp),
                shape = RoundedCornerShape(22.dp),
                color = Surface2,
                onPress = onLibrary
            ) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Icon(Icons.Filled.GridView, contentDescription = null, modifier = Modifier.size(20.dp))
                    Spacer(Modifier.width(8.dp))
                    Text("Library", fontWeight = FontWeight.SemiBold, fontSize = 16.sp)
                }
            }
            Spacer(Modifier.weight(1f))
            IconButton(onClick = { manualTouchpad = !touchpad }) {
                Icon(
                    if (touchpad) Icons.Filled.SportsEsports else Icons.Filled.Mouse,
                    contentDescription = if (touchpad) "Show the D-pad" else "Show the touchpad"
                )
            }
            IconButton(onClick = { keyboardOpen = !keyboardOpen }) {
                Icon(Icons.Filled.Keyboard, contentDescription = "Keyboard", tint = if (keyboardOpen) Accent else androidx.compose.ui.graphics.Color.White)
            }
            IconButton(onClick = onSettings) {
                Icon(Icons.Filled.Settings, contentDescription = "Settings")
            }
        }

        ConnectionBanner(state)

        // ---- what's playing (same header as the widget) ----
        val playing = status?.music?.playing == true
        NowPlayingCard(status, trailing = {
            PressBox(Modifier.size(44.dp), color = Surface2, onPress = { Remote.spotify("toggle") }) {
                Icon(if (playing) Icons.Filled.Pause else Icons.Filled.PlayArrow, contentDescription = "Play or pause")
            }
        })
        if (pc.label.isNotEmpty()) {
            Text(
                pc.label,
                color = TextDim,
                fontSize = 12.sp,
                modifier = Modifier.padding(start = 6.dp, top = 6.dp)
            )
        }
        Spacer(Modifier.height(8.dp))

        if (keyboardOpen) {
            LiveKeyboard()
            Spacer(Modifier.height(8.dp))
        }

        // ---- controls ----
        if (touchpad) {
            TouchpadSurface(
                Modifier
                    .fillMaxWidth()
                    .weight(1f),
                if (state == ConnState.Connected) "Drag to move · tap to click\nTwo fingers: scroll or right-click" else "Connecting..."
            )
            Spacer(Modifier.height(10.dp))
            Row(Modifier.fillMaxWidth().height(52.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                PressBox(
                    Modifier.weight(1f).fillMaxSize(),
                    shape = RoundedCornerShape(16.dp),
                    onHold = { Remote.tap("select") },
                    onPress = { Remote.tap("back") }
                ) { Text("Back") }
                ClickButton("Left", right = false, modifier = Modifier.weight(1f))
                ClickButton("Right", right = true, modifier = Modifier.weight(1f))
                PressBox(
                    Modifier.weight(1f).fillMaxSize(),
                    shape = RoundedCornerShape(16.dp),
                    onPress = { Remote.tap("select") }
                ) { Text("Exit") }
            }
            Spacer(Modifier.height(12.dp))
        } else {
            Box(
                Modifier
                    .fillMaxWidth()
                    .weight(1f)
            ) {
                DPad(Modifier.align(Alignment.Center))
                PressBox(
                    Modifier
                        .align(Alignment.BottomStart)
                        .padding(bottom = 12.dp)
                        .width(96.dp)
                        .height(60.dp),
                    shape = RoundedCornerShape(22.dp),
                    onHold = { Remote.tap("select") },
                    onPress = { Remote.tap("back") }
                ) {
                    Column(horizontalAlignment = Alignment.CenterHorizontally) {
                        Text("Back", fontWeight = FontWeight.Bold, fontSize = 16.sp)
                        Text("hold: Select", color = TextDim, fontSize = 10.sp)
                    }
                }
                if (inGame) {
                    PressBox(
                        Modifier
                            .align(Alignment.BottomEnd)
                            .padding(bottom = 12.dp)
                            .size(64.dp),
                        color = AccentPink.copy(alpha = 0.35f),
                        onPress = { Remote.tap("guide") }
                    ) {
                        Icon(Icons.Filled.Home, contentDescription = "Guide (overlay)", modifier = Modifier.size(30.dp))
                    }
                }
            }
            val game = status?.game
            if (inGame && game != null) {
                TextButton(
                    onClick = { confirmQuit = true },
                    modifier = Modifier.align(Alignment.CenterHorizontally)
                ) { Text("Quit ${game.name}", color = TextDim, maxLines = 1) }
            } else {
                Spacer(Modifier.height(12.dp))
            }
        }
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

@Composable
private fun DPad(modifier: Modifier = Modifier) {
    Box(
        modifier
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
            .padding(bottom = 8.dp)
            .background(Surface2, RoundedCornerShape(16.dp))
            .padding(horizontal = 16.dp, vertical = 8.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        Text(
            if (sent) "Wake signal sent. Waiting for ${Prefs.pcName(context)}..." else "Connecting to ${Prefs.pcName(context)}...",
            color = TextDim,
            fontSize = 13.sp,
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
