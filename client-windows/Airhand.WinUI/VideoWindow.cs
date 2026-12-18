using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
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
    private readonly TextBlock status = new() { Text = L.Text("正在创建原生呈现器…", "Starting the native video renderer…"), Margin = new Thickness(12, 4, 12, 4) };
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool closed;
    private bool closeApproved, disconnectPromptPending;
    private ContentDialog? disconnectDialog;
    private Action? refreshSessionDialogLanguage;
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
    private GCHandle inputGcHandle;
    private static readonly NativeInput.LocalEventCallback StaticLocalInputCallback = OnStaticNativeLocalInput;
    private static readonly nint LocalInputCallbackPtr = Marshal.GetFunctionPointerForDelegate(StaticLocalInputCallback);
    internal ulong CoreInputId;
    private sealed record SourceGeometry(uint Width, uint Height, ulong Epoch);
    private SourceGeometry source = new(0, 0, 1);
    private bool activeWindow, allowInput;
    private uint mouseButtons => inputPolicy.MouseButtons;
    private Func<string>? sessionStatus;
    internal event Action<string>? RemoteAction;
    internal Action<ulong, uint, nint, ulong>? BindCorePresenter;
    private ulong lastBoundRoute;
    internal volatile uint SessionId;
    private int inputEpoch;
    private long inputRoute;
    private bool releasingInput;
    private bool videoReady;
    private ulong streamEpoch = 1;
    private long presentationGeneration = 1, encodedRoute;
    private readonly TextBlock audioStatus = new() { Text = L.Text("等待远端声音", "Waiting for remote audio"), TextWrapping = TextWrapping.Wrap };
    private readonly ToggleSwitch micToggle = new() { IsEnabled = false };
    private readonly TextBlock micStatus = new() { Text = L.Text("远端尚未报告麦克风能力", "Remote microphone support unknown"), TextWrapping = TextWrapping.Wrap };
    private bool micKnown, suppressMic;
    private Func<string>? describeAudio, describeMicrophone;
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
        if (remote) sessionStatus = () => L.Text("正在连接远程设备…", "Connecting to the remote device…");
        sourceLabel = remote ? L.Text("远程桌面", "Remote desktop") : authenticatedProbe ? L.Text("本机真实认证测试源 · 单会话视图 · 远端输入关闭", "Local authenticated test source · Single session · Remote input disabled") : L.Text("文件测试 · 无认证会话/远端输入", "File test · No authenticated session or remote input");
        Title = remote ? L.Text("Airhand · 正在连接", "Airhand · Connecting") : L.Text("Airhand · WinUI 3 M0/M1 实验", "Airhand · WinUI 3 M0/M1 test");
        Ui.ApplyWindowIcon(this);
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
                    status.Text = L.Text("视频设备已中断，正在恢复…", "Video device interrupted. Recovering…"); RefreshStreamOverlay(); return;
                }
                if (stats.DeviceGeneration != boundDeviceGeneration)
                {
                    nint swap = NativePresenter.avw_swap_chain(currentPresenter); if (swap == 0) return;
                    try { videoSurfaces.Target.BindSwapChain(swap); }
                    finally { Marshal.Release(swap); }
                    boundDeviceGeneration = stats.DeviceGeneration; SubmitGeometry();
                }
                videoReady = !displayFrameFence && panel.IsLoaded && panel.ActualWidth > 0 && panel.ActualHeight > 0 &&
                    stats.HasReadyFrame(streamEpoch, recoveryFrame, videoReady && !videoSurfaces.HasCandidate);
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
                if (!remote) status.Text = sessionStatus?.Invoke() ?? L.Format("解码 {0} 帧 · Present {1} · {2}×{3} · {4}", "Decoded frames: {0} · Presents: {1} · {2}×{3} · {4}", stats.Frames, stats.Presents, stats.Width, stats.Height, sourceLabel);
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
        if (remote)
        {
            UpdateSessionMinimumSize();
            AppWindow.Changed += (_, args) =>
            {
                if (closed) return;
                if (args.DidPresenterChange) ConfigureSessionWindowFrame();
                if (args.DidPresenterChange || args.DidPositionChange) UpdateSessionMinimumSize();
                if (args.DidPresenterChange || args.DidSizeChange) RefreshSessionCaptionButtons();
                if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange)
                {
                    UpdateNativeRelative();
                    UpdateNativeViewport();
                }
            };
            Ui.Resize(this, 900, 700);
        }
        else AppWindow.Resize(new Windows.Graphics.SizeInt32(960, 640));
        var root = new Grid { Background = new SolidColorBrush(Colors.Black) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Padding = new Thickness(12, 6, 12, 6), Background = new SolidColorBrush(Colors.WhiteSmoke) };
        var add = new Button { Content = L.Text("新建测试窗", "New test window") }; add.Click += (_, _) => newWindow();
        add.IsEnabled = !authenticatedProbe;
        var path = new TextBox { PlaceholderText = L.Text("Annex B .h264/.hevc 文件（AUD，2560×1440）", "Annex B .h264/.hevc file (AUD, 2560×1440)"), Width = 350 };
        var replay = new Button { Content = L.Text("解码文件", "Decode file") };
        replay.IsEnabled = !authenticatedProbe;
        replay.Click += async (_, _) =>
        {
            try { await Ready; Replay(path.Text, 2560, 1440, path.Text.EndsWith(".hevc", StringComparison.OrdinalIgnoreCase) ? 1u : 0u); }
            catch (Exception error) { status.Text = error.Message; }
        };
        var menu = new Button { Content = L.Text("覆盖层", "Overlay") };
        var flyout = new MenuFlyout();
        flyout.Items.Add(new MenuFlyoutItem { Text = L.Text("本地 XAML 菜单（不发送远端输入）", "Local XAML menu (remote input off)") });
        menu.Flyout = flyout;
        toolbar.Children.Add(add); toolbar.Children.Add(path); toolbar.Children.Add(replay); toolbar.Children.Add(menu);
        if (remote)
        {
            RefreshAudioLanguage();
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
            Text = remote ? "" : L.Format("M1 宿主实验 · {0}", "M1 host test · {0}", sourceLabel),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false
        };
        Grid.SetRow(notice, 2); if (!remote) root.Children.Add(notice);
        else
        {
            notice.Margin = new Thickness(0);
            localNotice = new Border { Child = notice, MaxWidth = 560, Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(12), Style = (Style)Application.Current.Resources["AirhandStreamNoticeStyle"], CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed };
            localNotice.PointerPressed += (_, args) => { args.Handled = true; ReleaseInput(); localNotice.Visibility = Visibility.Collapsed; };
            Grid.SetRow(localNotice, 2); root.Children.Add(localNotice);
        }
        if (remote)
        {
            BuildStreamOverlay(); Grid.SetRow(streamOverlay, 2); root.Children.Add(streamOverlay); Grid.SetRow(sessionOverlay, 2); root.Children.Add(sessionOverlay);
            var overlay = new Canvas { Visibility = Visibility.Collapsed };
            fullscreenControl = new FullscreenControl(overlay, controlCenterFlyout!, () => ReleaseInput(), () => inputPolicy.TrackingClick || RelativeLocked);
            Grid.SetRow(overlay, 2);
            root.Children.Add(overlay);
        }
        root.Language = L.LanguageTag;
        Ui.Register(root); Content = root;
        bool xamlRootObserved = false;
        root.Loaded += (_, _) =>
        {
            if (remote && !xamlRootObserved && root.XamlRoot is not null)
            {
                xamlRootObserved = true;
                root.XamlRoot.Changed += (_, _) => { if (!closed) { UpdateSessionMinimumSize(); ApplyVideoViewport(); UpdateNativeRelative(); UpdateCursorVisual(); UpdateNativeViewport(); } };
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
        if (remote) L.Changed += RefreshSessionLanguage;
        Activated += (_, args) => { activeWindow = args.WindowActivationState != WindowActivationState.Deactivated; SyncNativeWindowState(); if (!activeWindow) ReleaseInput(); else UpdateNativeRelative(); UpdateNativeViewport(); };
        _ = InitializeAsync();
    }

    private void UpdateSessionMinimumSize()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        double scale = Ui.WindowScale(this);
        var minimum = WindowSizeSnapshot.SessionMinimum;
        int width = (int)Math.Ceiling(minimum.WidthDip * scale);
        int height = (int)Math.Ceiling(minimum.HeightDip * scale);
        if (presenter.PreferredMinimumWidth != width) presenter.PreferredMinimumWidth = width;
        if (presenter.PreferredMinimumHeight != height) presenter.PreferredMinimumHeight = height;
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
            if (inputHandle is not null)
            {
                inputGcHandle = GCHandle.Alloc(this);
                SyncNativeWindowState();
                SyncInputCoreBinding(SessionId != 0);
            }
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
            ulong generation = Volatile.Read(ref streamEpoch);
            if (epoch != 0 && epoch != (ulong)Interlocked.Read(ref encodedRoute)) return false;
            bool accepted = NativePresenter.avw_push(owned, data, (nuint)data.Length, codec, width, height, key, timestamp, generation);
            if (accepted && ReferenceEquals(surface, videoSurfaces.Target) && generation == Volatile.Read(ref streamEpoch) &&
                (epoch == 0 || epoch == (ulong)Interlocked.Read(ref encodedRoute)))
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
        HideNativeViewport();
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
                var remember = new CheckBox { IsChecked = false };
                var body = new StackPanel { Spacing = 12 };
                var description = Ui.Text("");
                body.Children.Add(description);
                body.Children.Add(remember);
                var dialog = disconnectDialog = new ContentDialog
                {
                    XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme,
                    Content = body, DefaultButton = ContentDialogButton.Close
                };
                refreshSessionDialogLanguage = () =>
                {
                    dialog.Title = SessionId != 0 ? L.Format("断开与「{0}」的连接？", "Disconnect from “{0}”?", remoteName.Text) : L.Text("关闭远程桌面？", "Close remote desktop?");
                    dialog.PrimaryButtonText = L.Text("断开连接", "Disconnect");
                    dialog.CloseButtonText = L.Text("取消", "Cancel");
                    description.Text = L.Text("只关闭当前远程桌面，其他连接不受影响。", "This closes the current remote desktop. Other connections stay open.");
                    remember.Content = L.Text("不再提示", "Don't ask again");
                };
                refreshSessionDialogLanguage();
                var result = await dialog.ShowAsync();
                disconnectDialog = null;
                if (closed || closeApproved || result != ContentDialogResult.Primary) return;
                if (remember.IsChecked == true)
                {
                    try { await UserPreferences.SaveAsync(p => p with { SkipDisconnectConfirmation = true }); }
                    catch (Exception error) { reportPreferenceError?.Invoke(L.Text("「不再提示」未保存：", "Could not save “Don't ask again”: ") + error.Message); }
                }
                CloseWithoutConfirmation();
            }
            finally { refreshSessionDialogLanguage = null; disconnectDialog = null; sessionDialogs.Release(); }
        }
        catch (OperationCanceledException) when (closed || inputStop.IsCancellationRequested) { }
        catch (Exception error) { if (!closed) ShowLocalNotice(L.Text("断开确认未完成：", "Could not confirm disconnection: ") + error.Message); }
        finally { disconnectPromptPending = false; }
    }

    private async void OnClosed(object sender, WindowEventArgs args)
    {
        if (closed) return;
        Task sizeSaved = windowSizeMemory?.StopAndSaveAsync() ?? Task.CompletedTask;
        Volatile.Read(ref displaySwitchMeasurement)?.End("window-closed");
        closed = true; ++generation;
        if (remote) L.Changed -= RefreshSessionLanguage;
        SyncCorePresenters();
        HideNativeViewport();
        if (inputHandle is { IsClosed: false, IsInvalid: false } viewportInput)
            NativeInput.awi_viewport(viewportInput, null, 0);
        inputLayer.DisposeCursors();
        displayCommands.Reset();
        DetachSessionCaptionInput();
        statsTimer.Stop(); qualityChangeTimer?.Stop(); desktopTimer?.Stop();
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
            if (keys is { IsClosed: false, IsInvalid: false })
                NativeInput.awi_bind_core(keys, 0, 0, 0, 0, 0);
            inputHandle = null;
            if (keys is not null) await Task.Run(keys.Dispose);
            if (inputGcHandle.IsAllocated) inputGcHandle.Free();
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
    internal void StopRememberingDeviceWindowSize()
    {
        windowSizeHostKey = null;
        windowSizeMemory?.UnbindDevice();
    }
    internal void PrepareWindowedConnection()
    {
        if (closed || AutomationLease.Active) return;
        if (isFullScreen)
        {
            ToggleSessionFullscreen();
            return;
        }
        if (windowSizeMemory is not null) windowSizeMemory.RestoreWindowed();
        else
        {
            if (AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter) AppWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.Default);
            if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter && presenter.State != Microsoft.UI.Windowing.OverlappedPresenterState.Restored) presenter.Restore(false);
        }
        LayoutSessionChrome();
        UpdateNativeViewport();
    }
    internal bool SetDeviceDisplayName(string name, string? reportedName = null)
    {
        string? normalizedReported = string.IsNullOrWhiteSpace(reportedName) ? reportedDeviceName : reportedName.Trim();
        bool changed = remoteName.Text != name || Title != $"{name} · Airhand" || reportedDeviceName != normalizedReported;
        if (closed || !changed) return false;
        reportedDeviceName = normalizedReported;
        hasReportedDeviceName = true;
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
        Interlocked.Increment(ref inputEpoch); SessionId = sid;
        SyncInputCoreBinding(true);
        allowInput = captureInput && displays.Current.HasValue;
        connectedAt = VideoMilliseconds; firstVisibleMs = null; lastVisibleDisplay = null;
        retryCountdown = null; sessionStatus = null; SetDeviceDisplayName(name, reportedName); sessionOverlay.Visibility = Visibility.Collapsed;
        RefreshDisplayChrome(); RefreshStreamOverlay();
        micToggle.IsEnabled = captureInput && micKnown;
        FlushQuality();
    }
    internal void SetSessionStatus(string text) => SetSessionStatus(() => text);

    internal void SetSessionStatus(Func<string> text)
    {
        if (closed) return;
        allowInput = false;
        micToggle.IsEnabled = false;
        HideNativeViewport();
        ReleaseInput();
        sessionStatus = text;
        retryCountdown = null;
        RefreshSessionStatusText();
        if (remote)
        {
            streamOverlay.Visibility = Visibility.Collapsed;
            RefreshDisplayChrome();
            sessionOverlay.Visibility = Visibility.Visible;
        }
    }

    private void RefreshSessionLanguage()
    {
        if (closed) return;
        if (Content is FrameworkElement root) root.Language = L.LanguageTag;
        if (!hasReportedDeviceName) Title = L.Text("Airhand · 正在连接", "Airhand · Connecting");
        RefreshSessionCaptionLanguage();
        RefreshRetryLanguage();
        RefreshSessionChromeLanguage();
        RenderPeerFeedback();
        if (displayTabs is not null) Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(displayTabs, L.Text("远端显示器页签", "Remote display tabs"));
        if (retryDisplay is not null) Ui.SetButtonLabel(retryDisplay, L.Text("重试切换", "Retry switch"), null);
        RefreshStreamOverlay();
        RefreshInputLanguage();
        RefreshViewportLanguage();
        RefreshAudioLanguage();
        refreshSessionDialogLanguage?.Invoke();
    }
    internal async Task PrepareConnectionVideoAsync(ulong route)
    {
        // Stop the outgoing route from publishing while the window is reset.
        Interlocked.Exchange(ref encodedRoute, 0);
        SyncCorePresenters();
        ResetRemoteMetadata();

        var surface = videoSurfaces.Target;
        await surface.RebuildTask;
        inputStop.Token.ThrowIfCancellationRequested();
        if (surface.Presenter is not { IsClosed: false, IsInvalid: false } handle ||
            !NativePresenter.avw_stats(handle, out var status) || status.Error != 0)
        {
            await StartSurfaceRebuild(surface, 0, surface.LastVideoError);
            inputStop.Token.ThrowIfCancellationRequested();
        }
        if (surface.Presenter is not { IsClosed: false, IsInvalid: false })
            throw new InvalidOperationException("MF/D3D11 presenter is unavailable");
        surface.RebuildAttempts = 0;
        surface.NextRebuildAt = 0;
        surface.LastVideoError = 0;
        Interlocked.Exchange(ref soloRecoveryRequest, 0);
        Interlocked.Exchange(ref surface.LastRecoveryRequest, 0);
        StartVideoProgress(route);
        BeginStream(route);
    }

    internal void BeginStream(ulong epoch)
    {
        if (closed || presenter is not { } owned) return;
        allowInput = false; videoReady = false;
        SessionInputGeneration.Invalidate(ref inputEpoch);
        if (NativePresenter.avw_stats(owned, out var before)) recoveryFrame = before.Frames;
        ReleaseInput();
        ulong generation = NativePresenter.avw_begin_stream(owned, (ulong)Interlocked.Increment(ref presentationGeneration));
        if (generation == 0) throw new InvalidOperationException(Diagnostic);
        Volatile.Write(ref streamEpoch, generation);
        videoSurfaces.Target.Epoch = generation;
        videoSurfaces.Target.Geometry = new SourceGeometry(0, 0, generation);
        Volatile.Write(ref source, new SourceGeometry(0, 0, generation));
        Interlocked.Exchange(ref encodedRoute, (long)epoch);
        SyncCorePresenters();
    }
    private void SyncCorePresenters()
    {
        var bind = BindCorePresenter;
        if (bind is null) return;
        ulong route = (ulong)Interlocked.Read(ref encodedRoute);
        if (route == 0 || closed)
        {
            if (lastBoundRoute != 0)
            {
                bind(lastBoundRoute, 0, 0, 0);
                bind(lastBoundRoute, 1, 0, 0);
                lastBoundRoute = 0;
            }
            return;
        }
        if (lastBoundRoute != 0 && lastBoundRoute != route)
        {
            bind(lastBoundRoute, 0, 0, 0);
            bind(lastBoundRoute, 1, 0, 0);
        }
        lastBoundRoute = route;
        if (!warmStreamsEnabled)
        {
            var surface0 = videoSurfaces.Target;
            nint ptr0 = !displayFrameFence && surface0.Presenter is { IsClosed: false, IsInvalid: false } h0
                ? h0.DangerousGetHandle() : 0;
            bind(route, 0, ptr0, ptr0 != 0 ? Volatile.Read(ref streamEpoch) : 0);
            bind(route, 1, 0, 0);
            return;
        }
        for (uint s = 0; s <= 1; ++s)
        {
            bool allowed = (s == 0 || warmMapConfirmed && !warmMappingPending) && !displayFrameFence;
            nint ptr = allowed && warmSurfaces.TryGetValue(s, out var surface) &&
                surface.Presenter is { IsClosed: false, IsInvalid: false } h
                ? h.DangerousGetHandle() : 0;
            ulong epoch = ptr != 0 && warmSurfaces.TryGetValue(s, out var active) ? active.Epoch : 0;
            bind(route, s, ptr, epoch);
        }
    }
    private void ReleaseInput(bool reset = false)
    {
        if (releasingInput) return;
        releasingInput = true;
        try {
            inputPolicy.OnInputReleased(WantsRelative, reset);
            CancelContacts();
            if (inputPolicy.TryReturnToDesktop(VideoMilliseconds)) RecordReadiness("mouse-auto-desktop", 0);
            ClearRelativeClip();
            if (inputHandle is not null) NativeInput.awi_owner(inputHandle, false, false, reset);
            if (nativeViewportVisible && inputHandle is { IsClosed: false, IsInvalid: false } keys)
                NativeInput.awi_viewport_release(keys);
            inputLayer.ReleasePointerCaptures();
            ScheduleDesktopReturn();
            UpdateCursorVisual();
        } finally { releasingInput = false; }
    }
    private void ShowLocalNotice(string text)
    {
        if (closed || localNotice is null) return;
        ((TextBlock)localNotice.Child).Text = text; localNotice.Visibility = Visibility.Visible; int expected = ++noticeEpoch;
        if (!RelativeLocked) HideNativeViewport();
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
            if (!foreground || (hover && mouseMode != "auto") ||
                (!hover && inputPolicy.RelativeClickRequired && !reset)) return;
            if (hover || reset) inputPolicy.OnKeyboardEnterAcquire();
        }
        bool useHover = !WantsRelative && (hover || !foreground);
        if (foreground && inputLayer.FocusState == FocusState.Unfocused) inputLayer.Focus(FocusState.Pointer);
        var shortcut = UserPreferences.Current;
        SyncNativeWindowState(foreground);
        NativeInput.awi_release_key(inputHandle, shortcut.ReleaseVirtualKey);
        NativeInput.awi_owner(inputHandle, true, useHover, reset);
        UpdateNativeRelative();
        if (RelativeLocked && lastCaptureHint != shortcut.ReleaseChord)
        {
            lastCaptureHint = shortcut.ReleaseChord;
            ShowLocalNotice(L.Format("已锁定鼠标，按 {0} 释放回主控端。", "Mouse captured. Press {0} to release it to this device.", lastCaptureHint));
        }
        UpdateCursorVisual();
        if (reset) sessionStatus = null;
    }
    private void TryHoverAcquire()
    {
        if (closed || !remote || inputHandle is null || !pointerInside) return;
        bool mapped = Volatile.Read(ref source).Epoch == streamEpoch &&
            PointerTransform().TryMap(cursorX, cursorY, false, out _, out _);
        if (!inputPolicy.CanHoverAcquire(RelativeLocked, allowInput, StreamOperable, LocalInputBlocked, mapped, contacts.Count)) return;
        if (!IsNativeInputActive) AcquireInput(false, hover: true);
    }
    private void SyncNativeWindowState(bool? knownForeground = null)
    {
        if (closed || inputHandle is not { IsClosed: false, IsInvalid: false } keys) return;
        NativeInput.awi_window_state(keys, knownForeground ?? IsWindowForeground, pointerInside);
    }
    private void SyncInputCoreBinding(bool active)
    {
        if (inputHandle is not { IsClosed: false, IsInvalid: false } keys) return;
        ulong coreId = !closed && !AutomationLease.Active ? CoreInputId : 0;
        ulong route = active && coreId != 0 ? (ulong)Interlocked.Read(ref inputRoute) : 0;
        nint inputFn = coreId != 0 ? CoreNative.InputFunctionPointer : 0;
        nint localFn = inputGcHandle.IsAllocated ? LocalInputCallbackPtr : 0;
        nint localCtx = inputGcHandle.IsAllocated ? GCHandle.ToIntPtr(inputGcHandle) : 0;
        NativeInput.awi_bind_core(keys, coreId, route, inputFn, localFn, localCtx);
    }
    private static void OnStaticNativeLocalInput(nint context, uint eventCode)
    {
        if (context == 0) return;
        if (GCHandle.FromIntPtr(context).Target is VideoWindow window)
            window.OnNativeLocalInput(eventCode);
    }
    private void OnNativeLocalInput(uint eventCode)
    {
        const uint possibleRemoteMenu = 4;
        const uint relativeClipAcquired = 5;
        const uint relativeClipRestored = 6;
        if (closed) return;
        int epochSnapshot = Volatile.Read(ref inputEpoch);
        if (eventCode == 2)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (closed || epochSnapshot != Volatile.Read(ref inputEpoch) || !WantsRelative) return;
                ReleaseInput();
                inputPolicy.OnRelativeLockFailed();
                RecordReadiness("mouse-relative-capture-failed", 0);
                ShowLocalNotice(L.Text("鼠标捕获失败，已暂停控制。点击画面重试。", "Mouse capture failed. Control paused. Click the video to retry."));
            });
        }
        else if (eventCode == 1)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (closed || epochSnapshot != Volatile.Read(ref inputEpoch)) return;
                bool wasRelative = WantsRelative;
                inputPolicy.OnLocalEscapeRelease(wasRelative);
                ReleaseInput(false);
                if (IsWindowForeground) ActiveControlCenterButton?.Focus(FocusState.Keyboard);
                ShowLocalNotice(wasRelative ? L.Text("已释放鼠标，可移出窗口操作主控端；点击画面重新锁定。", "Mouse released. Move outside the window to control this device. Click the video to capture the mouse again.") : L.Text("键鼠已返回本机；移出再滑入画面或点击画面可重新接管。", "Keyboard and mouse returned to this device. Move out of and back into the video, or click it, to resume remote control."));
            });
        }
        else if (eventCode == 3)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (closed || epochSnapshot != Volatile.Read(ref inputEpoch)) return;
                if (relativeClip is not null && !IsNativeInputActive)
                {
                    RecordReadiness("mouse-relative-ownership-lost", 0);
                    ClearRelativeClip();
                }
                UpdateCursorVisual();
            });
        }
        else if (eventCode == possibleRemoteMenu)
        {
            long sentMs = VideoMilliseconds;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (closed || epochSnapshot != Volatile.Read(ref inputEpoch) || mouseMode != "auto" || !RelativeLocked) return;
                inputPolicy.OnPossibleRemoteMenu(sentMs);
            });
        }
        else if (eventCode is relativeClipAcquired or relativeClipRestored)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (closed || epochSnapshot != Volatile.Read(ref inputEpoch) || relativeClip is null) return;
                RecordReadiness(eventCode == relativeClipAcquired ? "mouse-relative-clip-acquired" : "mouse-relative-clip-restored", 0);
            });
        }
    }
    private void SendMouseMove(double x, double y, uint stream)
    {
        if (!inputPolicy.CanSendAbsolute(WantsRelative) || LocalInputBlocked || inputHandle is null || !allowInput || !StreamOperable) return;
        NativeInput.awi_input(inputHandle, 1, (int)stream, 0, (float)x, (float)y, 0, 0);
    }
    private void SendMouseButton(int button, bool down)
    {
        if (LocalInputBlocked || inputHandle is null || !allowInput || !StreamOperable) return;
        NativeInput.awi_input(inputHandle, 3, button, down ? 1 : 0, 0f, 0f, 0, 0);
    }
    private void SendWheel(int dx, int dy)
    {
        if (LocalInputBlocked || inputHandle is null || !allowInput || !StreamOperable) return;
        NativeInput.awi_input(inputHandle, 4, dx, dy, 0f, 0f, 0, 0);
    }
    private void SendTouch(ContactEvent point)
    {
        if (LocalInputBlocked || inputHandle is null || !allowInput || !StreamOperable) return;
        NativeInput.awi_input(inputHandle, 7, point.Id, TouchPhaseCode(point.Phase), (float)point.X, (float)point.Y, 0, 0);
    }
    private void RefreshInputLanguage() =>
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(inputLayer, L.Text("远程画面，滑入即可操作，按 Enter 接管键鼠", "Remote video. Move the mouse inside or press Enter to take control."));

    private void ConfigureInput()
    {
        RefreshInputLanguage();
        inputLayer.UseSystemFocusVisuals = true;
        inputLayer.KeyDown += (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) args.Handled = true; };
        // Acquire on key-up: the local activation key and its repeats never enter the remote queue.
        inputLayer.KeyUp += (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) { args.Handled = true; inputPolicy.OnKeyboardEnterAcquire(); AcquireInput(true, hover: false); } };
        inputLayer.PointerEntered += (_, args) =>
        {
            if (args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse) return;
            var point = args.GetCurrentPoint(inputLayer).Position;
            EnterPicture(point.X, point.Y);
        };
        inputLayer.PointerExited += (_, args) =>
        {
            if (args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse) LeavePicture();
        };
        inputLayer.LostFocus += (_, _) =>
        {
            if (LocalInputBlocked || IsWindowForeground && !pointerInside) ReleaseInput();
            else if (IsWindowForeground && inputLayer.XamlRoot is { } xamlRoot &&
                FocusManager.GetFocusedElement(xamlRoot) is not null and not RemoteInputLayer)
                ReleaseInput();
        };
        inputLayer.PointerCaptureLost += (_, args) => { if (args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse) { if (inputPolicy.TrackingClick) ReleaseInput(); } else ContactPointer(args, "cancel"); };
        inputLayer.PointerCanceled += (_, args) => { if (args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse) ReleaseInput(); else ContactPointer(args, "cancel"); };
        static uint ButtonsAt(Microsoft.UI.Input.PointerPoint point)
        {
            var p = point.Properties;
            return (p.IsLeftButtonPressed ? 1u : 0) | (p.IsRightButtonPressed ? 2u : 0) | (p.IsMiddleButtonPressed ? 4u : 0) |
                (p.IsXButton1Pressed ? 8u : 0) | (p.IsXButton2Pressed ? 16u : 0);
        }
        inputLayer.PointerMoved += (_, args) =>
        {
            if (args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse) { ContactPointer(args, "move"); return; }
            // WinUI routes additional button presses and releases through PointerMoved.
            // Keep coalesced edges in order, without replaying all the positions.
            if (inputPolicy.TrackingClick)
            {
                foreach (var sample in args.GetIntermediatePoints(inputLayer))
                {
                    uint current = ButtonsAt(sample);
                    if (!inputPolicy.HasButtonChangeOnMove(current)) continue;
                    args.Handled = UpdatePictureButtons(sample.Position.X, sample.Position.Y, current,
                        (current & ~mouseButtons) != 0);
                    if (!inputPolicy.TrackingClick)
                    {
                        inputLayer.ReleasePointerCapture(args.Pointer);
                        return;
                    }
                }
            }
            var point = args.GetCurrentPoint(inputLayer).Position;
            MovePicturePointer(point.X, point.Y);
        };
        void Buttons(PointerRoutedEventArgs args, bool pressed)
        {
            if (args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse) { ContactPointer(args, pressed ? "down" : "up"); return; }
            var point = args.GetCurrentPoint(inputLayer);
            args.Handled = UpdatePictureButtons(point.Position.X, point.Position.Y, ButtonsAt(point), pressed, captured =>
            {
                if (captured) inputLayer.CapturePointer(args.Pointer);
                else inputLayer.ReleasePointerCapture(args.Pointer);
            });
        }
        inputLayer.PointerPressed += (_, args) => Buttons(args, true);
        inputLayer.PointerReleased += (_, args) => Buttons(args, false);
        inputLayer.PointerWheelChanged += (_, args) =>
        {
            var point = args.GetCurrentPoint(inputLayer);
            args.Handled = ScrollPicture(point.Position.X, point.Position.Y, point.Properties.IsHorizontalMouseWheel,
                Math.Clamp(point.Properties.MouseWheelDelta, short.MinValue, short.MaxValue));
        };
    }
    private void EnterPicture(double xPosition, double yPosition)
    {
        pointerInside = true; cursorX = xPosition; cursorY = yPosition;
        SyncNativeWindowState();
        if (!RelativeLocked && Volatile.Read(ref source).Epoch == streamEpoch &&
            PointerTransform().TryMap(cursorX, cursorY, mouseButtons != 0, out double x, out double y))
        {
            TryHoverAcquire();
            if (!RelativeLocked && IsNativeInputActive) SendMouseMove(x, y, ActiveVideoStream);
        }
        UpdateCursorVisual();
    }
    private void LeavePicture()
    {
        bool locked = RelativeLocked;
        inputPolicy.OnPointerLeftPicture(locked);
        if (locked) { UpdateNativeRelative(); UpdateCursorVisual(); return; }
        pointerInside = false;
        SyncNativeWindowState();
        if (inputPolicy.ShouldReleaseOnPointerExit(false, mouseButtons)) ReleaseInput(true);
        UpdateCursorVisual();
    }
    private void MovePicturePointer(double xPosition, double yPosition)
    {
        bool wasInside = pointerInside;
        pointerInside = true; cursorX = xPosition; cursorY = yPosition;
        if (!wasInside) SyncNativeWindowState();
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
        if (!RelativeLocked && IsNativeInputActive) SendMouseMove(x, y, ActiveVideoStream);
        UpdateCursorVisual();
    }
    private bool UpdatePictureButtons(double xPosition, double yPosition, uint current, bool pressed, Action<bool>? capture = null)
    {
        if (!pressed && !inputPolicy.TrackingClick) return false;
        cursorX = xPosition; cursorY = yPosition;
        bool firstPress = pressed && !inputPolicy.TrackingClick;
        if (firstPress && !pointerInside) { pointerInside = true; SyncNativeWindowState(); }
        bool validEpoch = Volatile.Read(ref source).Epoch == streamEpoch;
        bool overPicture = pointerInside && validEpoch && PointerTransform().TryMap(cursorX, cursorY, false, out _, out _);
        bool locked = RelativeLocked;
        if (firstPress)
        {
            var decision = inputPolicy.OnMousePress(mouseMode == "game" && WantsRelative, locked, overPicture, current);
            if (decision == PointerPressAction.Ignore) return false;
            if (decision == PointerPressAction.AcquireAndSwallow)
            {
                AcquireInput(true, hover: false);
                if (!RelativeLocked) { inputPolicy.OnRelativeLockFailed(); return false; }
                if (current != 0) capture?.Invoke(true);
                return true;
            }
            if (!locked)
            {
                if (!validEpoch || !PointerTransform().TryMap(cursorX, cursorY, false, out double mappedX, out double mappedY)) return false;
                AcquireInput(true, hover: false);
                if (!IsNativeInputActive) return false;
                SendMouseMove(mappedX, mappedY, ActiveVideoStream);
            }
            else if (!IsNativeInputActive) return false;
            inputPolicy.ForwardButtons(current, VideoMilliseconds, SendMouseButton);
            capture?.Invoke(current != 0);
            UpdateCursorVisual();
            return true;
        }
        // Once the first button has captured the pointer, changes to other
        // buttons share its ownership until the last release.
        bool physicallyOver = current != 0 || overPicture && (inputHandle is null || NativeInput.awi_pointer_over(inputHandle));
        if (!inputPolicy.OnCapturedButtons(current, physicallyOver, locked, out bool releaseAfterUp))
        {
            if (current == 0) capture?.Invoke(false);
            UpdateCursorVisual();
            return true;
        }
        if (IsNativeInputActive)
        {
            if (!RelativeLocked && validEpoch && PointerTransform().TryMap(cursorX, cursorY, true, out double releaseX, out double releaseY))
                SendMouseMove(releaseX, releaseY, ActiveVideoStream);
            inputPolicy.ForwardButtons(current, VideoMilliseconds, SendMouseButton);
        }
        else { ReleaseInput(); return true; }
        if (current == 0)
        {
            capture?.Invoke(false);
            if (releaseAfterUp) ReleaseInput(true);
            else
            {
                ScheduleDesktopReturn();
                if (!RelativeLocked && IsNativeInputActive)
                    NativeInput.awi_owner(inputHandle!, true, true, false);
            }
        }
        UpdateCursorVisual();
        return true;
    }
    private bool ScrollPicture(double xPosition, double yPosition, bool horizontal, int delta)
    {
        if (!pointerInside) { pointerInside = true; SyncNativeWindowState(); }
        cursorX = xPosition; cursorY = yPosition;
        if (!RelativeLocked)
        {
            if (Volatile.Read(ref source).Epoch != streamEpoch ||
                !PointerTransform().TryMap(cursorX, cursorY, mouseButtons != 0, out double x, out double y)) return false;
            TryHoverAcquire();
            if (!RelativeLocked && IsNativeInputActive) SendMouseMove(x, y, ActiveVideoStream);
        }
        if (!IsNativeInputActive) return false;
        SendWheel(horizontal ? delta : 0, horizontal ? 0 : delta);
        return true;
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
        string? errorText = value.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String ? error.GetString() : null;
        double? buffer = errorText is null && value.TryGetProperty("ready", out var ready) && ready.GetBoolean() ? value.GetProperty("bufferedMs").GetDouble() : null;
        describeAudio = () => errorText is not null ? L.Text("播放设备错误：", "Playback device error: ") + errorText
            : buffer is double ms ? L.Format("原生 Opus / WASAPI · 缓冲 {0:F0} ms", "Native Opus / WASAPI · Buffer {0:F0} ms", ms)
            : L.Text("等待远端声音或播放设备", "Waiting for remote audio or a playback device");
        audioStatus.Text = describeAudio();
    }
    internal void MicrophoneState(JsonElement value, bool local)
    {
        if (closed) return;
        if (local)
        {
            bool failed = value.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String;
            string? errorText = failed ? error.GetString() : null;
            bool enabled = !failed && value.GetProperty("enabled").GetBoolean();
            describeMicrophone = () => errorText is not null ? L.Text("本机麦克风错误：", "Local microphone error: ") + errorText
                : enabled ? L.Text("本机 WASAPI / Opus 正在转发", "Forwarding local microphone through WASAPI / Opus") : L.Text("本机麦克风未采集", "Local microphone is off");
            micStatus.Text = describeMicrophone();
            if (failed) { suppressMic = true; micToggle.IsOn = false; suppressMic = false; }
            return;
        }
        string? remoteState = value.GetProperty("state").GetString(); micKnown = remoteState != "unsupported";
        micToggle.IsEnabled = captureInput && SessionId != 0 && micKnown && remoteState != "preparing";
        string? details = value.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String ? detail.GetString() : null;
        describeMicrophone = () => L.Text("远端麦克风：", "Remote microphone: ") + RemoteMicrophoneLabel(remoteState) + (details is null ? "" : " · " + details);
        micStatus.Text = describeMicrophone();
    }

    private void RefreshAudioLanguage()
    {
        audioStatus.Text = describeAudio?.Invoke() ?? L.Text("等待远端声音", "Waiting for remote audio");
        micToggle.Header = L.Text("麦克风转发", "Microphone forwarding");
        micToggle.OnContent = L.Text("开", "On");
        micToggle.OffContent = L.Text("关", "Off");
        micStatus.Text = describeMicrophone?.Invoke() ?? L.Text("远端尚未报告麦克风能力", "Remote microphone support unknown");
    }

    private static string RemoteMicrophoneLabel(string? state) => state switch
    {
        "unsupported" => L.Text("不支持", "Unsupported"),
        "preparing" => L.Text("准备中", "Preparing"),
        "ready" => L.Text("就绪", "Ready"),
        "noDevice" => L.Text("无可用设备", "No device available"),
        "busy" => L.Text("正在使用", "In use"),
        "steamMissing" => L.Text("未找到 Steam", "Steam not found"),
        "setupFailed" => L.Text("安装失败", "Setup failed"),
        "failed" => L.Text("失败", "Failed"),
        _ => state ?? L.Text("未知", "Unknown")
    };
}
