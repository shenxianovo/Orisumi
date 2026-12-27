package dev.orisumi

import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt

// Paints are Android's 0xAARRGGBB, without its classes, so the rules can be tested off the phone.

internal const val WHITE = -1
/** What the far side of a box turns towards. */
internal const val SHADE = 0xff1a1d22.toInt()

/** `#rrggbb` or `#rrggbbaa`. */
internal fun paint(text: String): Int {
    val value = text.drop(1).toLong(16)
    return (if (text.length == 9) value shr 8 or (value and 0xff shl 24) else value or 0xff000000).toInt()
}

private val Int.red get() = this shr 16 and 0xff
private val Int.green get() = this shr 8 and 0xff
private val Int.blue get() = this and 0xff

private val Int.brightness get() = red * 0.3 + green * 0.59 + blue * 0.11
internal val Int.isBright get() = brightness > 158

internal fun Int.mixed(other: Int, share: Double): Int {
    fun part(from: Int, to: Int) = (from + (to - from) * share).roundToInt()
    return 0xff000000.toInt() or (part(red, other.red) shl 16) or (part(green, other.green) shl 8) or part(blue, other.blue)
}

internal fun Int.faded(share: Float) = this and 0xffffff or (((this ushr 24) * share).roundToInt() shl 24)

/** 0 to 360, or null for a paint without one. */
private fun hue(paint: Int): Float? {
    val (r, g, b) = listOf(paint.red, paint.green, paint.blue)
    val top = max(r, max(g, b))
    val range = top - min(r, min(g, b))
    if (range == 0) return null
    val sixth = when (top) {
        r -> (g - b).toFloat() / range
        g -> (b - r).toFloat() / range + 2
        else -> (r - g).toFloat() / range + 4
    }
    return (sixth * 60 + 360) % 360
}

/** The one of [paints] an icon is closest to by its strongest colour, one of [greys] when it has none, null without an icon. */
internal fun paintOf(pixels: IntArray, paints: List<Int>, greys: List<Int>): Int? {
    var seen = 0
    var brightness = 0.0
    val weights = FloatArray(36)
    for (pixel in pixels) {
        if (pixel ushr 24 < 128) continue
        seen++
        brightness += pixel.brightness
        val top = max(pixel.red, max(pixel.green, pixel.blue))
        val range = top - min(pixel.red, min(pixel.green, pixel.blue))
        // A tint on white or black is no colour of its own.
        if (range < 56) continue
        weights[(hue(pixel)!! / 10).toInt() % 36] += range / 255f
    }
    val strongest = weights.indices.maxBy { weights[it] + (weights[(it + 1) % 36] + weights[(it + 35) % 36]) / 2 }
    if (seen == 0) return null
    if (weights.sum() < seen * 0.06f) return greys.minBy { abs(it.brightness - brightness / seen) }
    val wanted = strongest * 10 + 5f
    return paints.minBy { paint -> abs(hue(paint)!! - wanted).let { min(it, 360 - it) } }
}
