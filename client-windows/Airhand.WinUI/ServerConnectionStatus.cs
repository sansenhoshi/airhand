using System.Text.Json;

namespace Airhand.WinUI;

internal sealed record ServerConnectionStatus(string State, string? ProblemKind = null, string? TechnicalDetail = null)
{
    internal string Caption => State switch
    {
        "connected" => "服务器已连接",
        "connecting" => "正在连接服务器…",
        "disconnected" => ProblemKind switch
        {
            "certMismatch" => "服务器证书不匹配",
            "incompatible" => "服务器协议版本不兼容",
            "serverUnreachable" => "无法连接中继服务器",
            "serverLost" => "中继连接已断开，正在重试",
            _ => "服务器连接失败"
        },
        _ => "尚未启动连接核心"
    };
    internal static ServerConnectionStatus Read(JsonElement value)
    {
        string state = value.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "unknown";
        if (!value.TryGetProperty("reason", out var reason) || reason.ValueKind != JsonValueKind.Object) return new(state);
        string? kind = reason.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
        return new(state, kind, reason.GetRawText());
    }
}
