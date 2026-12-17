using System.Text.Json;

namespace Airhand.WinUI;

internal readonly record struct RemoteResolution(int Width, int Height)
{
    internal bool IsValid => Width > 0 && Height > 0;
    public override string ToString() => $"{Width} × {Height}";
}

internal sealed record RemoteDisplay(
    int Index,
    string Name,
    int Width,
    int Height,
    bool Primary,
    string Label = "",
    RemoteResolution[]? Modes = null,
    RemoteResolution? NativeMode = null,
    int ScalePercent = 0,
    int RecommendedScalePercent = 0,
    int[]? Scales = null)
{
    internal RemoteResolution[] AvailableModes => Modes ?? [];
    internal int[] AvailableScales => Scales ?? [];
    internal RemoteResolution CurrentMode => new(Width, Height);
    internal RemoteResolution EffectiveNativeMode => NativeMode is { IsValid: true } native ? native : CurrentMode;
    internal bool SupportsResolutionChange => AvailableModes.Length > 0;
    internal bool SupportsScaleChange => AvailableScales.Length > 0;
    internal bool CanUseResolution(RemoteResolution mode) =>
        mode.IsValid && (AvailableModes.Contains(mode) || EffectiveNativeMode == mode || CurrentMode == mode);
    internal string FormatScaleChoice(int scale) =>
        scale == RecommendedScalePercent ? L.Format("缩放 {0}% (推荐)", "Scale {0}% (recommended)", scale) : L.Format("缩放 {0}%", "Scale {0}%", scale);
    internal (int[] Primary, int[] Extra) PartitionScales()
    {
        var all = AvailableScales.Where(s => s is >= 50 and <= 1000).Distinct().OrderBy(s => s).ToArray();
        return (all.Where(s => s <= 200).ToArray(), all.Where(s => s > 200).ToArray());
    }
}

