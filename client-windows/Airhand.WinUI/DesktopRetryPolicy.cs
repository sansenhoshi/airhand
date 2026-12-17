using System.Text.Json;

namespace Airhand.WinUI;

internal sealed record DesktopRetryPolicy(Func<string> DescribeMessage, bool CanRetry = true, bool EditConnection = false, int FixedDelay = 0)
{
    internal string Message => DescribeMessage();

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
            "pairingfailed" => new(() => L.Text("配对码不正确。请核对对方的六位配对码。", "Incorrect pairing code. Check the six-digit code with the remote user."), false, true),
            "pairingrequired" => new(() => L.Text("对方要求配对。请输入对方提供的配对码。", "The remote device requires pairing. Enter the code from the remote user."), false, true),
            "pairingunavailable" => new(() => L.Text("对方暂时不接受配对。请对方更换配对码后再试。", "The remote device is temporarily unavailable for pairing. Ask the remote user to change the pairing code, then try again."), false, true),
            "hostkeychanged" => new(() => L.Text("设备身份与上次不同。请先向对方核实，再在设备详情中处理旧配对。", "The device identity has changed. Verify it with the remote user, then review the saved pairing in Device details."), false, true),
            "codenotfound" or "codechanged" or "invalidcode" => new(() => L.Text("控制码不存在、已更换或对方已离线。请向对方核对控制码。", "The access code may be invalid or outdated, or the device may be offline. Verify the code with the remote user."), false, true),
            "kicked" or "hostended" => new(() => L.Text("对方已结束本次共享。", "The remote user ended sharing."), false),
            "peerincompatible" or "serverincompatible" or "incompatible" => new(() => L.Text("两端版本不兼容，请更新 Airhand 后再试。", "The versions are incompatible. Update Airhand and try again."), false),
            "ratelimited" => new(() => L.Text("连接尝试过于频繁。请稍后再试。", "Too many connection attempts. Try again later."), false),
            "certmismatch" => new(() => L.Text("服务器证书不匹配。请核对服务器设置。", "The server certificate does not match. Check the server settings."), false),
            "incomingcontrolactive" => new(() => DeviceControlPolicy.IncomingControlBlockedMessage, false),
            "selfcontrol" => new(() => DeviceControlPolicy.SelfControlBlockedMessage, false),
            "terminalunavailable" or "nonretryable" => new(() => L.Text("对方未接受本次连接。", "The remote device did not accept this connection."), false),
            "hostoffline" => new(() => L.Text("对方设备已离线。", "The remote device is offline."), FixedDelay: 60),
            "notconnected" => new(() => L.Text("尚未连上服务器。", "Not connected to the server yet."), FixedDelay: 5),
            "servertimeout" => new(() => L.Text("等待服务器响应超时。", "The server did not respond in time.")),
            "serverlost" or "serverunreachable" => new(() => L.Text("无法连接服务器，请检查网络。", "Could not connect to the server. Check your network connection.")),
            "hostbusy" => new(() => L.Text("对方设备的会话数已达上限。", "The remote device has reached its session limit.")),
            _ => new(() => L.Text("连接中断：", "Connection lost: ") + (detail.Length != 0 ? detail : kind))
        };
    }
}
