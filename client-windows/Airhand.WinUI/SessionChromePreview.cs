using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    // App-owned UI assertions exercise real native menu presenters/automation
    // peers. No authenticated core, physical input, clipboard or microphone.
    internal async Task<string[]> VerifyControlCenterForPreviewAsync(string evidence)
    {
        if (!Environment.GetCommandLineArgs().Contains("--ui-preview") || captureInput) throw new InvalidOperationException("Isolated UI fixture only");
        var menu = controlCenterFlyout ?? throw new InvalidOperationException("Menu did not open");
        var checks = new List<string>(); var actions = new List<string>();
        void Check(bool value, string text) { if (!value) throw new InvalidOperationException(text); checks.Add(text); }
        void Observe(string action) => actions.Add(action);
        RemoteAction += Observe;
        try
        {
            Check(chromeMenuOpen && menu.IsOpen, "native cascade opens with local input fenced");
            Check(menu.Items.OfType<MenuFlyoutSubItem>().Count() == 8, "main menu retains setting categories and exposes clipboard/files, tool shortcuts and pointer modes");
            Check(controlCenterBranches["pointer"].Items.OfType<RadioMenuFlyoutItem>().Count() == 3, "native pointer menu exposes automatic, desktop and Raw Input game modes");
            var root = MenuPresenter(menu.Items[0]);
            Check(HasReadableMenuSurface(root), "main menu uses an opaque, contrasting themed surface");
            Check(double.IsNaN(root.Width) && double.IsNaN(root.Height), "main menu uses content-sized dimensions");
            await CaptureTreeAsync(root, Path.ChangeExtension(evidence, ".main.png"));
            var quality = controlCenterBranches["quality"];
            await ExpandMenuAsync(quality);
            Check(quality.Items.Contains(controlCenterBranches["quality-resolution"]) && controlCenterBranches["quality-resolution"].Text == "传输分辨率", "stream resolution is promoted directly to the quality menu without short-edge jargon");
            Check(quality.Items.Contains(controlCenterBranches["quality-custom"]), "quality includes an actual custom submenu");
            var rates = quality.Items.OfType<RadioMenuFlyoutItem>().Where(i => i.GroupName.EndsWith("fps", StringComparison.Ordinal)).ToArray();
            CheckMarkerAlignment(rates[0], controlCenterBranches["quality-custom"]);
            CheckMarkerAlignment(rates[0], controlCenterBranches["quality-resolution"]);
            Check(rates.Any(i => i.Text == "120 帧") && rates.All(i => i.Text != "144 帧"), "frame-rate menu uses supported protocol values");
            await ExpandMenuAsync(controlCenterBranches["quality-custom"]);
            var custom = controlCenterBranches["quality-custom"];
            Check(!custom.Items.Contains(controlCenterBranches["quality-resolution"]), "stream resolution is no longer buried at level 4 inside custom");
            Check(custom.Items.OfType<MenuFlyoutControlItem>().Any(i => i.Text == "自定义码率") && custom.Items.OfType<MenuFlyoutControlItem>().Any(i => i.Text == "自定义帧率"), "custom contains bitrate and numeric frame-rate editors");
            await CaptureTreeAsync(MenuPresenter(custom.Items[0]), Path.ChangeExtension(evidence, ".custom.png"));
            var window = controlCenterBranches["window"];
            var zoomMenu = window.Items.OfType<MenuFlyoutSubItem>().Single(i => i.Text == "本地放大");
            Check(zoomMenu.Items.OfType<RadioMenuFlyoutItem>().Select(i => i.Text).SequenceEqual(new[] { "150%", "200%", "250%", "300%", "350%", "400%" }), "viewport menu retains every Tauri magnification step");
            await ExpandMenuAsync(window);
            var windowPresenter = MenuPresenter(window.Items[0]);
            Check(HasReadableMenuSurface(windowPresenter), "second-level menu uses an opaque, contrasting themed surface");
            Check(double.IsNaN(windowPresenter.Width) && double.IsNaN(windowPresenter.Height), "submenu has its own automatic width and height");
            double shortWidth = windowPresenter.ActualWidth, rootWidth = root.ActualWidth;
            var fit = (MenuFlyoutItem)window.Items[0]; string label = fit.Text;
            fit.Text = "按内容自动扩展宽度的较长菜单选项"; await Task.Delay(220);
            Check(windowPresenter.ActualWidth > shortWidth + 8, "a longer child label grows only its own menu");
            Check(Math.Abs(root.ActualWidth - rootWidth) < 1, "growing a submenu does not stretch the main menu");
            fit.Text = label; await Task.Delay(220);
            await CaptureTreeAsync(root, Path.ChangeExtension(evidence, ".window-main.png"));
            await CaptureTreeAsync(windowPresenter, Path.ChangeExtension(evidence, ".window.png"));
            var audio = controlCenterBranches["audio"];
            await ExpandMenuAsync(audio);
            var audioPresenter = MenuPresenter(audio.Items[0]);
            CheckMarkerAlignment(audio.Items.OfType<ToggleMenuFlyoutItem>().First(), controlCenterBranches["volume"]);
            Check(ExpandProvider(window).ExpandCollapseState == Microsoft.UI.Xaml.Automation.ExpandCollapseState.Collapsed, "changing category closes the previous submenu");
            double shortHeight = audioPresenter.ActualHeight;
            var extras = new List<MenuFlyoutItem>();
            for (int i = 0; i < 7; i++) { var extra = new MenuFlyoutItem { Text = "尺寸验证选项 " + i, IsEnabled = false }; PrepareMenuRow(extra); audio.Items.Add(extra); extras.Add(extra); }
            await Task.Delay(220);
            Check(audioPresenter.ActualHeight > shortHeight + 8, "menu height follows the number of items");
            Check(audioPresenter.ActualHeight <= audioPresenter.MaxHeight + 1, "only available-space bounds cap the menu");
            if (((FrameworkElement)Content).ActualHeight <= 350)
            {
                var scroll = FindMenuScroll(audioPresenter) ?? throw new InvalidOperationException("No native menu scroller");
                Check(scroll.ScrollableHeight > 0, "overflowing small-window menus provide native scrolling");
                scroll.ChangeView(null, scroll.ScrollableHeight, null, true); await Task.Delay(80);
                Check(scroll.VerticalOffset > 0, "overflow menu items remain reachable");
                scroll.ChangeView(null, 0, null, true);
            }
            foreach (var extra in extras) audio.Items.Remove(extra);
            await Task.Delay(220);
            await CaptureTreeAsync(audioPresenter, Path.ChangeExtension(evidence, ".audio.png"));
            await ExpandMenuAsync(controlCenterBranches["volume"]);
            var volumePresenter = MenuPresenter(controlCenterBranches["volume"].Items[0]);
            Check(HasReadableMenuSurface(volumePresenter), "third-level menu uses an opaque, contrasting themed surface");
            Check(menuVolume is not null && menuVolume.IsLoaded, "volume is hosted in its own native third-level menu");
            Check(actions.Count == 0, "opening and measuring menus sends no session command");
            Check(menuVolume!.Minimum == 0 && menuVolume.Maximum == 100 && actions.Count == 0, "read-only verification leaves volume and remote actions unchanged");
            Check(((Grid)((MenuFlyoutControlItem)controlCenterBranches["volume"].Items[0]).Tag).Children.OfType<TextBlock>().Any(t => t.Text == "音量"), "volume editor includes its visible label");
            Check(Math.Abs(volumePresenter.ActualWidth - root.ActualWidth) > 8 || Math.Abs(audioPresenter.ActualWidth - root.ActualWidth) > 8, "different menu levels are not forced to share a width");
            await CaptureTreeAsync(root, Path.ChangeExtension(evidence, ".volume-main.png"));
            await CaptureTreeAsync(audioPresenter, Path.ChangeExtension(evidence, ".volume-audio.png"));
            await CaptureTreeAsync(volumePresenter, Path.ChangeExtension(evidence, ".volume.png"));
            menu.Hide(); await Task.Delay(180);
            Check(!chromeMenuOpen, "closing the cascade releases its local input fence");
            PreviewControlCenter(); await Task.Delay(220);
            Check(controlCenterBranches["window"].IsLoaded && menu.IsOpen, "the cascade can be opened again");
            menu.Hide(); await Task.Delay(100);
            MediaStatus(System.Text.Json.JsonSerializer.SerializeToElement(new { type = "privacy", state = "unavailable" }));
            PreviewControlCenter(); await Task.Delay(220);
            await ExpandMenuAsync(controlCenterBranches["privacy"]);
            Check(privacyToggle is { IsEnabled: false, IsChecked: false } && privacyStateRow!.Text.Contains("暂不可用", StringComparison.Ordinal), "peer-reported unavailable privacy has a visible disabled native toggle and reason");
            await CaptureTreeAsync(MenuPresenter(privacyToggle!), Path.ChangeExtension(evidence, ".privacy.png"));
            MediaStatus(System.Text.Json.JsonSerializer.SerializeToElement(new { type = "privacy", state = "on" }));
            Check(privacyToggle is { IsEnabled: true, IsChecked: true } && peerFeedbackItems.ContainsKey("privacy"), "peer privacy changes refresh the open menu and persistent notice");
            MediaStatus(System.Text.Json.JsonSerializer.SerializeToElement(new { type = "privacy", state = "failed", detail = "fixture driver reason" }));
            Check(privacyToggle is { IsChecked: false } && peerFeedbackItems["privacy"].Error && peerFeedbackItems["privacy"].Message.Contains("fixture driver reason", StringComparison.Ordinal), "privacy failure retains the remote reason and confirmed inactive state");
            MediaStatus(System.Text.Json.JsonSerializer.SerializeToElement(new { type = "privacy", state = "futureState" }));
            Check(privacyBranch!.Visibility == Visibility.Collapsed && !peerFeedbackItems.ContainsKey("privacy"), "unknown future privacy states cannot leave a usable old menu");
            menu.Hide(); await Task.Delay(100);
            SetPreviewLocalResolution(1920, 1080);
            MediaStatus(System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                type = "displays",
                current = 0,
                displays = new[]
                {
                    new
                    {
                        index = 0,
                        name = "DISPLAY1",
                        label = "LQ25F240L",
                        width = 2560,
                        height = 1440,
                        primary = true,
                        nativeMode = new { width = 2560, height = 1440 },
                        modes = new[] { new { width = 2560, height = 1440 }, new { width = 1920, height = 1080 }, new { width = 1280, height = 720 } },
                        scalePercent = 125,
                        recommendedScalePercent = 125,
                        scales = new[] { 100, 125, 150, 175, 200, 225 }
                    }
                }
            }));
            PreviewControlCenter(); await Task.Delay(220);
            var displayBranch = controlCenterBranches["displays"];
            Check(displayBranch.Text == "显示屏 1 (LQ25F240L)", "single display branch shows model label like Image 2");
            await ExpandMenuAsync(displayBranch);
            var displayRadios = displayBranch.Items.OfType<RadioMenuFlyoutItem>().ToArray();
            Check(displayRadios.Any(i => i.Text == "跟随当前显示屏 (1920 × 1080)" && !i.IsChecked) &&
                  displayRadios.Any(i => i.Text == "跟随被控端 (2560 × 1440)" && i.IsChecked) &&
                  displayRadios.Any(i => i.Text == "缩放 125% (推荐)" && i.IsChecked) &&
                  controlCenterBranches.ContainsKey("display-resolutions") &&
                  controlCenterBranches.ContainsKey("display-scales"),
                  "display menu exposes follow-local, follow-remote, other resolutions, recommended DPI scale and other scales");
            CheckMarkerAlignment(displayRadios[0], controlCenterBranches["display-resolutions"]);
            await CaptureTreeAsync(MenuPresenter(displayRadios[0]), Path.ChangeExtension(evidence, ".displays.png"));
            await ExpandMenuAsync(controlCenterBranches["quality"]);
            await ExpandMenuAsync(controlCenterBranches["quality-resolution"]);
            var streamResChoices = controlCenterBranches["quality-resolution"].Items.OfType<RadioMenuFlyoutItem>().Select(i => i.Text).ToArray();
            Check(streamResChoices.SequenceEqual(new[] { "720p (1280 × 720)", "1080p (1920 × 1080)", "1440p (2560 × 1440)", "原始分辨率 (2560 × 1440)" }),
                  "promoted stream resolution submenu shows actual aspect-ratio dimensions and omits redundant 4K");
            await CaptureTreeAsync(MenuPresenter(controlCenterBranches["quality-resolution"].Items[0]), Path.ChangeExtension(evidence, ".stream-res.png"));
            return checks.ToArray();
        }
        finally { RemoteAction -= Observe; }
    }
    private static Microsoft.UI.Xaml.Automation.Provider.IExpandCollapseProvider ExpandProvider(MenuFlyoutSubItem item)
    {
        var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.FromElement(item)
            ?? Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(item);
        return (Microsoft.UI.Xaml.Automation.Provider.IExpandCollapseProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.ExpandCollapse);
    }
    private static async Task ExpandMenuAsync(MenuFlyoutSubItem item) { ExpandProvider(item).Expand(); await Task.Delay(220); }
    private static void CheckMarkerAlignment(MenuFlyoutItemBase choice, MenuFlyoutItemBase iconRow)
    {
        // Measure the rendered labels, not just the resource keys.
        static double LabelStart(MenuFlyoutItemBase row)
        {
            var label = HeaderElements(row).OfType<TextBlock>().First(t => t.Name == "TextBlock");
            return label.TransformToVisual(row).TransformPoint(new Windows.Foundation.Point()).X;
        }
        double choiceStart = LabelStart(choice), iconStart = LabelStart(iconRow);
        if (Math.Abs(choiceStart - iconStart) > 2 || choiceStart > 50 || iconStart > 50)
            throw new InvalidOperationException($"Submenu labels must share one marker column: {choiceStart:F1}/{iconStart:F1} DIPs.");
    }
    private static bool HasReadableMenuSurface(MenuFlyoutPresenter presenter)
    {
        if (presenter.Background is not Microsoft.UI.Xaml.Media.SolidColorBrush background ||
            presenter.Foreground is not Microsoft.UI.Xaml.Media.SolidColorBrush foreground ||
            background.Color.A != 255 || background.Opacity != 1 || presenter.Opacity != 1) return false;
        static double Linear(double component) => component <= 0.04045 ? component / 12.92 : Math.Pow((component + 0.055) / 1.055, 2.4);
        static double Luminance(double r, double g, double b) => 0.2126 * Linear(r / 255) + 0.7152 * Linear(g / 255) + 0.0722 * Linear(b / 255);
        var bg = background.Color; var fg = foreground.Color;
        double alpha = fg.A / 255d * foreground.Opacity;
        double backgroundLight = Luminance(bg.R, bg.G, bg.B);
        double textLight = Luminance(bg.R + (fg.R - bg.R) * alpha, bg.G + (fg.G - bg.G) * alpha, bg.B + (fg.B - bg.B) * alpha);
        return (Math.Max(textLight, backgroundLight) + 0.05) / (Math.Min(textLight, backgroundLight) + 0.05) >= 4.5;
    }
    private static MenuFlyoutPresenter MenuPresenter(DependencyObject item)
    {
        for (DependencyObject? parent = item; parent is not null; parent = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(parent)) if (parent is MenuFlyoutPresenter presenter) return presenter;
        throw new InvalidOperationException("Native menu presenter not loaded");
    }
    private static ScrollViewer? FindMenuScroll(DependencyObject element)
    {
        if (element is ScrollViewer scroll) return scroll;
        for (int i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(element); i++) if (FindMenuScroll(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(element, i)) is ScrollViewer found) return found;
        return null;
    }
    private static async Task CaptureTreeAsync(FrameworkElement element, string path)
    {
        var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.FromElement(element) ?? Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(element);
        var bounds = peer?.GetBoundingRectangle() ?? new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight);
        await File.WriteAllTextAsync(path + ".bounds.json", System.Text.Json.JsonSerializer.Serialize(new { x = bounds.X, y = bounds.Y, width = bounds.Width, height = bounds.Height }));
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap(); await bitmap.RenderAsync(element);
        var buffer = await bitmap.GetPixelsAsync(); byte[] pixels = new byte[checked((int)buffer.Length)];
        using (var reader = Windows.Storage.Streams.DataReader.FromBuffer(buffer)) reader.ReadBytes(pixels);
        var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(path)!);
        var file = await folder.CreateFileAsync(Path.GetFileName(path), Windows.Storage.CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(Windows.Storage.FileAccessMode.ReadWrite);
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96 * element.XamlRoot.RasterizationScale, 96 * element.XamlRoot.RasterizationScale, pixels); await encoder.FlushAsync();
    }
}