internal sealed class SessionDisplayState
{
    internal RemoteDisplay[] Displays { get; private set; } = [];
    internal int? Current { get; private set; }
    internal int? Pending { get; private set; }
    internal int Position(int index) => Array.FindIndex(Displays, d => d.Index == index) + 1;
    internal RemoteDisplay? ActiveMonitor
    {
        get
        {
            int? target = Pending ?? Current;
            if (target is int index && Displays.FirstOrDefault(d => d.Index == index) is { } found) return found;
            return Displays.Length == 1 ? Displays[0] : null;
        }
    }
    internal string Caption => Displays.Length == 0 ? L.Text("显示器待报告", "Waiting for displays") : Pending is int requested ? L.Format("切至 {0}/{1}…", "Switching to {0}/{1}…", Position(requested), Displays.Length) : Current is int current ? L.Format("显示器 {0}/{1}", "Display {0}/{1}", Position(current), Displays.Length) : L.Format("{0} 个显示器", "Displays: {0}", Displays.Length);
    internal string MenuTitle
    {
        get
        {
            if (Displays.Length == 0) return L.Text("显示屏待报告", "Waiting for displays");
            if (Pending is int requested) return L.Format("切至显示屏 {0}/{1}…", "Switching to display {0}/{1}…", Position(requested), Displays.Length);
            if (ActiveMonitor is { } active)
            {
                int pos = Position(active.Index);
                string prefix = Displays.Length == 1 ? L.Format("显示屏 {0}", "Display {0}", pos) : L.Format("显示屏 {0}/{1}", "Display {0}/{1}", pos, Displays.Length);
                if (!string.IsNullOrWhiteSpace(active.Label)) return $"{prefix} ({active.Label.Trim()})";
                return Displays.Length == 1 && active.Width > 0 && active.Height > 0 ? $"{prefix} ({active.Width} × {active.Height})" : prefix;
            }
            return L.Format("{0} 个显示屏", "Displays: {0}", Displays.Length);
        }
    }
    internal void Reset() { Displays = []; Current = Pending = null; }
    internal void SetLocalSelection(int current, int? pending)
    {
        if (!Displays.Any(d => d.Index == current) || pending is int target && !Displays.Any(d => d.Index == target))
            throw new InvalidOperationException("Local display selection must use confirmed display identities.");
        Current = current; Pending = pending;
    }
    internal void Read(JsonElement value)
    {
        if (!value.TryGetProperty("displays", out var list) || list.ValueKind != JsonValueKind.Array) return;
        var displays = new List<RemoteDisplay>();
        foreach (var item in list.EnumerateArray())
        {
            if (!item.TryGetProperty("index", out var id) || !id.TryGetInt32(out int index) || index is < 0 or > 255 || displays.Any(d => d.Index == index)) continue;
            string name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "";
            string label = item.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString()!.Trim() : "";
            int Number(string key) => item.TryGetProperty(key, out var v) && v.TryGetInt32(out int number) ? Math.Max(0, number) : 0;
            static RemoteResolution? ReadMode(JsonElement element)
            {
                if (element.ValueKind != JsonValueKind.Object) return null;
                if (!element.TryGetProperty("width", out var wProp) || !wProp.TryGetInt32(out int w) || w is < 1 or > 16384) return null;
                if (!element.TryGetProperty("height", out var hProp) || !hProp.TryGetInt32(out int h) || h is < 1 or > 16384) return null;
                return new RemoteResolution(w, h);
            }
            var modes = new List<RemoteResolution>();
            if (item.TryGetProperty("modes", out var modesProp) && modesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in modesProp.EnumerateArray())
                {
                    if (ReadMode(m) is { } parsed && !modes.Contains(parsed)) modes.Add(parsed);
                }
            }
            RemoteResolution? nativeMode = item.TryGetProperty("nativeMode", out var nativeProp) ? ReadMode(nativeProp) : null;
            int scalePercent = Number("scalePercent");
            if (scalePercent is < 50 or > 1000) scalePercent = 0;
            int recommendedScale = Number("recommendedScalePercent");
            if (recommendedScale is < 50 or > 1000) recommendedScale = 0;
            var scales = new List<int>();
            if (item.TryGetProperty("scales", out var scalesProp) && scalesProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in scalesProp.EnumerateArray())
                {
                    if (s.TryGetInt32(out int scale) && scale is >= 50 and <= 1000 && !scales.Contains(scale)) scales.Add(scale);
                }
            }
            displays.Add(new(
                index,
                name,
                Number("width"),
                Number("height"),
                item.TryGetProperty("primary", out var p) && p.ValueKind == JsonValueKind.True,
                label,
                modes.ToArray(),
                nativeMode,
                scalePercent,
                recommendedScale,
                scales.ToArray()));
        }
        Displays = displays.ToArray();
        Current = value.TryGetProperty("current", out var c) && c.TryGetInt32(out int current) && Displays.Any(d => d.Index == current) ? current : null;
        if (Pending == Current || !Displays.Any(d => d.Index == Pending)) Pending = null;
    }
    internal bool Request(int index, bool reconfirm = false)
    {
        if (!Displays.Any(d => d.Index == index) || !reconfirm && (Pending ?? Current) == index) return false;
        Pending = index; return true;
    }
    internal int? Next()
    {
        if (Displays.Length < 2) return null;
        int position = Array.FindIndex(Displays, d => d.Index == (Pending ?? Current));
        return Displays[(position + 1) % Displays.Length].Index;
    }
    internal void Cancel() => Pending = null;
}

internal enum SessionMetricTier
{
    None = 0,
    RttOnly = 1,
    RateAndRtt = 2,
    Full = 3
}

