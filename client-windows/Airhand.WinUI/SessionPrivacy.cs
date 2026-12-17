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
            peerFeedbackItems["privacy"] = new("privacy", () => state.Describe(peerPlatform == "mac"), state.State == "failed");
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
            string hint = privacyStatus?.Describe(peerPlatform == "mac") ?? L.Text("此连接未报告防窥能力。", "Privacy mode availability is unknown for this connection.");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(privacyToggle, hint);
            ToolTipService.SetToolTip(privacyToggle, hint);
        }
        if (privacyStateRow is not null)
        {
            privacyStateRow.Text = L.Text("对端状态：", "Remote status: ") + (privacyStatus?.Caption ?? L.Text("尚未报告", "Awaiting report"));
            ToolTipService.SetToolTip(privacyStateRow, privacyStatus?.Describe(peerPlatform == "mac") ?? L.Text("此连接未报告防窥能力。", "Privacy mode availability is unknown for this connection."));
        }
    }
    private async Task SetPrivacyAsync(bool enabled)
    {
        if (privacyStatus?.Usable != true) return;
        int revision = privacyRevision;
        await RunSessionOperationAsync(() => L.Text("防窥模式", "Privacy mode"), async (sid, route) =>
        {
            await SessionRequestAsync(sid, route, new { op = "command", command = new { cmd = "privacy", sid, on = enabled } });
            // An event can arrive before the local submission acknowledgment.
            if (privacyRevision == revision) privacyWanted = enabled;
            return enabled
                ? L.Text("防窥开启请求已提交，请以对端状态为准。", "Requested Privacy mode. Check the remote device status to confirm.")
                : L.Text("防窥关闭请求已提交，请以对端状态为准。", "Requested to turn off Privacy mode. Check the remote device status to confirm.");
        });
        RefreshPrivacyMenu();
    }
    private void BuildPrivacyMenu(MenuFlyout menu)
    {
        privacyToggle = null; privacyStateRow = null; privacyBranch = null;
        if (privacyStatus is null) return;
        var branch = new MenuFlyoutSubItem { Text = L.Text("安全与防窥", "Security and privacy"), Icon = Ui.Icon("shield-keyhole"), IsEnabled = SessionId != 0 };
        privacyBranch = branch;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(branch, "Menu.Privacy");
        controlCenterBranches["privacy"] = branch; PrepareMenuRow(branch);
        privacyToggle = new ToggleMenuFlyoutItem { Text = L.Text("遮蔽对端屏幕与键鼠", "Hide remote screens and block local input") };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(privacyToggle, "Menu.Privacy.Toggle");
        privacyToggle.Click += async (_, _) => await SetPrivacyAsync(privacyToggle?.IsChecked == true);
        privacyStateRow = new MenuFlyoutItem { IsEnabled = false };
        var note = new MenuFlyoutItem { Text = L.Text("完整说明请查看连接详情", "See Connection details for more information"), IsEnabled = false };
        foreach (var item in new MenuFlyoutItemBase[] { privacyToggle, privacyStateRow, note }) { PrepareMenuRow(item); branch.Items.Add(item); }
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(privacyToggle, privacyStatus.Describe(peerPlatform == "mac"));
        ToolTipService.SetToolTip(privacyToggle, privacyStatus.Describe(peerPlatform == "mac"));
        RefreshPrivacyMenu(); menu.Items.Add(branch);
    }
}
