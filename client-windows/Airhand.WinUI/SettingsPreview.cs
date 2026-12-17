using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Airhand.WinUI;

internal sealed partial class ConsoleWindow
{
    private async Task<string[]> VerifySettingsForPreviewAsync(string evidence)
    {
        var checks = new List<string>();
        void Check(bool valid, string name) { if (!valid) throw new InvalidOperationException(name); checks.Add(name); }
        Check(uiPreview && AutomationLease.Active && !shell.IsReady && shell.SessionCount == 0, "settings fixture has no core, identity write or sessions");
        Check(settingsSourceChoices.Count == 2 && settingsSourceChoices.All(r => r.IsChecked != true), "source mode has two explicit choices and no selected default");
        Check(settingsSourceChoices.All(r => !r.IsEnabled), "read-only fixture cannot select a runtime identity");
        Check(lockOnEndSetting is { IsOn: true, IsEnabled: false } && terminalSetting is { IsOn: false, IsEnabled: false }, "host values are distinct and unavailable fixture controls cannot write");
        Check(debugModeSetting is { IsOn: false, IsEnabled: false } && AutomationProperties.GetAutomationId(debugModeSetting) == "Settings.DebugMode",
            "debug logging is exposed as an automation-addressable setting and read-only preview cannot toggle it");
        Check(exportDiagnosticsButton is { IsEnabled: false } && AutomationProperties.GetAutomationId(exportDiagnosticsButton) == "Settings.ExportDiagnostics" &&
            diagnosticsHostState?.Text == L.Text("被控端日志已关闭", "Host diagnostics are disabled"),
            "diagnostic export and separate service logging status reflect the fixture");
        Check(Equals(lockOnEndSetting?.OnContent, L.Text("开", "On")) && Equals(terminalSetting?.OffContent, L.Text("关", "Off")),
            "toggle switches use labels in the selected display language");
        Check(settingsDefaultFps is { Minimum: 1, Maximum: 120, Value: 60 }, "default custom FPS retains 1 to 120 bounds");
        Check(settingsDefaultBitrate is { Minimum: .1, Maximum: 100, Value: 8 }, "new draft custom bitrate is 0.1 to 100 Mbps");
        Check(settingsQualityChoice is { SelectedIndex: 5 }, "settings exposes a real custom default quality editor");
        Check(settingsLanguageChoice is { IsEnabled: false } language &&
            Equals(language.Header, L.Text("界面语言", "Display language")) &&
            language.ItemsSource is string[] labels &&
            labels.SequenceEqual(new[] { L.Text("跟随系统", "System default"), "简体中文", "English" }),
            "display language offers the system default and both languages in their own script");
        Check(settingsServerAddress?.Text == L.Format("服务器地址：{0}", "Server address: {0}", "••••••"), "server address starts masked");
        Check(settingsPairing?.Text == "••• •••", "pairing starts hidden");
        Check(!page.Children.OfType<Button>().Any(), "settings omits redundant bottom lifecycle buttons");
        Check(home is not null && home.ScrollableHeight > 0, "settings uses native scrolling instead of a fixed panel");
        if (home is not null)
        {
            try
            {
                foreach (var (fraction, label) in new[] { (0d, "top"), (.5d, "middle"), (1d, "bottom") })
                {
                    home.ChangeView(null, home.ScrollableHeight * fraction, null, true); await Task.Delay(150);
                    await CaptureSettingsPreviewAsync(Path.Combine(Path.GetDirectoryName(evidence)!, Path.GetFileNameWithoutExtension(evidence) + "-" + label + ".png"));
                }
            }
            finally { home.ChangeView(null, 0, null, true); }
        }
        return checks.ToArray();
    }
    private async Task CaptureSettingsPreviewAsync(string path)
    {
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap(); await bitmap.RenderAsync(root);
        var buffer = await bitmap.GetPixelsAsync(); byte[] pixels = new byte[checked((int)buffer.Length)];
        using (var reader = Windows.Storage.Streams.DataReader.FromBuffer(buffer)) reader.ReadBytes(pixels);
        var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(path)!);
        var file = await folder.CreateFileAsync(Path.GetFileName(path), Windows.Storage.CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(Windows.Storage.FileAccessMode.ReadWrite);
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96 * root.XamlRoot.RasterizationScale, 96 * root.XamlRoot.RasterizationScale, pixels); await encoder.FlushAsync();
    }
}
