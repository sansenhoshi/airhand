using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private readonly InfoBar peerFeedback = new() { IsClosable = true, IsOpen = false, Visibility = Visibility.Collapsed, Margin = new Thickness(12, 0, 12, 8) };
    private readonly Dictionary<string, PeerFeedback> peerFeedbackItems = [];
    private string? shownPeerFeedback;
    private void ConfigurePeerFeedback()
    {
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(peerFeedback, "Session.PeerFeedback");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(peerFeedback, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        peerFeedback.Closed += (_, _) => { if (shownPeerFeedback is { } key) peerFeedbackItems.Remove(key); shownPeerFeedback = null; RenderPeerFeedback(); };
    }
    private void ReadPeerFeedback(JsonElement value)
    {
        if (PeerFeedbackText.Read(value) is not { } item) return;
        if (item.Key == "captureFailed" && item.Error) RemoteAction?.Invoke("cursor-capture-failed");
        if (item.Message.Length == 0) peerFeedbackItems.Remove(item.Key); else peerFeedbackItems[item.Key] = item;
        RenderPeerFeedback();
    }
    private void RenderPeerFeedback()
    {
        var next = peerFeedbackItems.Values.OrderByDescending(v => v.Error).FirstOrDefault();
        if (next is null) { shownPeerFeedback = null; peerFeedback.IsOpen = false; peerFeedback.Visibility = Visibility.Collapsed; return; }
        shownPeerFeedback = next.Key; peerFeedback.Message = next.Message;
        peerFeedback.Severity = next.Error ? InfoBarSeverity.Error : InfoBarSeverity.Warning;
        peerFeedback.IconSource = Ui.IconSource(next.Error ? "circle-exclamation" : "triangle-exclamation");
        peerFeedback.Visibility = Visibility.Visible; peerFeedback.IsOpen = true;
    }
}
