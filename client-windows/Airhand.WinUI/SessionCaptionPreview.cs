using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    [StructLayout(LayoutKind.Sequential)] private struct CaptionProbePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct CaptionProbeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct TrackSizeProbe
    {
        public CaptionProbePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, ref CaptionProbePoint point);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out CaptionProbeRect rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint CaptionProbeMessage(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern nint TrackSizeMessage(nint window, uint message, nint wParam, ref TrackSizeProbe sizes);
    private nint OwnPreviewWindow()
    {
        if (!AutomationLease.Active || captureInput || !Environment.GetCommandLineArgs().Contains("--ui-preview")) throw new InvalidOperationException("Caption queries are restricted to the input-disabled fixture");
        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        GetWindowThreadProcessId(hwnd, out uint owner);
        if (owner != Environment.ProcessId) throw new InvalidOperationException("Caption probe does not own this HWND");
        return hwnd;
    }
    private int ProbeOwnCaption(Point local)
    {
        nint hwnd = OwnPreviewWindow();
        double scale = ((FrameworkElement)Content).XamlRoot.RasterizationScale;
        var screen = new CaptionProbePoint { X = (int)Math.Round(local.X * scale), Y = (int)Math.Round(local.Y * scale) };
        if (!ClientToScreen(hwnd, ref screen)) throw new InvalidOperationException("Cannot map the owned caption point");
        int packed = unchecked((screen.Y & 0xffff) << 16 | (screen.X & 0xffff));
        // WM_NCHITTEST is a query only: no mouse/keyboard injection or move loop.
        return (int)CaptionProbeMessage(hwnd, 0x0084, 0, (nint)packed);
    }

    private async Task VerifyMinimumWindowForPreviewAsync(string evidence, Action<bool, string> check)
    {
        var root = (FrameworkElement)Content;
        var originalSize = AppWindow.Size;
        string originalName = remoteName.Text;
        string? originalReportedName = reportedDeviceName;
        double scale = Ui.WindowScale(this);
        var minimum = WindowSizeSnapshot.SessionMinimum;
        int width = (int)Math.Ceiling(minimum.WidthDip * scale);
        int height = (int)Math.Ceiling(minimum.HeightDip * scale);
        var limits = new TrackSizeProbe();
        TrackSizeMessage(OwnPreviewWindow(), 0x0024, 0, ref limits); // WM_GETMINMAXINFO
        check(limits.MinTrackSize.X == width && limits.MinTrackSize.Y == height,
            $"Windows minimum tracking size is {width} × {height}, got {limits.MinTrackSize.X} × {limits.MinTrackSize.Y}");
        Rect Bounds(FrameworkElement element) => element.TransformToVisual(root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        try
        {
            AppWindow.Resize(new Windows.Graphics.SizeInt32(width, height));
            SetDeviceDisplayName("辅机");
            await Task.Delay(180);
            root.UpdateLayout(); UpdateSessionCaptionRegions();
            check(AppWindow.Size.Width == width && AppWindow.Size.Height == height, "session can reach the minimum outer size");
            Rect identity = Bounds(sessionIdentity!), tabs = Bounds(displayTabs!), metrics = Bounds(sessionMetrics!), controls = Bounds(controlCenterTrigger!);
            check(identity.Width < 70 && ProbeOwnCaption(new Point(identity.X + identity.Width / 2, 16)) == 1,
                $"short device name uses a compact clickable area ({identity.Width:F0} DIP)");
            check(displayTabs!.Visibility == Visibility.Visible && tabs.Width >= 84 && tabs.Left > identity.Right,
                "both display tabs have room at the minimum window size");
            var selectedTab = (TabViewItem)displayTabs.SelectedItem;
            var nativeBackground = FindHeaderElement(selectedTab, "SelectedBackgroundPath") as Microsoft.UI.Xaml.Shapes.Path;
            check(nativeBackground is { Visibility: Visibility.Visible, Fill: Microsoft.UI.Xaml.Media.SolidColorBrush { Color.A: > 0 } },
                "the native TabViewItem template draws the selected background");
            check(displayTabs.TabItems.OfType<TabViewItem>().All(tab => !tab.IsClosable &&
                FindHeaderElement(tab, "CloseButton")?.Visibility != Visibility.Visible),
                "the native display tabs hide their close buttons");
            double dragGap = metrics.Left - tabs.Right;
            check(dragGap >= SessionChromeLayout.DragWidth - 1 && ProbeOwnCaption(new Point(tabs.Right + dragGap / 2, 16)) == 2,
                $"minimum window has a {dragGap:F0} DIP native drag area beside the display tabs");
            double captionLeft = Bounds(sessionCaptionButtons!).Left;
            check(controls.Right <= captionLeft && controls.Left >= metrics.Right,
                "control center fits before the window buttons at minimum width");
            await CaptureTreeAsync(sessionCaptionBackground!, Path.ChangeExtension(evidence, ".minimum-short.png"));
            const string longName = "设计工作站 研发部 多显示器 远程桌面测试设备";
            SetDeviceDisplayName(longName);
            await Task.Delay(100);
            root.UpdateLayout(); UpdateSessionCaptionRegions();
            identity = Bounds(sessionIdentity!); tabs = Bounds(displayTabs!); metrics = Bounds(sessionMetrics!);
            check(identity.Width > 70 && identity.Width <= SessionChromeLayout.MaxIdentityWidth + 1 &&
                remoteName.IsTextTrimmed && ToolTipService.GetToolTip(sessionIdentity)?.ToString()?.Contains(longName) == true,
                "long device name is ellipsized within its width cap and remains available on hover");
            dragGap = metrics.Left - tabs.Right;
            check(dragGap >= SessionChromeLayout.DragWidth - 1 && ProbeOwnCaption(new Point(tabs.Right + dragGap / 2, 16)) == 2,
                "long device name leaves the native drag area usable at minimum width");
            await CaptureTreeAsync(sessionCaptionBackground!, Path.ChangeExtension(evidence, ".minimum-long.png"));
        }
        finally
        {
            SetDeviceDisplayName(originalName, originalReportedName);
            AppWindow.Resize(originalSize);
            await Task.Delay(150);
            root.UpdateLayout();
        }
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
            double scale = root.XamlRoot.RasterizationScale;
            await File.WriteAllTextAsync(Path.ChangeExtension(evidence, ".caption-regions.json"), JsonSerializer.Serialize(new { scale, passthrough = sessionCaptionInput!.GetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough).Select(r => new { r.X, r.Y, r.Width, r.Height }), caption = sessionCaptionInput.GetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption).Select(r => new { r.X, r.Y, r.Width, r.Height }) }));
            var windowButtons = sessionCaptionButtons!.Children.OfType<Button>().ToArray();
            Check(windowButtons.Length == 3, "the custom titlebar has three window buttons");
            double buttonLeft = Bounds(sessionCaptionButtons).Left;
            foreach (var button in windowButtons)
            {
                string name = Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button);
                Rect bounds = Bounds(button);
                var icon = (FontIcon)button.Content;
                Rect iconBounds = Bounds(icon);
                double pixel = 1 / scale;
                Check(Math.Abs(bounds.Left - buttonLeft) <= pixel && Math.Abs(bounds.Top) <= pixel &&
                    Math.Abs(bounds.Width - SessionChromeLayout.CaptionButtonWidth) <= pixel &&
                    Math.Abs(bounds.Height - SessionChromeLayout.TitleHeight) <= pixel,
                    $"{name} keeps the 46 by 40 DIP titlebar hit area");
                string expectedGlyph = name switch
                {
                    "最小化" or "Minimize" => "\uE921",
                    "最大化" or "Maximize" => "\uE922",
                    "关闭" or "Close" => "\uE8BB",
                    _ => throw new InvalidOperationException($"Unexpected caption action {name}")
                };
                Check(icon.Glyph == expectedGlyph && icon.FontFamily.Source.Contains("Segoe Fluent Icons", StringComparison.Ordinal) &&
                    Math.Abs(icon.FontSize - 12) < .01 && Math.Abs(iconBounds.Y + iconBounds.Height / 2 - SessionChromeLayout.TitleHeight / 2) <= pixel,
                    $"{name} uses the Windows Fluent caption font centered in the custom-height titlebar");
                double x = bounds.X + bounds.Width / 2;
                Query(new Point(x, bounds.Top + 5), 1, $"{name} is clickable near the top");
                Query(new Point(x, bounds.Bottom - 3), 1, $"{name} is clickable near the bottom");
                buttonLeft = bounds.Right;
            }
            var captionGlyphSamples = new List<object>();
            var originalMaximizeContent = sessionMaximizeButton!.Content;
            try
            {
                foreach (var (state, glyph, icon) in new[]
                {
                    ("Maximize", "\uE922", sessionMaximizeIcon!),
                    ("Restore", "\uE923", sessionRestoreIcon!)
                })
                {
                    sessionMaximizeButton.Content = icon;
                    root.UpdateLayout();
                    await Task.Delay(25);
                    var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                    await bitmap.RenderAsync(sessionCaptionBackground!);
                    var buffer = await bitmap.GetPixelsAsync();
                    var pixels = new byte[checked((int)buffer.Length)];
                    using (var reader = Windows.Storage.Streams.DataReader.FromBuffer(buffer)) reader.ReadBytes(pixels);
                    var titlebar = sessionCaptionBackground!;
                    var titlebarColor = ((Microsoft.UI.Xaml.Media.SolidColorBrush)titlebar.Background).Color;
                    Rect bounds = sessionMaximizeButton.TransformToVisual(titlebar).TransformBounds(
                        new Rect(0, 0, sessionMaximizeButton.ActualWidth, sessionMaximizeButton.ActualHeight));
                    double scaleX = bitmap.PixelWidth / titlebar.ActualWidth, scaleY = bitmap.PixelHeight / titlebar.ActualHeight;
                    int buttonLeftPx = (int)Math.Ceiling(bounds.Left * scaleX) + 1;
                    int buttonRightPx = (int)Math.Floor(bounds.Right * scaleX) - 1;
                    int top = (int)Math.Ceiling(bounds.Top * scaleY);
                    int bottom = (int)Math.Floor(bounds.Bottom * scaleY);
                    int minX = buttonRightPx, minY = bottom, maxX = -1, maxY = -1, ink = 0;
                    for (int y = top; y < bottom; y++)
                        for (int x = buttonLeftPx; x < buttonRightPx; x++)
                        {
                            int offset = (y * bitmap.PixelWidth + x) * 4;
                            int difference = Math.Abs(pixels[offset] - (int)titlebarColor.B) +
                                Math.Abs(pixels[offset + 1] - (int)titlebarColor.G) +
                                Math.Abs(pixels[offset + 2] - (int)titlebarColor.R);
                            if (pixels[offset + 3] > 32 && difference > 72)
                            {
                                minX = Math.Min(minX, x); minY = Math.Min(minY, y);
                                maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y); ink++;
                            }
                        }
                    Check(icon.Glyph == glyph && ink > 5 &&
                        minX > buttonLeftPx && minY > top && maxX < buttonRightPx - 1 && maxY < bottom - 1 &&
                        Math.Abs((minX + maxX + 1) / 2d - (buttonLeftPx + buttonRightPx) / 2d) <= 4 &&
                        Math.Abs((minY + maxY + 1) / 2d - (top + bottom) / 2d) <= 2,
                        $"the Windows {state.ToLowerInvariant()} glyph is centered in the caption button (ink {minX},{minY} to {maxX},{maxY})");
                    await CaptureTreeAsync(titlebar, Path.ChangeExtension(evidence, $".caption-{state}.png"));
                    captionGlyphSamples.Add(new { state, glyph, rasterizationScale = scale, bitmap.PixelWidth, bitmap.PixelHeight,
                        ink, inkBounds = new { minX, minY, maxX, maxY } });
                }
            }
            finally
            {
                sessionMaximizeButton.Content = originalMaximizeContent;
                root.UpdateLayout();
            }
            await File.WriteAllTextAsync(Path.ChangeExtension(evidence, ".native-caption-glyphs.json"), JsonSerializer.Serialize(captionGlyphSamples));
            Check(Math.Abs(buttonLeft - root.ActualWidth) <= 1 / scale, "the close button reaches the window edge");
            var close = windowButtons[2];
            var closeSurface = (ContentPresenter)FindHeaderElement(close, "ContentPresenter")!;
            Check(VisualStateManager.GoToState(close, "PointerOver", false) &&
                closeSurface.Background is Microsoft.UI.Xaml.Media.SolidColorBrush { Color: { R: 196, G: 43, B: 28 } } &&
                ((FontIcon)close.Content).Foreground is Microsoft.UI.Xaml.Media.SolidColorBrush { Color: { R: 255, G: 255, B: 255 } } &&
                ((FontIcon)close.Content).Glyph == "\uE8BB",
                "hovering Close applies the red fill and white Windows caption symbol");
            await CaptureTreeAsync(sessionCaptionBackground!, Path.ChangeExtension(evidence, ".close-hover.png"));
            Check(VisualStateManager.GoToState(close, "Pressed", false) &&
                closeSurface.Background is Microsoft.UI.Xaml.Media.SolidColorBrush { Color: { R: 164, G: 38, B: 26 } },
                "pressing Close deepens the red fill");
            VisualStateManager.GoToState(close, "Normal", false);
            foreach (var element in new FrameworkElement[] { sessionIdentity!, sessionMetrics!, controlCenterTrigger!, displayTabItems[displays.Current!.Value].Item })
            {
                Rect bounds = Bounds(element); Query(new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2), 1, element.GetType().Name + " remains HTCLIENT, not a drag target");
            }
            double lastTabRight = displayTabItems.Values.Max(t => Bounds(t.Item).Right), beforeStats = Bounds(sessionMetrics!).Left;
            Check(beforeStats - lastTabRight > 8, "wide multi-display titlebar retains usable empty space");
            Query(new Point((lastTabRight + beforeStats) / 2, 16), 2, "empty space after native display tabs is HTCAPTION");
            MediaStatus(JsonSerializer.SerializeToElement(new { type = "displays", current = 1, displays = new[] { new { index = 1, name = "Only screen", width = 1920, height = 1080, primary = true } } }));
            root.UpdateLayout(); await Task.Delay(100); root.UpdateLayout(); UpdateSessionCaptionRegions(); await Task.Delay(40);
            var onlyTab = displayTabItems[1];
            Check(displayTabs!.Visibility == Visibility.Visible && ReferenceEquals(displayTabs.SelectedItem, onlyTab.Item) && onlyTab.Label.Text == "屏幕 1",
                "a single screen uses a selected tab with its screen number");
            Rect singleTab = Bounds(onlyTab.Item);
            Query(new Point(singleTab.X + singleTab.Width / 2, 16), 1, "the single screen tab remains HTCLIENT");
            double left = Bounds(displayTabs).Right, right = Bounds(sessionMetrics!).Left;
            Check(right - left > 200, "the single screen tab leaves room to drag the titlebar");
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

    private async Task VerifyCloseEdgeForPreviewAsync(string evidence, Action<bool, string> check)
    {
        nint hwnd = OwnPreviewWindow();
        var toolbar = sessionCaptionBackground!;
        var close = (Button)sessionCaptionButtons!.Children[2];
        var closeSurface = (ContentPresenter)FindHeaderElement(close, "ContentPresenter")!;
        var originalSize = AppWindow.Size;
        var samples = new List<object>();
        bool coversEdge = true;
        try
        {
            foreach (int count in new[] { 1, 2, 8 })
            {
                var screens = Enumerable.Range(0, count).Select(index => new { index, name = $"Screen {index + 1}", width = 1920, height = 1080, primary = index == 0 });
                MediaStatus(JsonSerializer.SerializeToElement(new { type = "displays", current = 0, displays = screens }));
                foreach (int offset in new[] { 0, 1, 2, 3, 8, 17 })
                {
                    AppWindow.Resize(new Windows.Graphics.SizeInt32(originalSize.Width + offset, originalSize.Height));
                    await Task.Delay(75);
                    toolbar.UpdateLayout();
                    VisualStateManager.GoToState(close, "PointerOver", false);
                    var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
                    await bitmap.RenderAsync(toolbar);
                    if (!GetClientRect(hwnd, out var client)) throw new InvalidOperationException("Cannot measure the preview client area");
                    var buffer = await bitmap.GetPixelsAsync();
                    using var reader = Windows.Storage.Streams.DataReader.FromBuffer(buffer);
                    var pixels = new byte[checked((int)buffer.Length)];
                    reader.ReadBytes(pixels);
                    var expected = ((Microsoft.UI.Xaml.Media.SolidColorBrush)closeSurface.Background).Color;
                    var localBounds = closeSurface.TransformToVisual(toolbar).TransformBounds(new Rect(0, 0, closeSurface.ActualWidth, closeSurface.ActualHeight));
                    int rightPixel = client.Right - 1;
                    int row = bitmap.PixelHeight * 3 / 4;
                    int index = (row * bitmap.PixelWidth + rightPixel) * 4;
                    string pixel = rightPixel < bitmap.PixelWidth ? Convert.ToHexString(pixels.AsSpan(index, 4)) : "outside bitmap";
                    bool covered = rightPixel < bitmap.PixelWidth && pixels[index] == expected.B && pixels[index + 1] == expected.G &&
                        pixels[index + 2] == expected.R && pixels[index + 3] == 255;
                    coversEdge &= covered;
                    samples.Add(new { count, offset, clientWidth = client.Right, bitmapWidth = bitmap.PixelWidth, surfaceRight = localBounds.Right, toolbarWidth = toolbar.ActualWidth, pixel, covered });
                }
            }
        }
        finally
        {
            VisualStateManager.GoToState(close, "Normal", false);
            AppWindow.Resize(originalSize);
            await File.WriteAllTextAsync(Path.ChangeExtension(evidence, ".close-edge.json"), JsonSerializer.Serialize(samples));
        }
        check(coversEdge, "close hover reaches the last client pixel in single and multi-display layouts");
    }
}
