using System.Text.Json;
using Microsoft.UI.Xaml.Controls;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private PrivacyStatus? privacyStatus;
    private bool privacyWanted;
    private int privacyRevision;
    private ToggleMenuFlyoutItem? privacyToggle;
    private MenuFlyoutItem? privacyStateRow;
    private MenuFlyoutSubItem? privacyBranch;
    internal bool PrivacyWanted => privacyWanted;

    private void ResetPrivacyMetadata()
    {
        // Preserve the user's request for the existing reconnect handshake.
        ++privacyRevision; privacyStatus = null; RefreshPrivacyMenu();
        privacyToggle = null; privacyStateRow = null; privacyBranch = null;
    }
    private void ReadPrivacyStatus(JsonElement value)
    {
        ++privacyRevision; privacyStatus = PrivacyStatus.Read(value);
        privacyWanted = privacyStatus?.Active == true;
        if (privacyStatus is { State: "on" or "starting" or "failed" } state)
            peerFeedbackItems["privacy"] = new("privacy", state.Describe(peerPlatform == "mac"), state.State == "failed");
        else peerFeedbackItems.Remove("privacy");
        RefreshPrivacyMenu(); RenderPeerFeedback();
    }
    private void RefreshPrivacyMenu()
    {
        if (closed) return;
        if (privacyBranch is not null)
        {
            privacyBranch.Visibility = privacyStatus is null ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
            privacyBranch.IsEnabled = SessionId != 0;
        }
        if (privacyToggle is not null)
        {
            privacyToggle.IsChecked = privacyStatus?.Active == true;
            privacyToggle.IsEnabled = SessionId != 0 && privacyStatus?.Usable == true && !sessionOperationBusy;
            string hint = privacyStatus?.Describe(peerPlatform == "mac") ?? "此连接未报告防窥能力。";
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(privacyToggle, hint);
            ToolTipService.SetToolTip(privacyToggle, hint);
        }
        if (privacyStateRow is not null)
        {
            privacyStateRow.Text = "对端状态：" + (privacyStatus?.Caption ?? "尚未报告");
            ToolTipService.SetToolTip(privacyStateRow, privacyStatus?.Describe(peerPlatform == "mac") ?? "此连接未报告防窥能力。");
        }
    }
    private async Task SetPrivacyAsync(bool enabled)
    {
        if (privacyStatus?.Usable != true) return;
        int revision = privacyRevision;
        await RunSessionOperationAsync("防窥模式", async (sid, route) =>
        {
            await SessionRequestAsync(sid, route, new { op = "command", command = new { cmd = "privacy", sid, on = enabled } });
            // An event can arrive before the local submission acknowledgment.
            if (privacyRevision == revision) privacyWanted = enabled;
            return "防窥" + (enabled ? "开启" : "关闭") + "请求已提交，请以对端状态为准。";
        });
        RefreshPrivacyMenu();
    }
    private void BuildPrivacyMenu(MenuFlyout menu)
    {
        privacyToggle = null; privacyStateRow = null; privacyBranch = null;
        if (privacyStatus is null) return;
        var branch = new MenuFlyoutSubItem { Text = "安全与防窥", Icon = Ui.Icon("shield-keyhole"), IsEnabled = SessionId != 0 };
        privacyBranch = branch;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(branch, "Menu.Privacy");
        controlCenterBranches["privacy"] = branch; PrepareMenuRow(branch);
        privacyToggle = new ToggleMenuFlyoutItem { Text = "遮蔽对端屏幕与键鼠" };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(privacyToggle, "Menu.Privacy.Toggle");
        privacyToggle.Click += async (_, _) => await SetPrivacyAsync(privacyToggle?.IsChecked == true);
        privacyStateRow = new MenuFlyoutItem { IsEnabled = false };
        var note = new MenuFlyoutItem { Text = "完整说明请查看连接详情", IsEnabled = false };
        foreach (var item in new MenuFlyoutItemBase[] { privacyToggle, privacyStateRow, note }) { PrepareMenuRow(item); branch.Items.Add(item); }
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(privacyToggle, privacyStatus.Describe(peerPlatform == "mac"));
        ToolTipService.SetToolTip(privacyToggle, privacyStatus.Describe(peerPlatform == "mac"));
        RefreshPrivacyMenu(); menu.Items.Add(branch);
    }
}
