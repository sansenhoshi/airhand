package app.airhand.android.host

import kotlin.math.min
import kotlin.math.roundToInt

data class HostPreview(val width: Int, val height: Int, val png: ByteArray, val capturedMs: Long)

object PreviewPixels {
    const val MAX_BYTES = 256 * 1024
    fun size(width: Int, height: Int): Pair<Int, Int> {
        require(width > 0 && height > 0)
        val scale = min(1.0, min(320.0 / width, 180.0 / height))
        return (width * scale).roundToInt().coerceIn(1, 320) to (height * scale).roundToInt().coerceIn(1, 180)
    }
    /** GLES rows start at the bottom; Android bitmap rows start at the top. */
    fun rgbaToArgb(rgba: ByteArray, width: Int, height: Int): IntArray {
        require(width in 1..320 && height in 1..180 && rgba.size == width * height * 4)
        return IntArray(width * height) { at ->
            val source = ((height - 1 - at / width) * width + at % width) * 4
            (0xff shl 24) or ((rgba[source].toInt() and 255) shl 16) or
                ((rgba[source + 1].toInt() and 255) shl 8) or (rgba[source + 2].toInt() and 255)
        }
    }
}
