using Airhand.WinUI;
using System.Text.Json;
int checks = 0;
void Check(bool condition, string message) { ++checks; if (!condition) throw new Exception(message); }

{
    var chineseWindows = new System.Globalization.CultureInfo("zh-TW");
    var otherWindows = new System.Globalization.CultureInfo("de-DE");
    Check(L.Resolve(null, chineseWindows) == L.Chinese && L.Resolve("unknown", otherWindows) == L.English,
        "missing and unrecognized preferences follow the Windows UI language");
    Check(L.Resolve(L.English, chineseWindows) == L.English && L.Resolve(L.Chinese, otherWindows) == L.Chinese,
        "explicit language takes precedence over the Windows UI language");
    L.Apply(L.Chinese);
    var server = new ServerConnectionStatus("disconnected", "certMismatch");
    var savedQuality = ConnectionQuality.Presets[1];
    string settingsJson = JsonSerializer.Serialize(savedQuality);
    int changes = 0;
    void CountChange() => changes++;
    L.Changed += CountChange;
    L.Apply(L.English);
    L.Apply(L.English);
    Check(changes == 1 && server.Caption == "Server certificate mismatch" && savedQuality.DisplayName == "Balanced",
        "switching to English updates existing models exactly once");
    Check(JsonSerializer.Serialize(savedQuality) == settingsJson, "language changes leave persisted quality settings intact");
    Check(L.Format("{1} · {0}", "{0} · {1}", "A", "B") == "A · B", "English placeholders retain their order");
    L.Apply(L.Chinese);
    Check(changes == 2 && server.Caption == "服务器证书不匹配" && savedQuality.DisplayName == "均衡",
        "switching back to Chinese updates the same models");
    L.Changed -= CountChange;
}
{
    const string target = "123456";
    var temporary = new TemporaryControl(target);
    var initialStream = ConnectionQuality.Presets[0].StreamSettings(false);
    JsonElement Desktop(TemporaryControl? current, bool fresh = false, bool retry = false) =>
        JsonSerializer.SerializeToElement(TemporaryControl.Request(3, target, current, "654321", fresh, retry, initialStream, true));
    var first = Desktop(temporary);
    var options = first.GetProperty("options");
    Check(first.GetProperty("temporary").GetBoolean() && options.GetProperty("pairing").GetString() == "654321" &&
        options.GetProperty("resume").ValueKind == JsonValueKind.Null && options.GetProperty("privacy").GetBoolean() &&
        options.GetProperty("settings").GetProperty("fps").GetInt32() == ConnectionQuality.Presets[0].Fps,
        "temporary desktop starts with the supplied pairing and stream settings");
    using (var document = JsonDocument.Parse("""{"hostKey":"test-host","resume":[1,2,3]}"""))
        temporary.Connected(document.RootElement);
    var retry = Desktop(temporary, retry: true);
    var retryOptions = retry.GetProperty("options");
    Check(retry.GetProperty("temporary").GetBoolean() && retry.GetProperty("autoRetry").GetBoolean() &&
        retryOptions.GetProperty("pairing").ValueKind == JsonValueKind.Null && retryOptions.GetProperty("hostKey").GetString() == "test-host" &&
        retryOptions.GetProperty("resume").GetArrayLength() == 3, "temporary retry keeps only its own in-memory resume and identity");
    var fresh = Desktop(temporary, fresh: true).GetProperty("options");
    Check(fresh.GetProperty("pairing").GetString() == "654321" && fresh.GetProperty("resume").ValueKind == JsonValueKind.Null &&
        fresh.GetProperty("hostKey").GetString() == "test-host", "fresh pairing replaces resume without dropping the identity");
    var terminal = JsonSerializer.SerializeToElement(TemporaryControl.Request(4, target, new TemporaryControl(target), null, false));
    Check(terminal.GetProperty("temporary").GetBoolean() && terminal.GetProperty("options").GetProperty("terminal").GetBoolean() &&
        terminal.GetProperty("options").GetProperty("resume").ValueKind == JsonValueKind.Null,
        "a terminal for the same code does not inherit the desktop's temporary session");
    var normal = Desktop(null);
    Check(!normal.GetProperty("temporary").GetBoolean() && normal.GetProperty("options").GetProperty("hostKey").ValueKind == JsonValueKind.Null &&
        normal.GetProperty("options").GetProperty("resume").ValueKind == JsonValueKind.Null, "next normal connection has no temporary credentials");
    temporary.Reset();
    Check(Desktop(temporary).GetProperty("options").GetProperty("resume").ValueKind == JsonValueKind.Null,
        "ending or repairing a temporary session forgets its resume token");
}
{
    const int width = 96, height = 101;
    var stripes = new byte[width * height * 4];
    for (int i = 0; i < width * height; i++)
        stripes[i * 4] = stripes[i * 4 + 3] = (byte)((i % width % 2) * 255);
    byte[] filtered = (byte[])stripes.Clone();
    SnapshotPreviewBlur.Apply(filtered, width, height);
    Check(filtered.Length == stripes.Length && filtered.AsSpan(0, 61 * width * 4).SequenceEqual(stripes.AsSpan(0, 61 * width * 4)),
        "bottom blur preserves dimensions and leaves the upper 60 percent bit-exact");
    int Contrast(int y) => Math.Abs(filtered[(y * width + 40) * 4] - filtered[(y * width + 41) * 4]);
    Check(Contrast(60) > Contrast(80) && Contrast(80) > Contrast(100) && Contrast(100) < 64,
        "high-frequency detail softens progressively towards the caption");
    Check(Enumerable.Range(0, width * height).All(i => filtered[i * 4] == filtered[i * 4 + 3] &&
        filtered[i * 4 + 1] == 0 && filtered[i * 4 + 2] == 0), "transparent stripe edges retain premultiplied color");
    byte[] flat = Enumerable.Range(0, width * height).SelectMany(_ => new byte[] { 12, 24, 48, 64 }).ToArray();
    byte[] original = (byte[])flat.Clone();
    SnapshotPreviewBlur.Apply(flat, width, height);
    Check(flat.SequenceEqual(original), "constant translucent color stays unchanged including all four edges");
}
Check(!TerminalPastePolicy.QuickPasteOnContext(false, false) && !TerminalPastePolicy.QuickPasteOnContext(false, true) &&
    !TerminalPastePolicy.QuickPasteOnContext(true, true) && TerminalPastePolicy.QuickPasteOnContext(true, false),
    "right-click requires explicit opt-in and no selection to request paste");
foreach (string separator in new[] { "\r", "\n", "\r\n", "\u0085", "\u2028", "\u2029" })
{
    int prompts = 0;
    Task<bool> CancelPaste() { prompts++; return Task.FromResult(false); }
    Check(!await TerminalPastePolicy.CanSendAsync("one" + separator + "two", CancelPaste, () => true) && prompts == 1,
        "cancelling a multiline preview must not permit terminal input");
}
bool sameTerminal = true;
Check(!await TerminalPastePolicy.CanSendAsync("one\ntwo", () => { sameTerminal = false; return Task.FromResult(true); }, () => sameTerminal),
    "a confirmation cannot send into a replaced terminal");
Check(await TerminalPastePolicy.CanSendAsync("one\ntwo", () => Task.FromResult(true), () => true), "an explicit confirmation can paste to its original terminal");
Check(await TerminalPastePolicy.CanSendAsync("one", () => throw new Exception("unexpected prompt"), () => true), "single-line paste remains immediate");
foreach (double dpi in new[] { 1.0, 1.25, 1.5, 2.0 })
{
    var t = new ViewportTransform(801.2, 601.6, 1920, 1080, dpi, dpi);
    double pw = Math.Ceiling(801.2 * dpi), ph = Math.Ceiling(601.6 * dpi);
    double scale = Math.Min(pw / 1920, ph / 1080), width = Math.Floor(1920 * scale), height = Math.Floor(1080 * scale);
    double left = Math.Floor((pw - width) / 2), top = Math.Floor((ph - height) / 2);
    foreach ((double x, double y) in new[] { (0.0, 0.0), (0.5, 0.5), (1.0, 1.0), (0.333, 0.777) })
    {
        Check(t.TryMap((left + width * x) / dpi, (top + height * y) / dpi, false, out double nx, out double ny), "valid video point rejected");
        Check(Math.Abs(nx - x) < 1e-10 && Math.Abs(ny - y) < 1e-10, "DPI/letterbox mapping drift");
    }
    Check(!t.TryMap(100, 0, false, out _, out _), "black bar is interactive");
    Check(t.TryMap(-50, -50, true, out double cx, out double cy) && cx == 0 && cy == 0, "drag clamp failed");
}
Check(!new ViewportTransform(0, 0, 0, 0).TryMap(0, 0, false, out _, out _), "zero geometry accepted");
foreach (string valid in new[] { "123456", "123 456-000 001", "airhand://connect?code=123456&pairing=000001" }) Check(ConnectionShare.Parse(valid).Code == "123456", "valid invitation rejected");
foreach (string invalid in new[] { "012345", "12345", "airhand://connect?code=123456&code=654321", "airhand://connect?code=123456&server=other", "airhand://user@connect?code=123456", "airhand://connect:443?code=123456", "airhand://connect/other?code=123456", "airhand://connect?code=123456#secret", new string('1', 8193) })
{
    bool rejected = false; try { ConnectionShare.Parse(invalid); } catch { rejected = true; } Check(rejected, "unsafe invitation accepted");
}
var saved = System.Text.Json.JsonSerializer.SerializeToElement(new { quality = new { fps = 24, bitrateKbps = 1200, maxShort = 720, adaptive = false, codec = "hevc" } });
var pairedRows = System.Text.Json.JsonSerializer.SerializeToElement(new[] {
    new { code = "123456", hostKey = "k1", quality = saved.GetProperty("quality") },
    new { code = "654321", hostKey = "k2", quality = saved.GetProperty("quality") }
});
var degradedRows = System.Text.Json.JsonSerializer.SerializeToElement(new[] { new { code = "123456", hostKey = "" } });
var mergedRows = DeviceMetadata.MergeDevices(pairedRows, degradedRows);
Check(mergedRows.GetArrayLength() == 2 && ConnectionQuality.FromSavedDevice(mergedRows[0])?.BitrateKbps == 1200 &&
    mergedRows[1].GetProperty("hostKey").GetString() == "k2", "partial list lost device quality or a missing device");
var emptyRows = System.Text.Json.JsonSerializer.SerializeToElement(Array.Empty<object>());
Check(DeviceMetadata.MergeDevices(mergedRows, emptyRows, "123456")[0].GetProperty("code").GetString() == "654321",
    "confirmed forget removed a different device");
var quality = ConnectionQuality.FromSavedDevice(saved)!;
var fallbackQuality = ConnectionQuality.Presets[1];
foreach (var edit in new[] { ConnectionQuality.Presets[2], quality with { Fps = 48 } })
    Check(ConnectionQuality.ResolveDraft(quality, fallbackQuality, edit, true) == (edit, false), "explicit draft edit lost to history");
Check(ConnectionQuality.ResolveDraft(quality, fallbackQuality, fallbackQuality, false) == (quality, true), "saved codec or quality lost");
Check(ConnectionQuality.ResolveDraft(null, fallbackQuality, quality, false) == (fallbackQuality, false), "unknown code inherited previous quality");
Check(quality.Fps == 24 && quality.BitrateKbps == 1200, "saved device FPS/bitrate changed without a user choice");
Check(quality.MaxShort == 720 && !quality.Adaptive, "saved resolution/adaptive preference changed");
Check(quality.Codec == "h265", "legacy HEVC spelling was not normalized to the existing H.265 protocol value");
Check(ConnectionQuality.FromSavedDevice(System.Text.Json.JsonSerializer.SerializeToElement(new { code = "123456" })) is null, "missing saved quality invented settings");
Check(ConnectionQuality.Presets[1].Fps == 30 && ConnectionQuality.Presets[1].BitrateKbps == 4000, "default balanced preset drifted");
Check(ConnectionQuality.FromBitrateSlider(0) == 500 && ConnectionQuality.FromBitrateSlider(100) == 100000, "session custom bitrate endpoints drifted");
foreach (int kbps in new[] { 500, 1200, 4000, 8000, 16000, 30000, 100000 })
    Check(Math.Abs(ConnectionQuality.FromBitrateSlider(ConnectionQuality.ToBitrateSlider(kbps)) - kbps) <= 100, "custom bitrate unit/log mapping drifted");
