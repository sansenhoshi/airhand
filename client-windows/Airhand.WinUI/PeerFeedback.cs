using System.Text.Json;

namespace Airhand.WinUI;

internal sealed record PeerFeedback(string Key, Func<string> DescribeMessage, bool Error)
{
    internal string Message => DescribeMessage();
}
internal static class PeerFeedbackText
{
    internal static PeerFeedback? Read(JsonElement value)
    {
        if (!value.TryGetProperty("kind", out var type) || type.ValueKind != JsonValueKind.String) return null;
        string kind = type.GetString()!;
        bool Flag(string key) => value.TryGetProperty(key, out var flag) && flag.ValueKind == JsonValueKind.True;
        bool screen = Flag("screen"), input = Flag("input"), active = Flag("active");
        string Message() => kind switch
        {
            "noDisplays" => L.Text("对端没有可用显示器。", "No displays are available on the remote device."),
            "wayland" => L.Text("对端正在使用 Wayland，部分采集或输入能力可能受限。", "The remote device uses Wayland. Capture or input features may be limited."),
            "captureFailed" => L.Text("对端画面采集失败，可检查显示器、权限或显卡状态。", "Remote screen capture failed. Check the displays, permissions, or graphics adapter."),
            "captureRecovered" => "",
            "audioFailed" => L.Text("对端声音采集失败，视频连接可以继续。", "Remote audio capture failed. Video can continue."),
            "audioRecovered" => "",
            "missingPermissions" => (screen, input) switch
            {
                (true, true) => L.Text("对端需要授予屏幕录制和输入控制权限。", "The remote device needs screen recording and input control permissions."),
                (true, false) => L.Text("对端需要授予屏幕录制权限。", "The remote device needs screen recording permission."),
                (false, true) => L.Text("对端需要授予输入控制权限。", "The remote device needs input control permission."),
                _ => ""
            },
            "awdl" => active ? L.Text("对端 Mac 的 Wi-Fi 直连可能导致周期性卡顿。", "Wi-Fi peer-to-peer activity on the remote Mac may cause periodic stuttering.") : "",
            "windowsToGo" => L.Text("对端被标记为 Windows To Go，系统可能限制硬件编码。", "The remote device reports Windows To Go, which may limit hardware encoding."),
            _ => ""
        };
        if (kind is not ("noDisplays" or "wayland" or "captureFailed" or "captureRecovered" or "audioFailed" or "audioRecovered" or "missingPermissions" or "awdl" or "windowsToGo")) return null;
        string key = kind switch { "captureRecovered" => "captureFailed", "audioRecovered" => "audioFailed", _ => kind };
        return new(key, Message, kind is "noDisplays" or "captureFailed" or "audioFailed");
    }
}
