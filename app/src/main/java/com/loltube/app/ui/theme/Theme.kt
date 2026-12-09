package com.loltube.app.ui.theme

import androidx.compose.foundation.background
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Shapes
import androidx.compose.material3.Typography
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.unit.dp

/**
 * Titan design language (matched to the Windows port's Theme.xaml contract):
 * layered near-black gradients #060609 -> #0A0B14 -> #0D0E1A, accent gradient
 * #4A5DFF -> #8A3FFC, text #E9EAF6 / #9AA0B5, card #101220 + border #232636.
 * Pitch black + dark blue-violet, always dark.
 */

// ---------------------------------------------------------------------------
// Core color tokens
// ---------------------------------------------------------------------------
val AccentBlue = Color(0xFF4A5DFF)      // electric blue
val AccentViolet = Color(0xFF8A3FFC)    // violet
val AccentMid = Color(0xFF5B6EFF)       // mid accent (borders, toggles)
val TextPrimary = Color(0xFFE9EAF6)     // titles / body
val TextSecondary = Color(0xFF9AA0B5)   // meta / secondary
val TextFaint = Color(0xFF6A7089)       // disabled / hints
val CardBg = Color(0xFF101220)          // card surface
val CardBorder = Color(0xFF232636)      // card border
val CardHoverBorder = Color(0xFF3A3F55) // hover border
val PanelBg = Color(0xF0141626)         // flyout / menu panel
val PanelBorder = Color(0xFF2A2D42)     // panel border
val ChipBg = Color(0xFF1A1D2E)          // chip / control bg
val ChipBorder = Color(0xFF2A2D42)      // chip border
val ChipSelected = Color(0xFF3A3F6A)    // selected chip bg
val DangerColor = Color(0xFFFF5449)
val OkColor = Color(0xFF5BD08A)
val RatingGold = Color(0xFFFFC94D)      // IMDb star gold

// ---------------------------------------------------------------------------
// Signature brushes
// ---------------------------------------------------------------------------
val TitanBg = Brush.verticalGradient(
    0.0f to Color(0xFF060609),          // pitch black
    0.55f to Color(0xFF0A0B14),         // barely lifted
    1.0f to Color(0xFF0D0E1A),          // violet-tinted bottom
)

val AccentBrushH = Brush.horizontalGradient(listOf(Color(0xFF4A5DFF), Color(0xFF8A3FFC)))
val AccentBrush = Brush.linearGradient(listOf(Color(0xFF4A5DFF), Color(0xFF8A3FFC)))
val AccentBrushSoft = Brush.horizontalGradient(listOf(Color(0x264A5DFF), Color(0x268A3FFC)))
val WordmarkBrush = Brush.horizontalGradient(
    listOf(Color(0xFFE9EAF6), Color(0xFFA9B2FF), Color(0xFFB98AF9))
)

// Scrims (all in #060609 so imagery melts into the Titan background)
val ScrimTop = Brush.verticalGradient(
    listOf(Color(0xE6060609), Color(0x4D060609), Color.Transparent)
)
val ScrimBottom = Brush.verticalGradient(
    listOf(Color.Transparent, Color(0x80060609), Color(0xF2060609))
)
val HeroScrim = Brush.verticalGradient(
    listOf(Color.Transparent, Color(0x66060609), Color(0xD9060609))
)
val PosterScrim = Brush.verticalGradient(
    listOf(Color.Transparent, Color(0x9905060A))
)
val EdgeBorderBrush = Brush.horizontalGradient(listOf(Color(0x1FFFFFFF), Color(0x08FFFFFF)))

/**
 * Full-screen Titan backdrop: the layered near-black vertical gradient plus the
 * soft blue/violet radial tint near the top. Draw AFTER nothing else; the content
 * above it stays transparent so the gradient never scrolls with lists.
 */
fun Modifier.titanBackdrop(): Modifier = this
    .background(TitanBg)
    .drawBehind {
        val center = Offset(size.width * 0.5f, size.height * 0.22f)
        val radius = maxOf(size.width * 0.75f, size.height * 0.6f)
        drawRect(
            Brush.radialGradient(
                colorStops = arrayOf(
                    0.0f to Color(0x1F4A5DFF),   // 12% alpha blue
                    0.45f to Color(0x128A3FFC),  // 7% alpha violet
                    1.0f to Color.Transparent,
                ),
                center = center,
                radius = radius,
            )
        )
    }

// ---------------------------------------------------------------------------
// Material scheme mapping
// ---------------------------------------------------------------------------
private val TitanColors = darkColorScheme(
    primary = AccentViolet,
    onPrimary = Color(0xFFFFFFFF),
    primaryContainer = Color(0xFF2A1048),
    onPrimaryContainer = Color(0xFFD8C4FF),
    secondary = AccentBlue,
    onSecondary = Color(0xFFFFFFFF),
    secondaryContainer = Color(0xFF10194A),
    onSecondaryContainer = Color(0xFFC5CBFF),
    tertiary = Color(0xFF7C9BFF),
    onTertiary = Color(0xFF06122E),
    tertiaryContainer = Color(0xFF16224E),
    onTertiaryContainer = Color(0xFFD9E2FF),
    background = Color(0xFF060609),
    onBackground = TextPrimary,
    surface = CardBg,
    onSurface = TextPrimary,
    surfaceVariant = ChipBg,
    onSurfaceVariant = TextSecondary,
    surfaceTint = AccentViolet,
    inverseSurface = Color(0xFFE9EAF6),
    inverseOnSurface = Color(0xFF14151F),
    inversePrimary = AccentBlue,
    outline = Color(0xFF48485E),
    outlineVariant = Color(0xFF26263A),
    error = Color(0xFFFF5449),
    onError = Color(0xFF2A0700),
    errorContainer = Color(0xFF8C1D18),
    onErrorContainer = Color(0xFFFFDAD5),
    scrim = Color(0xFF000000),
)

// Slightly rounder defaults so cards/buttons feel modern without per-site shapes.
private val AppShapes = Shapes(
    small = RoundedCornerShape(8.dp),
    medium = RoundedCornerShape(12.dp),
    large = RoundedCornerShape(16.dp),
)

@Composable
fun TitanTheme(content: @Composable () -> Unit) {
    // video app - always dark for comfortable viewing (Titan: pitch black)
    MaterialTheme(
        colorScheme = TitanColors,
        typography = Typography(),
        shapes = AppShapes,
        content = content,
    )
}
