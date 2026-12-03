package io.github.anikiremote.ui

import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Color

val Accent = Color(0xFF8C7CFF)
val AccentPink = Color(0xFFFF5E9C)
val Bg = Color(0xFF0E0E16)
val Surface1 = Color(0xFF181624)
val Surface2 = Color(0xFF231F35)
val TextDim = Color(0xFFB8B5CC)

private val colors = darkColorScheme(
    primary = Accent,
    onPrimary = Color.White,
    secondary = AccentPink,
    onSecondary = Color.White,
    background = Bg,
    onBackground = Color.White,
    surface = Surface1,
    onSurface = Color.White,
    surfaceVariant = Surface2,
    onSurfaceVariant = TextDim,
    surfaceContainer = Surface1,
    surfaceContainerHigh = Surface2,
    outline = Color(0xFF4A4566)
)

@Composable
fun AnikiTheme(content: @Composable () -> Unit) {
    MaterialTheme(colorScheme = colors, content = content)
}