Check(ConnectionQuality.MatchPreset(ConnectionQuality.Presets[1] with { Codec = "hevc" }) == 1, "preset matching must ignore the codec preference");
Check(ConnectionQuality.MatchPreset(ConnectionQuality.Presets[1] with { Adaptive = false }) == -1, "fixed-bitrate settings must not masquerade as an adaptive preset");
Check((ConnectionQuality.Presets[1] with { Name = "other" }).SameSettings(ConnectionQuality.Presets[1]), "display names must not trigger a settings command");
Check(!(ConnectionQuality.Presets[1] with { Fps = 144 }).IsValid, "unsupported 144fps was accepted");
Check(!(ConnectionQuality.Presets[1] with { BitrateKbps = 500000 }).IsValid, "unsupported 500Mbps was accepted");
Check((ConnectionQuality.Presets[1] with { Fps = 120, BitrateKbps = 100000, MaxShort = 2160 }).IsValid, "supported custom upper bounds rejected");
Check((ConnectionQuality.Presets[1] with { BitrateKbps = 100 }).IsValidDraft, "new draft must retain the separate 0.1 Mbps lower bound");
Check(!(ConnectionQuality.Presets[1] with { BitrateKbps = 100 }).IsValid, "session lower bound must remain 0.5 Mbps");
var lowDraft = ConnectionQuality.Presets[1] with { BitrateKbps = 100 };
Check((lowDraft with { Fps = 60 }).IsValidSessionChange(lowDraft), "a low-bitrate draft must be allowed to change FPS without a hidden bitrate increase");
Check(!(lowDraft with { BitrateKbps = 200 }).IsValidSessionChange(lowDraft), "session editor must not introduce a new bitrate below its 0.5 Mbps lower bound");
foreach (var invalid in new[] { ConnectionQuality.Presets[1] with { Fps = 0 }, ConnectionQuality.Presets[1] with { Fps = 121 }, ConnectionQuality.Presets[1] with { BitrateKbps = 99 }, ConnectionQuality.Presets[1] with { BitrateKbps = 100001 }, ConnectionQuality.Presets[1] with { MaxShort = 1234 }, ConnectionQuality.Presets[1] with { Codec = "unknown" } })
    Check(!invalid.IsValidDraft, "invalid persisted default quality accepted");
var unreachable = ServerConnectionStatus.Read(System.Text.Json.JsonSerializer.SerializeToElement(new { state = "disconnected", reason = new { kind = "serverUnreachable", detail = "private.example:4433 timed out" } }));
Check(unreachable.State == "disconnected" && unreachable.Caption == "无法连接中继服务器", "a failed relay connection was presented as indefinitely connecting");
Check(!unreachable.Caption.Contains("private.example") && unreachable.TechnicalDetail!.Contains("private.example"), "technical server details must remain separate from the masked status caption");
Check(ServerConnectionStatus.Read(System.Text.Json.JsonSerializer.SerializeToElement(new { state = "disconnected", reason = new { kind = "certMismatch" } })).Caption == "服务器证书不匹配", "certificate failures were hidden");
Check(ServerConnectionStatus.Read(System.Text.Json.JsonSerializer.SerializeToElement(new { state = "connected" })).Caption == "服务器已连接", "real connected state was not preserved");
var monitors = new SessionDisplayState();
Check(monitors.Current is null && monitors.Displays.Length == 0 && monitors.Caption == "显示器待报告", "an unknown peer was invented as a single monitor");
var pair = new[] { new { index = 0, name = "Primary", width = 3840, height = 2160, primary = true }, new { index = 1, name = "Secondary", width = 1920, height = 1080, primary = false } };
monitors.Read(System.Text.Json.JsonSerializer.SerializeToElement(new { current = 0, displays = pair }));
Check(monitors.Displays.Length == 2 && monitors.Displays[0].Primary && monitors.Caption == "显示器 1/2", "peer monitor metadata was lost");
Check(monitors.Request(1) && monitors.Current == 0 && monitors.Pending == 1, "screen selection falsely confirmed itself before the peer");
Check(monitors.Next() == 0, "rapid next must advance from the pending target");
monitors.Read(System.Text.Json.JsonSerializer.SerializeToElement(new { current = 0, displays = pair }));
Check(monitors.Pending == 1, "a stale display notification cleared the requested target");
monitors.Read(System.Text.Json.JsonSerializer.SerializeToElement(new { current = 1, displays = pair }));
Check(monitors.Pending is null && monitors.Current == 1 && monitors.Caption == "显示器 2/2", "confirmed screen did not clear its pending state");
Check(!monitors.Request(99) && !monitors.Request(1), "invalid or duplicate display commands were accepted");
monitors.Request(0); monitors.Read(System.Text.Json.JsonSerializer.SerializeToElement(new { current = 1, displays = new[] { pair[1] } }));
Check(monitors.Pending is null && monitors.Current == 1 && monitors.Caption == "显示器 1/1", "unplugged pending display was not cancelled");
monitors.Reset(); Check(monitors.Displays.Length == 0 && monitors.Current is null, "reconnect reused stale monitor metadata");
var media = new SessionTelemetry(); Check(media.Direct is null && media.Link == "协商中" && media.LossImpactPercent is null && media.LossSummary == "—", "relay/loss state was invented before telemetry");
media.ReadStats(System.Text.Json.JsonSerializer.SerializeToElement(new { frames = 0, fps = 0, kbps = 0, width = 0, height = 0, direct = false }));
Check(media.Direct is null && media.Link == "协商中", "the initial route stays unknown before the first video frame");
media.ReadStats(System.Text.Json.JsonSerializer.SerializeToElement(new { fps = 10, kbps = 530, rttMs = 15, stallPct = 2.4, width = 1920, height = 1080, direct = false }));
Check(media.Link == "中转 · QUIC/UDP" && media.Statistics.Contains("530 kbps") && media.Resolution == "1920 × 1080" && media.LossSummary == "2.4%", "legacy relayed samples still identify the transport and expose statistics and packet-loss impact");
media.ReadStats(System.Text.Json.JsonSerializer.SerializeToElement(new { frames = 3, fps = 60, kbps = 8000, videoKbps = 6000, rttMs = (double?)null, stallPct = 0d, width = 2560, height = 1440, direct = true }));
Check(media.Link == "直连 · QUIC/UDP" && media.Statistics.Contains("接收总 8.0 Mbps") && media.Statistics.Contains("视频 6.0 Mbps") && media.Statistics.EndsWith("—") && media.LossSummary == "0%", "direct path transition/unknown RTT/zero packet-loss impact was misrepresented, or video/total bitrate were not distinguished");
media.ReadEncoder(System.Text.Json.JsonSerializer.SerializeToElement(new { codec = "h265", hardware = true, name = "actual-encoder" }));
Check(media.Encoder == "H.265 · 硬件编码" && media.EncoderName == "actual-encoder", "requested codec replaced the actual encoder metadata");
Check(SessionTelemetry.FormatDeviceSummary("办公室电脑", "DESKTOP-WORK") == "办公室电脑（DESKTOP-WORK）" &&
      SessionTelemetry.FormatDeviceSummary("DESKTOP-WORK", "DESKTOP-WORK") == "DESKTOP-WORK",
      "device alias summary must combine distinct alias/hostname without duplicating identical names");
string hoverSummary = media.FormatHoverSummary("办公室电脑", "DESKTOP-WORK", "123 456");
Check(hoverSummary.Contains("设备：办公室电脑（DESKTOP-WORK）") &&
      hoverSummary.Contains("连接码：123 456") &&
      hoverSummary.Contains("连接方式：直连 · QUIC/UDP") &&
      hoverSummary.Split('\n').Contains("性能：60 FPS · 8Mbps · —ms") &&
      hoverSummary.Contains("编码方式：H.265 · 硬件编码") &&
      hoverSummary.Contains("丢包影响：0%"),
      "metrics hover summary omitted one of the six required session fields");
media.ReadStats(System.Text.Json.JsonSerializer.SerializeToElement(new { frames = 4, fps = 60, kbps = 8000, width = 2560, height = 1440 }));
Check(media.Direct is null && media.Link == "协商中", "a sample without a route does not retain the last reported transport");
media.ReadStats(System.Text.Json.JsonSerializer.SerializeToElement(new { frames = 5, fps = 60, kbps = 8000, width = 2560, height = 1440, direct = true, stallPct = 1d }));
media.Reset(); Check(media.Direct is null && media.Link == "协商中" && media.LossImpactPercent is null && media.LossSummary == "—", "reconnect retained a stale direct/relay or packet-loss state");
var floatingLayout = new FloatingControlLayout();
floatingLayout.Resize(844, 544);
Check(floatingLayout.Position == new BallPosition(784, 24), "floating control starts near the top right");
floatingLayout.Begin(new(790, 33));
floatingLayout.Move(new(792, 35));
Check(!floatingLayout.Dragging && floatingLayout.Position == new BallPosition(784, 24), "small pointer jitter remains a click");
floatingLayout.Move(new(780, 38));
Check(floatingLayout.Dragging && floatingLayout.Position == new BallPosition(774, 29), "off-center drag preserves the grab point");
floatingLayout.Move(new(790, 33));
Check(floatingLayout.Dragging, "drag returning to its origin must not open the menu");
foreach (var (edge, destination, hidden, revealed) in new (DockEdge, BallPosition, BallPosition, BallPosition)[] {
    (DockEdge.Right, new(790, 180), new(822, 180), new(800, 180)),
    (DockEdge.Top, new(400, 10), new(400, -22), new(400, 0)),
    (DockEdge.Left, new(14, 155), new(-22, 155), new(0, 155)),
    (DockEdge.Bottom, new(260, 480), new(260, 522), new(260, 500))
})
{
    floatingLayout.Begin(floatingLayout.Position);
    floatingLayout.Move(destination);
    Check(floatingLayout.Position == destination && floatingLayout.Edge == edge, $"drag selects nearest {edge} edge");
    Check(floatingLayout.AtEdge(true) == hidden, $"visible tab is 22 DIP at {edge}");
    floatingLayout.Reveal();
    Check(floatingLayout.Position == revealed, $"revealing keeps {edge} tab under pointer");
}
floatingLayout.Begin(floatingLayout.Position);
floatingLayout.Move(new(-300, 2000));
Check(floatingLayout.Position == new BallPosition(0, 500), "drag stays within the viewport");
floatingLayout.Resize(600, 350);
Check(floatingLayout.Position == new BallPosition(0, 306), "resizing clamps the control to the viewport");
floatingLayout.Begin(new(6, 320));
Check(!floatingLayout.Dragging, "the first press after a drag can open the menu");
Check(SessionChromeLayout.TitleHeight == 40 && SessionChromeLayout.TabViewHeight == 35 &&
    SessionChromeLayout.CaptionButtonWidth == 46, "the 40 DIP session titlebar fits the 35 DIP tab strip and 46 DIP window buttons");
const double chromePad = 10 + 8 + 138, chromeGap = 6;
var singleWide = SessionChromeLayout.Measure(900, chromePad, chromeGap, 1);
var singleMid = SessionChromeLayout.Measure(560, chromePad, chromeGap, 1);
var singleNarrow = SessionChromeLayout.Measure(480, chromePad, chromeGap, 1);
Check(singleWide.MetricTier == SessionMetricTier.Full && singleWide.MetricsWidth == SessionChromeLayout.FullMetricsWidth && !singleWide.CompactControls,
      "default 900 DIP single-display window must display FPS, bandwidth and latency");
Check(singleMid.MetricTier == SessionMetricTier.RateAndRtt && singleMid.MetricsWidth == SessionChromeLayout.RateAndRttMetricsWidth && singleMid.CompactControls,
      "medium single-display window must drop FPS first while keeping bandwidth and latency");
Check(singleNarrow.MetricTier == SessionMetricTier.RttOnly && singleNarrow.MetricsWidth == SessionChromeLayout.RttMetricsWidth,
      "narrow 480 DIP single-display window must preserve latency");
var dualWide = SessionChromeLayout.Measure(1120, chromePad, chromeGap, 2);
var dualMid = SessionChromeLayout.Measure(900, chromePad, chromeGap, 2);
var dualCompact = SessionChromeLayout.Measure(720, chromePad, chromeGap, 2);
var dualNarrow = SessionChromeLayout.Measure(480, chromePad, chromeGap, 2);
var manyNarrow = SessionChromeLayout.Measure(480, chromePad, chromeGap, 8);
Check(dualWide.MetricTier == SessionMetricTier.Full &&
      dualMid.MetricTier == SessionMetricTier.RateAndRtt &&
      dualCompact.MetricTier == SessionMetricTier.RateAndRtt &&
      dualNarrow.MetricTier == SessionMetricTier.RttOnly &&
      manyNarrow.MetricTier == SessionMetricTier.RttOnly,
      "multi-display titlebar must progressively disclose FPS -> bandwidth -> latency across widths");
