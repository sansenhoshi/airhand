using System.Security.Principal;
using System.Text.Json;

namespace Airhand.WinUI;

internal static class SingleInstancePolicy
{
    internal static string ElevatedBlockedByRunningTrayMessage =>
        L.Text("检测到已有 Airhand 实例正在后台托盘运行，当前管理员启动未能接管。请先在右下角托盘菜单中选择“退出”（或在任务管理器结束旧进程），再以管理员身份启动。", "Airhand is already running in the system tray. Choose Quit from the tray menu, or end the running process in Task Manager, then start Airhand as administrator.");

    internal static string ElevatedBlockedByNonElevatedSourceMessage =>
        L.Text("检测到后台已有非管理员权限的源码测试实例在运行；不会静默复用旧进程。请先在右下角托盘菜单退出当前 Airhand，再以管理员身份启动。", "A development instance is already running without administrator rights. Quit Airhand from the tray menu, then start it as administrator.");

    internal static bool IsProcessElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    internal static bool IsAlreadyRunningError(string? message) =>
        !string.IsNullOrEmpty(message) && message.Contains("already running", StringComparison.OrdinalIgnoreCase);

    internal static bool ShouldExitSilentlyOnDuplicate(bool consoleOpen, bool currentElevated, string? errorMessage) =>
        !consoleOpen && !currentElevated && IsAlreadyRunningError(errorMessage);

    internal static string FormatStartupError(bool currentElevated, string errorMessage) =>
        currentElevated && IsAlreadyRunningError(errorMessage) ? ElevatedBlockedByRunningTrayMessage : errorMessage;

    internal static bool CanReuseDevelopmentInstance(bool currentElevated, JsonElement status)
    {
        if (!currentElevated) return true;
        return status.TryGetProperty("elevated", out var prop) && prop.ValueKind == JsonValueKind.True;
    }

    internal static bool IsServiceCliFlag(string? firstArgument) =>
        firstArgument is "--service" or "--agent" or "--install" or "--install-user"
            or "--stop" or "--uninstall" or "--install-vdd" or "--uninstall-vdd"
            or "--terminal" or "--verify-service-cli";

    internal static string? ExtractInvitationArgument(IReadOnlyList<string> arguments)
    {
        for (int i = 1; i < arguments.Count; ++i)
        {
            string candidate = arguments[i].Trim();
            if (candidate.Length is > 0 and <= 8192 &&
                candidate.StartsWith("airhand://", StringComparison.OrdinalIgnoreCase))
                return candidate;
        }
        return null;
    }
}
