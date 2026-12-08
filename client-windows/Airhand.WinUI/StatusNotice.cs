using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Airhand.WinUI;

// Native feedback kept outside the page scroller: errors cannot disappear below
// a long settings form. Existing error call sites keep their Text contract.
internal sealed class StatusNotice : UserControl
{
    private readonly InfoBar bar = new() { IsClosable = true, IsOpen = false };
    internal string Text { get => bar.Message; set => Show(value, InfoBarSeverity.Error); }
    internal InfoBarSeverity Severity => bar.Severity;
    internal void Success(string message) => Show(message, InfoBarSeverity.Success);
    internal void Information(string message) => Show(message, InfoBarSeverity.Informational);
    private void Show(string message, InfoBarSeverity severity)
    {
        bar.Severity = severity; bar.Message = message;
        if (!string.IsNullOrWhiteSpace(message))
            bar.IconSource = Ui.IconSource(severity switch
            {
                InfoBarSeverity.Error => "circle-exclamation",
                InfoBarSeverity.Warning => "triangle-exclamation",
                InfoBarSeverity.Success => "circle-check",
                _ => "circle-info"
            });
        bar.IsOpen = !string.IsNullOrWhiteSpace(message); Visibility = bar.IsOpen ? Visibility.Visible : Visibility.Collapsed;
    }
    internal StatusNotice()
    {
        Content = bar; Visibility = Visibility.Collapsed; HorizontalAlignment = HorizontalAlignment.Stretch;
        AutomationProperties.SetAutomationId(bar, "Console.StatusNotice");
        AutomationProperties.SetLiveSetting(bar, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        bar.Closed += (_, _) => { bar.Message = ""; Visibility = Visibility.Collapsed; };
    }
}
