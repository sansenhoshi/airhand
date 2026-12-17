using System.Text.Json;

namespace Airhand.WinUI;

internal sealed record ServerConnectionStatus(string State, string? ProblemKind = null, string? TechnicalDetail = null)
{
    internal string Caption => State switch
    {
        "connected" => L.Text("服务器已连接", "Connected to server"),
        "connecting" => L.Text("正在连接服务器…", "Connecting to server…"),
        "disconnected" => ProblemKind switch
        {
            "certMismatch" => L.Text("服务器证书不匹配", "Server certificate mismatch"),
            "incompatible" => L.Text("服务器协议版本不兼容", "Incompatible server protocol version"),
            "serverUnreachable" => L.Text("无法连接中继服务器", "Cannot reach the relay server"),
            "serverLost" => L.Text("中继连接已断开，正在重试", "Relay disconnected. Retrying…"),
            _ => L.Text("服务器连接失败", "Server connection failed")
        },
        _ => L.Text("尚未启动连接核心", "Connection service has not started")
    };
    internal static ServerConnectionStatus Read(JsonElement value)
    {
        string state = value.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "unknown";
        if (!value.TryGetProperty("reason", out var reason) || reason.ValueKind != JsonValueKind.Object) return new(state);
        string? kind = reason.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
        return new(state, kind, reason.GetRawText());
    }
}
