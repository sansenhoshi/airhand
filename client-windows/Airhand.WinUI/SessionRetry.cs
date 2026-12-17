using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private readonly Button retryNowButton = Ui.Button(L.Text("立即重试", "Retry now"), "arrows-rotate-right");
    private readonly Button stopRetryButton = Ui.Button(L.Text("停止重试", "Stop retrying"));
    private readonly Button editConnectionButton = Ui.Button(L.Text("修改连接信息", "Edit connection details"));

    private readonly Button closeRetryButton = Ui.Button(L.Text("关闭", "Close"), "xmark");
    private int? retryCountdown;

    private FrameworkElement BuildRetryButtons()
    {
        retryNowButton.Click += (_, _) => RemoteAction?.Invoke("reconnect");
        stopRetryButton.Click += (_, _) => RemoteAction?.Invoke("stopRetry");
        editConnectionButton.Click += (_, _) => RemoteAction?.Invoke("editPairing");
        closeRetryButton.Click += (_, _) => RequestDisconnect();
        retryNowButton.Visibility = stopRetryButton.Visibility = editConnectionButton.Visibility = Visibility.Collapsed;
        return Ui.Row(retryNowButton, stopRetryButton, editConnectionButton, closeRetryButton);
    }

    internal void ShowRetryStatus(string text, bool retry = false, bool stop = false, bool edit = false) =>
        ShowRetryStatus(() => text, retry, stop, edit);

    internal void ShowRetryStatus(Func<string> text, bool retry = false, bool stop = false, bool edit = false)
    {
        if (closed) return;
        SetSessionStatus(text);
        retryNowButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        stopRetryButton.Visibility = stop ? Visibility.Visible : Visibility.Collapsed;
        editConnectionButton.Visibility = edit ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void SetRetryCountdown(Func<string> reason, int seconds)
    {
        if (closed) return;
        sessionStatus = reason;
        retryCountdown = seconds;
        RefreshSessionStatusText();
    }

    private void RefreshSessionStatusText()
    {
        if (sessionStatus?.Invoke() is not { } text) return;
        status.Text = text;
        overlayText.Text = retryCountdown is int seconds
            ? L.Format("{0}\n{1} 秒后再次尝试。", "{0}\nRetrying in {1} s.", text, seconds)
            : text;
    }

    private void RefreshRetryLanguage()
    {
        Ui.SetButtonLabel(retryNowButton, L.Text("立即重试", "Retry now"), "arrows-rotate-right");
        Ui.SetButtonLabel(stopRetryButton, L.Text("停止重试", "Stop retrying"), null);
        Ui.SetButtonLabel(editConnectionButton, L.Text("修改连接信息", "Edit connection details"), null);
        Ui.SetButtonLabel(closeRetryButton, L.Text("关闭", "Close"), "xmark");
        RefreshSessionStatusText();
    }
}
