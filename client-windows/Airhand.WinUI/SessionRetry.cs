using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private readonly Button retryNowButton = Ui.Button("立即重试", "arrows-rotate-right");
    private readonly Button stopRetryButton = Ui.Button("停止重试");
    private readonly Button editConnectionButton = Ui.Button("修改连接信息");

    private FrameworkElement BuildRetryButtons()
    {
        retryNowButton.Click += (_, _) => RemoteAction?.Invoke("reconnect");
        stopRetryButton.Click += (_, _) => RemoteAction?.Invoke("stopRetry");
        editConnectionButton.Click += (_, _) => RemoteAction?.Invoke("editPairing");
        var close = Ui.Button("关闭", "xmark");
        close.Click += (_, _) => RequestDisconnect();
        retryNowButton.Visibility = stopRetryButton.Visibility = editConnectionButton.Visibility = Visibility.Collapsed;
        return Ui.Row(retryNowButton, stopRetryButton, editConnectionButton, close);
    }

    internal void ShowRetryStatus(string text, bool retry = false, bool stop = false, bool edit = false)
    {
        if (closed) return;
        SetSessionStatus(text);
        retryNowButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        stopRetryButton.Visibility = stop ? Visibility.Visible : Visibility.Collapsed;
        editConnectionButton.Visibility = edit ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void SetRetryCountdown(string reason, int seconds)
    {
        if (!closed) overlayText.Text = $"{reason}\n{seconds} 秒后再次尝试。";
    }
}
