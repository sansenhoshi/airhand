using System.Text.Json;

namespace Airhand.WinUI;

internal sealed record PeerFeedback(string Key, string Message, bool Error);
internal static class PeerFeedbackText
{
    internal static PeerFeedback? Read(JsonElement value)
    {
        if (!value.TryGetProperty("kind", out var type) || type.ValueKind != JsonValueKind.String) return null;
        string kind = type.GetString()!;
        bool Flag(string key) => value.TryGetProperty(key, out var flag) && flag.ValueKind == JsonValueKind.True;
        string? message = kind switch
        {
            "noDisplays" => "对端没有可用显示器。",
            "wayland" => "对端正在使用 Wayland，部分采集或输入能力可能受限。",
            "captureFailed" => "对端画面采集失败，可检查显示器、权限或显卡状态。",
            "captureRecovered" => "",
            "audioFailed" => "对端声音采集失败，视频连接可以继续。",
            "audioRecovered" => "",
            "missingPermissions" => Flag("screen") || Flag("input") ? "对端需要授予" + (Flag("screen") ? "屏幕录制" : "") + (Flag("screen") && Flag("input") ? "和" : "") + (Flag("input") ? "输入控制" : "") + "权限。" : "",
            "awdl" => Flag("active") ? "对端 Mac 的 Wi-Fi 直连可能导致周期性卡顿。" : "",
            "windowsToGo" => "对端被标记为 Windows To Go，系统可能限制硬件编码。",
            _ => null
        };
        if (message is null) return null;
        string key = kind switch { "captureRecovered" => "captureFailed", "audioRecovered" => "audioFailed", _ => kind };
        return new(key, message, kind is "noDisplays" or "captureFailed" or "audioFailed");
    }
}
