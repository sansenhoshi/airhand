namespace Airhand.WinUI;

internal readonly record struct VideoViewLayout(double BaseWidth, double BaseHeight, double ExtentWidth, double ExtentHeight, double Zoom)
{
    internal static VideoViewLayout Calculate(double viewportWidth, double viewportHeight, uint pixelWidth, uint pixelHeight, double dpiScale, bool fit, double zoom)
    {
        viewportWidth = double.IsFinite(viewportWidth) ? Math.Max(0, viewportWidth) : 0;
        viewportHeight = double.IsFinite(viewportHeight) ? Math.Max(0, viewportHeight) : 0;
        if (fit || pixelWidth == 0 || pixelHeight == 0) return new(viewportWidth, viewportHeight, viewportWidth, viewportHeight, 1);
        dpiScale = double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1;
        zoom = double.IsFinite(zoom) ? Math.Clamp(zoom, 1, 4) : 1;
        double width = pixelWidth / dpiScale, height = pixelHeight / dpiScale;
        return new(width, height, width * zoom, height * zoom, zoom);
    }
    internal static double KeepCenter(double oldOffset, double oldExtent, double oldViewport, double newExtent, double newViewport)
    {
        double center = oldExtent > 0 ? (oldOffset + oldViewport / 2) / oldExtent : .5;
        return Math.Clamp(center * newExtent - newViewport / 2, 0, Math.Max(0, newExtent - newViewport));
    }
}