internal readonly record struct SessionChromeLayout(
    SessionMetricTier MetricTier,
    double IdentityWidth,
    double MetricsWidth,
    double ControlsWidth,
    bool CompactControls)
{
    internal const double TitleHeight = 40;
    internal const double CaptionButtonWidth = 46;
    internal const double TabViewHeight = 35;
    internal const double ControlHeight = 26;
    internal const double MaxIdentityWidth = 120;
    internal const double MinIdentityWidth = 36;
    internal const double DragWidth = 40;
    internal const double SingleTabWidth = 112;
    internal const double TabLabelMinWidth = 84;
    internal const double IconButtonWidth = 32;
    internal const double FullControlsWidth = 96;
    internal const double FullControlsWidthEnglish = 136;
    internal const double FpsWidth = 48;
    internal const double RateWidth = 68;
    internal const double RttWidth = 50;
    internal const double MetricGap = 6;
    internal const double MetricPadding = 4;
    internal const double RttMetricsWidth = 2 * MetricPadding + RttWidth;
    internal const double RateAndRttMetricsWidth = 2 * MetricPadding + RateWidth + MetricGap + RttWidth;
    internal const double FullMetricsWidth = 2 * MetricPadding + FpsWidth + MetricGap + RateWidth + MetricGap + RttWidth;

    internal static SessionChromeLayout Measure(double toolbarWidth, double horizontalPadding, double columnSpacing, int displayCount, double fullControlsWidth = FullControlsWidth)
    {
        double contentWidth = Math.Max(0, toolbarWidth - horizontalPadding - columnSpacing * 3);
        bool compactControls = toolbarWidth < 760;
        double controlsWidth = compactControls ? IconButtonWidth : fullControlsWidth;

        double fullTabs = displayCount > 1 ? Math.Min(364, displayCount * 150d + 4) : displayCount * SingleTabWidth;
        double mediumTabs = displayCount > 1 ? Math.Min(320, displayCount * 105d + 4) : displayCount * (TabLabelMinWidth + 4);
        double mediumIdentity = displayCount == 1 ? 80 : MaxIdentityWidth;

        SessionMetricTier tier;
        double metricsWidth;
        if (contentWidth >= MaxIdentityWidth + fullTabs + DragWidth + FullMetricsWidth + controlsWidth)
        {
            tier = SessionMetricTier.Full;
            metricsWidth = FullMetricsWidth;
        }
        else if (contentWidth >= mediumIdentity + mediumTabs + DragWidth + RateAndRttMetricsWidth + controlsWidth)
        {
            tier = SessionMetricTier.RateAndRtt;
            metricsWidth = RateAndRttMetricsWidth;
        }
        else if (contentWidth >= MinIdentityWidth + DragWidth + RttMetricsWidth + controlsWidth)
        {
            tier = SessionMetricTier.RttOnly;
            metricsWidth = RttMetricsWidth;
        }
        else
        {
            tier = SessionMetricTier.None;
            metricsWidth = 0;
        }

        double tabsBudget = displayCount > 1 ? Math.Min(360, displayCount * 90d + 4) : displayCount * SingleTabWidth;
        double remainingForIdentity = contentWidth - tabsBudget - metricsWidth - controlsWidth - DragWidth;
        double maxFitIdentity = Math.Max(0, contentWidth - metricsWidth - controlsWidth - DragWidth);
        double identityWidth = Math.Min(maxFitIdentity, Math.Clamp(remainingForIdentity, MinIdentityWidth, MaxIdentityWidth));
        return new(tier, identityWidth, metricsWidth, controlsWidth, compactControls);
    }
}