int inputGeneration = 0; SessionInputGeneration.Invalidate(ref inputGeneration);
Check(inputGeneration == 2 && (inputGeneration & 1) == 0, "display invalidation left the input poller in its odd-epoch route lock");
int previousGeneration = inputGeneration; SessionInputGeneration.Invalidate(ref inputGeneration);
Check(inputGeneration != previousGeneration && (inputGeneration & 1) == 0, "repeated display changes must invalidate batches while preserving input polling");
var caption = new CaptionRegion(0, 0, 1000, 60);
var captionControls = new[] { new CaptionRegion(700, 10, 150, 40), new CaptionRegion(860, 10, 120, 40), new CaptionRegion(300, 0, 180, 60) };
var dragRegions = CaptionRegionLayout.Exclude(caption, captionControls);
bool Contains(CaptionRegion r, int x, int y) => x >= r.X && y >= r.Y && x < r.X + r.Width && y < r.Y + r.Height;
Check(dragRegions.Any(r => Contains(r, 550, 30)), "empty center of the titlebar is not draggable");
Check(captionControls.All(c => !dragRegions.Any(r => Contains(r, c.X + c.Width / 2, c.Y + c.Height / 2))), "interactive header controls overlap caption drag rectangles");
Check(dragRegions.Sum(r => r.Width * r.Height) == 1000 * 60 - 150 * 40 - 120 * 40 - 180 * 60, "caption subtraction lost or duplicated pixel coverage");
Check(CaptionRegionLayout.Exclude(caption, new[] { caption }).Length == 0, "fullscreen passthrough retained drag regions");
Check(CaptionRegionLayout.Exclude(caption, new[] { new CaptionRegion(-100, -100, 20, 20) }).SequenceEqual(new[] { caption }), "out-of-bounds controls changed the caption");
Check(CodecPolicy.Best(new[] { "h264", "h265", "av1" }) == "av1", "fresh connection priority drifted from the original client");
Check(CodecPolicy.Best(new[] { "h264", "h265" }) == "h265", "fresh connection was pinned to H.264 despite a local H.265 decoder");
Check(CodecPolicy.Best(new[] { "h264", "h265", "av1" }, new[] { "h264", "h265" }) == "h265", "negotiation ignored the common H.265 capability");
Check(CodecPolicy.Best(new[] { "h264" }, new[] { "h264", "h265" }) == "h264", "H.265 was forced without a local decoder");
Check(CodecPolicy.Best(new[] { "h264", "h265" }, new[] { "h264" }) == "h264", "H.265 was forced on an unsupported peer");
Check(CodecPolicy.Usable("hevc", new[] { "h265" }, new[] { "h265" }), "HEVC alias disabled a supported H.265 choice");
Check(CodecPolicy.Fit("av1", new[] { "av1", "h265", "h264" }, new[] { "h265", "h264" }) == "h265", "unsupported AV1 did not fit to common H.265");
Check(CodecPolicy.Fit("h264", new[] { "av1", "h265", "h264" }, new[] { "h265", "h264" }) == "h264", "a valid saved/manual H.264 preference was silently replaced");
Check(CodecPolicy.ForConnection(ConnectionQuality.Presets[1], new[] { "h264", "h265" }, false).Codec == "h265", "new draft did not resolve the native decoder preference");
Check(CodecPolicy.ForConnection(ConnectionQuality.Presets[1], new[] { "h264", "h265" }, true).Codec == "h264", "saved H.264 was silently upgraded");
Check(CodecPolicy.ForConnection(null, new[] { "h264", "h265" }, true).Codec == "h265", "a device without a saved quality was mistaken for an explicit H.264 preference");
Check((ConnectionQuality.Presets[1] with { Codec = "h265" }).IsValid && (ConnectionQuality.Presets[1] with { Codec = "h265" }).IsValidDraft, "the actual H.265 protocol identifier was rejected");
Check((ConnectionQuality.Presets[1] with { Codec = "hevc" }).SameSettings(ConnectionQuality.Presets[1] with { Codec = "h265" }), "an equivalent legacy HEVC alias changed the settings meaning");
var displayNotice = System.Text.Json.JsonSerializer.SerializeToElement(new { type = "session", @event = new { type = "displays", current = 1 } });
var statsNotice = System.Text.Json.JsonSerializer.SerializeToElement(new { type = "session", @event = new { type = "stats" } });
Check(CoreEventDispatch.RequiresDisplayBarrier(displayNotice) && !CoreEventDispatch.RequiresDisplayBarrier(statsNotice), "only display metadata should delay frame delivery");
bool legacyFence = true; Action? deferredUiConfirmation = null;
await CoreEventDispatch.ApplyAsync(1, displayNotice, (_, _) => deferredUiConfirmation = () => legacyFence = false, null, CancellationToken.None);
int legacyLostKeyframes = legacyFence ? 1 : 0; deferredUiConfirmation!();
Check(legacyLostKeyframes == 1 && !legacyFence, "the legacy fire-and-forget control path did not reproduce the first-keyframe race");
var uiEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var uiApplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
bool fencedForUi = true, firstFrameProcessed = false; int keyframesLostToUi = 0;
async Task SimulatedPump()
{
    await CoreEventDispatch.ApplyAsync(1, displayNotice, (_, _) => throw new Exception("display notification bypassed its ordering barrier"), async (_, _) => { uiEntered.SetResult(); await uiApplied.Task; fencedForUi = false; }, CancellationToken.None);
    if (fencedForUi) ++keyframesLostToUi; firstFrameProcessed = true;
}
var orderedPump = SimulatedPump(); await uiEntered.Task;
Check(!firstFrameProcessed && fencedForUi, "a post-notification keyframe overtook UI confirmation");
uiApplied.SetResult(); await orderedPump;
Check(firstFrameProcessed && keyframesLostToUi == 0, "UI scheduling discarded the first post-confirmation keyframe");
int ordinaryEvents = 0;
await CoreEventDispatch.ApplyAsync(1, statsNotice, (_, _) => ++ordinaryEvents, (_, _) => throw new Exception("ordinary stats incorrectly waited for UI"), CancellationToken.None);
Check(ordinaryEvents == 1, "ordinary core events changed delivery semantics");
using (var cancelBarrier = new CancellationTokenSource())
{
    var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var interrupted = CoreEventDispatch.ApplyAsync(1, displayNotice, null, (_, _) => never.Task, cancelBarrier.Token);
    cancelBarrier.Cancel(); bool cancelled = false; try { await interrupted; } catch (OperationCanceledException) { cancelled = true; }
    Check(cancelled, "closing the core could not cancel an unfinished display ordering barrier");
}
long switchClock = 100; var switchTime = new DisplaySwitchMeasurement(1, () => switchClock);
switchTime.Drop(true); switchClock = 120; switchTime.MetadataReceived(); switchTime.Drop(true);
switchClock = 130; switchTime.UiConfirmed(); switchClock = 143; switchTime.KeyframeAccepted(); switchClock = 150; switchTime.PresentObserved();
switchClock = 999; switchTime.KeyframeAccepted(); switchTime.PresentObserved();
Check(switchTime.MetadataMs == 20 && switchTime.UiConfirmedMs == 30 && switchTime.FirstKeyframeMs == 43 && switchTime.FirstPresentObservedMs == 50, "switch diagnostics mixed clocks or replaced first-stage times");
Check(switchTime.DroppedKeys == 2 && switchTime.DroppedKeysAfterMetadata == 1 && switchTime.Complete, "dropped switch keys were not split around metadata arrival");
var switchRecords = new List<DisplaySwitchSample>();
long logClock = 1000;
var loggedSwitch = new DisplaySwitchMeasurement(2, () => logClock, switchRecords.Add);
loggedSwitch.Emit("request-submitted"); loggedSwitch.Drop(false); loggedSwitch.Drop(true);
logClock = 1020; loggedSwitch.MetadataReceived(); loggedSwitch.Drop(true);
logClock = 1026; loggedSwitch.UiConfirmed();
logClock = 1042; loggedSwitch.KeyframeAccepted(new(Codec: 1, Width: 1920, Height: 1080, Bytes: 50000, StreamEpoch: 3));
loggedSwitch.KeyframeAccepted();
logClock = 1053; loggedSwitch.PresentObserved(new(StreamEpoch: 3, Frames: 4, Presents: 5));
loggedSwitch.PresentObserved(); loggedSwitch.End("window-closed");
Check(loggedSwitch.OperableMs == -1, "first presentation alone must not declare the remote input route operable");
logClock = 1063; loggedSwitch.Operable(); loggedSwitch.Operable();
Check(loggedSwitch.OperableMs == 63 && switchRecords.Count(r => r.Phase == "switch-to-operable") == 1, "input readiness must log its own once-only monotonic milestone");
Check(switchRecords[0].Phase == "requested" && switchRecords[0].ElapsedMs == 0 && switchRecords.All(r => r.SwitchId == loggedSwitch.SwitchId && r.DisplayIndex == 2), "switch log lost its operation identity");
Check(switchRecords.Count(r => r.Phase == "first-keyframe-queued") == 1 && switchRecords.Count(r => r.Phase == "first-present-observed") == 1, "duplicate callbacks logged duplicate first-frame milestones");
var finalSwitch = switchRecords.Last();
Check(finalSwitch.MetadataMs == 20 && finalSwitch.UiConfirmedMs == 26 && finalSwitch.FirstKeyframeMs == 42 && finalSwitch.FirstPresentObservedMs == 53, "persisted stage timings disagree with the monotonic measurement");
Check(finalSwitch.DroppedFrames == 3 && finalSwitch.DroppedKeys == 2 && finalSwitch.DroppedKeysAfterMetadata == 1 && !switchRecords.Any(r => r.Phase == "window-closed"), "switch log lost fenced frames or cancelled an already presented switch");
var endedRecords = new List<DisplaySwitchSample>();
var endedSwitch = new DisplaySwitchMeasurement(0, () => logClock, endedRecords.Add);
endedSwitch.End("request-failed", unchecked((int)0x80004005)); endedSwitch.MetadataReceived(); endedSwitch.PresentObserved(); endedSwitch.End("window-closed");
Check(endedRecords.Count == 2 && endedRecords.Last().Context?.HResult == unchecked((int)0x80004005), "failed switch continued logging milestones or lost its HRESULT");

string logTestDirectory = Path.Combine(Path.GetTempPath(), "airhand-switch-log-test-" + Guid.NewGuid().ToString("N"));
var cursorTraceTest = new CursorPolicyTrace(41, 0, 1000);
cursorTraceTest.NotePacket(42, 0, true, true); cursorTraceTest.NotePacket(41, 1, true, true);
cursorTraceTest.NotePacket(41, 0, true, false); cursorTraceTest.NotePacket(41, 0, false, true);
Check(cursorTraceTest.Counts() == (2L, 1L, 1L), "cursor trace counts only the selected route and stream, including fenced packets");
Check(cursorTraceTest.NextDelayMs(0) == 250 && cursorTraceTest.NextDelayMs(270) == 730 &&
    cursorTraceTest.NextDelayMs(3050) == 2950 && cursorTraceTest.NextDelayMs(6020) is null,
    "cursor observations stop after six seconds and do not replay missed samples");
var nextCursorTrace = new CursorPolicyTrace(42, 0, 2000);
Check(nextCursorTrace.Id != cursorTraceTest.Id && nextCursorTrace.Counts() == (0L, 0L, 0L) &&
    !cursorTraceTest.Matches(42, 0), "new cursor changes and reconnects do not inherit an observation window");
var diskLog = new DisplaySwitchLog(logTestDirectory);
var progressTrace = new VideoProgressTrace(12, 1_000);
Check(progressTrace.IsDue(1_000) && !progressTrace.IsDue(10_999) && progressTrace.IsDue(11_000) &&
    progressTrace.IsDue(45_000) && !progressTrace.IsDue(45_001), "video progress is sampled every ten seconds without backfilling a delayed UI tick");
Check(progressTrace.IsDue(46_000, true) && !progressTrace.IsDue(46_250, true) && progressTrace.IsDue(46_500),
    "waiting overlay transitions are sampled immediately even before the next periodic observation");
progressTrace.Note(11, 0, 45, true, false);
progressTrace.Note(12, 9, 46, true, false);
Check(progressTrace.Stream0.Received == 0 && progressTrace.Stream1.LastReceivedSequence is null, "stale routes and unsupported streams cannot pollute session video evidence");
progressTrace.Note(12, 0, uint.MaxValue, true, false);
progressTrace.Note(12, 0, 0, false, true);
progressTrace.Note(12, 1, 7, false, false);
Check(progressTrace.Stream0 == new VideoPacketProgress(2, 1, 1, 0, uint.MaxValue) &&
    progressTrace.Stream1 == new VideoPacketProgress(1, 0, 0, 7, null), "video evidence distinguishes received, queued and fenced packets across routes, sequence wrap and warm streams");
progressTrace.NoteBatch(12, 1, 10, 3, 2, 9, 0);
Check(progressTrace.Stream1 == new VideoPacketProgress(4, 2, 0, 10, 9) && progressTrace.Stream1.Rejected == 2,
    "a batch ending with a rejected packet preserves its earlier presenter admissions and their sequence");
Check(progressTrace.RejectionsDue(46_500, 2) && !progressTrace.RejectionsDue(47_000, 3) &&
    progressTrace.RejectionsDue(48_500, 3) && !progressTrace.RejectionsDue(50_500, 3), "rejection samples are bounded and report new activity only");
Check(progressTrace.ObservePipeline(50_000, 0, 1, 2, 1, 1, 1, 1) is null &&
    progressTrace.ObservePipeline(90_000, 0, 1, 2, 1, 1, 1, 1) is null,
    "a static desktop without new frames does not count as stalled");
Check(progressTrace.ObservePipeline(90_250, 0, 1, 2, 1, 2, 1, 1) is null &&
    progressTrace.ObservePipeline(91_750, 0, 1, 2, 1, 2, 1, 1) is null &&
    progressTrace.ObservePipeline(92_000, 0, 1, 2, 1, 3, 1, 1) == "video-decode-stalled" &&
    progressTrace.ObservePipeline(92_000, 0, 1, 2, 1, 4, 1, 1) is null,
    "continued admission without decode output reports one stall after the grace period and ignores a delayed metadata tail");
Check(progressTrace.ObservePipeline(92_250, 0, 1, 2, 1, 4, 4, 1) is null &&
    progressTrace.ObservePipeline(93_750, 0, 1, 2, 1, 4, 4, 1) == "video-present-stalled" &&
    progressTrace.ObservePipeline(94_000, 0, 1, 3, 1, 4, 0, 0) is null &&
    progressTrace.ObservePipeline(96_000, 0, 1, 3, 1, 4, 0, 0) is null,
    "decode output without a presentation is distinguished and a new epoch clears prior evidence");
