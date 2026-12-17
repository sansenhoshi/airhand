using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Devices.Input;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    [StructLayout(LayoutKind.Sequential)] private struct ScreenPoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref ScreenPoint point);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    private readonly RemoteCursorState remoteCursor = new();
    private readonly RemoteContacts contacts = new();
    private readonly SessionInputPolicy inputPolicy = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? desktopTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? relativeClipRetry;
    private ScreenClipBounds? relativeClip;
    private int relativeClipRetries;
    private double cursorX, cursorY;
    private bool pointerInside, touchSupported;
    private bool showCursorInFrame = true;
    private string mouseMode = "auto";
    private bool IsWindowForeground => activeWindow || (!closed && GetForegroundWindow() == WinRT.Interop.WindowNative.GetWindowHandle(this));
    private bool IsNativeInputActive => inputHandle is not null && NativeInput.awi_active(inputHandle);
    private bool RelativeLocked => inputPolicy.IsRelativeLocked(WantsRelative, IsWindowForeground, allowInput, StreamOperable, LocalInputBlocked, IsNativeInputActive);
    internal bool DrawCursorOnHost => RemoteCursorState.DrawOnHost(mouseMode);
    internal bool SeparateVisibleCursor => remoteCursor.Known && remoteCursor.Visible && !remoteCursor.InFrame;
    internal void NotifyCursorCaptureReverted(bool captureFailed)
    {
        RecordReadiness(captureFailed ? "cursor-source-reverted-capture-error" : "cursor-source-reverted-unconfirmed", 0);
        ShowLocalNotice((captureFailed ? L.Text("对端报告画面采集失败。", "The remote device reported a capture failure. ") : L.Text("未确认切换后的新画面。", "No new frame was confirmed after the switch. ")) + L.Text("已请求恢复原始采集，本机光标叠加设置未变。", "Restoration of the original capture was requested. Your local cursor setting is unchanged."));
    }
    private bool RemoteCursorHidden => remoteCursor.Known && !remoteCursor.Visible;
    private bool WantsRelative => peerPlatform is not ("android" or "ios") && contacts.Count == 0 &&
        (mouseMode == "game" || mouseMode == "auto" && inputPolicy.AutomaticRelative);
    private double PointerVisualScale() => Ui.WindowScale(this) * (viewportFit ? 1 : Math.Clamp(viewportZoom, 1, 4));
    private ViewportTransform PointerTransform()
    {
        var geometry = Volatile.Read(ref source);
        double scale = PointerVisualScale();
        return new(inputLayer.ActualWidth, inputLayer.ActualHeight, geometry.Width, geometry.Height, scale, scale);
    }
    private void InitializePointerVisual()
    {
        inputLayer.Content = new Border { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        inputLayer.ManipulationMode = ManipulationModes.None; inputLayer.IsTapEnabled = false; inputLayer.IsDoubleTapEnabled = false; inputLayer.IsHoldingEnabled = false;
        inputLayer.SizeChanged += (_, _) => { UpdateNativeRelative(); UpdateCursorVisual(); };
    }
    internal void ReceiveCursorPacket(string encoded)
    {
        if (closed || encoded.Length > 1400000) return;
        try
        {
            bool wasRelative = WantsRelative, wasSeparate = SeparateVisibleCursor;
            bool foregroundActive = IsWindowForeground && IsNativeInputActive;
            if (!remoteCursor.Read(Convert.FromBase64String(encoded))) return;
            if (mouseMode == "auto")
            {
                long now = VideoMilliseconds;
                bool pending = inputPolicy.DesktopDueMs.HasValue;
                inputPolicy.ObserveCursor(RemoteCursorHidden, now);
                if (!pending && inputPolicy.DesktopDueMs is long due)
                    RecordReadiness("mouse-auto-desktop-candidate", due - now);
                else if (pending && inputPolicy.DesktopDueMs is null)
                    RecordReadiness("mouse-auto-desktop-cancelled", 0);
                ScheduleDesktopReturn();
            }
            inputPolicy.OnRemoteCursorChanged(wasRelative, WantsRelative, foregroundActive);
            if (!wasRelative && WantsRelative) RecordReadiness("mouse-auto-relative", 0);
            UpdateNativeRelative(); UpdateCursorVisual(); UpdateNativeViewport();
            if (!wasSeparate && SeparateVisibleCursor && DrawCursorOnHost) RemoteAction?.Invoke("cursor-metadata");
        }
        catch (FormatException) { }
    }
    private void ScheduleDesktopReturn()
    {
        // The final button up or input cancellation schedules a new tick even
        // if the peer never sends another cursor packet.
        if (closed || inputPolicy.TrackingClick || inputPolicy.DesktopDueMs is not long due)
        {
            desktopTimer?.Stop();
            return;
        }
        if (desktopTimer is null)
        {
            desktopTimer = DispatcherQueue.CreateTimer();
            desktopTimer.IsRepeating = false;
            desktopTimer.Tick += (_, _) =>
            {
                if (closed || inputPolicy.DesktopDueMs is null || inputPolicy.TrackingClick) return;
                if (!TryReturnToDesktop()) ScheduleDesktopReturn();
            };
        }
        if (desktopTimer.IsRunning) return;
        desktopTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, due - VideoMilliseconds));
        desktopTimer.Start();
    }
    private bool TryReturnToDesktop()
    {
        if (!inputPolicy.TryReturnToDesktop(VideoMilliseconds)) return false;
        desktopTimer?.Stop();
        RecordReadiness("mouse-auto-desktop", 0);
        UpdateNativeRelative();
        if (IsNativeInputActive && contacts.Count == 0)
            NativeInput.awi_owner(inputHandle!, true, true, false);
        UpdateCursorVisual();
        UpdateNativeViewport();
        return true;
    }
    private void UpdateCursorVisual()
    {
        if (!remote || closed) return;
        bool locked = RelativeLocked;
        bool overPicture = contacts.Count == 0 && (locked || pointerInside && allowInput && StreamOperable && !LocalInputBlocked &&
            PointerTransform().TryMap(cursorX, cursorY, false, out _, out _));
        bool owned = overPicture && IsNativeInputActive;
        bool showLocal = remoteCursor.ShowLocalPointer(locked, showCursorInFrame);
        bool hide = owned && !showLocal;
        int? activeDisplay = warmStreamsEnabled && warmPlan.DisplayFor(ActiveVideoStream) is >= 0 and int warmDisplay ? warmDisplay : displays.Current;
        double effectiveScale = RemoteCursorState.PhysicalScale(PointerTransform(), RemoteCursorState.ActiveDisplay(displays.Displays, activeDisplay));
        try
        {
            inputLayer.SetPictureCursor(hide, owned && showLocal ? remoteCursor.Shape : null, effectiveScale);
            if (nativeViewportVisible && inputHandle is { IsClosed: false, IsInvalid: false } keys)
                NativeInput.awi_viewport_cursor(keys, inputLayer.CursorHandle);
        }
        catch (Exception) when (!closed)
        {
            // Never let a transient Win32/WinRT cursor creation failure fault the UI dispatcher.
            try { inputLayer.SetPictureCursor(false, null, 1); } catch { }
        }
    }
    private void UpdateNativeRelative()
    {
        if (inputHandle is not { IsClosed: false, IsInvalid: false } keys || closed) return;
        if (!RelativeLocked)
        {
            ClearRelativeClip();
            return;
        }
        if (!TryGetRelativeClip(out var clip))
        {
            // Layout can be unsettled during a move, resize, or presenter change.
            // Keep the current constraint in place while waiting for valid metrics.
            if (relativeClipRetries >= 6)
            {
                RecordReadiness("mouse-relative-clip-layout-timeout", 0);
                ReleaseInput();
                inputPolicy.OnRelativeLockFailed();
                return;
            }
            if (relativeClipRetry is null)
            {
                relativeClipRetry = DispatcherQueue.CreateTimer();
                relativeClipRetry.Interval = TimeSpan.FromMilliseconds(25);
                relativeClipRetry.IsRepeating = true;
                relativeClipRetry.Tick += (_, _) =>
                {
                    ++relativeClipRetries;
                    UpdateNativeRelative();
                };
            }
            if (!relativeClipRetry.IsRunning)
            {
                RecordReadiness("mouse-relative-clip-layout-pending", 0);
                relativeClipRetry.Start();
            }
            return;
        }
        relativeClipRetry?.Stop();
        relativeClipRetries = 0;
        if (relativeClip == clip) return;
        relativeClip = clip;
        NativeInput.awi_relative(keys, true, clip.Left, clip.Top, clip.Width, clip.Height);
    }
    private bool TryGetRelativeClip(out ScreenClipBounds clip)
    {
        clip = default;
        var origin = new ScreenPoint();
        if (Content is not FrameworkElement root || !inputLayer.IsLoaded || !viewportScroll.IsLoaded ||
            inputLayer.XamlRoot != root.XamlRoot || viewportScroll.XamlRoot != root.XamlRoot ||
            !ClientToScreen(WinRT.Interop.WindowNative.GetWindowHandle(this), ref origin))
            return false;
        var layerOffset = inputLayer.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point());
        var scrollOffset = viewportScroll.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point());
        double scale = Ui.WindowScale(this);
        return PointerTransform().TryClipBounds(origin.X, origin.Y, layerOffset.X, layerOffset.Y,
            scrollOffset.X, scrollOffset.Y, viewportScroll.ActualWidth, viewportScroll.ActualHeight, scale, out clip);
    }
    private void ClearRelativeClip()
    {
        relativeClipRetry?.Stop();
        relativeClipRetries = 0;
        if (relativeClip is null) return;
        relativeClip = null;
        if (inputHandle is { IsClosed: false, IsInvalid: false } keys)
            NativeInput.awi_relative(keys, false, 0, 0, 0, 0);
    }
    private static int TouchPhaseCode(string phase) => phase switch
    {
        "down" => 0,
        "move" => 1,
        "up" => 2,
        _ => 3
    };
    private void CancelContacts()
    {
        var cancelled = contacts.CancelAll();
        ulong route = (ulong)Interlocked.Read(ref inputRoute);
        if (route == 0 || inputHandle is null || AutomationLease.Active) return;
        foreach (var point in cancelled)
            NativeInput.awi_input(inputHandle, 107, point.Id, 3, (float)point.X, (float)point.Y, 0, 0);
    }
    private void ContactPointer(PointerRoutedEventArgs args, string phase)
    {
        args.Handled = true;
        uint pointer = args.Pointer.PointerId;
        if (phase == "cancel") { if (contacts.End(pointer, true) is { } cancelled) SendTouch(cancelled); if (contacts.Count == 0) ReleaseInput(); return; }
        if (!RemoteContacts.CanForward(touchSupported, ActiveVideoStream))
        {
            if (phase == "down") { ReleaseInput(); ShowLocalNotice(!touchSupported ? L.Text("对端未声明触摸能力；当前协议的笔接触也需要该能力。", "The remote device has not reported touch support. Pen contact requires touch support too.") : L.Text("当前协议触摸仅支持首路画面；请切回连接时的屏幕。", "Touch works on the first stream only. Switch back to the screen you connected to.")); }
            return;
        }
        var position = args.GetCurrentPoint(inputLayer).Position;
        if (Volatile.Read(ref source).Epoch != streamEpoch) return;
        if (!PointerTransform().TryMap(position.X, position.Y, phase != "down", out double x, out double y)) return;
        ContactEvent? point;
        if (phase == "down")
        {
            point = contacts.Down(pointer, x, y); if (point is null) return;
            AcquireInput(true);
            if (inputHandle is null || !NativeInput.awi_active(inputHandle)) { contacts.End(pointer, true); return; }
        }
        else { if (inputHandle is null || !NativeInput.awi_active(inputHandle)) return; point = contacts.Move(pointer, x, y); }
        if (phase == "up") point = contacts.End(pointer, false);
        if (point is not null) SendTouch(point);
        UpdateNativeRelative();
        if (phase == "down" && point is not null) inputLayer.CapturePointer(args.Pointer);
        if (phase == "up") { inputLayer.ReleasePointerCapture(args.Pointer); if (contacts.Count == 0) ReleaseInput(); }
    }
    private string TouchCapabilityCaption => !touchSupported ? L.Text("对端未报告触控支持", "Remote touch support unknown") : ActiveVideoStream == 0 ? L.Text("当前画面支持触控", "Touch is available for this screen") : L.Text("当前画面不支持触控", "Touch is unavailable for this screen");
    private void SetLocalCursorOverlay(bool enabled)
    {
        bool previous = showCursorInFrame;
        if (previous == enabled) return;
        showCursorInFrame = enabled;
        TraceCursorPolicyChange(previous, enabled);
        UpdateCursorVisual();
        ControlSettingsChanged?.Invoke();
    }
    private void BuildPointerMenu(MenuFlyout menu)
    {
        var branch = new MenuFlyoutSubItem { Text = L.Text("鼠标与触控", "Mouse and touch"), Icon = Ui.Icon("hand-point-up"), IsEnabled = SessionId != 0 }; PrepareMenuRow(branch);
        controlCenterBranches["pointer"] = branch;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(branch, "Menu.Pointer");
        if (peerPlatform is not ("android" or "ios"))
        {
            string label = L.Text("画面里有光标时也显示本机光标", "Show local cursor over captured cursor");
            var cursor = new ToggleMenuFlyoutItem { Text = label, IsChecked = showCursorInFrame };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(cursor, "Menu.Pointer.LocalCursor");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(cursor, label);
            void RefreshCursorOption()
            {
                cursor.IsEnabled = mouseMode != "game";
                string hint = cursor.IsEnabled
                    ? L.Text("画面已包含光标时，开启会保留跟手的本机光标，关闭则只看画面里的光标。远端单独发送形状时始终使用一支系统光标。", "Keep a responsive local cursor when the cursor is already visible in the video. When the remote device sends a separate cursor shape, the app shows a single system cursor.")
                    : L.Text("游戏模式下只显示画面里的光标。", "Game mode shows the cursor captured in the video.");
                ToolTipService.SetToolTip(cursor, hint);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(cursor, hint);
            }
            cursor.Click += (_, _) => SetLocalCursorOverlay(cursor.IsChecked);
            foreach (var (mode, name, hint) in new[] {
                ("auto", L.Text("自动模式", "Automatic"), L.Text("跟随远端光标状态选择移动方式。", "Choose mouse movement based on the remote cursor state.")),
                ("desktop", L.Text("桌面模式", "Desktop mode"), L.Text("使用绝对坐标定位光标。", "Position the cursor using absolute coordinates.")),
                ("game", L.Text("游戏模式", "Game mode"), L.Format("使用 Raw Input 发送相对移动。按 {0} 可释放鼠标。", "Use Raw Input for relative movement. Press {0} to release the mouse.", UserPreferences.Current.ReleaseChord)) })
            {
                var item = new RadioMenuFlyoutItem { Text = name, GroupName = menuScope + "mouse", IsChecked = mouseMode == mode };
                ToolTipService.SetToolTip(item, hint);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(item, hint);
                item.Click += (_, _) =>
                {
                    bool previous = DrawCursorOnHost;
                    ReleaseInput(true); mouseMode = mode; ResetPointerMode();
                    if (DrawCursorOnHost != previous) RemoteAction?.Invoke("cursor-mode-changed");
                    RefreshCursorOption(); ControlSettingsChanged?.Invoke(); UpdateCursorVisual();
                    ShowLocalNotice(mode == "game" ? L.Format("点击画面锁定鼠标；按 {0} 释放。", "Click the video to capture the mouse. Press {0} to release it.", UserPreferences.Current.ReleaseChord) : L.Text("鼠标模式已切换；滑入画面即可操作。", "Mouse mode changed. Move the pointer into the video to control the remote device."));
                    UpdateNativeViewport();
                };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, "Menu.Pointer." + mode);
                PrepareMenuRow(item); branch.Items.Add(item);
            }
            RefreshCursorOption(); PrepareMenuRow(cursor);
            branch.Items.Add(new MenuFlyoutSeparator()); branch.Items.Add(cursor);
        }
        else
        {
            var touch = new MenuFlyoutItem { Text = TouchCapabilityCaption, IsEnabled = false };
            PrepareMenuRow(touch); branch.Items.Add(touch);
        }
        menu.Items.Add(branch);
    }

    private void ResetPointerMode()
    {
        desktopTimer?.Stop();
        inputPolicy.OnModeChanged();
        if (mouseMode == "auto") inputPolicy.ObserveCursor(RemoteCursorHidden, VideoMilliseconds);
    }
}
