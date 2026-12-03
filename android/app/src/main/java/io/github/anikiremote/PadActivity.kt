package io.github.anikiremote

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.core.tween
import androidx.compose.animation.fadeOut
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.slideOutVertically
import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.gestures.detectVerticalDragGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Keyboard
import androidx.compose.material3.Icon
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import io.github.anikiremote.ui.AnikiTheme
import io.github.anikiremote.ui.ClickButton
import io.github.anikiremote.ui.LiveKeyboard
import io.github.anikiremote.ui.PressBox
import io.github.anikiremote.ui.Surface2
import io.github.anikiremote.ui.TextDim
import io.github.anikiremote.ui.TouchpadSurface
import kotlinx.coroutines.delay

/**
 * The widget's touchpad "coming alive": a see-through sheet over the home screen with a real
 * drag pad. Tap above it or swipe it down to close.
 */
class PadActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        enableEdgeToEdge()
        super.onCreate(savedInstanceState)
        setContent {
            AnikiTheme {
                PadSheet(onClose = { finish() })
            }
        }
    }

    override fun onStart() {
        super.onStart()
        Remote.acquire(this, "pad")
    }

    override fun onStop() {
        super.onStop()
        Remote.release("pad")
        // It's a pop-up: once it's out of sight it's done.
        if (!isChangingConfigurations) finish()
    }

    override fun finish() {
        super.finish()
        @Suppress("DEPRECATION")
        overridePendingTransition(0, android.R.anim.fade_out)
    }
}

@Composable
private fun PadSheet(onClose: () -> Unit) {
    val state by Remote.state.collectAsState()
    var shown by remember { mutableStateOf(false) }
    var closing by remember { mutableStateOf(false) }
    var dragDown by remember { mutableFloatStateOf(0f) }
    var keyboardOpen by remember { mutableStateOf(false) }
    val context = androidx.compose.ui.platform.LocalContext.current
    val label = Prefs.widgetLabel(context)

    LaunchedEffect(Unit) { shown = true }
    LaunchedEffect(closing) {
        if (closing) {
            shown = false
            delay(180)
            onClose()
        }
    }

    Box(
        Modifier
            .fillMaxSize()
            .background(Color.Black.copy(alpha = 0.45f))
            .pointerInput(Unit) { detectTapGestures { closing = true } }
            .navigationBarsPadding()
            .imePadding(),
        contentAlignment = Alignment.BottomCenter
    ) {
        AnimatedVisibility(
            visible = shown,
            enter = slideInVertically(tween(220)) { it },
            exit = slideOutVertically(tween(180)) { it } + fadeOut(tween(180))
        ) {
            Column(
                Modifier
                    .fillMaxWidth()
                    .padding(10.dp)
                    .background(Color(0xEB181624), RoundedCornerShape(28.dp))
                    // Taps on the sheet itself mustn't close it.
                    .pointerInput(Unit) { detectTapGestures { } }
                    .padding(12.dp)
            ) {
                // Handle + header: swipe down here to close.
                Column(
                    Modifier
                        .fillMaxWidth()
                        .pointerInput(Unit) {
                            detectVerticalDragGestures(
                                onDragEnd = { if (dragDown > 90f) closing = true; dragDown = 0f },
                                onDragCancel = { dragDown = 0f }
                            ) { _, dy -> dragDown = (dragDown + dy).coerceAtLeast(0f) }
                        },
                    horizontalAlignment = Alignment.CenterHorizontally
                ) {
                    Box(
                        Modifier
                            .width(40.dp)
                            .height(4.dp)
                            .background(Color.White.copy(alpha = 0.35f), RoundedCornerShape(2.dp))
                    )
                    Spacer(Modifier.height(10.dp))
                    Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                        Box(
                            Modifier
                                .size(8.dp)
                                .background(if (state == ConnState.Connected) Color(0xFF5DCAA5) else Color(0xFFEF9F27), CircleShape)
                        )
                        Spacer(Modifier.width(8.dp))
                        Text(
                            if (state == ConnState.Connected) label.ifEmpty { Prefs.pcName(context) }
                            else "Connecting...",
                            fontSize = 13.sp
                        )
                        Spacer(Modifier.weight(1f))
                        Text("swipe down to close", color = TextDim, fontSize = 12.sp)
                    }
                    Spacer(Modifier.height(8.dp))
                }

                TouchpadSurface(
                    Modifier
                        .fillMaxWidth()
                        .height(if (keyboardOpen) 200.dp else 300.dp),
                    "Drag to move · tap to click\nTwo fingers: scroll or right-click"
                )

                Spacer(Modifier.height(8.dp))
                Row(Modifier.fillMaxWidth().height(44.dp), horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                    PressBox(Modifier.weight(1f).fillMaxSize(), shape = RoundedCornerShape(14.dp), color = Surface2, onPress = { Remote.tap("back") }) {
                        Text("Back", fontSize = 14.sp)
                    }
                    ClickButton("Left", right = false, modifier = Modifier.weight(1f))
                    ClickButton("Right", right = true, modifier = Modifier.weight(1f))
                    PressBox(
                        Modifier.weight(1f).fillMaxSize(),
                        shape = RoundedCornerShape(14.dp),
                        color = if (keyboardOpen) io.github.anikiremote.ui.Accent.copy(alpha = 0.4f) else Surface2,
                        onPress = { keyboardOpen = !keyboardOpen }
                    ) {
                        Icon(Icons.Filled.Keyboard, contentDescription = "Keyboard")
                    }
                }

                if (keyboardOpen) {
                    Spacer(Modifier.height(8.dp))
                    LiveKeyboard()
                }
            }
        }
    }
}
