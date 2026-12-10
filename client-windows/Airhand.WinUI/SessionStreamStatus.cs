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
    private string? displayFailureReason;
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
        retryDisplay = Ui.Button("重试切换");
        returnDisplay = Ui.Button("返回原屏幕");
        retryDisplay.Click += (_, _) => { if (failedDisplay is int target) SelectDisplay(target); };
        returnDisplay.Click += (_, _) => { if (lastVisibleDisplay is int shown) SelectDisplay(shown); };
        var actions = Ui.Row(retryDisplay, returnDisplay); actions.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(actions); streamOverlay.Child = stack;
    }
    private string ScreenName(int index)
    {
        int position = displays.Position(index);
        return position > 0 ? $"屏幕 {position}" : "原屏幕";
    }
    private void FailDisplaySwitch(int index, string reason)
    {
        failedDisplay = index; displayFailureReason = reason;
        displays.Cancel(); displayFrameFence = true; SyncCorePresenters(); allowInput = false; videoReady = false;
        ReleaseInput(); RefreshDisplayChrome(); RefreshStreamOverlay();
    }
    private string StreamWaitReason()
    {
        if (failedDisplay is int failed)
        {
            string shown = lastVisibleDisplay is int previous ? $"仍显示{ScreenName(previous)}" : "没有已确认的画面";
            return $"未切换到{ScreenName(failed)}：{displayFailureReason}。当前{shown}，键鼠已暂停。";
        }
        if (displays.Pending is int pending) return $"正在切换至{ScreenName(pending)}，等待远端确认或新画面。键鼠已暂停。";
        if (!videoReady && displaySwitchMeasurement is { Complete: false, UiConfirmedMs: >= 0 } switchTiming)
            return $"已确认{ScreenName(switchTiming.Display)}，正在等待新画面。键鼠已暂停。";
        if (!videoReady) return "已连接，正在等待画面。";
        if (!MappingReady || displayFrameFence || videoSurfaces.HasCandidate) return "已收到画面，正在等待显示器和输入坐标准备就绪。";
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
            string caption = "返回" + ScreenName(lastVisibleDisplay!.Value);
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
    private string StreamReadinessDescription()
    {
        string detail = SessionId == 0 ? sessionStatus ?? "尚未连接" : StreamWaitReason();
        string next = failedDisplay.HasValue ? "可重试切换或返回原屏幕。" :
            SessionId == 0 ? "请查看会话窗口中的连接操作。" : detail.Length > 0 ? "请等待；如长时间不变，请提供诊断日志。" : "画面与输入映射已就绪。若仍感觉卡顿，仅凭当前数据暂无法判断原因。";
        string Since(long? ms) => ms is long value ? value + " ms" : "尚无样本";
        string elapsed = SessionId != 0 && firstVisibleMs is null && connectedAt > 0 ? $"（已等待 {VideoMilliseconds - connectedAt} ms）" :
            displaySwitchMeasurement is { OperableMs: < 0 } waiting && detail.Length > 0 ? $"（已等待 {waiting.ElapsedMs} ms）" : "";
        return detail + elapsed + (detail.Length > 0 ? "\n" : "") + next + $"\n连通至首帧：{Since(firstVisibleMs)} · 切屏至可操作：{Since(displaySwitchMeasurement is { OperableMs: >= 0 } timing ? timing.OperableMs : null)} · 断线至恢复可操作：{Since(recoveryMs)}";
    }
}
