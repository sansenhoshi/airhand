using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Airhand.WinUI;

internal sealed partial class ConsoleWindow
{
    private readonly bool uiPreview = Environment.GetCommandLineArgs().Contains("--ui-preview");
    internal void VerifyConsoleLanguages()
    {
        var captionButtons = workspaceTitlebar!.Children.OfType<Panel>().SelectMany(panel => panel.Children.OfType<Button>()).ToArray();
        if (captionButtons.Length != 2 || captionButtons.Any(button =>
            button.Width != 46 || button.Height != ConsoleTitleHeight || button.Content is not Microsoft.UI.Xaml.Controls.FontIcon { FontSize: 12, IsTextScaleFactorEnabled: false }))
            throw new InvalidOperationException("The console caption glyphs must keep 12 DIP text and the full 46 by 40 DIP hit targets.");

        if (temporaryControl.IsOn || temporaryHint.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Temporary control must default to off.");
        temporaryControl.IsOn = true;
        TryFillInvitation("airhand://connect?code=123456&pairing=654321");
        var expectedQuality = lastCustom with { Fps = 90 };
        draftQuality = lastCustom = expectedQuality;
        customSelected = draftQualityEdited = syncingQuality = true;
        try { LoadCustomQuality(expectedQuality); }
        finally { syncingQuality = false; }
        RenderQuality();
        foreach (string tag in new[] { L.Chinese, L.English, L.Chinese })
        {
            ShowSettings();
            L.Apply(tag);
            string header = tag == L.Chinese ? "界面语言" : "Display language";
            string navigation = tag == L.Chinese ? "远程连接" : "Remote access";
            if (root.Language != tag || selectedPage != "settings" || !Equals(settingsLanguageChoice?.Header, header) ||
                !Equals(connectNavigation?.Content, navigation) || code.Text != "123456" || pairing.Text != "654321")
                throw new InvalidOperationException("Switching the console language did not update settings and navigation or preserve the invitation draft: " + tag);
            selectedPage = "connect";
            RenderPage();
            if (!temporaryControl.IsOn || temporaryHint.Visibility != Visibility.Visible ||
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(temporaryControl) != (tag == L.Chinese ? "临时控制" : "Temporary control") ||
                !temporaryHint.Text.Contains(tag == L.Chinese ? "我的设备" : "My devices"))
                throw new InvalidOperationException("The temporary switch and hint must follow the language and preserve the draft: " + tag);
            var card = (Microsoft.UI.Xaml.Controls.StackPanel)connectCard!.Child;
            var options = card.Children.OfType<Microsoft.UI.Xaml.Controls.Grid>().Single(g => g.Children.Contains(temporaryHint));
            const int rowWidth = 656;
            options.Measure(new Windows.Foundation.Size(rowWidth, double.PositiveInfinity));
            options.Arrange(new Windows.Foundation.Rect(0, 0, rowWidth, options.DesiredSize.Height));
            var position = temporaryControl.TransformToVisual(options).TransformPoint(new Windows.Foundation.Point());
            if (temporaryControl.ActualWidth != 40 || Math.Abs(position.X + temporaryControl.ActualWidth - rowWidth) > 1 ||
                temporaryHint.ActualWidth < 100 || options.ActualHeight > 36)
                throw new InvalidOperationException($"Unexpected temporary switch layout ({tag}): row={options.ActualHeight}, hint={temporaryHint.ActualWidth}, x={position.X}, switch={temporaryControl.ActualWidth}.");
            string qualityHeader = tag == L.Chinese ? "画质预设" : "Quality presets";
            string resolutionHeader = tag == L.Chinese ? "传输分辨率上限" : "Maximum resolution";
            if (!Equals(qualityChoices.Header, qualityHeader) || !Equals(customResolution?.Header, resolutionHeader) ||
                pairingArea.Visibility != Visibility.Visible || !customSelected || draftQuality != expectedQuality || customFps?.Value != 90)
                throw new InvalidOperationException("The connection page lost localized labels or its custom quality draft after returning from settings: " + tag);
        }
        var pending = pendingTemporary = new TemporaryControl(code.Text);
        TemporaryConnectionStarted(new TemporaryControl(code.Text));
        if (!temporaryControl.IsOn) throw new InvalidOperationException("Another session cleared this draft.");
        TemporaryConnectionStarted(pending);
        if (temporaryControl.IsOn || pendingTemporary is not null || temporaryHint.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("A successful temporary connection must reset only its own switch.");
    }
    // Visual fixtures never start the core, load identities, or send commands.
    internal async Task PreparePreviewAsync(string scenario, string theme, int width, int height, string evidence)
    {
        if (!uiPreview || shell.IsReady) throw new InvalidOperationException("UI fixture requires a core-free preview process");
        try
        {
            if (!root.IsLoaded)
            {
                var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                RoutedEventHandler handler = (_, _) => loaded.TrySetResult(); root.Loaded += handler;
                try { await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5)); } finally { root.Loaded -= handler; }
            }
            Ui.SetTheme(theme == "dark" ? ElementTheme.Dark : ElementTheme.Light); Ui.Resize(this, width, height);
            var assertions = new List<string>();
            void Check(bool condition, string name) { if (!condition) throw new InvalidOperationException(name); assertions.Add(name); }
            TryFillInvitation("airhand://connect?code=123456&pairing=654321");
            Check(code.Text == "123456" && pairing.Text == "654321" && pairingArea.Visibility == Visibility.Visible, "invitation fills one draft and expands pairing");
            importFeedback.Visibility = Visibility.Collapsed;
            const string invalidInvite = "airhand://connect?code=111111&server=evil";
            TryFillInvitation(invalidInvite);
            Check(code.Text == "123456" &&
                importFeedback.Visibility == Visibility.Visible && importFeedback.Text.Contains(L.Text("参数", "parameter")), "invalid invitation shows inline rejection without overwriting draft");
            code.Text = "012345"; UpdateState(); Check(!connect.IsEnabled, "leading zero cannot connect");
            code.Text = ""; pairing.Text = ""; pairingArea.Visibility = importFeedback.Visibility = Visibility.Collapsed;
            selectedPage = scenario == "settings" ? "settings" : scenario == "local" ? "local" : "connect";
            if (scenario == "pairing") TryFillInvitation("123456 654321");
            if (scenario is "device" or "devices" or "confirm")
            {
                deviceList = JsonSerializer.SerializeToElement(new[] { new { code = "123456", alias = "设计工作站", name = "DESIGN-PC", os = "Windows 11", lastUsed = 1 }, new { code = "234567", alias = "用于检查长设备名称是否截断的工作电脑 — Windows", name = "LONG-NAME-PC", os = "Windows 11", lastUsed = 0 } });
                RenderDevices(); Check(deviceNavigationItems.Count == 2 && Equals(devicesNavigationHeader.Content, L.Text("我的设备 · 2", "My devices · 2")), "saved devices are native navigation items with their count");
                if (scenario is "device" or "confirm") { selectedDevice = "123456"; selectedPage = "device"; }
            }
            RenderPage(); RenderDevices(); if (selectedPage == "connect" && !offscreenConsolePreview) code.Focus(FocusState.Programmatic); await Task.Delay(400);
            Check(Math.Abs(root.ActualWidth - width) <= .8 && Math.Abs(root.ActualHeight - height) <= .8, "measured XAML client size matches requested DIP size");
            if (homeCards is not null)
            {
                Check(homeCards.Children.IndexOf(connectCard!) == 0 && homeCards.Children.IndexOf(hostCard!) == 1, "connection precedes local access in the vertical layout");
                Check(connectCard!.ActualWidth > 250 && hostCard!.ActualWidth > 250, "cards retain usable input width");
            }
            if (scenario == "confirm") { var dialog = RemovalDialog("设计工作站"); Check(dialog.DefaultButton == Microsoft.UI.Xaml.Controls.ContentDialogButton.Close, "dangerous action defaults to cancel"); _ = dialog.ShowAsync(); await Task.Delay(300); }
            Check(root.ActualTheme == (theme == "dark" ? ElementTheme.Dark : ElementTheme.Light), "native theme applied");
            Check(workspaceNavigation!.AutoSuggestBox is null, "native device navigation has no search box");
            Check(!shell.IsReady && shell.SessionCount == 0, "fixture started no core or sessions");
            if (scenario == "console-navigation") assertions.AddRange(await VerifyConsoleNavigationForPreviewAsync(evidence));
            if (scenario == "settings") assertions.AddRange(await VerifySettingsForPreviewAsync(evidence));
            if (Environment.GetCommandLineArgs().Contains("--capture-xaml"))
            {
                var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap(); await bitmap.RenderAsync(root);
                var buffer = await bitmap.GetPixelsAsync(); byte[] pixels = new byte[checked((int)buffer.Length)];
                using (var reader = Windows.Storage.Streams.DataReader.FromBuffer(buffer)) reader.ReadBytes(pixels);
                var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(evidence)!);
                var file = await folder.CreateFileAsync(Path.GetFileNameWithoutExtension(evidence) + ".png", Windows.Storage.CreationCollisionOption.ReplaceExisting);
                using var stream = await file.OpenAsync(Windows.Storage.FileAccessMode.ReadWrite);
                var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
                encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96 * root.XamlRoot.RasterizationScale, 96 * root.XamlRoot.RasterizationScale, pixels); await encoder.FlushAsync();
            }
            await File.WriteAllTextAsync(evidence, JsonSerializer.Serialize(new { exitCode = 0, visualFixture = true, hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this).ToInt64(), scenario, theme, width = root.ActualWidth, height = root.ActualHeight, assertions }, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception error) { await File.WriteAllTextAsync(evidence, JsonSerializer.Serialize(new { exitCode = 1, visualFixture = true, error = error.ToString() })); }
    }
}
