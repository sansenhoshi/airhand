namespace Airhand.WinUI;

internal sealed record ConnectionQuality(string Name, int Fps, int BitrateKbps, int MaxShort, string Description, bool Adaptive = true, string Codec = "h264")
{
    internal static ConnectionQuality? FromSavedDevice(System.Text.Json.JsonElement device)
    {
        if (!device.TryGetProperty("quality", out var q) || q.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
        int fps = q.GetProperty("fps").GetInt32(), bitrate = q.GetProperty("bitrateKbps").GetInt32(), maxShort = q.GetProperty("maxShort").GetInt32();
        bool adaptive = q.GetProperty("adaptive").GetBoolean();
        return new ConnectionQuality("上次连接", fps, bitrate, maxShort, "", adaptive, CodecPolicy.Canonical(q.GetProperty("codec").GetString()));
    }
    internal static (ConnectionQuality Quality, bool PreserveCodec) ResolveDraft(
        ConnectionQuality? saved, ConnectionQuality fallback, ConnectionQuality draft, bool edited) =>
        edited ? (draft, false) : saved is null ? (fallback, false) : (saved, true);
    internal bool SameSettings(ConnectionQuality other) => Fps == other.Fps && BitrateKbps == other.BitrateKbps && MaxShort == other.MaxShort && Adaptive == other.Adaptive && CodecPolicy.Canonical(Codec) == CodecPolicy.Canonical(other.Codec);
    internal object StreamSettings(bool drawCursor) => new { fps = Fps, bitrateKbps = BitrateKbps, maxShort = MaxShort, adaptive = Adaptive, codec = Codec, drawCursor };
    internal static readonly int[] FrameRates = [24, 30, 60, 90, 120];
    internal static readonly int[] Resolutions = [720, 1080, 1440, 2160, 0];
    internal static string[] DraftResolutionLabels => ["720p", "1080p", "1440p (2K)", "2160p (4K)", L.Text("原始分辨率", "Original resolution")];
    internal string DisplayName => Name switch
    {
        "省流" => L.Text("省流", "Data saver"),
        "均衡" => L.Text("均衡", "Balanced"),
        "流畅" => L.Text("流畅", "Smooth"),
        "高清" => L.Text("高清", "High quality"),
        "原画" => L.Text("原画", "Original"),
        "上次连接" => L.Text("上次连接", "Last connection"),
        _ => L.Text("自定义", "Custom")
    };
    internal string DisplayDescription
    {
        get
        {
            string format = $"{FormatStreamResolution(MaxShort)} · {Fps}fps · {FormatBitrate(BitrateKbps)}";
            return Name switch
            {
                "省流" => L.Format("{0}，适合移动网络", "{0} · Mobile networks", format),
                "均衡" => L.Format("{0}，办公首选", "{0} · Office work", format),
                "流畅" => L.Format("{0}，滚动与动画更顺滑", "{0} · Smoother scrolling and animations", format),
                "高清" => L.Format("{0}，设计/看图", "{0} · Design and image viewing", format),
                "原画" => L.Format("{0}，局域网", "{0} · Local networks", format),
                "上次连接" => format + " · " + (Adaptive ? L.Text("自适应", "Adaptive") : L.Text("固定", "Fixed")),
                _ => format
            };
        }
    }
    internal static (int Width, int Height) TargetStreamSize(int sourceWidth, int sourceHeight, int maxShort)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0) return (0, 0);
        double w = sourceWidth, h = sourceHeight, shortEdge = Math.Min(w, h);
        if (maxShort > 0 && shortEdge > maxShort)
        {
            double factor = maxShort / shortEdge;
            w *= factor; h *= factor;
        }
        double maxW = w >= h ? 3840 : 2160, maxH = w >= h ? 2160 : 3840;
        double cap = Math.Min(Math.Min(maxW / w, maxH / h), 1.0);
        w *= cap; h *= cap;
        static int Even(double v) => Math.Max(64, ((int)Math.Round(v)) & ~1);
        return (Even(w), Even(h));
    }
    internal static int[] VisibleStreamResolutions(int sourceWidth, int sourceHeight, int currentMaxShort)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0) return Resolutions;
        int sourceShort = Math.Min(sourceWidth, sourceHeight);
        return Resolutions.Where(size => size == 0 || size <= sourceShort || size == currentMaxShort).ToArray();
    }
    internal static string FormatStreamResolution(int maxShort, int sourceWidth = 0, int sourceHeight = 0)
    {
        string tier = maxShort == 0 ? L.Text("原始分辨率", "Original resolution") : maxShort == 2160 ? "4K" : $"{maxShort}p";
        if (sourceWidth <= 0 || sourceHeight <= 0) return maxShort == 2160 ? "4K (2160p)" : tier;
        var (w, h) = TargetStreamSize(sourceWidth, sourceHeight, maxShort);
        return $"{tier} ({w} × {h})";
    }
    // 自适应开关也是预设的一部分：adaptive:false 的 8 Mbps 不是“流畅”（那是允许向下调整的自适应预设）
    internal static int MatchPreset(ConnectionQuality value) => Array.FindIndex(Presets, p => p.Fps == value.Fps && p.BitrateKbps == value.BitrateKbps && p.MaxShort == value.MaxShort && p.Adaptive == value.Adaptive);
    internal static double ToBitrateSlider(int kbps) => Math.Clamp(Math.Log(Math.Clamp(kbps, 500, 100000) / 500d) / Math.Log(200d) * 100, 0, 100);
    internal static int FromBitrateSlider(double value)
    {
        double kbps = 500 * Math.Pow(200, Math.Clamp(value, 0, 100) / 100);
        return kbps >= 10000 ? (int)Math.Round(kbps / 1000) * 1000 : (int)Math.Round(kbps / 100) * 100;
    }
    internal static string FormatBitrate(int kbps) => kbps < 1000 ? $"{kbps} kbps" : $"{kbps / 1000d:0.#} Mbps";
    internal bool IsValid => Fps is >= 1 and <= 120 && BitrateKbps is >= 500 and <= 100000 && MaxShort is >= 0 and <= 8192 && CodecPolicy.Known(Codec);
    internal bool IsValidDraft => Fps is >= 1 and <= 120 && BitrateKbps is >= 100 and <= 100000 && MaxShort is 0 or 720 or 1080 or 1440 or 2160 && CodecPolicy.Known(Codec);
    // A session opened from a 0.1 Mbps draft may change FPS/resolution without
    // silently raising its existing bitrate. Its bitrate editor still starts at 0.5.
    internal bool IsValidSessionChange(ConnectionQuality previous) => IsValid || BitrateKbps == previous.BitrateKbps && IsValidDraft;
    internal static readonly ConnectionQuality[] Presets = [
        new("省流", 24, 1200, 720, "720p · 24fps · 1.2 Mbps，适合移动网络"),
        new("均衡", 30, 4000, 1080, "1080p · 30fps · 4 Mbps，办公首选"),
        new("流畅", 60, 8000, 1080, "1080p · 60fps · 8 Mbps，滚动与动画更顺滑"),
        new("高清", 60, 16000, 1440, "1440p · 60fps · 16 Mbps，设计/看图"),
        new("原画", 60, 30000, 0, "原始分辨率 · 60fps · 30 Mbps，局域网") ];
}