await diskLog.Ready.WaitAsync(TimeSpan.FromSeconds(5));
Check(diskLog.Failure is null && File.Exists(diskLog.FilePath), "asynchronous switch log did not create its file");
var sampleSurface = new VideoSurfaceProgress(17, 3, true, 2, 2, true, true, true, 1, 640, 360, 3, 3, 40, 43, 0, 0,
    GeometrySubmitted: 12, GeometryApplied: 11, GeometryProcessed: 8, WorkerWakeups: 72);
diskLog.RecordVideoProgress(new(1, DateTimeOffset.UtcNow, Environment.ProcessId, 12, "video-progress", 10_000,
    0, 0, false, false, true, 1, sampleSurface, null, progressTrace.Stream0, progressTrace.Stream1, null,
    VideoReady: false, MappingReady: true, WaitingOverlayVisible: true, NativeViewportVisible: false,
    NativeOutputState: null, NativeOutputDetaching: true));
Parallel.For(0, 24, _ =>
{
    var sample = new DisplaySwitchMeasurement(0, record: diskLog.Record);
    sample.MetadataReceived(); sample.UiConfirmed(); sample.KeyframeAccepted(); sample.PresentObserved();
});
await diskLog.DisposeAsync();
string[] logLines = await File.ReadAllLinesAsync(diskLog.FilePath);
Check(logLines.Length == 123 && diskLog.DroppedRecords == 0, "concurrent switch and video progress logging lost records or shutdown did not drain the queue");
using (var firstLogRecord = JsonDocument.Parse(logLines[0]))
using (var lastLogRecord = JsonDocument.Parse(logLines[^1]))
{
    Check(firstLogRecord.RootElement.GetProperty("phase").GetString() == "logging-started" && lastLogRecord.RootElement.GetProperty("phase").GetString() == "logging-stopped", "log lifecycle markers are missing");
}
using (var progressRecord = JsonDocument.Parse(logLines[1]))
{
    var row = progressRecord.RootElement;
    Check(row.GetProperty("phase").GetString() == "video-progress" && row.GetProperty("target").ValueKind == JsonValueKind.Null &&
        row.GetProperty("displayed").GetProperty("swapChainAttached").GetBoolean() &&
        row.GetProperty("displayed").GetProperty("freshFramePresents").GetUInt64() == 40 &&
        row.GetProperty("displayed").GetProperty("decodedFrames").GetUInt64() == 40 &&
        row.GetProperty("displayed").GetProperty("presentsIncludingRedraw").GetUInt64() == 43 &&
        row.GetProperty("displayed").GetProperty("geometrySubmitted").GetUInt64() == 12 &&
        row.GetProperty("displayed").GetProperty("geometryApplied").GetUInt64() == 11 &&
        row.GetProperty("displayed").GetProperty("workerWakeups").GetUInt64() == 72 &&
        row.GetProperty("waitingOverlayVisible").GetBoolean() && row.GetProperty("nativeOutputDetaching").GetBoolean() &&
        row.GetProperty("stream0").GetProperty("lastReceivedSequence").GetUInt32() == 0,
        "structured video progress preserves ingress, geometry, output handoff and overlay state");
}
var diskRecords = logLines[2..^1].Select(line => JsonSerializer.Deserialize<DisplaySwitchSample>(line, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!).ToArray();
Check(diskRecords.GroupBy(r => r.SwitchId).Count() == 24 && diskRecords.GroupBy(r => r.SwitchId).All(g => g.Count() == 5 && g.Last().Phase == "first-present-observed"), "JSONL records interleaved or switched operation identity");
string logBlocker = Path.Combine(logTestDirectory, "blocker"); await File.WriteAllTextAsync(logBlocker, "test");
await using (var badLog = new DisplaySwitchLog(Path.Combine(logBlocker, "child")))
{
    await badLog.Ready.WaitAsync(TimeSpan.FromSeconds(5));
    Check(badLog.Failure is not null && !badLog.Enabled, "an inaccessible diagnostic directory did not fail without affecting the caller");
    badLog.Record(switchRecords[0]);
}
File.Delete(diskLog.FilePath); File.Delete(logBlocker); Directory.Delete(logTestDirectory);
{
    string archiveTestRoot = Path.Combine(Path.GetTempPath(), "airhand-diagnostic-archive-test-" + Guid.NewGuid().ToString("N"));
    string controllerLogs = Path.Combine(archiveTestRoot, "controller");
    string hostLogs = Path.Combine(archiveTestRoot, "host");
    Directory.CreateDirectory(controllerLogs); Directory.CreateDirectory(hostLogs);
    DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
    string displayName = $"display-switch-{nowUtc:yyyyMMdd-HHmmss-fff}-p7-{Guid.NewGuid():N}.jsonl";
    string displayPath = Path.Combine(controllerLogs, displayName);
    string networkPath = Path.Combine(controllerLogs, "network-path-12345-p7.jsonl");
    string hostPath = Path.Combine(hostLogs, "host-video.jsonl");
    string currentUtc = JsonSerializer.Serialize(new { schema = 1, timestampUtc = nowUtc, phase = "current-controller-record" });
    string oldUtc = JsonSerializer.Serialize(new { schema = 1, timestampUtc = nowUtc.AddDays(-1), phase = "old-controller-record" });
    string currentMs = JsonSerializer.Serialize(new { schema = 1, timestampMs = nowUtc.ToUnixTimeMilliseconds(), phase = "current-network-record" });
    string oldMs = JsonSerializer.Serialize(new { schema = 1, timestampMs = nowUtc.AddDays(-1).ToUnixTimeMilliseconds(), phase = "old-network-record" });
    string hostRecord = JsonSerializer.Serialize(new { schema = 1, timestampMs = nowUtc.ToUnixTimeMilliseconds(), phase = "current-host-record" });
    await File.WriteAllLinesAsync(displayPath, [oldUtc, currentUtc]);
    await File.WriteAllLinesAsync(networkPath, [oldMs, currentMs]);
    await File.WriteAllTextAsync(hostPath, hostRecord);
    await File.WriteAllTextAsync(Path.Combine(controllerLogs, "config.toml"), "private-config-marker");
    await File.WriteAllTextAsync(Path.Combine(controllerLogs, "unrecognized.jsonl"), "unrecognized-marker");
    string archivePath = Path.Combine(archiveTestRoot, "selected", "selected.zip");
    DateTimeOffset cutoff = nowUtc.AddHours(-1);
    string exportedPath = await DiagnosticArchive.ExportAsync(archivePath, controllerLogs, hostLogs, cutoff);
    Check(exportedPath == Path.GetFullPath(archivePath) && File.Exists(exportedPath), "diagnostic export did not return its created ZIP path");
    using (var archive = System.IO.Compression.ZipFile.OpenRead(exportedPath))
    {
        string[] entries = archive.Entries.Select(entry => entry.FullName).Order().ToArray();
        Check(entries.SequenceEqual(new[] { $"controller/{displayName}", "controller/network-path-12345-p7.jsonl", "host/host-video.jsonl", "manifest.json" }.Order()),
            "diagnostic export included an unknown file or omitted an allowlisted source");
        using var displayReader = new StreamReader(archive.GetEntry("controller/" + displayName)!.Open());
        using var networkReader = new StreamReader(archive.GetEntry("controller/network-path-12345-p7.jsonl")!.Open());
        using var hostReader = new StreamReader(archive.GetEntry("host/host-video.jsonl")!.Open());
        using var manifestReader = new StreamReader(archive.GetEntry("manifest.json")!.Open());
        string displayText = await displayReader.ReadToEndAsync();
        string networkText = await networkReader.ReadToEndAsync();
        string hostText = await hostReader.ReadToEndAsync();
        string manifestText = await manifestReader.ReadToEndAsync();
        Check(displayText.Contains("current-controller-record") && !displayText.Contains("old-controller-record") &&
            networkText.Contains("current-network-record") && !networkText.Contains("old-network-record") && hostText.Contains("current-host-record"),
            "diagnostic export did not filter both supported timestamp formats");
        Check(!manifestText.Contains("private-config-marker") && !manifestText.Contains("unrecognized-marker") && manifestText.Contains("sinceUtc"),
            "diagnostic manifest included private file contents or omitted the selected time range");
    }
    bool noOverwrite = false;
    try { await DiagnosticArchive.ExportAsync(archivePath, controllerLogs, hostLogs, cutoff); }
    catch (IOException) { noOverwrite = true; }
    Check(noOverwrite && File.Exists(archivePath), "diagnostic export overwrote or removed an existing ZIP");
    string emptyPath = Path.Combine(archiveTestRoot, "empty.zip");
    bool emptyRangeReported = false;
    try { await DiagnosticArchive.ExportAsync(emptyPath, controllerLogs, hostLogs, nowUtc.AddDays(1)); }
    catch (InvalidOperationException error) { emptyRangeReported = error.Message.Contains("时间范围") || error.Message.Contains("time range"); }
    Check(emptyRangeReported && !File.Exists(emptyPath), "an empty selected time range left an unusable archive");
    Directory.Delete(archiveTestRoot, recursive: true);
}
var visibleSurface = new object(); var candidateSurface = new object(); var replacementSurface = new object();
var handoff = new VideoHandoffState<object>(visibleSurface);
Check(ReferenceEquals(handoff.Target, visibleSurface) && !handoff.HasCandidate && handoff.Owned.Length == 1, "initial video container ownership is not singular");
handoff.Prepare(candidateSurface);
Check(ReferenceEquals(handoff.Displayed, visibleSurface) && ReferenceEquals(handoff.Target, candidateSurface) && handoff.Owned.Length == 2, "preparation replaced the displayed picture before a new first frame");
Check(handoff.Commit(replacementSurface) is null && ReferenceEquals(handoff.Displayed, visibleSurface), "a stale first-frame callback promoted a different candidate");
bool thirdRejected = false; try { handoff.Prepare(replacementSurface); } catch (InvalidOperationException) { thirdRejected = true; }
Check(thirdRejected && handoff.Owned.Length == 2, "rapid switching could allocate an unbounded third container");
Check(ReferenceEquals(handoff.Abort(), candidateSurface) && !handoff.HasCandidate && ReferenceEquals(handoff.Target, visibleSurface), "cancelling a candidate discarded the old visible picture");
Check(handoff.Commit(candidateSurface) is null && handoff.Abort() is null, "late callbacks revived an aborted candidate");
handoff.Prepare(replacementSurface);
Check(ReferenceEquals(handoff.Commit(replacementSurface), visibleSurface) && ReferenceEquals(handoff.Displayed, replacementSurface) && handoff.Owned.Length == 1, "first-frame handoff did not return exactly the old resource for retirement");
Check(handoff.Commit(replacementSurface) is null, "duplicate first-frame callbacks retired the displayed resource twice");
bool sameRejected = false; try { handoff.Prepare(replacementSurface); } catch (InvalidOperationException) { sameRejected = true; }
Check(sameRejected && ReferenceEquals(handoff.Target, replacementSurface), "handoff silently reused the old container instead of preparing an independent one");
var resizing = new PresenterStats { Frames = 8, PresentedEpoch = 2, GeometryApplied = 4, GeometrySubmitted = 5 };
Check(resizing.HasReadyFrame(2, 0, alreadyDisplayed: true), "resizing a displayed stream discarded its existing frame");
Check(!resizing.HasReadyFrame(2, 0, alreadyDisplayed: false), "a candidate became ready before its initial layout was applied");
Check(!resizing.HasReadyFrame(3, 0, alreadyDisplayed: true) && !resizing.HasReadyFrame(2, 8, alreadyDisplayed: true),
    "a stale frame survived a new stream or device recovery");
resizing.RecoveryState = 1;
Check(!resizing.HasReadyFrame(2, 0, alreadyDisplayed: true), "a recovering presenter reported a usable frame");
var displayFence = new DisplayRequestFence();
var firstCommand = displayFence.Begin(1); var nextCommandWait = displayFence.WaitAsync(CancellationToken.None);
Check(!nextCommandWait.IsCompleted, "a second display command could overtake its predecessor's confirmation");
displayFence.Observe(0); Check(!nextCommandWait.IsCompleted, "an unrelated current-display event acknowledged the wrong target");
displayFence.Observe(1); await nextCommandWait;
var nextCommand = displayFence.Begin(0);
using (var stopWaiting = new CancellationTokenSource())
{
    var waiter = displayFence.WaitAsync(stopWaiting.Token); stopWaiting.Cancel();
    bool stopped = false; try { await waiter; } catch (OperationCanceledException) { stopped = true; }
    Check(stopped && !nextCommand.Done.Task.IsCompleted, "superseding UI selection cancelled an already sent remote command");
}
displayFence.Fail(firstCommand); Check(!nextCommand.Done.Task.IsCompleted, "an older timeout failed a newer remote command");
displayFence.Observe(0); await nextCommand.Done.Task;
var timedOut = displayFence.Begin(1); displayFence.Fail(timedOut);
Check(timedOut.Done.Task.IsFaulted, "missing remote acknowledgement left later selections waiting forever");
Check(!displayFence.CanReuseCurrent, "a timed-out command left stale display metadata trusted for local handoff");
var closingCommand = displayFence.Begin(0); displayFence.Reset();
Check(closingCommand.Done.Task.IsCanceled && displayFence.WaitAsync(CancellationToken.None).IsCompletedSuccessfully, "closing a window left its remote command waiter alive");
Check(!displayFence.CanReuseCurrent, "reconnect reused display authority from the previous session");
displayFence.Observe(0); Check(displayFence.CanReuseCurrent, "fresh remote metadata did not restore display authority");
var warm = new DisplayWarmPlan();
RemoteDisplay[] warmDisplays = [new(0, "A", 1920, 1080, true), new(1, "B", 1920, 1080, false)];
Check(!warm.Configure(warmDisplays, 0, 1) && !warm.Enabled, "single-stream peer was forced into prewarming");
Check(warm.Configure(warmDisplays, 0, 2) && warm.ActiveStream == 0 && warm.ActiveDisplay == 0 && !warm.Confirmed, "initial warm view did not preserve the remote primary stream");
Check(warm.View.SequenceEqual(new[] { new DisplayStreamRequest(0, 0), new DisplayStreamRequest(1, 540, 2) }), "background preview must request both the 540px and 2 fps limits");
using (var wireView = JsonDocument.Parse(JsonSerializer.Serialize(warm.View)))
{
    Check(wireView.RootElement[1].GetProperty("display").GetInt32() == 1 && wireView.RootElement[1].GetProperty("maxShort").GetInt32() == 540 && wireView.RootElement[1].GetProperty("maxFps").GetInt32() == 2 && !wireView.RootElement[0].TryGetProperty("maxFps", out _), "typed view requests must encode only the background fps limit using protocol casing");
}
Check(!warm.Confirm(new[] { 1, 0 }), "reordered peer stream identities were silently accepted");
Check(warm.Request(1) && warm.ActiveStream == 0 && warm.Pending == 1 && !warm.Activate(1), "a not-yet-confirmed warm frame changed input routing");
Check(warm.View.SequenceEqual(new[] { new DisplayStreamRequest(0, 540, 2), new DisplayStreamRequest(1, 0) }), "pending selection must request foreground quality before local activation");
Check(warm.Confirm(new[] { 0, 1 }) && warm.Activate(1) && warm.ActiveStream == 1, "ready screen B did not select stream 1 for input");
Check(warm.View.SequenceEqual(new[] { new DisplayStreamRequest(0, 540, 2), new DisplayStreamRequest(1, 0) }), "tab selection reordered streams or did not request foreground quality");
Check(!warm.Request(1) && !warm.Request(99) && warm.ActiveStream == 1, "duplicate/unknown warm tabs changed the active stream");
Check(warm.Request(0) && warm.Pending == 0 && warm.ActiveStream == 1 && warm.Activate(0) && warm.ActiveStream == 0, "pending warm switch changed input before promotion or did not return correctly");
Check(warm.Request(1) && warm.Request(0) && warm.Activate(0), "returning to the visible screen did not cancel a not-ready selection");
Check(warm.StillMatches(new[] { warmDisplays[1], warmDisplays[0] }) && !warm.StillMatches(new[] { warmDisplays[0] }), "hotplug identity changes were not detected");
Check(DisplayWarmPlan.ReadShown(JsonSerializer.SerializeToElement(new { shown = new[] { 0, 1 } })).SequenceEqual(new[] { 0, 1 }), "valid shown mapping was lost");
Check(DisplayWarmPlan.ReadShown(JsonSerializer.SerializeToElement(new { shown = new[] { 0, 0 } })).Length == 0 && DisplayWarmPlan.ReadShown(JsonSerializer.SerializeToElement(new { shown = new object[] { 0, true } })).Length == 0, "duplicate/malformed peer streams were accepted");
warm.Reset(); Check(!warm.Enabled && !warm.Confirmed && warm.Pending is null, "old session warm mappings survived reconnect");
Check(warm.Configure(warmDisplays, 1, 2) && warm.Confirm(new[] { 1, 0 }) && warm.Request(0) && warm.Activate(0) && warm.ActiveStream == 1, "physical display identity was confused with input stream ordinal");
var localDisplay = new SessionDisplayState(); localDisplay.Read(JsonSerializer.SerializeToElement(new { current = 0, displays = new[] { new { index = 0 }, new { index = 1 } } }));
localDisplay.SetLocalSelection(1, null); Check(localDisplay.Current == 1 && localDisplay.Pending is null, "the visible warm display could not differ from the peer's primary stream");
localDisplay.SetLocalSelection(1, 0); Check(localDisplay.Current == 1 && localDisplay.Pending == 0, "local pending tab replaced the displayed warm screen");
long warmClock = 0; var warmRecords = new List<DisplaySwitchSample>();
var cachedTiming = new DisplaySwitchMeasurement(1, () => warmClock, warmRecords.Add); cachedTiming.WarmSelection(); cachedTiming.MetadataReceived(); cachedTiming.UiConfirmed();
cachedTiming.PresentObserved(new(Stream: 1, ReusedFrame: true)); warmClock = 3000; cachedTiming.QualityFrameQueued(new(Stream: 1, Width: 1920, Height: 1080));
warmClock = 4000; cachedTiming.QualityFrameQueued(new(Stream: 1));
Check(cachedTiming.FirstPresentObservedMs == 0 && cachedTiming.QualityKeyframeMs == 3000, "warm-frame display and quality recovery were collapsed into one misleading time");
Check(warmRecords.Count(r => r.Phase == "quality-keyframe-queued") == 1 && warmRecords.Single(r => r.Phase == "first-present-observed").Context?.ReusedFrame == true, "cached-frame provenance or first quality milestone was lost");
Check(cachedTiming.Describe().Contains("分别计时", StringComparison.Ordinal), "connection details did not explain cached display versus quality recovery");
foreach (double dpi in new[] { 1d, 1.25, 1.5, 2d })
foreach (double zoom in new[] { 1d, 1.5, 2d, 2.5, 3d, 3.5, 4d })
{
    var natural = VideoViewLayout.Calculate(1000, 700, 2560, 1440, dpi, false, zoom);
    Check(Math.Abs(natural.BaseWidth * dpi - 2560) < .001 && Math.Abs(natural.BaseHeight * dpi - 1440) < .001, "native size confused source pixels with DIPs");
    Check(natural.ExtentWidth == natural.BaseWidth * zoom && natural.ExtentHeight == natural.BaseHeight * zoom, "zoom does not advertise the correct scroll extent");
    var fitView = VideoViewLayout.Calculate(1000, 700, 2560, 1440, dpi, true, zoom);
    Check(fitView == new VideoViewLayout(1000, 700, 1000, 700, 1), "fit view inherited local magnification");
}
Check(VideoViewLayout.Calculate(800, 600, 0, 0, 0, false, double.NaN) == new VideoViewLayout(800, 600, 800, 600, 1), "missing video geometry did not retain a usable viewport");
Check(VideoViewLayout.Calculate(800, 600, 1920, 1080, 1.5, false, 999).Zoom == 4, "view zoom escaped the supported 100-400 percent range");
Check(VideoViewLayout.KeepCenter(0, 1000, 1000, 2000, 1000) == 500 && VideoViewLayout.KeepCenter(900, 2000, 1000, 500, 1000) == 0, "view resizing lost center or produced negative scrolling");
string unicodeText = string.Concat(Enumerable.Repeat("中文😀\r\nX\n", 400));
var unicodeChunks = SessionTextInput.Chunks(unicodeText).ToArray();
Check(string.Concat(unicodeChunks) == unicodeText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\n', '\r'), "typed clipboard text differs from Tauri newline normalization");
Check(unicodeChunks.All(part => part.EnumerateRunes().Count() <= 512 && !char.IsHighSurrogate(part[^1]) && !char.IsLowSurrogate(part[0])), "typed text chunks split a Unicode scalar or exceeded 512 code points");
Check(!SessionTextInput.Chunks("").Any() && SessionTextInput.Chunks(new string('x', 1024)).Count() == 2, "empty or exactly bounded typed text chunks are wrong");
var combo = JsonSerializer.SerializeToElement(SessionTextInput.Combo("ControlLeft", "ShiftLeft", "Escape"));
Check(combo.GetArrayLength() == 8 && combo[0].GetProperty("type").GetString() == "releaseAll" && combo[7].GetProperty("type").GetString() == "releaseAll", "shortcut did not bracket input with explicit release boundaries");
Check(combo[1].GetProperty("code").GetString() == "ControlLeft" && combo[3].GetProperty("code").GetString() == "Escape" && combo[4].GetProperty("code").GetString() == "Escape" && !combo[4].GetProperty("down").GetBoolean() && combo[6].GetProperty("code").GetString() == "ControlLeft", "shortcut modifiers were released in the wrong order");
var capturedError = PeerFeedbackText.Read(JsonSerializer.SerializeToElement(new { kind = "captureFailed", detail = "driver detail" }));
var capturedRecovered = PeerFeedbackText.Read(JsonSerializer.SerializeToElement(new { kind = "captureRecovered" }));
Check(capturedError is { Error: true, Key: "captureFailed" } && capturedRecovered is { Message.Length: 0, Key: "captureFailed" }, "capture recovery does not withdraw exactly the capture warning");
Check(PeerFeedbackText.Read(JsonSerializer.SerializeToElement(new { kind = "missingPermissions", screen = false, input = false }))?.Message == "" && PeerFeedbackText.Read(JsonSerializer.SerializeToElement(new { kind = "missingPermissions", screen = true, input = true }))!.Message.Contains("屏幕录制和输入控制", StringComparison.Ordinal), "permission notice clearing or distinction is wrong");
Check(PeerFeedbackText.Read(JsonSerializer.SerializeToElement(new { kind = "futureNotice" })) is null, "unknown peer notices were presented as a known failure");
foreach (string state in new[] { "unavailable", "notAllowed", "off", "starting", "on", "failed" })
{
    var privacy = PrivacyStatus.Read(JsonSerializer.SerializeToElement(new { state, detail = "driver reason" }));
    Check(privacy is not null && privacy.Caption.Length > 0, "known privacy state was discarded");
    Check(privacy!.Active == (state is "on" or "starting") && privacy.Usable == (state is not ("unavailable" or "notAllowed")), "privacy capability/confirmed-state policy is wrong");
    Check(privacy.Describe(false).Length > 0 && privacy.Describe(true).Length > 0, "privacy state lacks its platform explanation");
}
Check(PrivacyStatus.Read(JsonSerializer.SerializeToElement(new { state = "futureState" })) is null && PrivacyStatus.Read(JsonSerializer.SerializeToElement(new { state = 6 })) is null, "unknown privacy state became an enabled control");
Check(PrivacyStatus.Read(JsonSerializer.SerializeToElement(new { state = "failed", detail = "driver reason" }))!.Describe(false).Contains("driver reason", StringComparison.Ordinal), "privacy failure discarded peer detail");
var remembered = new WindowSizeSnapshot(1200, 800);
foreach (double dpi in new[] { 1d, 1.25, 1.5, 2d })
{
    var pixels = remembered.Fit(dpi, 5000, 3000);
    Check(pixels.Width == 1200 * dpi && pixels.Height == 800 * dpi, "window restoration copied previous physical pixels across DPI");
    Check(WindowSizeSnapshot.Observe(null, pixels.Width, pixels.Height, dpi, RememberedWindowMode.Restored) == remembered, "window dimensions did not round trip through physical pixels");
    var small = remembered.Fit(dpi, 1024, 700);
    Check(small.Width <= 1024 && small.Height <= 700, "remembered window escaped a smaller monitor's work area");
}
var maximizedSize = WindowSizeSnapshot.Observe(remembered, 3840, 2160, 1.5, RememberedWindowMode.Maximized);
Check(maximizedSize == remembered, "maximizing persisted state or replaced the normal restore size");
Check(WindowSizeSnapshot.Observe(maximizedSize, 0, 0, 2, RememberedWindowMode.Minimized) == maximizedSize, "minimizing overwrote restored/maximized state");
Check(WindowSizeSnapshot.Observe(maximizedSize, 3840, 2160, 1, RememberedWindowMode.FullScreen) == maximizedSize, "temporary fullscreen overwrote saved window size");
Check(WindowSizeSnapshot.Observe(maximizedSize, 900, 600, 1, RememberedWindowMode.Restored) == new WindowSizeSnapshot(900, 600), "leaving maximized did not remember the resized normal window");
Check(WindowSizeSnapshot.Observe(remembered, 0, 0, 1, RememberedWindowMode.Restored) == remembered && WindowSizeSnapshot.Observe(remembered, 900, 700, double.NaN, RememberedWindowMode.Restored) == remembered, "transient invalid geometry overwrote window preferences");
string deviceA = WindowSizePreferences.KeyForDevice("fixture host identity A"), deviceB = WindowSizePreferences.KeyForDevice("fixture host identity B");
var windowPrefs = new WindowSizePreferences().With(deviceA, remembered).With(deviceB, new(640, 480)).With(WindowSizePreferences.ConsoleKey, new(900, 700));
var windowRoundtrip = JsonSerializer.Deserialize<WindowSizePreferences>(JsonSerializer.Serialize(windowPrefs))!.Normalize();
Check(windowRoundtrip.Get(deviceA) == remembered && windowRoundtrip.Get(deviceB) == new WindowSizeSnapshot(640, 480) && windowRoundtrip.Console == new WindowSizeSnapshot(900, 700), "console/device window sizes bled together in persisted JSON");
var legacySize = JsonSerializer.Deserialize<WindowSizeSnapshot>("{\"WidthDip\":1200,\"HeightDip\":800,\"Maximized\":true}");
Check(legacySize == remembered && !JsonSerializer.Serialize(legacySize).Contains("Maximized", StringComparison.Ordinal), "legacy maximized state was retained instead of keeping only normal dimensions");
Check(deviceA.Length == 64 && deviceA != deviceB && deviceA == WindowSizePreferences.KeyForDevice("fixture host identity A"), "window sizes are not keyed by stable individual device identity");
Check(!JsonSerializer.Serialize(windowPrefs).Contains("fixture host", StringComparison.Ordinal), "window preferences persisted raw device identity text");
Check(JsonSerializer.Deserialize<WindowSizePreferences>("{}")!.Normalize().Get(deviceA) is null, "old preference files without window sizes cannot fall back cleanly");
var malformedWindows = new WindowSizePreferences { Console = new(-1, 800), Devices = new() { [deviceA] = new(double.PositiveInfinity, 700), ["not-an-identity"] = remembered } }.Normalize();
Check(malformedWindows.Console is null && malformedWindows.Devices.Count == 0, "invalid remembered dimensions or untrusted keys survived normalization");
for (int i = 0; i < 150; i++) windowPrefs = windowPrefs.With(WindowSizePreferences.KeyForDevice("fixture capacity " + i), new(800 + i, 600));
Check(windowPrefs.Devices.Count == WindowSizePreferences.DeviceLimit && windowPrefs.Console == new WindowSizeSnapshot(900, 700), "device size cache is unbounded or evicted the independent console size");
var metadata = new DeviceMetadata();
var savedMetadata = JsonSerializer.SerializeToElement(new[] { new { code = "123456", hostKey = new string('a', 64) }, new { code = "234567", hostKey = "" } });
metadata.ReplaceDevices(savedMetadata);
Check(metadata.Status("123456").State == "unknown" && metadata.Status("234567").State == "unknown", "relay disconnect was misrepresented as offline/unpaired");
metadata.SetConnected(true);
Check(metadata.Status("123456").State == "unknown" && metadata.Status("234567").State == "unpaired", "unknown authenticated presence and missing pairing were conflated");
metadata.ApplyStatus(JsonSerializer.SerializeToElement(new { code = 123456, state = "online", preview = true, lastSeenMs = (long?)null }));
Check(metadata.Status("123456") is { State: "online", Preview: true, LastSeenMs: null }, "actual online capability or null timestamp was not accepted");
Check(metadata.BeginPreview("123456") && !metadata.BeginPreview("123456"), "preview requests were duplicated while one is pending");
const string tinyPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aN1cAAAAASUVORK5CYII=";
Check(metadata.ApplyPreview("123456", JsonSerializer.SerializeToElement(new { width = 1, height = 1, capturedMs = 1000, png = tinyPng })) && metadata.Snapshot("123456") is { Width: 1, Height: 1 }, "validated paired-device snapshot did not enter its per-device cache");
metadata.ApplyStatus(JsonSerializer.SerializeToElement(new { code = 123456, state = "offline", preview = false, lastSeenMs = 1234 }));
Check(metadata.Status("123456") is { State: "offline", LastSeenMs: 1234 } && metadata.Snapshot("123456") is { CapturedMs: 1000 } && !metadata.BeginPreview("123456"), "offline devices lost their last snapshot or requested a new one");
var offlineRetry = DesktopRetryPolicy.Describe("""{"kind":"hostOffline"}""");
Check(offlineRetry.CanRetry && offlineRetry.DelaySeconds(1) == 60, "offline close did not schedule the advertised reconnect delay");
var pairingFailure = DesktopRetryPolicy.Describe("nonRetryable PairingFailed");
Check(!pairingFailure.CanRetry && pairingFailure.EditConnection, "a transport refusal hid the pairing correction or enabled automatic retry");
Check(!DesktopRetryPolicy.Describe("""{"kind":"kicked"}""").CanRetry, "a host ending sharing would trigger automatic reconnection");
Check(DesktopRetryPolicy.Describe("ServerTimeout").DelaySeconds(20) == 8, "transient retry backoff exceeded its bounded interval");
var reopened = new DeviceMetadata(); reopened.ReplaceDevices(savedMetadata);
var diskSnapshot = JsonSerializer.Deserialize<DeviceSnapshot>(JsonSerializer.Serialize(metadata.Snapshot("123456")))!;
Check(!reopened.RestoreSnapshot("123456", new string('b', 64), diskSnapshot), "a cached snapshot from another identity was accepted");
Check(reopened.RestoreSnapshot("123456", new string('a', 64), diskSnapshot) && reopened.Snapshot("123456")?.CapturedMs == 1000, "offline startup could not restore the previous snapshot");
metadata.ApplyStatus(JsonSerializer.SerializeToElement(new { code = 123456, state = "online", preview = true }));
metadata.ApplyPreview("123456", JsonSerializer.SerializeToElement(new { width = 99999, height = 1, capturedMs = 1000, png = tinyPng }));
Check(metadata.Snapshot("123456") is { Width: 1, CapturedMs: 1000 } && !metadata.BeginPreview("123456"), "a malformed refresh erased a valid snapshot or retried forever");
metadata.RetryPreview("123456"); Check(metadata.BeginPreview("123456"), "explicit preview retry did not release the failure cache");
metadata.ResetPreviewRequests(); Check(!metadata.PreviewPending("123456") && metadata.BeginPreview("123456"), "replacing a native watch left a canceled preview spinning forever");
metadata.ReplaceDevices(JsonSerializer.SerializeToElement(new[] { new { code = "123456", hostKey = new string('b', 64) } }));
Check(metadata.Status("123456").State == "unknown" && metadata.Snapshot("123456") is null, "reassigned code reused another paired device's presence or image");
Check(!metadata.ApplyStatus(JsonSerializer.SerializeToElement(new { code = 999999, state = "online", preview = true })), "unwatched devices changed the metadata list");
metadata.SetConnected(false); Check(metadata.Status("123456").State == "unknown", "disconnect retained online certainty");
{
    var snapshotMetadata = new DeviceMetadata();
    var authoritative = JsonSerializer.SerializeToElement(new[] { new { code = "123456", hostKey = new string('a', 64) }, new { code = "234567", hostKey = new string('c', 64) } });
    snapshotMetadata.ReplaceDevices(authoritative); snapshotMetadata.SetConnected(true);
    snapshotMetadata.ApplyStatus(JsonSerializer.SerializeToElement(new { code = 123456, state = "online", preview = true }));
    snapshotMetadata.ApplyPreview("123456", JsonSerializer.SerializeToElement(new { width = 1, height = 1, capturedMs = 1000, png = tinyPng }));
    var kept = snapshotMetadata.Snapshot("123456");
    snapshotMetadata.ReplaceDevices(JsonSerializer.SerializeToElement(Array.Empty<object>()));
    Check(snapshotMetadata.SnapshotIdentity("123456") == new string('a', 64) && ReferenceEquals(snapshotMetadata.Snapshot("123456"), kept) && snapshotMetadata.IsStale("123456") && snapshotMetadata.IsStale("234567"),
        "an empty degraded device list deleted identities or snapshots instead of marking them stale");
    snapshotMetadata.ReplaceDevices(JsonSerializer.SerializeToElement(new[] { new { code = "123456", hostKey = (string?)null }, new { code = "234567", hostKey = (string?)null } }));
    Check(snapshotMetadata.SnapshotIdentity("123456") == new string('a', 64) && ReferenceEquals(snapshotMetadata.Snapshot("123456"), kept),
        "a missing hostKey in one entry erased a known identity or image");
    snapshotMetadata.ReplaceDevices(JsonSerializer.SerializeToElement(new[] { new { code = "123456", hostKey = new string('b', 64) }, new { code = "234567", hostKey = new string('c', 64) } }));
    Check(snapshotMetadata.Snapshot("123456") is null && snapshotMetadata.SnapshotIdentity("123456") == new string('b', 64),
        "a genuinely replaced identity kept the previous device's image");
}
{
    string root = Path.Combine(Path.GetTempPath(), "airhand-snap-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
        var reports = new List<string>();
        var cache = new DeviceSnapshotCache(reports.Add, root);
        string identity = new string('a', 64), other = new string('b', 64);
        string key = DeviceSnapshotCache.KeyForIdentity(identity);
        Check(key == DeviceSnapshotCache.KeyForIdentity(identity.ToUpperInvariant()) && key != DeviceSnapshotCache.KeyForIdentity(other) &&
            key.Length == 64 && !key.Contains(identity, StringComparison.OrdinalIgnoreCase),
            "snapshot cache key is not a stable, code-free identity hash");
        Check(await cache.ReadAsync(identity) is null, "missing snapshot reading returned something");
        var snapshot = new DeviceSnapshot(Convert.FromBase64String(tinyPng), 1, 1, 1000);
        Check(snapshot.IsValid(), "snapshot fixture must be valid");
        cache.Save(identity, snapshot); await cache.Pending;
        Check(File.Exists(Path.Combine(root, key + ".json")), "snapshot file is not named by the identity hash alone");
        var restored = await cache.ReadAsync(identity);
        Check(restored is { Width: 1, Height: 1, CapturedMs: 1000 } && restored.Png.SequenceEqual(snapshot.Png), "snapshot did not round trip through disk");
        cache.Save(identity, snapshot with { Width = 0 }); await cache.Pending;
        Check((await cache.ReadAsync(identity))?.CapturedMs == 1000, "an invalid snapshot overwrote a valid cache entry");
        File.WriteAllBytes(Path.Combine(root, DeviceSnapshotCache.KeyForIdentity(other) + ".json"), new byte[400000]);
        Check(await cache.ReadAsync(other) is null, "oversized snapshot file was loaded");
        File.WriteAllText(Path.Combine(root, DeviceSnapshotCache.KeyForIdentity(other) + ".json"), "{not json");
        Check(await cache.ReadAsync(other) is null && reports.Count > 0, "malformed snapshot JSON was accepted or not reported");
        cache.Save(other, snapshot); await cache.Pending;
        cache.Forget(identity); await cache.Pending;
        Check(!File.Exists(Path.Combine(root, key + ".json")) && (await cache.ReadAsync(other))?.CapturedMs == 1000, "forget removed the wrong snapshot");
        string code = "123456", codeB = "234567", identityC = new string('e', 64);
        File.WriteAllText(Path.Combine(root, DeviceSnapshotCache.LegacyKeyFor(code, identity) + ".json"), JsonSerializer.Serialize(snapshot));
        Directory.CreateDirectory(Path.Combine(root, new string('d', 64)));
        File.WriteAllText(Path.Combine(root, new string('d', 64), DeviceSnapshotCache.LegacyKeyFor(codeB, identityC) + ".json"), JsonSerializer.Serialize(snapshot with { CapturedMs = 2000 }));
        cache.Migrate(new[] { (code, identity), (codeB, identityC) }); await cache.Pending;
        Check((await cache.ReadAsync(identity))?.CapturedMs == 1000 && (await cache.ReadAsync(identityC))?.CapturedMs == 2000,
            "legacy flat or per-profile snapshot files were not migrated to the identity key");
        Check(!File.Exists(Path.Combine(root, DeviceSnapshotCache.LegacyKeyFor(code, identity) + ".json")), "a migrated legacy file was left behind");
        File.WriteAllText(Path.Combine(root, DeviceSnapshotCache.LegacyKeyFor(codeB, identityC) + ".json"), JsonSerializer.Serialize(snapshot with { CapturedMs = 2000 }));
        cache.Save(identityC, snapshot); await cache.Pending;
        cache.Migrate(new[] { (codeB, identityC) }); await cache.Pending;
        Check((await cache.ReadAsync(identityC))?.CapturedMs == 1000, "migration overwrote an existing identity-keyed snapshot");
    }
    finally { try { Directory.Delete(root, true); } catch (Exception) { } }
}
var paired = JsonSerializer.SerializeToElement(new { pairingsAvailable = true, pairedControllers = new[] { new { key = new string('a', 64), name = "同名控制端", since = 100L }, new { key = new string('b', 64), name = "同名控制端", since = 200L } } });
var pairings = PairedController.Read(paired);
Check(pairings.Length == 2 && pairings[0].Since == 200 && pairings[0].ShortKey != pairings[1].ShortKey, "paired controllers lost reverse order or duplicate-name identity distinction");
Check(pairings[0].IsCurrent(paired) && !pairings[0].IsCurrent(JsonSerializer.SerializeToElement(new { pairingsAvailable = true, pairedControllers = new[] { new { key = new string('b', 64), name = "同名控制端", since = 201L } } })), "pairing revocation matched only a display name or ignored its since generation");
Check(PairedController.Read(JsonSerializer.SerializeToElement(new { pairingsAvailable = false, pairedControllers = new[] { new { key = new string('a', 64), name = "旧记录", since = 100L } } })).Length == 0, "unreachable local host exposed revokable stale pairings");
var cursorState = new RemoteCursorState(); byte[] cursorPacket = new byte[32]; cursorPacket[0] = 2; cursorPacket[1] = 3; cursorPacket[2] = 3; cursorPacket[3] = 24; cursorPacket[8] = 2; cursorPacket[10] = 1; cursorPacket[12] = 1;
new byte[] { 255, 0, 0, 128, 0, 255, 0, 255 }.CopyTo(cursorPacket, 24);
Check(cursorState.Read(cursorPacket) && cursorState is { Known: true, Visible: true, Shape.HotX: 1 }, "cursor image/visibility/hotspot packet was not decoded");
Check(cursorState.Shape!.Rgba.AsSpan().SequenceEqual(cursorPacket.AsSpan(24)), "native cursor must receive straight-alpha RGBA without channel swapping");
cursorPacket[24] = 7;
Check(cursorState.Shape.Rgba[0] == 255, "cached native cursor must own its pixels independently of the incoming packet");
cursorPacket[24] = 255;
var firstShape = cursorState.Shape; byte[] cachedCursor = new byte[24]; cachedCursor[0] = 2; cachedCursor[1] = 5; cachedCursor[2] = 3; cachedCursor[3] = 24;
Check(cursorState.Read(cachedCursor) && ReferenceEquals(firstShape, cursorState.Shape), "cached cursor slot was copied/lost instead of reused");
cachedCursor[1] = 0; Check(cursorState.Read(cachedCursor) && !cursorState.Visible, "hidden remote cursor did not update automatic mode authority");
{
    var policy = new SessionInputPolicy();
    var edges = new List<(int Button, bool Down)>();
    void Send(int button, bool down) => edges.Add((button, down));
    void Move(uint mask, long nowMs)
    {
        if (policy.HasButtonChangeOnMove(mask)) policy.ForwardButtons(mask, nowMs, Send);
    }
    Move(2, 0);
    Check(!policy.TrackingClick && edges.Count == 0, "dragging into the picture must not manufacture a button press");
    policy.ForwardButtons(2, 0, Send);
    policy.ObserveCursor(false, 0);
    Check(policy.CanSendAbsolute(policy.AutomaticRelative), "a software cursor must allow absolute drag");
    policy.ObserveCursor(true, 10);
    policy.OnRemoteCursorChanged(false, policy.AutomaticRelative, foregroundAndActive: true);
    Check(policy.AutomaticRelative && !policy.RelativeClickRequired, "a held game camera button must switch to relative immediately");
    Check(!policy.CanSendAbsolute(policy.AutomaticRelative), "game capture must suppress absolute moves during the handoff");
    policy.ObserveCursor(false, 20);
    Move(3, 100); Move(3, 200); Move(2, 300); Move(3, 500); Move(2, 700);
    Check(!policy.TryReturnToDesktop(900) && policy.AutomaticRelative && policy.MouseButtons == 2,
        "two shots with the right button held must keep the camera locked past the deadline");
    policy.ForwardButtons(0, 901, Send);
    Check(edges.SequenceEqual([(1, true), (0, true), (0, false), (0, true), (0, false), (1, false)]),
        "right-held shots must reach the peer independently, including both left releases");
    Check(!policy.TryReturnToDesktop(1020) && !policy.CanSendAbsolute(policy.AutomaticRelative),
        "the final release must retain relative input briefly when the visibility deadline already elapsed");
    Check(policy.TryReturnToDesktop(1021) && policy.CanSendAbsolute(policy.AutomaticRelative),
        "the deferred desktop transition must finish without a new cursor packet");
    edges.Clear();
    policy.ForwardButtons(1, 1030, Send);
    Move(3, 1031); Move(2, 1032); Move(6, 1033); Move(30, 1034); Move(14, 1035); Move(10, 1036); Move(2, 1037); Move(0, 1038);
    Check(edges.SequenceEqual([(0, true), (1, true), (0, false), (2, true), (3, true), (4, true),
        (4, false), (2, false), (3, false), (1, false)]), "reverse release and five-button chords must preserve all changes");
    policy.ForwardButtons(2, 1040, Send);
    policy.OnInputReleased(false, false);
    Move(3, 1041);
    Check(!policy.TrackingClick && edges.Count == 11, "capture loss must cancel a chord without re-pressing on stale motion");

    policy.ObserveCursor(true, 1100);
    policy.ObserveCursor(false, 1110);
    policy.ObserveCursor(true, 1270);
    Check(!policy.TryReturnToDesktop(1300) && policy.AutomaticRelative, "a brief visible cursor must cancel its pending desktop return");
    policy.ObserveCursor(false, 1400);
    policy.ObserveCursor(false, 1600);
    Check(!policy.TryReturnToDesktop(1649) && policy.TryReturnToDesktop(1650),
        "a sustained visible cursor must exit on time even when the shape changes");
    policy.ObserveCursor(true, 1700);
    policy.ObserveCursor(false, 1710);
    policy.ForwardButtons(1, 1711, Send);
    policy.ForwardButtons(0, 1720, Send);
    Check(policy.DesktopDueMs == 1960 && !policy.TryReturnToDesktop(1720), "an early release must keep the longer visible deadline");
    policy.OnModeChanged();
    policy.ObserveCursor(true, 1850);
    Check(!policy.TryReturnToDesktop(2000) && policy.AutomaticRelative, "a previous mode's timer must not unlock the next capture");
    policy.OnLocalEscapeRelease(true);
    policy.ObserveCursor(true, 2010);
    policy.OnRemoteCursorChanged(false, true, foregroundAndActive: true);
    Check(policy.RelativeClickRequired && policy.HoverSuppressed, "visibility changes must not undo an explicit release");
    policy.OnRelativeLockFailed();
    Check(!policy.CanHoverAcquire(false, true, true, false, true, 0) && !policy.CanSendAbsolute(policy.AutomaticRelative),
        "capture failure must keep automatic game input off the absolute path and wait for deliberate reacquisition");
    Check(policy.OnMousePress(true, false, true, 2) == PointerPressAction.AcquireAndSwallow, "game activation must swallow its first click");
    policy.OnKeyboardEnterAcquire();
    Check(policy.SwallowingClick && !policy.HasButtonChangeOnMove(3) && !policy.HasButtonChangeOnMove(1),
        "acquiring the native owner must not forward part of an activation chord");
    Check(!policy.OnCapturedButtons(3, true, true, out _) && !policy.OnCapturedButtons(1, true, true, out _) && policy.SwallowingClick &&
        !policy.OnCapturedButtons(0, true, true, out _) && !policy.TrackingClick, "activation ends when every button is up");
    Check(policy.OnCapturedButtons(2, false, false, out bool leave) && !leave &&
        policy.OnCapturedButtons(0, false, false, out leave) && leave, "outside a desktop drag only the final up should release ownership");
    Check(policy.OnMousePress(true, true, true, 2) == PointerPressAction.AcquireAndForward, "the next game click must pass through");
}
{
    var policy = new SessionInputPolicy();
    policy.ObserveCursor(true, 0);
    policy.OnPossibleRemoteMenu(100);
    Check(!policy.TryReturnToDesktop(500), "a forwarded menu key by itself must not unlock the game");
    policy.ObserveCursor(true, 550);
    policy.ObserveCursor(false, 600);
    Check(policy.DesktopDueMs == 680 && !policy.TryReturnToDesktop(679), "a confirmed menu must use the shorter visible interval");
    policy.ForwardButtons(2, 690, (_, _) => { });
    Check(!policy.TryReturnToDesktop(700), "menu opening during a camera drag must wait for the last button up");
    policy.ForwardButtons(0, 701, (_, _) => { });
    Check(!policy.TryReturnToDesktop(780) && policy.TryReturnToDesktop(781), "the final release must complete a visible menu transition after the shorter grace");

    policy.ObserveCursor(true, 800);
    policy.OnPossibleRemoteMenu(900);
    policy.ObserveCursor(false, 1100);
    policy.ObserveCursor(true, 1150);
    Check(!policy.TryReturnToDesktop(1180), "hidden confirmation must still cancel a shorter desktop deadline");
    policy.ObserveCursor(false, 1200);
    policy.OnPossibleRemoteMenu(1210);
    Check(policy.DesktopDueMs == 1450 && !policy.TryReturnToDesktop(1449), "an existing cursor deadline must not be shortened");
    policy.ObserveCursor(true, 1450);
    policy.OnPossibleRemoteMenu(1500);
    policy.ObserveCursor(false, 2500);
    Check(policy.DesktopDueMs == 2750, "an expired menu hint must use the ordinary visible interval");

    policy.ObserveCursor(true, 2600);
    policy.OnPossibleRemoteMenu(2650);
    policy.OnInputReleased(true, true);
    policy.ObserveCursor(false, 2700);
    Check(policy.DesktopDueMs == 2950, "releasing input must discard a possible menu from the old capture");

    policy.ObserveCursor(true, 3000);
    policy.ForwardButtons(2, 3010, (_, _) => { });
    policy.ObserveCursor(false, 3020);
    policy.ForwardButtons(0, 3250, (_, _) => { });
    Check(policy.DesktopDueMs == 3370, "the final release must also postpone a nearly expired transition");
    policy.ForwardButtons(1, 3330, (_, _) => { });
    Check(!policy.TryReturnToDesktop(3370), "pressing again before the deadline must retain relative input");
    policy.ForwardButtons(0, 3390, (_, _) => { });
    Check(policy.DesktopDueMs == 3510, "releasing the new press must allow another capture confirmation");
    policy.ObserveCursor(true, 3470);
    Check(policy.DesktopDueMs is null && !policy.TryReturnToDesktop(3510) && policy.AutomaticRelative,
        "a resumed game capture during the release grace must discard the old visible sample");
}
cachedCursor[1] = 9; Check(cursorState.Read(cachedCursor) && cursorState.InFrame, "in-frame cursor was not distinguished from a local overlay");
Check(cursorState.ShowLocalPointer(false, true) && !cursorState.ShowLocalPointer(false, false), "embedded cursor must respect the local cursor preference");
Check(!cursorState.ShowLocalPointer(true, true), "relative mode must not draw a local cursor");
cachedCursor[1] = 1; Check(cursorState.Read(cachedCursor) && !cursorState.InFrame && cursorState.ShowLocalPointer(false, false), "a separately supplied cursor must remain the one system pointer with overlay unchecked");
Check(new RemoteCursorState().ShowLocalPointer(false, false), "unknown cursor metadata uses the ordinary arrow in absolute mode");
foreach (bool embedded in new[] { false, true })
{
    cachedCursor[1] = (byte)(embedded ? 9 : 1);
    Check(cursorState.Read(cachedCursor), "cursor metadata fixture must be valid");
    foreach (bool relative in new[] { false, true })
    foreach (bool overlay in new[] { false, true })
        Check(cursorState.ShowLocalPointer(relative, overlay) == (!relative && (!embedded || overlay)),
            $"native cursor visibility: embedded={embedded}, relative={relative}, overlay={overlay}");
}
foreach (var mode in new[] { "auto", "desktop", "game" })
{
    var settings = JsonSerializer.SerializeToElement(ConnectionQuality.Presets[1].StreamSettings(RemoteCursorState.DrawOnHost(mode)));
    Check(settings.GetProperty("drawCursor").GetBoolean() == (mode == "game"), $"only game mode requests host cursor composition: {mode}");
}
{
    var compatLane = new CursorCapturePolicy();
    compatLane.Reset();
    Check(!compatLane.Reconcile(true, true, false) && !compatLane.Draw, "saved game mode must not replace the ordinary capture before the first visible frame");
    compatLane.HasBaseline = true;
    Check(!compatLane.Reconcile(true, false, false) && !compatLane.Draw, "native in-frame, hidden or unknown cursor needs no live capture switch");
    Check(compatLane.Reconcile(true, true, false) && compatLane.Draw, "a confirmed separate visible cursor can request host painting after baseline");
    long firstPaint = compatLane.Revision;
    Check(!compatLane.Reconcile(true, false, false) && compatLane.Draw, "a host paint request must not oscillate on later in-frame metadata");
    Check(compatLane.Reconcile(false, true, true) && !compatLane.Draw && compatLane.Reconcile(true, true, true), "rapid toggles immediately select the latest policy");
    Check(!compatLane.Revert(firstPaint) && compatLane.Draw, "a late timeout cannot revert a newer cursor change");
    long secondPaint = compatLane.Revision;
    Check(compatLane.Revert(secondPaint) && !compatLane.Draw && !compatLane.Revert(secondPaint), "one failed source switch reverts exactly once");
    Check(!compatLane.Reconcile(true, true, false) && !JsonSerializer.SerializeToElement(ConnectionQuality.Presets[1].StreamSettings(compatLane.Draw)).GetProperty("drawCursor").GetBoolean(),
        "metadata and ordinary quality changes must retain a working fallback lane");
    Check(compatLane.Reconcile(true, true, true), "an explicit user change may try the painted source again");
    long beforeReconnect = compatLane.Revision;
    compatLane.Reset();
    Check(!compatLane.HasBaseline && !compatLane.Draw && !compatLane.Revert(beforeReconnect), "reconnection starts plain and invalidates pending checks");
    var compatProbe = new CursorFrameProbe(5, 1);
    compatProbe.Note(6, 1, true, 100);
    compatProbe.Note(5, 0, true, 101);
    Check(!compatProbe.RepliedOrStreaming(101), "unrelated route or background stream cannot confirm a source change");
    compatProbe.Note(5, 1, false, 1000);
    Check(compatProbe.Streaming(1400) && compatProbe.RepliedOrStreaming(1400) && !compatProbe.Streaming(3000) && !compatProbe.RepliedOrStreaming(3000), "flowing deltas count as live video but an old delta does not");
    compatProbe.Note(5, 1, true, 3200);
    Check(compatProbe.RepliedOrStreaming(8000) && !compatProbe.Streaming(8000), "an early pre-switch keyframe without continued streaming requires a post-switch confirmation probe");
    var confirmProbe = new CursorFrameProbe(5, 1);
    Check(!confirmProbe.RepliedOrStreaming(8500), "stalled capture after an old keyframe must fail the confirmation probe");
    confirmProbe.Note(5, 1, true, 8600);
    Check(confirmProbe.RepliedOrStreaming(9000), "a post-switch refresh response confirms a healthy static desktop");
}
cursorPacket[12] = 2; Check(!cursorState.Read(cursorPacket), "out-of-bounds cursor hotspot was accepted");
foreach (double dpi in new[] { 1d, 1.25, 1.5, 2d })
{
    var scale = RemoteCursorState.PixelScale(new ViewportTransform(1000, 800, 2000, 1000, dpi, dpi));
    Check(Math.Abs(scale.X - .5) < .001 && Math.Abs(scale.Y - .5) < .001, "cursor/hotspot scaled with DPI twice or ignored letterbox scaling");
    var host4k = new RemoteDisplay(0, "DELL U2723QE", 3840, 2160, true);
    foreach (var (streamW, streamH) in new[] { (3840u, 2160u), (1920u, 1080u), (1280u, 720u), (960u, 540u) })
    {
        double physical = RemoteCursorState.PhysicalScale(new ViewportTransform(1920 / dpi, 1080 / dpi, streamW, streamH, dpi, dpi), host4k);
        Check(Math.Abs(physical - .5) < .002, "encoded stream downscaling or local DPI distorted remote cursor physical size");
    }
}
{
    var displays = new[] { new RemoteDisplay(0, "4K", 3840, 2160, true), new RemoteDisplay(1, "FHD", 1920, 1080, false) };
    Check(RemoteCursorState.ActiveDisplay(displays, 1)?.Width == 1920 && RemoteCursorState.ActiveDisplay(displays, null) is null &&
        RemoteCursorState.ActiveDisplay([displays[0]], null)?.Width == 3840, "active display lookup misattributed multi-monitor or single-monitor capture bounds");
    double zoomedOn4k = RemoteCursorState.PhysicalScale(new ViewportTransform(1920, 1080, 1920, 1080, 2.5, 2.5), displays[1]);
    Check(Math.Abs(zoomedOn4k - 2.5) < .001, "high-DPI or zoomed cursor scale was prematurely clamped");
    double rotated = RemoteCursorState.PhysicalScale(new ViewportTransform(1080, 1920, 1080, 1920, 1, 1), new RemoteDisplay(0, "Rotated", 2160, 3840, true));
    double staleLandscape = RemoteCursorState.PhysicalScale(new ViewportTransform(1080, 1920, 1080, 1920, 1, 1), displays[0]);
    Check(Math.Abs(rotated - .5) < .001 && Math.Abs(staleLandscape - .5) < .001, "portrait rotation mismatched landscape display metadata");
}
cursorState.Reset(); cachedCursor[1] = 5;
Check(cursorState.Read(cachedCursor) && cursorState.Shape is null, "a new authenticated session reused the old cursor cache");
var touchPoints = new RemoteContacts();
for (uint i = 10; i < 20; i++) Check(touchPoints.Down(i, .2, .8) is { Phase: "down" }, "protocol contact capacity was lost");
Check(touchPoints.Down(20, 0, 0) is null && touchPoints.Down(10, 0, 0) is null, "overflow or duplicate contact ids were forwarded");
Check(touchPoints.Move(11, -1, 2) is { X: 0, Y: 1, Phase: "move" }, "captured contact moving outside the image did not clamp");
var ended = touchPoints.End(11, false); Check(ended is { Phase: "up" } && touchPoints.Down(30, .5, .5)!.Id == ended.Id, "contact up did not free the protocol slot");
var cancelledPoints = touchPoints.CancelAll(); Check(cancelledPoints.Length == 10 && cancelledPoints.All(p => p.Phase == "cancel") && touchPoints.Count == 0, "focus/session release left remote contact state held");
Check(RemoteContacts.CanForward(true, 0) && !RemoteContacts.CanForward(true, 1) && !RemoteContacts.CanForward(false, 0), "touch ignored the existing protocol capability/multi-stream boundary");
{
    var enrichedMonitors = new SessionDisplayState();
    Check(enrichedMonitors.MenuTitle == "显示屏待报告", "empty display menu title drifted");
    enrichedMonitors.Read(JsonSerializer.SerializeToElement(new
    {
        current = 0,
        displays = new[]
        {
            new
            {
                index = 0,
                name = "DISPLAY1",
                label = "LQ25F240L",
                width = 1920,
                height = 1080,
                primary = true,
                nativeMode = new { width = 2560, height = 1440 },
                modes = new[] { new { width = 2560, height = 1440 }, new { width = 1920, height = 1080 }, new { width = 1280, height = 720 } },
                scalePercent = 125,
                recommendedScalePercent = 125,
                scales = new[] { 100, 125, 150, 175, 200, 225, 250 }
            }
        }
    }));
    Check(enrichedMonitors.MenuTitle == "显示屏 1 (LQ25F240L)" && enrichedMonitors.Caption == "显示器 1/1", "display model label did not format into menu title while preserving diagnostic caption");
    var activeMonitor = enrichedMonitors.ActiveMonitor!;
    Check(activeMonitor.EffectiveNativeMode == new RemoteResolution(2560, 1440) && activeMonitor.CurrentMode == new RemoteResolution(1920, 1080), "overridden display lost its host baseline native resolution");
    Check(activeMonitor.CanUseResolution(new RemoteResolution(1920, 1080)) && !activeMonitor.CanUseResolution(new RemoteResolution(3440, 1440)), "resolution capability check accepted an unsupported display mode");
    Check(activeMonitor.FormatScaleChoice(125) == "缩放 125% (推荐)" && activeMonitor.FormatScaleChoice(150) == "缩放 150%", "recommended scale badge formatting drifted");
    var (primaryScales, extraScales) = activeMonitor.PartitionScales();
    Check(primaryScales.SequenceEqual(new[] { 100, 125, 150, 175, 200 }) && extraScales.SequenceEqual(new[] { 225, 250 }), "DPI scale partitioning did not separate >200% into Other Scales");

    Check(ConnectionQuality.VisibleStreamResolutions(2560, 1440, 1080).SequenceEqual(new[] { 720, 1080, 1440, 0 }), "2K monitor failed to hide redundant 4K stream resolution tier");
    Check(ConnectionQuality.VisibleStreamResolutions(1920, 1080, 1080).SequenceEqual(new[] { 720, 1080, 0 }), "1080p monitor failed to hide redundant 1440p/4K stream resolution tiers");
    Check(ConnectionQuality.VisibleStreamResolutions(1920, 1080, 2160).SequenceEqual(new[] { 720, 1080, 2160, 0 }), "explicitly active stream tier must remain visible so user can see current selection");
    Check(ConnectionQuality.FormatStreamResolution(1080, 2560, 1440) == "1080p (1920 × 1080)" &&
          ConnectionQuality.FormatStreamResolution(0, 2560, 1440) == "原始分辨率 (2560 × 1440)" &&
          ConnectionQuality.FormatStreamResolution(1080, 1920, 1200) == "1080p (1728 × 1080)", "stream resolution label did not compute actual aspect-ratio pixel dimensions");
}
{
    Check(DeviceControlPolicy.ReadDesktopControllers(JsonSerializer.SerializeToElement(new { controllers = 2, desktopControllers = 1 })) == 1 &&
          DeviceControlPolicy.ReadDesktopControllers(JsonSerializer.SerializeToElement(new { controllers = 2 })) == 0,
          "desktop controller count parser must read explicit desktopControllers without conflating terminal-only controllers");
    Check(DeviceControlPolicy.OutgoingBlockReason(false, 1, true, 123456, "654321") == DeviceControlPolicy.IncomingControlBlockedMessage,
          "incoming desktop control must block outgoing remote desktop and terminal connections");
    Check(DeviceControlPolicy.OutgoingBlockReason(false, 0, true, 123456, "123456") == DeviceControlPolicy.SelfControlBlockedMessage &&
          DeviceControlPolicy.OutgoingBlockReason(false, 0, false, 123456, "123456") is null &&
          DeviceControlPolicy.OutgoingBlockReason(false, 0, true, 123456, "654321") is null,
          "self-control block must match only the connected local host code");
    Check(DeviceControlPolicy.OutgoingBlockReason(true, 1, true, 123456, "123456") is null,
          "isolated integration tests must remain exempt for local loopback smoke validation");
    var incomingRetry = DesktopRetryPolicy.Describe("nonRetryable incomingControlActive");
    var selfRetry = DesktopRetryPolicy.Describe("nonRetryable selfControl");
    Check(!incomingRetry.CanRetry && incomingRetry.Message == DeviceControlPolicy.IncomingControlBlockedMessage &&
          !selfRetry.CanRetry && selfRetry.Message == DeviceControlPolicy.SelfControlBlockedMessage,
          "retry policy must stop automatic retries and show clear Chinese messages for reverse/self control blocks");
    Check(!DeviceControlPolicy.CanDisconnect(OutgoingDeviceControlState.None) &&
          DeviceControlPolicy.CanDisconnect(OutgoingDeviceControlState.Connecting) &&
          DeviceControlPolicy.CanDisconnect(OutgoingDeviceControlState.Controlling),
          "disconnect capability must track active or connecting control states");
    Check(DeviceControlPolicy.BadgeText(OutgoingDeviceControlState.Controlling) == "操控中" &&
          DeviceControlPolicy.BadgeText(OutgoingDeviceControlState.Connecting) == "连接中" &&
          DeviceControlPolicy.BadgeText(OutgoingDeviceControlState.None) == "" &&
          DeviceControlPolicy.SidebarCaption(OutgoingDeviceControlState.Controlling, "online") == "本机正在操控" &&
          DeviceControlPolicy.DetailBannerTitle(OutgoingDeviceControlState.Controlling) == "本机正在控制此设备",
          "sidebar and detail captions for device control state drifted");
    var disconnectPrompt = DeviceControlPolicy.FormatDisconnectDialog("设计工作站");
    Check(disconnectPrompt.Title == "断开与「设计工作站」的连接？" && disconnectPrompt.Content.Contains("设计工作站"),
          "disconnect confirmation dialog must name the target device");
    const string duplicateErr = "Airhand is already running; exit its tray before switching clients";
    Check(SingleInstancePolicy.ShouldExitSilentlyOnDuplicate(false, false, duplicateErr) &&
          !SingleInstancePolicy.ShouldExitSilentlyOnDuplicate(false, true, duplicateErr) &&
          !SingleInstancePolicy.ShouldExitSilentlyOnDuplicate(true, false, duplicateErr) &&
          !SingleInstancePolicy.ShouldExitSilentlyOnDuplicate(false, false, "other failure"),
          "elevated startup blocked by an existing tray instance must not exit silently");
    Check(SingleInstancePolicy.FormatStartupError(true, duplicateErr) == SingleInstancePolicy.ElevatedBlockedByRunningTrayMessage &&
          SingleInstancePolicy.FormatStartupError(false, duplicateErr) == duplicateErr,
          "elevated duplicate startup must explain exiting the background tray before relaunching as administrator");
    Check(SingleInstancePolicy.CanReuseDevelopmentInstance(false, JsonSerializer.SerializeToElement(new { elevated = false })) &&
          !SingleInstancePolicy.CanReuseDevelopmentInstance(true, JsonSerializer.SerializeToElement(new { elevated = false })) &&
          !SingleInstancePolicy.CanReuseDevelopmentInstance(true, JsonSerializer.SerializeToElement(new { protocol = 1 })) &&
          SingleInstancePolicy.CanReuseDevelopmentInstance(true, JsonSerializer.SerializeToElement(new { elevated = true })),
          "elevated source launch must reject silently reusing a non-elevated background instance");
    foreach (string cli in new[] { "--service", "--agent", "--install", "--install-user", "--stop", "--uninstall", "--install-vdd", "--uninstall-vdd", "--terminal", "--verify-service-cli" })
        Check(SingleInstancePolicy.IsServiceCliFlag(cli), $"service/installer CLI flag was not routed pre-XAML: {cli}");
    foreach (string uiArg in new[] { "--console", "--development", "--ui-preview", "--verify-diagnostics", "airhand://connect?code=123456", "" })
        Check(!SingleInstancePolicy.IsServiceCliFlag(uiArg), $"UI argument was misclassified as headless service CLI: {uiArg}");
    Check(SingleInstancePolicy.ExtractInvitationArgument(["Airhand.WinUI.exe", "--console", "airhand://connect?code=123456&pairing=654321"]) == "airhand://connect?code=123456&pairing=654321" &&
          SingleInstancePolicy.ExtractInvitationArgument(["airhand://connect?code=123456"]) is null &&
          SingleInstancePolicy.ExtractInvitationArgument(["Airhand.WinUI.exe", "--console"]) is null &&
          SingleInstancePolicy.ExtractInvitationArgument(["Airhand.WinUI.exe", "airhand://connect?code=" + new string('1', 9000)]) is null,
          "URL protocol argument extractor must pick bounded airhand:// arguments after argv[0]");
}
Console.WriteLine($"model tests passed: {checks} assertions; geometry, codecs, UI state, input, ordered display delivery and persisted switch diagnostics");
