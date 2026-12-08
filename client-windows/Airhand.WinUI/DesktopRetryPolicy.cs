using System.Text.Json;

namespace Airhand.WinUI;

internal sealed record DesktopRetryPolicy(string Message, bool CanRetry = true, bool EditConnection = false, int FixedDelay = 0)
{
    internal int DelaySeconds(int attempt) => FixedDelay != 0 ? FixedDelay : 1 << Math.Clamp(attempt - 1, 0, 3);

    internal static DesktopRetryPolicy Describe(string raw)
    {
        string kind = raw.Trim(), detail = "";
        const string stoppedPrefix = "nonRetryable ";
        if (kind.StartsWith(stoppedPrefix, StringComparison.OrdinalIgnoreCase))
            return Describe(kind[stoppedPrefix.Length..]) with { CanRetry = false };
        if (kind.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(kind);
                var root = document.RootElement;
                if (root.TryGetProperty("kind", out var value) && value.ValueKind == JsonValueKind.String) kind = value.GetString()!;
                if (root.TryGetProperty("detail", out var extra) && extra.ValueKind == JsonValueKind.String) detail = extra.GetString()!;
            }
            catch (JsonException) { }
        }
        // Immediate connect failures use Rust's Debug variant; closed events carry a tagged JSON problem.
        string name = kind.Split([' ', '{', ':'], 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant() ?? "";
        return name switch
        {
            "pairingfailed" => new("配对码不正确。请核对对方的六位配对码。", false, true),
            "pairingrequired" => new("对方要求配对。请输入对方提供的配对码。", false, true),
            "pairingunavailable" => new("对方暂时不接受配对。请对方更换配对码后再试。", false, true),
            "hostkeychanged" => new("设备身份与上次不同。请先向对方核实，再在设备详情中处理旧配对。", false, true),
            "codenotfound" or "codechanged" or "invalidcode" => new("控制码不存在、已更换或对方已离线。请向对方核对控制码。", false, true),
            "kicked" or "hostended" => new("对方已结束本次共享。", false),
            "peerincompatible" or "serverincompatible" or "incompatible" => new("两端版本不兼容，请更新 Airhand 后再试。", false),
            "ratelimited" => new("连接尝试过于频繁。请稍后再试。", false),
            "certmismatch" => new("服务器证书不匹配。请核对服务器设置。", false),
            "incomingcontrolactive" => new(DeviceControlPolicy.IncomingControlBlockedMessage, false),
            "selfcontrol" => new(DeviceControlPolicy.SelfControlBlockedMessage, false),
            "terminalunavailable" or "nonretryable" => new("对方未接受本次连接。", false),
            "hostoffline" => new("对方设备已离线。", FixedDelay: 60),
            "notconnected" => new("尚未连上服务器。", FixedDelay: 5),
            "servertimeout" => new("等待服务器响应超时。"),
            "serverlost" or "serverunreachable" => new("无法连接服务器，请检查网络。"),
            "hostbusy" => new("对方设备的会话数已达上限。"),
            _ => new("连接中断：" + (detail.Length != 0 ? detail : kind))
        };
    }
}
