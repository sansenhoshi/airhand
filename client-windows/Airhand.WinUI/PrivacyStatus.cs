using System.Text.Json;

namespace Airhand.WinUI;

// The peer owns this state. A queued command is deliberately not an On/Off event.
internal sealed record PrivacyStatus(string State, string? Detail)
{
    internal bool Active => State is "starting" or "on";
    internal bool Usable => State is "off" or "starting" or "on" or "failed";
    internal string Caption => State switch
    {
        "unavailable" => L.Text("对端暂不可用", "Unavailable on remote device"), "notAllowed" => L.Text("对端设置不允许", "Blocked by remote settings"),
        "starting" => L.Text("正在开启", "Turning on"), "on" => L.Text("已开启", "On"), "failed" => L.Text("开启失败", "Could not turn on"), _ => L.Text("已关闭", "Off")
    };
    internal string Describe(bool mac) => State switch
    {
        "unavailable" => mac ? L.Text("需要在对端 Mac 的系统设置 → 隐私与安全性 → 辅助功能中允许 Airhand。", "On the remote Mac, allow Airhand in System Settings → Privacy & Security → Accessibility.") : L.Text("需要对端为所有用户安装 Airhand，并安装虚拟显示器驱动。源码测试版不会自动安装。", "Install Airhand for all users and install the virtual display driver on the remote device. Development builds do not install the driver automatically."),
        "notAllowed" => L.Text("对端配置 privacy_mode 不允许防窥模式。", "The remote privacy_mode setting blocks Privacy mode."),
        "starting" => mac ? L.Text("正在开启防窥模式，请等待对端状态确认。", "Turning on Privacy mode. Waiting for the remote device to confirm.") : L.Text("正在开启防窥模式：对端正在切换虚拟显示器，可能需要几秒钟。", "Turning on Privacy mode. The remote device is switching to a virtual display and may take a few seconds."),
        "on" => L.Text("防窥模式已开启：对端的本机屏幕与键鼠被遮蔽，远程操作仍可继续。断开后按对端既有恢复规则处理；重连期间可能继续保持。", "Privacy mode is on. The remote device hides its local screens and pauses local input. Remote control remains available. The remote device handles recovery after disconnect and may keep Privacy mode active during reconnection."),
        "failed" => L.Text("防窥模式未能开启，对端已恢复。原因：", "Could not turn on Privacy mode. The remote device recovered. Reason: ") + (string.IsNullOrWhiteSpace(Detail) ? L.Text("对端未提供详情", "No details from remote device") : Detail),
        _ => mac ? L.Text("开启后，对端 Mac 的屏幕黑屏，本机键鼠和触控板不可操作；远程操作仍可继续。断开后由对端自动恢复。", "Privacy mode blanks the remote Mac's screens and disables its local keyboard, mouse, and trackpad. Remote control remains available. The remote Mac restores local access automatically after disconnect.") : L.Text("开启后，对端全部物理屏幕黑屏，本机键鼠不可操作，远程画面切换到虚拟显示器。断开后由对端自动恢复。", "Privacy mode blanks all physical screens on the remote device, disables local input, and switches the session to a virtual display. The remote device restores local access automatically after disconnect.")
    };
    internal static PrivacyStatus? Read(JsonElement value)
    {
        if (!value.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String) return null;
        string? name = state.GetString();
        if (name is not ("unavailable" or "notAllowed" or "off" or "starting" or "on" or "failed")) return null;
        return new(name, value.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String ? detail.GetString() : null);
    }
}
