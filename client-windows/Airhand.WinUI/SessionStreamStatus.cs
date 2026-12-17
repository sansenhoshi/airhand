using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private readonly Border streamOverlay = new() { Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, MaxWidth = 460, Margin = new Thickness(16), Padding = new Thickness(18), CornerRadius = new CornerRadius(8) };
    private readonly TextBlock streamMessage = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
    private Button? retryDisplay, returnDisplay;
    private int? lastVisibleDisplay, failedDisplay;
    private Func<string>? displayFailureReason;
    private long connectedAt, lastOperableSwitch;
    private long? disconnectedAt, firstVisibleMs, recoveryMs;

    private bool MappingReady
    {
        get
        {
            var geometry = Volatile.Read(ref source);
            return displays.Current.HasValue && geometry.Epoch == streamEpoch && geometry.Width > 0 && geometry.Height > 0 &&
                inputLayer.ActualWidth > 0 && inputLayer.ActualHeight > 0;
        }
    }
    private bool StreamOperable => SessionId != 0 && videoReady && MappingReady && !displayFrameFence &&
        !failedDisplay.HasValue && !displays.Pending.HasValue && !videoSurfaces.HasCandidate && sessionOverlay.Visibility != Visibility.Visible;
    internal void NoteConnectionLost()
    {
        SyncInputCoreBinding(false);
        StopVideoProgress();
        StopCursorPolicyTrace();
        if (connectedAt != 0) disconnectedAt ??= VideoMilliseconds;
    }
    private void BuildStreamOverlay()
    {
        streamOverlay.Style = (Style)Application.Current.Resources["AirhandStreamNoticeStyle"];
        AutomationProperties.SetAutomationId(streamOverlay, "Session.StreamStatus");
        AutomationProperties.SetLiveSetting(streamMessage, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var stack = new StackPanel { Spacing = 12 };
        stack.Children.Add(streamMessage);
        retryDisplay = Ui.Button(L.Text("重试切换", "Retry switch"));
        returnDisplay = Ui.Button(L.Text("返回原屏幕", "Return to previous screen"));
        retryDisplay.Click += (_, _) => { if (failedDisplay is int target) SelectDisplay(target); };
        returnDisplay.Click += (_, _) => { if (lastVisibleDisplay is int shown) SelectDisplay(shown); };
        var actions = Ui.Row(retryDisplay, returnDisplay); actions.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(actions); streamOverlay.Child = stack;
    }
    private string ScreenName(int index)
    {
        int position = displays.Position(index);
        return position > 0 ? L.Format("屏幕 {0}", "Screen {0}", position) : L.Text("原屏幕", "Previous screen");
    }
    private void FailDisplaySwitch(int index, Func<string> reason)
    {
        failedDisplay = index; displayFailureReason = reason;
        displays.Cancel(); displayFrameFence = true; SyncCorePresenters(); allowInput = false; videoReady = false;
        ReleaseInput(); RefreshDisplayChrome(); RefreshStreamOverlay();
    }
    private string StreamWaitReason()
    {
        if (failedDisplay is int failed)
        {
            string shown = lastVisibleDisplay is int previous ? L.Format("仍显示{0}", "still showing {0}", ScreenName(previous)) : L.Text("没有已确认的画面", "waiting for confirmed video");
            return L.Format("未切换到{0}：{1}。当前{2}，键鼠已暂停。", "Could not switch to {0}: {1}. The session is {2}. Keyboard and mouse input is paused.", ScreenName(failed), displayFailureReason?.Invoke(), shown);
        }
        if (displays.Pending is int pending) return L.Format("正在切换至{0}，等待远端确认或新画面。键鼠已暂停。", "Switching to {0}. Waiting for remote confirmation or new video. Keyboard and mouse input is paused.", ScreenName(pending));
        if (!videoReady && displaySwitchMeasurement is { Complete: false, UiConfirmedMs: >= 0 } switchTiming)
            return L.Format("已确认{0}，正在等待新画面。键鼠已暂停。", "{0} confirmed. Waiting for new video. Keyboard and mouse input is paused.", ScreenName(switchTiming.Display));
        if (!videoReady) return L.Text("已连接，正在等待画面。", "Connected. Waiting for video.");
        if (!MappingReady || displayFrameFence || videoSurfaces.HasCandidate) return L.Text("已收到画面，正在等待显示器和输入坐标准备就绪。", "Video received. Waiting for display and input mapping.");
        return "";
    }
    private void RefreshStreamOverlay()
    {
        if (!remote || closed || retryDisplay is null || returnDisplay is null) return;
        if (SessionId == 0 || sessionOverlay.Visibility == Visibility.Visible)
        { streamOverlay.Visibility = Visibility.Collapsed; HideNativeViewport(); return; }
        string wait = StreamWaitReason();
        if (streamMessage.Text != wait) streamMessage.Text = wait;
        streamOverlay.Visibility = wait.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateNativeViewport();
        bool failed = failedDisplay.HasValue;
        retryDisplay.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        retryDisplay.IsEnabled = failedDisplay is int target && displays.Position(target) > 0;
        returnDisplay.Visibility = failed && lastVisibleDisplay is int previous && displays.Position(previous) > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (returnDisplay.Visibility == Visibility.Visible)
        {
            string caption = L.Format("返回{0}", "Back to {0}", ScreenName(lastVisibleDisplay!.Value));
            if (returnDisplay.Content as string != caption) Ui.SetButtonLabel(returnDisplay, caption, null);
        }
        if (videoReady && !videoSurfaces.HasCandidate && !displayFrameFence && !failed && connectedAt != 0 && firstVisibleMs is null)
        {
            firstVisibleMs = VideoMilliseconds - connectedAt;
            RecordReadiness("connected-to-visible-frame", firstVisibleMs.Value);
            RemoteAction?.Invoke("cursor-baseline");
        }
        if (!StreamOperable)
        {
            if (inputHandle is not null && NativeInput.awi_active(inputHandle)) ReleaseInput();
            return;
        }
        TryHoverAcquire();
        lastVisibleDisplay = displays.Current;
        if (disconnectedAt is long lost)
        {
            recoveryMs = VideoMilliseconds - lost; disconnectedAt = null;
            RecordReadiness("disconnected-to-operable", recoveryMs.Value);
        }
        if (displaySwitchMeasurement is { Complete: true } timing && timing.Display == displays.Current && timing.SwitchId != lastOperableSwitch)
        {
            lastOperableSwitch = timing.SwitchId;
            timing.Operable();
        }
    }
    private void RecordReadiness(string phase, long duration) =>
        DisplaySwitchLog.Current?.Record(new(1, DateTimeOffset.UtcNow, Environment.ProcessId, (long)SessionId, displays.Current ?? -1,
            phase, duration, -1, -1, -1, -1, 0, 0, 0, 0));
    private string ConnectionDetailsStatus()
    {
        if (sessionStatus is not null && sessionOverlay.Visibility == Visibility.Visible) return overlayText.Text;
        if (SessionId == 0) return L.Text("尚未连接", "Not connected");
        string wait = StreamWaitReason();
        if (wait.Length == 0) return "";
        if (failedDisplay.HasValue) return wait + L.Text("可重试切换或返回原屏幕。", " Retry the switch or return to the previous screen.");
        long? elapsed = firstVisibleMs is null && connectedAt > 0 ? VideoMilliseconds - connectedAt :
            displaySwitchMeasurement is { OperableMs: < 0 } switching ? switching.ElapsedMs : null;
        return elapsed is long ms ? wait + L.Format("（已等待 {0:0} 秒）", " ({0:0} s elapsed)", ms / 1000d) : wait;
    }
    private string StreamTimingDescription()
    {
        var samples = new List<string>(3);
        if (firstVisibleMs is long firstFrame)
            samples.Add(L.Format("连通至首帧 {0} ms", "Connection to first frame {0} ms", firstFrame));
        if (displaySwitchMeasurement is { OperableMs: >= 0 } timing)
            samples.Add(L.Format("切屏至可操作 {0} ms", "Display switch to input ready {0} ms", timing.OperableMs));
        if (recoveryMs is long recovery)
            samples.Add(L.Format("断线至恢复可操作 {0} ms", "Disconnection to input recovery {0} ms", recovery));
        return string.Join(" · ", samples);
    }
}
