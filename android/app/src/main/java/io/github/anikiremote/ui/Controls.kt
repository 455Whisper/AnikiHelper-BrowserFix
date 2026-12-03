package io.github.anikiremote.ui

import android.graphics.Bitmap
import android.view.HapticFeedbackConstants
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxScope
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.MusicNote
import androidx.compose.material.icons.filled.SportsEsports
import androidx.compose.material3.Icon
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Shape
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import io.github.anikiremote.Images
import io.github.anikiremote.Remote
import io.github.anikiremote.Status
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

/**
 * A pressable area with a light click on touch.
 * repeat: keeps firing while held (D-pad). onHold: a long press does something else (Back -> Select).
 */
@Composable
fun PressBox(
    modifier: Modifier = Modifier,
    shape: Shape = CircleShape,
    color: Color = Surface2,
    repeat: Boolean = false,
    onHold: (() -> Unit)? = null,
    onPress: () -> Unit,
    content: @Composable BoxScope.() -> Unit
) {
    val scope = rememberCoroutineScope()
    val view = LocalView.current
    var pressed by remember { mutableStateOf(false) }
    val press by rememberUpdatedState(onPress)
    val hold by rememberUpdatedState(onHold)
    val repeats by rememberUpdatedState(repeat)

    Box(
        modifier
            .graphicsLayer {
                val s = if (pressed) 0.92f else 1f
                scaleX = s
                scaleY = s
            }
            .clip(shape)
            .background(if (pressed) color.copy(alpha = 1f).brighter() else color)
            .pointerInput(Unit) {
                detectTapGestures(onPress = {
                    pressed = true
                    view.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
                    var held = false
                    val holdAction = hold
                    val job: Job = scope.launch {
                        if (holdAction != null) {
                            delay(450)
                            held = true
                            view.performHapticFeedback(HapticFeedbackConstants.LONG_PRESS)
                            holdAction()
                        } else if (repeats) {
                            delay(380)
                            while (true) {
                                press()
                                delay(85)
                            }
                        }
                    }
                    if (holdAction == null) press()
                    tryAwaitRelease()
                    job.cancel()
                    pressed = false
                    if (holdAction != null && !held) press()
                })
            },
        contentAlignment = Alignment.Center,
        content = content
    )
}

private fun Color.brighter(): Color =
    Color(red = (red + 0.12f).coerceAtMost(1f), green = (green + 0.12f).coerceAtMost(1f), blue = (blue + 0.12f).coerceAtMost(1f), alpha = alpha)

@Composable
fun LabelButton(
    text: String,
    modifier: Modifier = Modifier,
    size: Dp = 56.dp,
    color: Color = Surface2,
    onHold: (() -> Unit)? = null,
    onPress: () -> Unit
) {
    PressBox(modifier.size(size), color = color, onHold = onHold, onPress = onPress) {
        Text(text, fontWeight = FontWeight.Bold, fontSize = 16.sp)
    }
}

/** What's on: the running game or the Spotify song, with its picture. */
@Composable
fun NowPlayingCard(status: Status?, modifier: Modifier = Modifier, trailing: (@Composable () -> Unit)? = null) {
    val music = status?.music
    val game = status?.game
    val showMusic = music != null && (music.playing || game == null)
    val coverVersion by Remote.coverVersion.collectAsState()

    val artUrl = if (showMusic) music?.art else null
    val art by produceState<Bitmap?>(initialValue = artUrl?.let { Images.cached(it) }, artUrl) {
        value = artUrl?.let { url -> withContext(Dispatchers.IO) { Images.load(url) } }
    }
    val gameShown = game ?: status?.last
    val cover = remember(gameShown?.id, gameShown?.coverStamp, coverVersion) { gameShown?.let { Remote.cover(it.id, it.coverStamp) } }
    val picture = if (showMusic) art else cover

    val title: String
    val subtitle: String
    when {
        showMusic && music != null -> {
            title = music.title
            subtitle = music.artist + if (music.playing) "" else "  (paused)"
        }
        game != null -> {
            title = game.name
            subtitle = "Playing now"
        }
        gameShown != null -> {
            title = gameShown.name
            subtitle = "Last played"
        }
        status != null -> {
            title = "Playnite"
            subtitle = "Nothing playing"
        }
        else -> {
            title = "Connecting..."
            subtitle = ""
        }
    }

    Row(
        modifier
            .fillMaxWidth()
            .background(Surface1, RoundedCornerShape(20.dp))
            .padding(12.dp),
        verticalAlignment = Alignment.CenterVertically
    ) {
        Box(
            Modifier
                .size(64.dp)
                .clip(RoundedCornerShape(12.dp))
                .background(Surface2),
            contentAlignment = Alignment.Center
        ) {
            if (picture != null) {
                Image(
                    bitmap = picture.asImageBitmap(),
                    contentDescription = null,
                    contentScale = ContentScale.Crop,
                    modifier = Modifier.size(64.dp)
                )
            } else {
                Icon(
                    if (showMusic) Icons.Filled.MusicNote else Icons.Filled.SportsEsports,
                    contentDescription = null,
                    tint = Accent
                )
            }
        }
        Spacer(Modifier.width(12.dp))
        Column(Modifier.weight(1f)) {
            Text(title, fontWeight = FontWeight.SemiBold, fontSize = 17.sp, maxLines = 1, overflow = TextOverflow.Ellipsis)
            if (subtitle.isNotEmpty()) {
                Text(subtitle, color = TextDim, fontSize = 14.sp, maxLines = 1, overflow = TextOverflow.Ellipsis)
            }
        }
        if (trailing != null) {
            Spacer(Modifier.width(8.dp))
            trailing()
        }
    }
}

/** A picture from the web (url) or sent as base64 (data), loaded off the main thread. */
@Composable
fun NetImage(
    url: String?,
    data: String? = null,
    modifier: Modifier = Modifier,
    maxSize: Int = 480,
    contentScale: ContentScale = ContentScale.Crop
) {
    val bitmap by produceState<Bitmap?>(initialValue = url?.let { Images.cached("$maxSize|$it") }, url, data) {
        value = withContext(Dispatchers.IO) {
            when {
                data != null -> Images.decodeBase64(data)
                url != null -> Images.load(url, maxSize)
                else -> null
            }
        }
    }
    Box(modifier.background(Surface2), contentAlignment = Alignment.Center) {
        val b = bitmap
        if (b != null) {
            Image(bitmap = b.asImageBitmap(), contentDescription = null, contentScale = contentScale, modifier = Modifier.matchParentSize())
        }
    }
}
