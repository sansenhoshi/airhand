namespace Airhand.WinUI;

internal static class SnapshotPreviewBlur
{
    internal const int MaxEdge = 640;

    // Input and output are tightly packed premultiplied BGRA. Filtering alpha
    // with the same kernel as color keeps transparent edges free of dark halos.
    internal static void Apply(byte[] pixels, int width, int height, bool fullFrame = false)
    {
        if (width is < 1 or > MaxEdge || height is < 1 or > MaxEdge || pixels.Length != width * height * 4)
            throw new ArgumentException("Invalid snapshot preview buffer.");
        if (height == 1 && !fullFrame) return;

        double start = (height - 1) * .60;
        int firstRow = fullFrame ? 0 : (int)Math.Floor(start) + 1;
        int radius = fullFrame ? Math.Clamp((int)Math.Round(Math.Min(width, height) / 24d), 6, 22)
                               : Math.Clamp((int)Math.Round(Math.Min(width, height) / 32d), 2, 14);
        int firstSourceRow = Math.Max(0, firstRow - radius);
        int stride = width + 1;
        var sums = new int[(height - firstSourceRow + 1) * stride];

        // A summed-area table for one channel at a time: each blur sample needs
        // four lookups regardless of radius. Rows above the transition stay untouched.
        for (int channel = 0; channel < 4; channel++)
        {
            for (int y = firstSourceRow; y < height; y++)
            {
                int sum = 0;
                int previous = (y - firstSourceRow) * stride;
                for (int x = 0; x < width; x++)
                {
                    sum += pixels[(y * width + x) * 4 + channel];
                    sums[previous + stride + x + 1] = sums[previous + x + 1] + sum;
                }
            }
            for (int y = firstRow; y < height; y++)
            {
                double t = fullFrame ? 1 : (y - start) / (height - 1 - start);
                double blend = t * t * (3 - 2 * t);
                int top = Math.Max(firstSourceRow, y - radius);
                int bottom = Math.Min(height, y + radius + 1);
                int upper = (top - firstSourceRow) * stride;
                int lower = (bottom - firstSourceRow) * stride;
                for (int x = 0; x < width; x++)
                {
                    int left = Math.Max(0, x - radius), right = Math.Min(width, x + radius + 1);
                    int sum = sums[lower + right] - sums[lower + left] - sums[upper + right] + sums[upper + left];
                    double mean = (double)sum / ((right - left) * (bottom - top));
                    int index = (y * width + x) * 4 + channel;
                    pixels[index] = (byte)Math.Round(pixels[index] + (mean - pixels[index]) * blend);
                }
            }
        }
    }
}
