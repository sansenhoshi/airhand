using System.Text.Json;

namespace Airhand.WinUI;

internal enum OutgoingDeviceControlState
{
    None = 0,
    Connecting = 1,
    Controlling = 2
}

internal static class DeviceControlPolicy
{
    internal const string IncomingControlBlockedMessage = "本机正在被远程控制中，暂不允许从本机发起远程桌面或终端连接。";
    internal const string SelfControlBlockedMessage = "不能远程控制本机。";

    internal static uint ReadDesktopControllers(JsonElement host)
    {
        if (host.ValueKind != JsonValueKind.Object) return 0;
        if (host.TryGetProperty("desktopControllers", out var desktop) && desktop.ValueKind == JsonValueKind.Number && desktop.TryGetUInt32(out uint count))
            return count;
        return 0;
    }

    internal static string? OutgoingBlockReason(bool isolated, uint hostDesktopControllers, bool hostConnected, uint? hostCode, string? targetCode = null)
    {
        if (isolated) return null;
        if (hostDesktopControllers > 0) return IncomingControlBlockedMessage;
        if (hostConnected && hostCode.HasValue && !string.IsNullOrWhiteSpace(targetCode) &&
            targetCode.Trim() == hostCode.Value.ToString("000000", System.Globalization.CultureInfo.InvariantCulture))
            return SelfControlBlockedMessage;
        return null;
    }

    internal static bool CanDisconnect(OutgoingDeviceControlState state) => state != OutgoingDeviceControlState.None;

    internal static string BadgeText(OutgoingDeviceControlState state) => state switch
    {
        OutgoingDeviceControlState.Controlling => "操控中",
        OutgoingDeviceControlState.Connecting => "连接中",
        _ => ""
    };

    internal static string SidebarCaption(OutgoingDeviceControlState state, string presenceState) => state switch
    {
        OutgoingDeviceControlState.Controlling => "本机正在操控",
        OutgoingDeviceControlState.Connecting => "本机正在连接",
        _ => DeviceMetadata.Caption(presenceState)
    };

    internal static string DetailBannerTitle(OutgoingDeviceControlState state) => state switch
    {
        OutgoingDeviceControlState.Controlling => "本机正在控制此设备",
        OutgoingDeviceControlState.Connecting => "本机正在连接此设备…",
        _ => ""
    };

    internal static (string Title, string Content) FormatDisconnectDialog(string deviceName)
    {
        string label = string.IsNullOrWhiteSpace(deviceName) ? "该设备" : deviceName.Trim();
        return ($"断开与「{label}」的连接？", $"确定要断开本机对「{label}」的远程连接吗？");
    }
}
