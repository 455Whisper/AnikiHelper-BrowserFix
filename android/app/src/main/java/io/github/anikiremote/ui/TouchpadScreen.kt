package io.github.anikiremote.ui

import android.view.HapticFeedbackConstants
import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Slider
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import io.github.anikiremote.ConnState
import io.github.anikiremote.Prefs
import io.github.anikiremote.Remote
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.roundToInt

/** The drag-to-move pad: one finger moves, tap clicks, two fingers right-click or scroll. */
@Composable
fun TouchpadSurface(modifier: Modifier, hint: String, speed: Float? = null) {
    val context = LocalContext.current
    val view = LocalView.current
    val currentSpeed by rememberUpdatedState(speed ?: Prefs.touchpadSpeed(context))
    Box(
        modifier
            .clip(RoundedCornerShape(24.dp))
            .background(Surface1)
                .pointerInput(Unit) {
            awaitEachGesture {
                val first = awaitFirstDown(requireUnconsumed = false)
                val start = System.currentTimeMillis()
                var maxFingers = 1
                var travel = 0f
                var accX = 0f
                var accY = 0f
                var scrollAcc = 0f
                var lastTwoY: Float? = null
                first.consume()
                while (true) {
                    val event = awaitPointerEvent()
                    val down = event.changes.filter { it.pressed }
                    if (down.isEmpty()) break
                    maxFingers = max(maxFingers, down.size)
                    if (down.size >= 2) {
                        val y = down.map { it.position.y }.average().toFloat()
                        val prev = lastTwoY
                        if (prev != null) {
                            val dy = y - prev
                            travel += abs(dy)
                            scrollAcc += dy
                            val steps = (scrollAcc / 36f).toInt()
                            if (steps != 0) {
                                scrollAcc -= steps * 36f
                                // Fingers up -> page moves up (natural scrolling).
                                Remote.scroll(steps * 120)
                            }
                        }
                        lastTwoY = y
                    } else {
                        lastTwoY = null
                        val c = down[0]
                        val d = c.position - c.previousPosition
                        val dist = d.getDistance()
                        travel += dist
                        val gain = currentSpeed * (1.1f + (dist * 0.045f).coerceAtMost(2.2f))
                        accX += d.x * gain
                        accY += d.y * gain
                        val mx = accX.roundToInt()
                        val my = accY.roundToInt()
                        if (mx != 0 || my != 0) {
                            accX -= mx
                            accY -= my
                            Remote.mouse(mx, my)
                        }
                    }
                    event.changes.forEach { it.consume() }
                }
                val duration = System.currentTimeMillis() - start
                if (travel < 14f && duration < 260) {
                    view.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
                    Remote.click(right = maxFingers >= 2)
                }
            }
        },
        contentAlignment = Alignment.Center
    ) {
        Text(hint, color = TextDim, textAlign = TextAlign.Center, fontSize = 14.sp)
    }
}

/** Tap = click; hold = button held down so you can drag on the touchpad. */
@Composable
fun ClickButton(label: String, right: Boolean, modifier: Modifier) {
    val view = LocalView.current
    Box(
        modifier
            .height(56.dp)
            .clip(RoundedCornerShape(16.dp))
            .background(Surface2)
            .pointerInput(right) {
                awaitEachGesture {
                    awaitFirstDown(requireUnconsumed = false)
                    view.performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
                    Remote.mouseButton(right, true)
                    while (true) {
                        val event = awaitPointerEvent()
                        if (event.changes.none { it.pressed }) break
                    }
                    Remote.mouseButton(right, false)
                }
            },
        contentAlignment = Alignment.Center
    ) {
        Text(label)
    }
}
