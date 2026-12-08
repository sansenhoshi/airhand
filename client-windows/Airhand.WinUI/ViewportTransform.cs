namespace Airhand.WinUI;

internal readonly record struct ScreenClipBounds(int Left, int Top, int Width, int Height);

// UI dimensions are DIP; the source dimensions are pixels. Uniform aspect-fit
// makes the normalized transform DPI-independent, including letterboxing.
internal readonly record struct ViewportTransform(double Width, double Height, uint SourceWidth, uint SourceHeight, double ScaleX = 1, double ScaleY = 1)
{
    internal bool TryPicturePixels(out double left, out double top, out double width, out double height)
    {
        left = top = width = height = 0;
        if (!(Width > 0 && Height > 0) || SourceWidth == 0 || SourceHeight == 0 || !(ScaleX > 0 && ScaleY > 0)) return false;
        if (!double.IsFinite(Width) || !double.IsFinite(Height) || !double.IsFinite(ScaleX) || !double.IsFinite(ScaleY)) return false;
        double physicalWidth = Math.Ceiling(Width * ScaleX), physicalHeight = Math.Ceiling(Height * ScaleY);
        double scale = Math.Min(physicalWidth / SourceWidth, physicalHeight / SourceHeight);
        width = Math.Floor(SourceWidth * scale); height = Math.Floor(SourceHeight * scale);
        if (width < 1 || height < 1) return false;
        left = Math.Floor((physicalWidth - width) / 2); top = Math.Floor((physicalHeight - height) / 2);
        return true;
    }

    internal bool TryMap(double x, double y, bool clamp, out double nx, out double ny)
    {
        nx = ny = 0;
        if (!double.IsFinite(x) || !double.IsFinite(y)) return false;
        if (!TryPicturePixels(out double left, out double top, out double width, out double height)) return false;
        x *= ScaleX; y *= ScaleY;
        if (!clamp && (x < left || y < top || x > left + width || y > top + height)) return false;
        nx = Math.Clamp((x - left) / width, 0, 1); ny = Math.Clamp((y - top) / height, 0, 1); return true;
    }

    internal bool TryClipBounds(int screenOriginX, int screenOriginY, double layerOffsetXDip, double layerOffsetYDip,
        double viewportOffsetXDip, double viewportOffsetYDip, double viewportWidthDip, double viewportHeightDip,
        double windowScale, out ScreenClipBounds bounds)
    {
        bounds = default;
        if (!TryPicturePixels(out double picLeft, out double picTop, out double picWidth, out double picHeight)) return false;
        if (!(windowScale > 0) || !double.IsFinite(windowScale) || !(viewportWidthDip > 0 && viewportHeightDip > 0)) return false;
        if (!double.IsFinite(layerOffsetXDip) || !double.IsFinite(layerOffsetYDip) ||
            !double.IsFinite(viewportOffsetXDip) || !double.IsFinite(viewportOffsetYDip) ||
            !double.IsFinite(viewportWidthDip) || !double.IsFinite(viewportHeightDip)) return false;
        double layerX = layerOffsetXDip * windowScale, layerY = layerOffsetYDip * windowScale;
        double viewLeft = viewportOffsetXDip * windowScale, viewTop = viewportOffsetYDip * windowScale;
        double viewRight = viewLeft + viewportWidthDip * windowScale, viewBottom = viewTop + viewportHeightDip * windowScale;
        int left = (int)Math.Ceiling(Math.Max(viewLeft, layerX + picLeft));
        int top = (int)Math.Ceiling(Math.Max(viewTop, layerY + picTop));
        int right = (int)Math.Floor(Math.Min(viewRight, layerX + picLeft + picWidth));
        int bottom = (int)Math.Floor(Math.Min(viewBottom, layerY + picTop + picHeight));
        int width = right - left, height = bottom - top;
        if (width <= 0 || height <= 0) return false;
        int insetX = width > 8 ? 2 : width > 4 ? 1 : 0;
        int insetY = height > 8 ? 2 : height > 4 ? 1 : 0;
        bounds = new(screenOriginX + left + insetX, screenOriginY + top + insetY, width - insetX * 2, height - insetY * 2);
        return bounds.Width > 0 && bounds.Height > 0;
    }
}
