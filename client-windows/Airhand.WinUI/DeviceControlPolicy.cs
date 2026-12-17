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
    internal static string IncomingControlBlockedMessage => L.Text("本机正在被远程控制中，暂不允许从本机发起远程桌面或终端连接。", "This computer is being controlled remotely. Outgoing desktop and terminal connections are temporarily unavailable.");
    internal static string SelfControlBlockedMessage => L.Text("不能远程控制本机。", "You can’t start a remote connection to this computer from itself.");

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
        OutgoingDeviceControlState.Controlling => L.Text("操控中", "Controlling"),
        OutgoingDeviceControlState.Connecting => L.Text("连接中", "Connecting"),
        _ => ""
    };

    internal static string SidebarCaption(OutgoingDeviceControlState state, string presenceState) => state switch
    {
        OutgoingDeviceControlState.Controlling => L.Text("本机正在操控", "Controlled by this computer"),
        OutgoingDeviceControlState.Connecting => L.Text("本机正在连接", "Connecting from this computer"),
        _ => DeviceMetadata.Caption(presenceState)
    };

    internal static string DetailBannerTitle(OutgoingDeviceControlState state) => state switch
    {
        OutgoingDeviceControlState.Controlling => L.Text("本机正在控制此设备", "This computer is controlling this device"),
        OutgoingDeviceControlState.Connecting => L.Text("本机正在连接此设备…", "This computer is connecting to this device…"),
        _ => ""
    };

    internal static (string Title, string Content) FormatDisconnectDialog(string deviceName)
    {
        string label = string.IsNullOrWhiteSpace(deviceName) ? L.Text("该设备", "this device") : deviceName.Trim();
        return (L.Format("断开与「{0}」的连接？", "Disconnect from {0}?", label), L.Format("确定要断开本机对「{0}」的远程连接吗？", "End the remote connection to {0} from this computer?", label));
    }
}
