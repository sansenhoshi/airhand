using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private string[] VerifyCodecForPreview()
    {
        if (!AutomationLease.Active || captureInput) throw new InvalidOperationException("Input-disabled codec fixture required");
        var checks = new List<string>(); var actions = new List<string>();
        void Check(bool valid, string name) { if (!valid) throw new InvalidOperationException(name); checks.Add(name); }
        var original = requestedQuality; string[] local = localCodecs.ToArray(), peer = peerCodecs.ToArray();
        RemoteAction += actions.Add;
        try
        {
            SetLocalCodecs(new[] { "h264", "h265", "av1" }); SetRequestedQuality(original with { Codec = "av1" });
            SessionId = 0;
            MediaStatus(JsonSerializer.SerializeToElement(new { type = "hello", codecs = new[] { "h264", "h265" } }));
            Check(requestedQuality.Codec == "h265" && qualityDirty, "early peer capabilities fit unsupported AV1 to common H.265");
            Check(!actions.Any(a => a.StartsWith("quality:", StringComparison.Ordinal)), "codec fit waits for a valid session id before sending");
            SetConnected(1, 1, remoteName.Text);
            var sent = actions.Where(a => a.StartsWith("quality:", StringComparison.Ordinal)).ToArray();
            Check(sent.Length == 1, "connecting flushes the deferred codec correction exactly once");
            using (var json = JsonDocument.Parse(sent[0][8..])) Check(json.RootElement.GetProperty("codec").GetString() == "h265", "wire settings use protocol h265 instead of unsupported hevc spelling");
            var menu = controlCenterFlyout!; BuildControlCenter(menu);
            var choices = controlCenterBranches["quality-codec"].Items.OfType<RadioMenuFlyoutItem>().ToArray();
            var hevc = choices.Single(i => AutomationProperties.GetAutomationId(i) == "Menu.Quality.Codec.h265");
            Check(hevc.IsEnabled && hevc.IsChecked, "native H.265 menu stays enabled and selected when both peers report h265");
            Check(!choices.Single(i => AutomationProperties.GetAutomationId(i) == "Menu.Quality.Codec.av1").IsEnabled, "unsupported peer AV1 stays disabled");
            MediaStatus(JsonSerializer.SerializeToElement(new { type = "encoder", stream = 0, codec = "h264", name = "H.264 fixture", hardware = true }));
            Check(telemetry.Encoder == "H.264 · 硬件编码" && requestedQuality.Codec == "h265", "actual H.264 report is not relabelled as the requested H.265");
            ChangeQuality(requestedQuality with { Codec = "h264" });
            int count = actions.Count; FitRequestedCodec();
            Check(requestedQuality.Codec == "h264" && actions.Count == count, "a manual compatible H.264 choice is preserved");
            return checks.ToArray();
        }
        finally
        {
            RemoteAction -= actions.Add; SetRequestedQuality(original); SetLocalCodecs(local);
            peerCodecs.Clear(); foreach (string codec in peer) peerCodecs.Add(codec);
        }
    }
}
