package app.airhand.android.host

import org.junit.Assert.*
import org.junit.Test

class PreviewPixelsTest {
    @Test fun landscapePortraitAndSmallImagesKeepAspectAndBudget() {
        assertEquals(320 to 180, PreviewPixels.size(2560, 1440))
        assertEquals(101 to 180, PreviewPixels.size(1080, 1920))
        assertEquals(180 to 180, PreviewPixels.size(1200, 1200))
        assertEquals(100 to 50, PreviewPixels.size(100, 50))
        for ((w, h) in listOf(3840 to 2160, 2160 to 3840, 1 to 10000, 10000 to 1)) {
            val (x, y) = PreviewPixels.size(w, h)
            assertTrue(x in 1..320 && y in 1..180)
            assertTrue(x * y * 4 < PreviewPixels.MAX_BYTES)
        }
    }
    @Test fun bottomUpRgbaIsFlippedAndConvertedWithoutSwappingRedAndBlue() {
        val rgba = byteArrayOf(255.toByte(), 0, 0, 0, 0, 0, 255.toByte(), 127)
        assertArrayEquals(intArrayOf(0xff0000ff.toInt(), 0xffff0000.toInt()), PreviewPixels.rgbaToArgb(rgba, 1, 2))
    }
    @Test(expected = IllegalArgumentException::class) fun badBufferIsRejected() {
        PreviewPixels.rgbaToArgb(ByteArray(3), 1, 1)
    }
}
