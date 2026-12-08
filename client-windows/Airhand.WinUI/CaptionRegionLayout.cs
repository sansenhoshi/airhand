namespace Airhand.WinUI;

internal readonly record struct CaptionRegion(int X, int Y, int Width, int Height);
internal static class CaptionRegionLayout
{
    internal static CaptionRegion[] Exclude(CaptionRegion bounds, IEnumerable<CaptionRegion> controls)
    {
        var regions = new List<CaptionRegion> { bounds };
        foreach (var control in controls)
        {
            var remaining = new List<CaptionRegion>();
            foreach (var r in regions)
            {
                int left = Math.Max(r.X, control.X), top = Math.Max(r.Y, control.Y);
                int right = Math.Min(r.X + r.Width, control.X + control.Width), bottom = Math.Min(r.Y + r.Height, control.Y + control.Height);
                if (right <= left || bottom <= top) { remaining.Add(r); continue; }
                void Add(int x, int y, int width, int height) { if (width > 0 && height > 0) remaining.Add(new(x, y, width, height)); }
                Add(r.X, r.Y, r.Width, top - r.Y); Add(r.X, bottom, r.Width, r.Y + r.Height - bottom);
                Add(r.X, top, left - r.X, bottom - top); Add(right, top, r.X + r.Width - right, bottom - top);
            }
            regions = remaining;
        }
        return regions.Where(r => r.Width > 0 && r.Height > 0).ToArray();
    }
}
