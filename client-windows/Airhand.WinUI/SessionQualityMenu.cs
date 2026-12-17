using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private ConnectionQuality requestedQuality = ConnectionQuality.Presets[1];
    private DispatcherQueueTimer? qualityChangeTimer;
    private readonly string menuScope = Guid.NewGuid().ToString("N");
    private readonly List<(RadioMenuFlyoutItem Item, Func<ConnectionQuality, bool> Selected)> qualityChoices = [];
    private readonly HashSet<string> localCodecs = ["h264"], peerCodecs = [];
    internal void SetRequestedQuality(ConnectionQuality value) { qualityChangeTimer?.Stop(); qualityDirty = false; requestedQuality = value with { Codec = CodecPolicy.Canonical(value.Codec) }; RefreshQualitySelection(); }
    internal void SetLocalCodecs(IEnumerable<string> codecs) { localCodecs.Clear(); foreach (var codec in codecs) localCodecs.Add(CodecPolicy.Canonical(codec)); }
    private void FitRequestedCodec()
    {
        if (peerCodecs.Count == 0) return;
        string codec = CodecPolicy.Fit(requestedQuality.Codec, localCodecs, peerCodecs);
        if (codec != requestedQuality.Codec) ChangeQuality(requestedQuality with { Codec = codec });
    }
    private void RefreshQualitySelection() { foreach (var (item, selected) in qualityChoices) item.IsChecked = selected(requestedQuality); }
    private void ChangeQuality(ConnectionQuality value, bool debounce = false)
    {
        if (closed || !value.IsValidSessionChange(requestedQuality) || value.SameSettings(requestedQuality)) return;
        requestedQuality = value; qualityDirty = true; RefreshQualitySelection();
        qualityChangeTimer ??= DispatcherQueue.CreateTimer(); qualityChangeTimer.IsRepeating = false; qualityChangeTimer.Interval = TimeSpan.FromMilliseconds(250);
        qualityChangeTimer.Stop();
        if (debounce)
        {
            // One timer handler for this window, not one handler per menu visit.
            if (!qualityTimerWired) { qualityChangeTimer.Tick += (_, _) => SendQuality(); qualityTimerWired = true; }
            qualityChangeTimer.Start();
        }
        else SendQuality();
    }
    private bool qualityTimerWired, qualityDirty;
    internal void FlushQuality() { qualityChangeTimer?.Stop(); if (qualityDirty) SendQuality(); }
    private void SendQuality()
    {
        if (closed || SessionId == 0) return;
        qualityDirty = false;
        RemoteAction?.Invoke("quality:" + JsonSerializer.Serialize(new { fps = requestedQuality.Fps, bitrateKbps = requestedQuality.BitrateKbps, maxShort = requestedQuality.MaxShort, adaptive = requestedQuality.Adaptive, codec = requestedQuality.Codec }));
    }
    private MenuFlyoutSubItem BuildQualityMenu(Func<string, string, string, bool, MenuFlyoutSubItem> branch)
    {
        qualityChoices.Clear();
        var menu = branch("quality", L.Text("画质", "Quality"), "sliders", SessionId != 0);
        RadioMenuFlyoutItem Radio(string text, string group, string id, Func<ConnectionQuality, bool> selected, Func<ConnectionQuality, ConnectionQuality> update)
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = menuScope + group, IsChecked = selected(requestedQuality) };
            AutomationProperties.SetAutomationId(item, id); item.Click += (_, _) => ChangeQuality(update(requestedQuality));
            qualityChoices.Add((item, selected)); PrepareMenuRow(item); return item;
        }
        foreach (var preset in ConnectionQuality.Presets)
        {
            var item = Radio($"{preset.DisplayName} · {ConnectionQuality.FormatBitrate(preset.BitrateKbps)}", "preset", "Menu.Quality.Preset." + preset.MaxShort + "." + preset.Fps + "." + preset.BitrateKbps,
                q => q.Fps == preset.Fps && q.BitrateKbps == preset.BitrateKbps && q.MaxShort == preset.MaxShort && q.Adaptive == preset.Adaptive,
                q => preset with { Codec = q.Codec });
            ToolTipService.SetToolTip(item, preset.DisplayDescription); menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var bitrate = new Slider { Minimum = 0, Maximum = 100, StepFrequency = .5, Value = ConnectionQuality.ToBitrateSlider(requestedQuality.BitrateKbps), MinWidth = 160 };
        AutomationProperties.SetName(bitrate, L.Text("自定义码率，0.5到100 Mbps", "Custom bitrate, 0.5–100 Mbps")); AutomationProperties.SetAutomationId(bitrate, "Menu.Quality.Bitrate");
        var valueText = Ui.Text(ConnectionQuality.FormatBitrate(requestedQuality.BitrateKbps), 11, true); valueText.MinWidth = 65;
        var bitrateRow = new Grid { ColumnSpacing = 8 }; bitrateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); bitrateRow.ColumnDefinitions.Add(new ColumnDefinition()); bitrateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var label = Ui.Text(L.Text("码率", "Bitrate"), 12); label.VerticalAlignment = valueText.VerticalAlignment = VerticalAlignment.Center;
        bitrateRow.Children.Add(label); Grid.SetColumn(bitrate, 1); bitrateRow.Children.Add(bitrate); Grid.SetColumn(valueText, 2); bitrateRow.Children.Add(valueText);
        bitrate.ValueChanged += (_, e) => { int kbps = ConnectionQuality.FromBitrateSlider(e.NewValue); valueText.Text = ConnectionQuality.FormatBitrate(kbps); ChangeQuality(requestedQuality with { Name = "自定义", BitrateKbps = kbps }, true); };
        var bitrateItem = new MenuFlyoutControlItem(bitrateRow, bitrate, L.Text("自定义码率", "Custom bitrate"));
        PrepareMenuRow(bitrateItem);
        menu.Items.Add(bitrateItem);
        foreach (int rate in ConnectionQuality.FrameRates) menu.Items.Add(Radio(rate + L.Text(" 帧", " fps"), "fps", "Menu.Quality.Fps." + rate, q => q.Fps == rate, q => q with { Name = "自定义", Fps = rate }));

        menu.Items.Add(new MenuFlyoutSeparator());
        var resolution = branch("quality-resolution", L.Text("传输分辨率", "Stream resolution"), "video", true);
        ToolTipService.SetToolTip(resolution, L.Text("仅缩放传输视频流以节省带宽，不改变被控端桌面排版与系统缩放", "Scale the video stream to save bandwidth while keeping the remote desktop layout and system scaling."));
        int srcW = displays.ActiveMonitor?.Width ?? 0, srcH = displays.ActiveMonitor?.Height ?? 0;
        foreach (int size in ConnectionQuality.VisibleStreamResolutions(srcW, srcH, requestedQuality.MaxShort))
            resolution.Items.Add(Radio(ConnectionQuality.FormatStreamResolution(size, srcW, srcH), "resolution", "Menu.Quality.Resolution." + size, q => q.MaxShort == size, q => q with { Name = "自定义", MaxShort = size }));
        var adaptive = new ToggleMenuFlyoutItem { Text = L.Text("自适应码率", "Adaptive bitrate"), IsChecked = requestedQuality.Adaptive };
        AutomationProperties.SetAutomationId(adaptive, "Menu.Quality.Adaptive");
        adaptive.Click += (_, _) => ChangeQuality(requestedQuality with { Adaptive = adaptive.IsChecked });
        PrepareMenuRow(adaptive);
        var codecs = branch("quality-codec", L.Text("编码格式", "Codec"), "cpu", true);
        foreach (var (codec, name) in new[] { ("av1", "AV1"), ("h265", "H.265 / HEVC"), ("h264", "H.264") })
        {
            var item = Radio(name, "codec", "Menu.Quality.Codec." + codec, q => q.Codec == codec, q => q with { Codec = codec });
            item.IsEnabled = localCodecs.Contains(codec) && peerCodecs.Contains(codec);
            if (!item.IsEnabled) ToolTipService.SetToolTip(item, !localCodecs.Contains(codec) ? L.Text("本机没有此解码器", "No compatible decoder on this device") : L.Text("对端尚未报告支持此编码格式", "The remote device has not reported support for this codec"));
            codecs.Items.Add(item);
        }
        menu.Items.Add(codecs);
        menu.Items.Add(resolution);
        menu.Items.Add(adaptive);
        return menu;
    }
}
