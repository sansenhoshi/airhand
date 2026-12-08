using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml.Input;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow : Window
{
    private readonly TextBlock status = new() { Text = "正在创建原生呈现器…", Margin = new Thickness(12, 4, 12, 4) };
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool closed;
    private bool closeApproved, disconnectPromptPending;
    private ContentDialog? disconnectDialog;
    private readonly Action<string>? reportPreferenceError;
    private bool LocalInputBlocked => chromeMenuOpen || disconnectPromptPending;
    private int generation;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer statsTimer;
    private readonly string sourceLabel;
    private readonly bool remote;
    private readonly bool captureInput;
    private readonly RemoteInputLayer inputLayer = new() { IsTabStop = true, Content = new Border { Background = new SolidColorBrush(Colors.Transparent) } };
    private readonly CancellationTokenSource inputStop = new();
    private InputHandle? inputHandle;
    private Task? inputPump;
    private sealed record SourceGeometry(uint Width, uint Height, ulong Epoch);
    private SourceGeometry source = new(0, 0, 1);
    private bool activeWindow, allowInput;
    private uint mouseButtons;
    private string? sessionStatus;
    internal event Action<ulong, string>? RemoteInput;
    internal event Action<string>? RemoteAction;
    internal volatile uint SessionId;
    private int inputEpoch;
    private long inputRoute;
    private bool releasingInput;
    private bool videoReady;
    private ulong streamEpoch = 1;
    private long presentationGeneration = 1, encodedRoute;
    private readonly TextBlock audioStatus = new() { Text = "等待远端声音", TextWrapping = TextWrapping.Wrap };
    private readonly ToggleSwitch micToggle = new() { Header = "麦克风转发", IsEnabled = false };
    private readonly TextBlock micStatus = new() { Text = "远端尚未报告麦克风能力", TextWrapping = TextWrapping.Wrap };
    private bool micKnown, suppressMic;
    private Border? localNotice;
    private int noticeEpoch;
    private WindowSizeMemory? windowSizeMemory;
    private string? windowSizeHostKey;

    internal Task Ready => ready.Task;
    internal Task Released => released.Task;
    internal PresenterStats Stats
    {
        get
        {
            var owned = presenter;
            if (owned is null || closed || !NativePresenter.avw_stats(owned, out var value))
                throw new InvalidOperationException("Presenter is unavailable");
            if (value.Error != 0) throw new InvalidOperationException(Diagnostic, Marshal.GetExceptionForHR(value.Error));
            return value;
        }
    }

    internal VideoWindow(Func<VideoWindow> newWindow, bool authenticatedProbe, bool remote = false, bool captureInput = true, Action<string>? reportPreferenceError = null)
    {
        this.remote = remote;
        this.captureInput = captureInput;
        this.reportPreferenceError = reportPreferenceError;
        if (remote) sessionStatus = "正在连接远程设备…";
        sourceLabel = remote ? "远程桌面" : authenticatedProbe ? "本机真实认证测试源 · 单会话视图 · 远端输入关闭" : "文件测试 · 无认证会话/远端输入";
        Title = remote ? "Airhand · 正在连接" : "Airhand · WinUI 3 M0/M1 实验";
        statsTimer = DispatcherQueue.CreateTimer();
        statsTimer.Interval = TimeSpan.FromMilliseconds(250);
        statsTimer.Tick += (_, _) =>
        {
            ObserveVideoProgress();
            var currentPresenter = presenter;
            if (closed || currentPresenter is null) return;
            try
            {
                if (warmStreamsEnabled) { TickWarmVideo(); RefreshStreamOverlay(); return; }
                var stats = Stats;
                if (stats.RecoveryState != 0)
                {
                    videoReady = false; recoveryFrame = stats.Frames; ReleaseInput();
                    if (stats.RecoveryState == 1) { videoSurfaces.Target.BindSwapChain(0); NativePresenter.avw_device_detached(currentPresenter); }
                    status.Text = "视频设备已中断，正在恢复…"; RefreshStreamOverlay(); return;
                }
                if (stats.DeviceGeneration != boundDeviceGeneration)
                {
                    nint swap = NativePresenter.avw_swap_chain(currentPresenter); if (swap == 0) return;
                    try { videoSurfaces.Target.BindSwapChain(swap); }
                    finally { Marshal.Release(swap); }
                    boundDeviceGeneration = stats.DeviceGeneration; SubmitGeometry();
                }
                videoReady = stats.Frames > recoveryFrame && stats.PresentedEpoch == streamEpoch && !displayFrameFence &&
                    panel.IsLoaded && panel.ActualWidth > 0 && panel.ActualHeight > 0 && stats.GeometryApplied >= stats.GeometrySubmitted;
                if (videoReady)
                {
                    videoSurfaces.Target.RebuildAttempts = 0;
                    videoSurfaces.Target.LastVideoError = 0;
                    CommitSurfaceIfReady(videoSurfaces.Target);
                }
                if (videoReady && Volatile.Read(ref displaySwitchMeasurement) is { Complete: false } timing && timing.UiConfirmedMs >= 0 && videoSurfaces.Target.SwitchId == timing.SwitchId)
                {
                    timing.PresentObserved(new(StreamEpoch: stats.PresentedEpoch, Frames: stats.Frames, Presents: stats.Presents)); statsTimer.Interval = TimeSpan.FromMilliseconds(250);
                }
                if (remote && SessionId != 0 && NativePresenter.avw_keyframe_requested(currentPresenter)) { Volatile.Read(ref displaySwitchMeasurement)?.RecoveryRequested(); RemoteAction?.Invoke("keyframe"); }
                if (remote) RefreshStreamOverlay();
                if (!remote) status.Text = sessionStatus ?? $"解码 {stats.Frames} 帧 · Present {stats.Presents} · {stats.Width}×{stats.Height} · {sourceLabel}";
            }
            catch (Exception error)
            {
                Volatile.Read(ref displaySwitchMeasurement)?.End("presenter-error", error.HResult);
                if (!remote)
                {
                    ObserveVideoProgress(error.HResult);
                    status.Text = error.Message;
                    statsTimer.Stop();
                    return;
                }
                if (videoSurfaces.Target.LastVideoError != error.HResult)
                {
                    videoSurfaces.Target.LastVideoError = error.HResult;
                    ObserveVideoProgress(error.HResult);
                }
                ScheduleSurfaceRebuild(videoSurfaces.Target, ActiveVideoStream, error.HResult);
            }
        };
        if (remote) Ui.Resize(this, 900, 700); else AppWindow.Resize(new Windows.Graphics.SizeInt32(960, 640));
        var root = new Grid { Background = new SolidColorBrush(Colors.Black) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Padding = new Thickness(12, 6, 12, 6), Background = new SolidColorBrush(Colors.WhiteSmoke) };
        var add = new Button { Content = "新建测试窗" }; add.Click += (_, _) => newWindow();
        add.IsEnabled = !authenticatedProbe;
        var path = new TextBox { PlaceholderText = "Annex B .h264/.hevc 文件（AUD，2560×1440）", Width = 350 };
        var replay = new Button { Content = "解码文件" };
        replay.IsEnabled = !authenticatedProbe;
        replay.Click += async (_, _) =>
        {
            try { await Ready; Replay(path.Text, 2560, 1440, path.Text.EndsWith(".hevc", StringComparison.OrdinalIgnoreCase) ? 1u : 0u); }
            catch (Exception error) { status.Text = error.Message; }
        };
        var menu = new Button { Content = "覆盖层" };
        var flyout = new MenuFlyout();
        flyout.Items.Add(new MenuFlyoutItem { Text = "本地 XAML 菜单（不发送远端输入）" });
        menu.Flyout = flyout;
        toolbar.Children.Add(add); toolbar.Children.Add(path); toolbar.Children.Add(replay); toolbar.Children.Add(menu);
        if (remote)
        {
            micToggle.Toggled += (_, _) => { if (!suppressMic) RemoteAction?.Invoke(micToggle.IsOn ? "mic:on" : "mic:off"); };
            root.Children.Add(BuildRemoteChrome());
        }
        if (!remote) root.Children.Add(toolbar);
        var label = new Border { Background = new SolidColorBrush(Colors.WhiteSmoke), Child = status };
        Grid.SetRow(label, 1); if (!remote) root.Children.Add(label);
        if (remote) { ConfigurePeerFeedback(); Grid.SetRow(peerFeedback, 1); root.Children.Add(peerFeedback); }
        videoHost.Children.Add(panel); var videoViewport = BuildVideoViewport(); Grid.SetRow((FrameworkElement)videoViewport, 2); root.Children.Add(videoViewport);
        if (remote) { InitializePointerVisual(); ConfigureInput(); ConfigureFileDrop(); }
        var notice = new TextBlock
        {
            Text = remote ? "" : $"M1 宿主实验 · {sourceLabel}",
            Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false
        };
        Grid.SetRow(notice, 2); if (!remote) root.Children.Add(notice);
        else
        {
            notice.Margin = new Thickness(0);
            localNotice = new Border { Child = notice, Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(12), Style = (Style)Application.Current.Resources["AirhandStreamNoticeStyle"], CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed };
            localNotice.PointerPressed += (_, args) => { args.Handled = true; ReleaseInput(); localNotice.Visibility = Visibility.Collapsed; };
            Grid.SetRow(localNotice, 2); root.Children.Add(localNotice);
        }
        if (remote) { BuildStreamOverlay(); Grid.SetRow(streamOverlay, 2); root.Children.Add(streamOverlay); Grid.SetRow(sessionOverlay, 2); root.Children.Add(sessionOverlay); }
        Ui.Register(root); Content = root;
        bool xamlRootObserved = false;
        root.Loaded += (_, _) =>
        {
            if (remote && !xamlRootObserved && root.XamlRoot is not null)
            {
                xamlRootObserved = true;
                root.XamlRoot.Changed += (_, _) => { if (!closed) { ApplyVideoViewport(); UpdateNativeRelative(); UpdateCursorVisual(); } };
            }
            if (remote && !AutomationLease.Active && !Environment.GetCommandLineArgs().Contains("--ui-preview") && windowSizeMemory is null)
                windowSizeMemory = new(this, windowSizeHostKey is null ? null : WindowSizePreferences.KeyForDevice(windowSizeHostKey), reportPreferenceError ?? (message => { if (!closed) ShowLocalNotice(message); }));
        };
        ObserveSurfaceGeometry(videoSurfaces.Target);
        AppWindow.Closing += (_, args) =>
        {
            if (!remote || closeApproved || (!disconnectPromptPending && UserPreferences.Current.SkipDisconnectConfirmation))
            {
                FlushQuality();
                return;
            }
            args.Cancel = true;
            RequestDisconnect();
        };
        Closed += OnClosed;
        Activated += (_, args) => { activeWindow = args.WindowActivationState != WindowActivationState.Deactivated; if (!activeWindow) ReleaseInput(); else UpdateNativeRelative(); };
        _ = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        int expected = generation;
        PresenterHandle? created = null;
        InputHandle? createdInput = null;
        try
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            var resources = await Task.Run(() =>
            {
                if (NativePresenter.avw_version() != 3) throw new InvalidOperationException("Presenter ABI mismatch");
                if (remote && captureInput && NativeInput.awi_version() != 5) throw new InvalidOperationException("Native input ABI mismatch");
                var handle = NativePresenter.avw_create();
                if (handle.IsInvalid) { handle.Dispose(); throw new InvalidOperationException("MF/D3D11 initialization failed"); }
                InputHandle? keys = remote && captureInput && !AutomationLease.Active ? NativeInput.awi_create(hwnd) : null;
                if (keys is { IsInvalid: true }) { keys.Dispose(); handle.Dispose(); throw new InvalidOperationException("Native keyboard hook initialization failed"); }
                return (handle, keys);
            });
            created = resources.handle; createdInput = resources.keys;
            if (closed || generation != expected) { await Task.Run(() => { createdInput?.Dispose(); created.Dispose(); }); released.TrySetResult(); return; }
            var swap = NativePresenter.avw_swap_chain(created);
            if (swap == 0) throw new InvalidOperationException("No composition swap chain");
            try { videoSurfaces.Target.BindSwapChain(swap); }
            finally { Marshal.Release(swap); }
            presenter = created; created = null;
            if (presenter is { } initialized && NativePresenter.avw_stats(initialized, out var initial)) boundDeviceGeneration = initial.DeviceGeneration;
            inputHandle = createdInput; createdInput = null;
            if (inputHandle is not null) inputPump = Task.Run(PumpInput);
            SubmitGeometry();
            status.Text = $"MF＋D3D11 → SwapChainPanel · {sourceLabel}";
            ready.TrySetResult();
            statsTimer.Start();
        }
        catch (Exception error)
        {
            if (created is not null) await Task.Run(created.Dispose);
            if (createdInput is not null) await Task.Run(createdInput.Dispose);
            if (!closed) status.Text = error.Message;
            ready.TrySetException(error);
            if (closed) released.TrySetResult();
        }
        finally { initialSurfaceCreating = false; }
    }

    private void SubmitGeometry() => SubmitGeometry(videoSurfaces.Target);

    internal void Replay(string path, uint width, uint height, uint codec)
    {
        var owned = presenter;
        if (closed || owned is null || !NativePresenter.avw_replay(owned, Path.GetFullPath(path), width, height, codec))
            throw new InvalidOperationException("Fixture submission rejected");
    }

    internal void Resize(int width, int height) => AppWindow.Resize(new Windows.Graphics.SizeInt32(width, height));

    // Test transport passes compressed access units only. SafeHandle's P/Invoke
    // lease protects a submission racing UI-thread close; there are no callbacks.
    internal bool PushEncoded(byte[] data, uint codec, uint width, uint height, bool key, ulong timestamp, ulong epoch = 0)
    {
        var surface = videoSurfaces.Target;
        var owned = surface.Presenter;
        if (closed || owned is null) return false;
        var timing = Volatile.Read(ref displaySwitchMeasurement);
        try {
            if (epoch != 0 && epoch != (ulong)Interlocked.Read(ref encodedRoute)) return false;
            ulong generation = Volatile.Read(ref streamEpoch);
            bool accepted = NativePresenter.avw_push(owned, data, (nuint)data.Length, codec, width, height, key, timestamp, generation);
            if (accepted && ReferenceEquals(surface, videoSurfaces.Target) && generation == Volatile.Read(ref streamEpoch))
            {
                var previous = surface.Geometry;
                surface.Geometry = new SourceGeometry(width, height, generation);
                Volatile.Write(ref source, surface.Geometry);
                if (previous.Width != width || previous.Height != height) QueueViewportRefresh();
                if (key && timing is not null && timing.UiConfirmedMs >= 0) timing.KeyframeAccepted(new(Codec: codec, Width: width, Height: height, Bytes: data.Length, StreamEpoch: generation));
            }
            return accepted;
        }
        catch (ObjectDisposedException) { return false; }
    }

    // Used after explicit approval or while the shell tears down all its sessions.
    internal void CloseWithoutConfirmation()
    {
        if (closed || closeApproved) return;
        closeApproved = true;
        disconnectDialog?.Hide();
        FlushQuality();
        Close();
    }

    internal void RequestDisconnect()
    {
        if (closed || closeApproved || disconnectPromptPending) return;
        if (!remote || UserPreferences.Current.SkipDisconnectConfirmation)
        {
            CloseWithoutConfirmation();
            return;
        }
        disconnectPromptPending = true;
        ReleaseInput();
        // Let a native close event or the invoking menu finish before presenting a dialog.
        if (!DispatcherQueue.TryEnqueue(() => _ = ConfirmDisconnectAsync())) disconnectPromptPending = false;
    }

    private async Task ConfirmDisconnectAsync()
    {
        try
        {
            await sessionDialogs.WaitAsync(inputStop.Token);
            try
            {
                if (closed || closeApproved || Content is not FrameworkElement root || root.XamlRoot is null) return;
                var remember = new CheckBox { Content = "不再提示", IsChecked = false };
                var body = new StackPanel { Spacing = 12 };
                body.Children.Add(Ui.Text("只关闭当前远程桌面，其他连接不受影响。"));
                body.Children.Add(remember);
                disconnectDialog = new ContentDialog
                {
                    XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme,
                    Title = SessionId != 0 ? $"断开与「{remoteName.Text}」的连接？" : "关闭远程桌面？",
                    Content = body, PrimaryButtonText = "断开连接", CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close
                };
                var result = await disconnectDialog.ShowAsync();
                disconnectDialog = null;
                if (closed || closeApproved || result != ContentDialogResult.Primary) return;
                if (remember.IsChecked == true)
                {
                    try { await UserPreferences.SaveAsync(p => p with { SkipDisconnectConfirmation = true }); }
                    catch (Exception error) { reportPreferenceError?.Invoke("「不再提示」未保存：" + error.Message); }
                }
                CloseWithoutConfirmation();
            }
            finally { disconnectDialog = null; sessionDialogs.Release(); }
        }
        catch (OperationCanceledException) when (closed || inputStop.IsCancellationRequested) { }
        catch (Exception error) { if (!closed) ShowLocalNotice("断开确认未完成：" + error.Message); }
        finally { disconnectPromptPending = false; }
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        if (closed) return;
        Task sizeSaved = windowSizeMemory?.StopAndSaveAsync() ?? Task.CompletedTask;
        Volatile.Read(ref displaySwitchMeasurement)?.End("window-closed");
        closed = true; ++generation;
        inputLayer.DisposeCursors();
        displayCommands.Reset();
        DetachSessionCaptionInput();
        statsTimer.Stop(); qualityChangeTimer?.Stop();
        StopVideoProgress();
        StopCursorPolicyTrace();
        allowInput = false; ReleaseInput(); inputStop.Cancel();
        ready.TrySetCanceled();
        // COM detach stays on XAML's UI thread. GPU teardown/join never does.
        try { foreach (var surface in OwnedVideoSurfaces()) DetachSurface(surface); }
        finally
        {
            var owned = OwnedVideoSurfaces();
            var keys = inputHandle;
            if (inputPump is not null) await inputPump;
            inputHandle = null;
            if (keys is not null) await Task.Run(keys.Dispose);
            if (surfacePreparations.Count != 0) await Task.WhenAll(surfacePreparations.ToArray());
            foreach (var surface in owned) RetireSurface(surface, null);
            await surfaceRetirement;
            await sizeSaved;
            displayPreparationCancel?.Dispose();
            warmCancel?.Dispose();
            if (!initialSurfaceCreating) released.TrySetResult();
            // If create is in flight, its generation check releases and signals.
        }
    }

    internal void RememberDeviceWindowSize(string? hostKey)
    {
        if (AutomationLease.Active || string.IsNullOrWhiteSpace(hostKey)) return;
        windowSizeHostKey = hostKey; windowSizeMemory?.BindDevice(hostKey);
    }
    internal void PrepareWindowedConnection()
    {
        if (closed || AutomationLease.Active) return;
        isFullScreen = false;
        if (windowSizeMemory is not null) windowSizeMemory.RestoreWindowed();
        else
        {
            if (AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter) AppWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.Default);
            if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter && presenter.State != Microsoft.UI.Windowing.OverlappedPresenterState.Restored) presenter.Restore(false);
        }
        LayoutSessionChrome();
    }
    internal bool SetDeviceDisplayName(string name, string? reportedName = null)
    {
        string? normalizedReported = string.IsNullOrWhiteSpace(reportedName) ? reportedDeviceName : reportedName.Trim();
        bool changed = remoteName.Text != name || Title != $"{name} · Airhand" || reportedDeviceName != normalizedReported;
        if (closed || !changed) return false;
        reportedDeviceName = normalizedReported;
        remoteName.Text = name;
        Title = $"{name} · Airhand";
        if (sessionIdentity is not null) ToolTipService.SetToolTip(sessionIdentity, SessionTelemetry.FormatDeviceSummary(name, reportedDeviceName));
        UpdateStatisticsDescription();
        return true;
    }
    internal void SetConnected(ulong route, uint sid, string name, string? reportedName = null)
    {
        if (closed) return;
        allowInput = false; Interlocked.Increment(ref inputEpoch);
        StopCursorPolicyTrace();
        ReleaseInput(true); Interlocked.Exchange(ref inputRoute, (long)route);
        Interlocked.Increment(ref inputEpoch); SessionId = sid; allowInput = captureInput && displays.Current.HasValue;
        StartVideoProgress(route);
        connectedAt = VideoMilliseconds; firstVisibleMs = null; lastVisibleDisplay = null;
        sessionStatus = null; SetDeviceDisplayName(name, reportedName); sessionOverlay.Visibility = Visibility.Collapsed;
        RefreshDisplayChrome(); RefreshStreamOverlay();
        micToggle.IsEnabled = captureInput && micKnown;
        FlushQuality();
    }
    internal void SetSessionStatus(string text) { if (closed) return; allowInput = false; micToggle.IsEnabled = false; ReleaseInput(); sessionStatus = text; status.Text = text; if (remote) { streamOverlay.Visibility = Visibility.Collapsed; RefreshDisplayChrome(); overlayText.Text = text; sessionOverlay.Visibility = Visibility.Visible; } }
    internal void BeginStream(ulong epoch)
    {
        if (closed || presenter is not { } owned) return;
        allowInput = false; videoReady = false;
        SessionInputGeneration.Invalidate(ref inputEpoch);
        if (NativePresenter.avw_stats(owned, out var before)) recoveryFrame = before.Frames;
        ReleaseInput();
        Interlocked.Exchange(ref encodedRoute, (long)epoch);
        ulong generation = NativePresenter.avw_begin_stream(owned, (ulong)Interlocked.Increment(ref presentationGeneration));
        if (generation == 0) throw new InvalidOperationException(Diagnostic);
        Volatile.Write(ref streamEpoch, generation);
        videoSurfaces.Target.Epoch = generation;
        videoSurfaces.Target.Geometry = new SourceGeometry(0, 0, generation);
        Volatile.Write(ref source, new SourceGeometry(0, 0, generation));
    }
    private void ReleaseInput(bool reset = false)
    {
        if (releasingInput) return;
        releasingInput = true;
        try {
            inputPolicy.OnInputReleased(WantsRelative, reset);
            CancelContacts();
            mouseButtons = 0;
            if (inputHandle is not null) NativeInput.awi_relative(inputHandle, false, 0, 0, 0, 0);
            if (inputHandle is not null) NativeInput.awi_owner(inputHandle, false, false, reset);
            inputLayer.ReleasePointerCaptures();
            UpdateCursorVisual();
        } finally { releasingInput = false; }
    }
    private void ShowLocalNotice(string text)
    {
        if (closed || localNotice is null) return;
        ((TextBlock)localNotice.Child).Text = text; localNotice.Visibility = Visibility.Visible; int expected = ++noticeEpoch;
        _ = HideAsync();
        async Task HideAsync()
        {
            try { await Task.Delay(2400, inputStop.Token); if (!closed) DispatcherQueue.TryEnqueue(() => { if (!closed && expected == noticeEpoch) localNotice.Visibility = Visibility.Collapsed; }); }
            catch (OperationCanceledException) { }
        }
    }
    private string? lastCaptureHint;
    private void AcquireInput(bool reset, bool hover = false)
    {
        if (closed || LocalInputBlocked || !allowInput || !StreamOperable || inputHandle is null) return;
        bool foreground = IsWindowForeground;
        if (!hover && !foreground)
        {
            Activate();
            foreground = IsWindowForeground;
        }
        if (WantsRelative)
        {
            if (hover || !foreground || inputPolicy.RelativeClickRequired && !reset) return;
            if (reset && contacts.Count == 0) inputPolicy.OnKeyboardEnterAcquire();
        }
        bool useHover = !WantsRelative && (hover || !foreground);
        if (foreground && inputLayer.FocusState == FocusState.Unfocused) inputLayer.Focus(FocusState.Pointer);
        var shortcut = UserPreferences.Current;
        NativeInput.awi_release_key(inputHandle, shortcut.ReleaseVirtualKey);
        NativeInput.awi_owner(inputHandle, true, useHover, reset);
        UpdateNativeRelative();
        if (RelativeLocked && lastCaptureHint != shortcut.ReleaseChord)
        {
            lastCaptureHint = shortcut.ReleaseChord;
            ShowLocalNotice($"已锁定鼠标，按 {lastCaptureHint} 释放回主控端。");
        }
        UpdateCursorVisual();
        if (reset) sessionStatus = null;
    }
    private void TryHoverAcquire()
    {
        if (closed || !remote || inputHandle is null || !pointerInside) return;
        bool mapped = Volatile.Read(ref source).Epoch == streamEpoch &&
            PointerTransform().TryMap(cursorX, cursorY, false, out _, out _);
        if (!inputPolicy.CanHoverAcquire(WantsRelative, allowInput, StreamOperable, LocalInputBlocked, mapped, contacts.Count)) return;
        if (!IsNativeInputActive) AcquireInput(false, hover: true);
    }
    private void SendPointer(object value)
    {
        if (LocalInputBlocked || inputHandle is null || !allowInput || !StreamOperable) return;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value); NativeInput.awi_send(inputHandle, bytes, (nuint)bytes.Length);
    }
    private void ConfigureInput()
    {
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(inputLayer, "远程画面，滑入即可操作，按 Enter 接管键鼠");
        inputLayer.UseSystemFocusVisuals = true;
        inputLayer.KeyDown += (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) args.Handled = true; };
        // Acquire on key-up: the local activation key and its repeats never enter the remote queue.
        inputLayer.KeyUp += (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) { args.Handled = true; inputPolicy.OnKeyboardEnterAcquire(); AcquireInput(true, hover: false); } };
        inputLayer.PointerEntered += (_, args) =>
        {
            if (args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse) return;
            var point = args.GetCurrentPoint(inputLayer).Position;
            pointerInside = true; cursorX = point.X; cursorY = point.Y;
            if (!RelativeLocked && Volatile.Read(ref source).Epoch == streamEpoch &&
                PointerTransform().TryMap(cursorX, cursorY, mouseButtons != 0, out double x, out double y))
            {
                TryHoverAcquire();
                if (!WantsRelative && IsNativeInputActive) SendPointer(new { type = "mouseMove", x, y, stream = ActiveVideoStream });
            }
            UpdateCursorVisual();
        };
        inputLayer.PointerExited += (_, args) =>
        {
            if (args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse) return;
            bool locked = RelativeLocked;
            inputPolicy.OnPointerLeftPicture(locked);
            if (locked) { UpdateNativeRelative(); UpdateCursorVisual(); return; }
            pointerInside = false;
            if (inputPolicy.ShouldReleaseOnPointerExit(false, mouseButtons)) ReleaseInput(true);
            UpdateCursorVisual();
        };
        inputLayer.LostFocus += (_, _) =>
        {
            if (LocalInputBlocked || IsWindowForeground && !pointerInside) ReleaseInput();
            else if (IsWindowForeground && inputLayer.XamlRoot is { } xamlRoot &&
                FocusManager.GetFocusedElement(xamlRoot) is not null and not RemoteInputLayer)
                ReleaseInput();
        };
        inputLayer.PointerCaptureLost += (_, args) => { if (args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse) { if (mouseButtons != 0 || inputPolicy.SwallowingClick) ReleaseInput(); } else ContactPointer(args, "cancel"); };
        inputLayer.PointerCanceled += (_, args) => { if (args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse) ReleaseInput(); else ContactPointer(args, "cancel"); };
        inputLayer.PointerMoved += (_, args) =>
        {
            if (args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse) { ContactPointer(args, "move"); return; }
            var point = args.GetCurrentPoint(inputLayer).Position;
            pointerInside = true; cursorX = point.X; cursorY = point.Y;
            if (RelativeLocked) { UpdateCursorVisual(); return; }
            double x = 0, y = 0;
            bool mapped = Volatile.Read(ref source).Epoch == streamEpoch &&
                PointerTransform().TryMap(cursorX, cursorY, mouseButtons != 0, out x, out y);
            if (!mapped)
            {
                inputPolicy.OnPointerLeftPicture(false);
                if (inputPolicy.ShouldReleaseOnUnmappedMove(false, mouseButtons) && IsNativeInputActive) ReleaseInput(true);
                UpdateCursorVisual();
                return;
            }
            TryHoverAcquire();
            if (!WantsRelative && IsNativeInputActive) SendPointer(new { type = "mouseMove", x, y, stream = ActiveVideoStream });
            UpdateCursorVisual();
        };
        void SendButtonDiff(uint current)
        {
            string[] names = ["left", "right", "middle", "back", "forward"];
            for (int i = 0; i < names.Length; ++i)
                if (((mouseButtons ^ current) & (1u << i)) != 0)
                    SendPointer(new { type = "mouseButton", button = names[i], down = (current & (1u << i)) != 0 });
            mouseButtons = current;
        }
        void Buttons(PointerRoutedEventArgs args, bool pressed)
        {
            if (args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse) { ContactPointer(args, pressed ? "down" : "up"); return; }
            var point = args.GetCurrentPoint(inputLayer);
            cursorX = point.Position.X; cursorY = point.Position.Y;
            if (pressed) pointerInside = true;
            var p = point.Properties;
            uint current = (p.IsLeftButtonPressed ? 1u : 0) | (p.IsRightButtonPressed ? 2u : 0) | (p.IsMiddleButtonPressed ? 4u : 0) | (p.IsXButton1Pressed ? 8u : 0) | (p.IsXButton2Pressed ? 16u : 0);
            bool validEpoch = Volatile.Read(ref source).Epoch == streamEpoch;
            bool overPicture = pointerInside && validEpoch && PointerTransform().TryMap(cursorX, cursorY, false, out double mappedX, out double mappedY);
            bool locked = RelativeLocked;
            if (pressed)
            {
                var decision = inputPolicy.OnMousePress(WantsRelative, locked, overPicture || mouseButtons != 0 && validEpoch, current);
                if (decision == PointerPressAction.Ignore) return;
                if (decision == PointerPressAction.Swallow)
                {
                    if (current != 0) inputLayer.CapturePointer(args.Pointer); else inputLayer.ReleasePointerCapture(args.Pointer);
                    args.Handled = true;
                    return;
                }
                if (decision == PointerPressAction.AcquireAndSwallow)
                {
                    AcquireInput(true, hover: false);
                    if (!RelativeLocked) { inputPolicy.OnRelativeLockFailed(); return; }
                    if (current != 0) inputLayer.CapturePointer(args.Pointer);
                    args.Handled = true;
                    return;
                }
                if (!locked)
                {
                    if (!validEpoch || !PointerTransform().TryMap(cursorX, cursorY, mouseButtons != 0, out mappedX, out mappedY)) return;
                    AcquireInput(true, hover: false);
                    if (!IsNativeInputActive) return;
                    SendPointer(new { type = "mouseMove", x = mappedX, y = mappedY, stream = ActiveVideoStream });
                }
                else if (!IsNativeInputActive) return;
                SendButtonDiff(current);
                if (current != 0) inputLayer.CapturePointer(args.Pointer); else inputLayer.ReleasePointerCapture(args.Pointer);
                UpdateCursorVisual();
                args.Handled = true;
                return;
            }
            bool physicallyOver = overPicture && (inputHandle is null || NativeInput.awi_pointer_over(inputHandle));
            bool forwardUp = inputPolicy.OnMouseRelease(current, physicallyOver, locked, out bool releaseAfterUp);
            if (!forwardUp)
            {
                if (current == 0) inputLayer.ReleasePointerCapture(args.Pointer);
                UpdateCursorVisual();
                args.Handled = true;
                return;
            }
            if (IsNativeInputActive)
            {
                if (!WantsRelative && validEpoch && PointerTransform().TryMap(cursorX, cursorY, true, out double releaseX, out double releaseY))
                    SendPointer(new { type = "mouseMove", x = releaseX, y = releaseY, stream = ActiveVideoStream });
                SendButtonDiff(current);
            }
            else mouseButtons = current;
            if (current != 0) inputLayer.CapturePointer(args.Pointer);
            else
            {
                inputLayer.ReleasePointerCapture(args.Pointer);
                if (releaseAfterUp) ReleaseInput(true);
                else if (!WantsRelative && IsNativeInputActive) NativeInput.awi_owner(inputHandle!, true, true, false);
            }
            UpdateCursorVisual();
            args.Handled = true;
        }
        inputLayer.PointerPressed += (_, args) => Buttons(args, true);
        inputLayer.PointerReleased += (_, args) => Buttons(args, false);
        inputLayer.PointerWheelChanged += (_, args) =>
        {
            var point = args.GetCurrentPoint(inputLayer);
            pointerInside = true; cursorX = point.Position.X; cursorY = point.Position.Y;
            if (!RelativeLocked)
            {
                if (Volatile.Read(ref source).Epoch != streamEpoch ||
                    !PointerTransform().TryMap(cursorX, cursorY, mouseButtons != 0, out double x, out double y)) return;
                TryHoverAcquire();
                if (!WantsRelative && IsNativeInputActive) SendPointer(new { type = "mouseMove", x, y, stream = ActiveVideoStream });
            }
            if (!IsNativeInputActive) return;
            var p = point.Properties; int delta = Math.Clamp(p.MouseWheelDelta, short.MinValue, short.MaxValue);
            SendPointer(new { type = "wheel", dx = p.IsHorizontalMouseWheel ? delta : 0, dy = p.IsHorizontalMouseWheel ? 0 : delta });
            args.Handled = true;
        };
    }
    private void PumpInput()
    {
        byte[] buffer = new byte[8192]; var keys = inputHandle!;
        try {
        while (!inputStop.IsCancellationRequested)
        {
            int epoch = Volatile.Read(ref inputEpoch);
            if ((epoch & 1) != 0) { Thread.Yield(); continue; }
            ulong route = (ulong)Interlocked.Read(ref inputRoute);
            nuint length = NativeInput.awi_poll(keys, buffer, (nuint)buffer.Length);
            if (epoch != Volatile.Read(ref inputEpoch)) continue;
            if (length == 0) { NativeInput.awi_wait(keys, 100); continue; }
            if (length > (nuint)buffer.Length) throw new InvalidDataException("Input event exceeds buffer");
            string value = Encoding.UTF8.GetString(buffer, 0, (int)length);
            if (value.Contains("localRelativeError", StringComparison.Ordinal)) DispatcherQueue.TryEnqueue(() => { if (closed) return; ReleaseInput(true); mouseMode = "desktop"; inputPolicy.OnModeChanged(); ShowLocalNotice("相对鼠标捕获失败，已回到桌面模式。"); });
            else if (value.Contains("localRelease", StringComparison.Ordinal)) DispatcherQueue.TryEnqueue(() =>
            {
                if (closed || epoch != Volatile.Read(ref inputEpoch)) return;
                bool wasRelative = WantsRelative;
                inputPolicy.OnLocalEscapeRelease(wasRelative);
                ReleaseInput(false);
                if (IsWindowForeground) controlCenterTrigger?.Focus(FocusState.Keyboard);
                ShowLocalNotice(wasRelative ? "已释放鼠标，可移出窗口操作主控端；点击画面重新锁定。" : "键鼠已返回本机；移出再滑入画面或点击画面可重新接管。");
            });
            else
            {
                if (route != 0) lock (inputSubmission) { if (!closed && epoch == Volatile.Read(ref inputEpoch)) RemoteInput?.Invoke(route, value); }
                if (value.Contains("releaseAll", StringComparison.Ordinal) && !NativeInput.awi_active(keys))
                    DispatcherQueue.TryEnqueue(() => { if (!closed) UpdateCursorVisual(); });
            }
        }
        } catch (Exception error) { if (!closed) DispatcherQueue.TryEnqueue(() => SetSessionStatus(error.Message)); }
    }
    internal string Diagnostic
    {
        get
        {
            var owned = presenter; if (owned is null) return "Presenter is unavailable";
            byte[] message = new byte[1024]; nuint size = NativePresenter.avw_diagnostic(owned, message, (nuint)message.Length);
            return Encoding.UTF8.GetString(message, 0, (int)size);
        }
    }
    internal bool ResetDevice() => presenter is not null && NativePresenter.avw_reset_device(presenter);
    internal void AudioState(JsonElement value)
    {
        if (closed) return;
        audioStatus.Text = value.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String ? "播放设备错误：" + error.GetString()
            : value.TryGetProperty("ready", out var ready) && ready.GetBoolean() ? "原生 Opus / WASAPI · 缓冲 " + value.GetProperty("bufferedMs").GetDouble().ToString("F0") + " ms" : "等待远端声音或播放设备";
    }
    internal void MicrophoneState(JsonElement value, bool local)
    {
        if (closed) return;
        if (local)
        {
            bool failed = value.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String;
            micStatus.Text = failed ? "本机麦克风错误：" + error.GetString() : value.GetProperty("enabled").GetBoolean() ? "本机 WASAPI / Opus 正在转发" : "本机麦克风未采集";
            if (failed) { suppressMic = true; micToggle.IsOn = false; suppressMic = false; }
            return;
        }
        string? remoteState = value.GetProperty("state").GetString(); micKnown = remoteState != "unsupported";
        micToggle.IsEnabled = captureInput && SessionId != 0 && micKnown && remoteState != "preparing";
        micStatus.Text = "远端麦克风：" + remoteState + (value.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String ? " · " + detail.GetString() : "");
    }
}
