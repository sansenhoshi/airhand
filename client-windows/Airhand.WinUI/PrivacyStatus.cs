using System.Text.Json;

namespace Airhand.WinUI;

// The peer owns this state. A queued command is deliberately not an On/Off event.
internal sealed record PrivacyStatus(string State, string? Detail)
{
    internal bool Active => State is "starting" or "on";
    internal bool Usable => State is "off" or "starting" or "on" or "failed";
    internal string Caption => State switch
    {
        "unavailable" => "对端暂不可用", "notAllowed" => "对端设置不允许",
        "starting" => "正在开启", "on" => "已开启", "failed" => "开启失败", _ => "已关闭"
    };
    internal string Describe(bool mac) => State switch
    {
        "unavailable" => mac ? "需要在对端 Mac 的系统设置 → 隐私与安全性 → 辅助功能中允许 Airhand。" : "需要对端为所有用户安装 Airhand，并安装虚拟显示器驱动。源码测试版不会自动安装。",
        "notAllowed" => "对端配置 privacy_mode 不允许防窥模式。",
        "starting" => mac ? "正在开启防窥模式，请等待对端状态确认。" : "正在开启防窥模式：对端正在切换虚拟显示器，可能需要几秒钟。",
        "on" => "防窥模式已开启：对端的本机屏幕与键鼠被遮蔽，远程操作仍可继续。断开后按对端既有恢复规则处理；重连期间可能继续保持。",
        "failed" => "防窥模式未能开启，对端已恢复。原因：" + (string.IsNullOrWhiteSpace(Detail) ? "对端未提供详情" : Detail),
        _ => mac ? "开启后，对端 Mac 的屏幕黑屏，本机键鼠和触控板不可操作；远程操作仍可继续。断开后由对端自动恢复。" : "开启后，对端全部物理屏幕黑屏，本机键鼠不可操作，远程画面切换到虚拟显示器。断开后由对端自动恢复。"
    };
    internal static PrivacyStatus? Read(JsonElement value)
    {
        if (!value.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String) return null;
        string? name = state.GetString();
        if (name is not ("unavailable" or "notAllowed" or "off" or "starting" or "on" or "failed")) return null;
        return new(name, value.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String ? detail.GetString() : null);
    }
}
