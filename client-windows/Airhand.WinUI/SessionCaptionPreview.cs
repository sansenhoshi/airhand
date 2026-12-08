using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Windows.Foundation;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    [StructLayout(LayoutKind.Sequential)] private struct CaptionProbePoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref CaptionProbePoint point);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint CaptionProbeMessage(nint window, uint message, nint wParam, nint lParam);
    private int ProbeOwnCaption(Point local)
    {
        if (!AutomationLease.Active || captureInput || !Environment.GetCommandLineArgs().Contains("--ui-preview")) throw new InvalidOperationException("Caption queries are restricted to the input-disabled fixture");
        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        GetWindowThreadProcessId(hwnd, out uint owner);
        if (owner != Environment.ProcessId) throw new InvalidOperationException("Caption probe does not own this HWND");
        double scale = ((FrameworkElement)Content).XamlRoot.RasterizationScale;
        var screen = new CaptionProbePoint { X = (int)Math.Round(local.X * scale), Y = (int)Math.Round(local.Y * scale) };
        if (!ClientToScreen(hwnd, ref screen)) throw new InvalidOperationException("Cannot map the owned caption point");
        int packed = unchecked((screen.Y & 0xffff) << 16 | (screen.X & 0xffff));
        // WM_NCHITTEST is a query only: no mouse/keyboard injection or move loop.
        return (int)CaptionProbeMessage(hwnd, 0x0084, 0, (nint)packed);
    }
    private async Task<string[]> VerifyCaptionForPreviewAsync(string evidence)
    {
        var checks = new List<string>(); var probes = new List<object>();
        var root = (FrameworkElement)Content;
        Rect Bounds(FrameworkElement element) => element.TransformToVisual(root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        void Check(bool valid, string name) { if (!valid) throw new InvalidOperationException(name); checks.Add(name); }
        void Query(Point point, int expected, string description)
        {
            int actual = ProbeOwnCaption(point); probes.Add(new { description, point.X, point.Y, expected, actual });
            Check(actual == expected, description);
        }
        var metadata = JsonSerializer.SerializeToElement(new { type = "displays", current = displays.Current, displays = displays.Displays.Select(d => new { index = d.Index, name = d.Name, width = d.Width, height = d.Height, primary = d.Primary }).ToArray() });
        try
        {
            Ui.Resize(this, 1120, 700); await Task.Delay(150); root.UpdateLayout(); UpdateSessionCaptionRegions(); await Task.Delay(40);
            await File.WriteAllTextAsync(Path.ChangeExtension(evidence, ".caption-regions.json"), JsonSerializer.Serialize(new { scale = root.XamlRoot.RasterizationScale, passthrough = sessionCaptionInput!.GetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough).Select(r => new { r.X, r.Y, r.Width, r.Height }), caption = sessionCaptionInput.GetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption).Select(r => new { r.X, r.Y, r.Width, r.Height }) }));
            foreach (var element in new FrameworkElement[] { sessionIdentity!, sessionMetrics!, controlCenterTrigger!, displayTabItems[displays.Current!.Value].Item })
            {
                Rect bounds = Bounds(element); Query(new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2), 1, element.GetType().Name + " remains HTCLIENT, not a drag target");
            }
            double lastTabRight = displayTabItems.Values.Max(t => Bounds(t.Item).Right), beforeStats = Bounds(sessionMetrics!).Left;
            Check(beforeStats - lastTabRight > 8, "wide multi-display titlebar retains usable empty space");
            Query(new Point((lastTabRight + beforeStats) / 2, 16), 2, "empty space after native display tabs is HTCAPTION");
            MediaStatus(JsonSerializer.SerializeToElement(new { type = "displays", current = 1, displays = new[] { new { index = 1, name = "Only screen", width = 1920, height = 1080, primary = true } } }));
            root.UpdateLayout(); await Task.Delay(100); root.UpdateLayout(); UpdateSessionCaptionRegions(); await Task.Delay(40);
            double left = Bounds(sessionIdentity!).Right, right = Bounds(sessionMetrics!).Left;
            Check(right - left > 200, "single-screen elastic titlebar gap matches the reported regression");
            foreach (double fraction in new[] { .15, .5, .85 }) Query(new Point(left + (right - left) * fraction, 16), 2, "single-screen empty titlebar is HTCAPTION at " + fraction);
            await File.WriteAllTextAsync(Path.ChangeExtension(evidence, ".caption-probes.json"), JsonSerializer.Serialize(probes));
            return checks.ToArray();
        }
        finally
        {
            await File.WriteAllTextAsync(Path.ChangeExtension(evidence, ".caption-probes.json"), JsonSerializer.Serialize(probes));
            MediaStatus(metadata);
        }
    }
}