internal sealed class SessionTelemetry
{
    internal bool? Direct { get; private set; }
    internal double? LossImpactPercent { get; private set; }
    // The native core carries video over QUIC/UDP on both media routes.
    internal string Link => Direct switch
    {
        true => L.Text("直连 · QUIC/UDP", "Direct · QUIC/UDP"),
        false => L.Text("中转 · QUIC/UDP", "Relay · QUIC/UDP"),
        null => L.Text("协商中", "Negotiating")
    };
    private (double Fps, double TotalKbps, double? VideoKbps, double? AudioKbps, double? WindowMs, double? RttMs)? stats;
    private string? resolution, activeCodec;
    private bool hardwareEncoder;
    internal string Statistics
    {
        get
        {
            if (stats is not { } sample) return L.Text("帧率 — · 接收总码率 — · 延迟 —", "Frame rate — · Total receive rate — · Latency —");
            string video = "";
            if (sample.VideoKbps is double videoKbps)
            {
                string audio = sample.AudioKbps is double audioKbps ? L.Format(" · 音频 {0}", " · Audio {0}", Rate(audioKbps)) : "";
                string window = sample.WindowMs is double windowMs ? L.Format(" · {0:0} ms 窗口", " · {0:0} ms window", windowMs) : "";
                video = L.Format("（视频 {0}{1}{2}）", " (Video {0}{1}{2})", Rate(videoKbps), audio, window);
            }
            string rtt = sample.RttMs is double rttMs ? $"{rttMs:0} ms" : "—";
            return L.Format("{0:0} fps · 接收总 {1}{2} · {3}", "{0:0} fps · Total received {1}{2} · {3}", sample.Fps, Rate(sample.TotalKbps), video, rtt);
        }
    }
    private static string Rate(double kbps) => kbps >= 1000 ? $"{kbps / 1000:0.0} Mbps" : $"{kbps:0} kbps";
    internal string HeaderFps { get; private set; } = "— FPS";
    internal string HeaderRate { get; private set; } = "—Mbps";
    internal string HeaderRtt { get; private set; } = "—ms";
    internal string HoverStatistics => $"{HeaderFps} · {HeaderRate} · {HeaderRtt}";
    internal string LossSummary => LossImpactPercent is double pct ? $"{pct:0.#}%" : "—";
    internal string Resolution => resolution ?? L.Text("等待视频尺寸", "Waiting for video dimensions");
    internal string Encoder => activeCodec is null ? L.Text("编码器待报告", "Waiting for encoder report") :
        activeCodec + (hardwareEncoder ? L.Text(" · 硬件编码", " · Hardware encoding") : L.Text(" · 软件编码", " · Software encoding"));
    internal string EncoderName { get; private set; } = "";
    internal static string FormatDeviceSummary(string displayName, string? reportedName)
    {
        string primary = string.IsNullOrWhiteSpace(displayName) ? "—" : displayName.Trim();
        if (!string.IsNullOrWhiteSpace(reportedName))
        {
            string reported = reportedName.Trim();
            if (!string.Equals(primary, reported, StringComparison.Ordinal)) return L.Format("{0}（{1}）", "{0} ({1})", primary, reported);
        }
        return primary;
    }
    internal string FormatHoverSummary(string displayName, string? reportedName, string formattedCode)
    {
        string code = string.IsNullOrWhiteSpace(formattedCode) ? "—" : formattedCode.Trim();
        return string.Join("\n",
            L.Format("设备：{0}", "Device: {0}", FormatDeviceSummary(displayName, reportedName)),
            L.Format("连接码：{0}", "Access code: {0}", code),
            L.Format("连接方式：{0}", "Connection: {0}", Link),
            L.Format("性能：{0}", "Performance: {0}", HoverStatistics),
            L.Format("编码方式：{0}", "Encoding: {0}", Encoder),
            L.Format("丢包影响：{0}", "Packet loss: {0}", LossSummary));
    }
    internal void Reset()
    {
        Direct = null; LossImpactPercent = null;
        stats = null; resolution = activeCodec = null; EncoderName = "";
        HeaderFps = "— FPS"; HeaderRate = "—Mbps"; HeaderRtt = "—ms";
    }
    internal void ReadStats(JsonElement value)
    {
        // The native route field starts at false until the first video packet arrives.
        bool awaitingVideo = value.TryGetProperty("frames", out var frames) && frames.ValueKind == JsonValueKind.Number
            && frames.TryGetUInt64(out var count) && count == 0;
        Direct = !awaitingVideo && value.TryGetProperty("direct", out var direct) && direct.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? direct.GetBoolean() : null;
        LossImpactPercent = value.TryGetProperty("stallPct", out var stall) && stall.ValueKind == JsonValueKind.Number && double.IsFinite(stall.GetDouble())
            ? Math.Clamp(stall.GetDouble(), 0, 100) : null;
        double fps = value.GetProperty("fps").GetDouble(), kbps = value.GetProperty("kbps").GetDouble();
        // kbps 是画面 + 声音的应用层接收总速率；videoKbps 只算视频包（多路相加，含画面包头），用来对照编码器输出
        double? video = (value.TryGetProperty("videoRxKbps", out var vk) || value.TryGetProperty("videoKbps", out vk)) && vk.ValueKind == JsonValueKind.Number ? vk.GetDouble() : null;
        double? Number(string key) => value.TryGetProperty(key, out var number) && number.ValueKind == JsonValueKind.Number ? number.GetDouble() : null;
        double? rtt = Number("rttMs");
        stats = (fps, kbps, video, Number("audioKbps"), Number("statsWindowMs"), rtt);
        HeaderFps = $"{fps:0} FPS";
        HeaderRate = kbps >= 1000 ? $"{kbps / 1000:0.#}Mbps" : $"{kbps:0}kbps";
        HeaderRtt = rtt is double latency ? $"{latency:0}ms" : "—ms";
        resolution = $"{value.GetProperty("width")} × {value.GetProperty("height")}";
    }
    internal void ReadEncoder(JsonElement value)
    {
        string codec = value.GetProperty("codec").GetString()!;
        activeCodec = codec switch { "h264" => "H.264", "h265" or "hevc" => "H.265", _ => codec.ToUpperInvariant() };
        hardwareEncoder = value.GetProperty("hardware").GetBoolean();
        EncoderName = value.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
    }
}
