using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;

namespace Airhand.WinUI;

internal static class SnapshotPreviewBitmap
{
    // Decode once and prepare both states off-thread; hovering only changes opacity.
    internal static async Task<(WriteableBitmap Normal, WriteableBitmap Hover)> DecodeAsync(DeviceSnapshot snapshot)
    {
        var preview = await Task.Run(async () =>
        {
            using var png = new MemoryStream(snapshot.Png, writable: false);
            using var stream = png.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, stream);
            double scale = Math.Min(1, SnapshotPreviewBlur.MaxEdge / (double)Math.Max(decoder.PixelWidth, decoder.PixelHeight));
            int width = Math.Max(1, (int)Math.Round(decoder.PixelWidth * scale));
            int height = Math.Max(1, (int)Math.Round(decoder.PixelHeight * scale));
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)width, ScaledHeight = (uint)height,
                InterpolationMode = BitmapInterpolationMode.Fant
            };
            var decoded = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb);
            byte[] pixels = decoded.DetachPixelData();
            byte[] hover = (byte[])pixels.Clone();
            SnapshotPreviewBlur.Apply(pixels, width, height);
            SnapshotPreviewBlur.Apply(hover, width, height, fullFrame: true);
            return (width, height, pixels, hover);
        });

        return (CreateBitmap(preview.width, preview.height, preview.pixels),
                CreateBitmap(preview.width, preview.height, preview.hover));
    }

    private static WriteableBitmap CreateBitmap(int width, int height, byte[] pixels)
    {
        var bitmap = new WriteableBitmap(width, height);
        using (var output = bitmap.PixelBuffer.AsStream()) output.Write(pixels);
        bitmap.Invalidate();
        return bitmap;
    }
}
