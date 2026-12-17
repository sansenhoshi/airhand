using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private readonly SessionDisplayState displays = new();
    private readonly HashSet<int> preferredLocalDisplay = [];
    private RemoteResolution? localResolutionOverride;
    private readonly TextBlock displayText = ChromeText(L.Text("显示器待报告", "Waiting for displays"));
    private TabView? displayTabs;
    private readonly Dictionary<int, (TabViewItem Item, Grid Header, BitmapIcon Icon, TextBlock Label, ProgressRing Progress)> displayTabItems = [];
    private bool updatingDisplayTabs;
    private volatile bool displayFrameFence;
    private int displayRequestVersion;
    private DisplaySwitchMeasurement? displaySwitchMeasurement;
    internal bool DisplayFrameFenced => displayFrameFence;
    private TabView BuildDisplayTabs()
    {
        // The user explicitly chose TabView. Configure the official static-tab
        // mode; the existing shared video surface remains the session owner.
        var tabs = displayTabs = new TabView
        {
            IsAddTabButtonVisible = false,
            CanDragTabs = false,
            CanReorderTabs = false,
            AllowDrop = false,
            TabWidthMode = TabViewWidthMode.Equal,
            Height = SessionChromeLayout.TabViewHeight,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(tabs, "Session.DisplayTabs");
        AutomationProperties.SetName(tabs, L.Text("远端显示器页签", "Remote display tabs"));
        tabs.GotFocus += (_, _) => ReleaseInput();
        tabs.PointerPressed += (_, _) => ReleaseInput();
        tabs.SelectionChanged += (_, _) =>
        {
            if (updatingDisplayTabs || tabs.SelectedItem is not TabViewItem { Tag: int index }) return;
            SelectDisplay(index);
            // Reconcile invalid/duplicate selections against actual/pending state.
            RefreshDisplayChrome();
        };
        return tabs;
    }
    internal void SetPreviewLocalResolution(int width, int height) => localResolutionOverride = new(width, height);
    private RemoteResolution LocalMonitorResolution()
    {
        if (localResolutionOverride is { IsValid: true } overridden) return overridden;
        try
        {
            var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest);
            if (area is not null && area.OuterBounds.Width > 0 && area.OuterBounds.Height > 0)
                return new(area.OuterBounds.Width, area.OuterBounds.Height);
        }
        catch { }
        return default;
    }
    private void ConfigureRemoteDisplay(int index, int? width = null, int? height = null, int? scalePercent = null)
    {
        if (closed || SessionId == 0) return;
        ReleaseInput();
        RemoteAction?.Invoke("configureDisplay:" + JsonSerializer.Serialize(new { index, width, height, scalePercent }));
    }
    private void PopulateDisplayMenu(IList<MenuFlyoutItemBase> items)
    {
        bool enabled = SessionId != 0;
        if (displays.Displays.Length > 1)
        {
            foreach (var monitor in displays.Displays)
            {
                int index = monitor.Index;
                string modelSuffix = string.IsNullOrWhiteSpace(monitor.Label) ? "" : $" ({monitor.Label.Trim()})";
                var item = new RadioMenuFlyoutItem
                {
                    Text = L.Format("显示屏 {0}{1}{2}   {3} × {4}", "Display {0}{1}{2}   {3} × {4}", displays.Position(index), monitor.Primary ? L.Text(" · 主屏", " · Primary") : "", modelSuffix, monitor.Width, monitor.Height),
                    GroupName = menuScope + "display",
                    IsChecked = displays.Current == index,
                    IsEnabled = enabled
                };
                ToolTipService.SetToolTip(item, string.IsNullOrWhiteSpace(monitor.Label) ? monitor.Name : $"{monitor.Label} ({monitor.Name})");
                AutomationProperties.SetName(item, item.Text);
                item.Click += (_, _) => SelectDisplay(index); PrepareMenuRow(item); items.Add(item);
            }
            items.Add(new MenuFlyoutSeparator());
        }
        if (displays.ActiveMonitor is not { } active) return;
        var local = LocalMonitorResolution();
        var native = active.EffectiveNativeMode;
        var current = active.CurrentMode;
        if (active.SupportsResolutionChange)
        {
            bool followLocal = preferredLocalDisplay.Contains(active.Index);
            bool localChecked = local.IsValid && current == local && (local != native || followLocal);
            bool nativeChecked = native.IsValid && current == native && !localChecked;
            if (local.IsValid)
            {
                bool localSupported = active.CanUseResolution(local);
                var followLocalItem = new RadioMenuFlyoutItem
                {
                    Text = L.Format("跟随当前显示屏 ({0})", "Match local display ({0})", local),
                    GroupName = menuScope + "display-res",
                    IsChecked = localChecked,
                    IsEnabled = enabled && localSupported
                };
                AutomationProperties.SetAutomationId(followLocalItem, "Menu.Display.FollowLocal");
                if (!localSupported) ToolTipService.SetToolTip(followLocalItem, L.Text("被控端显示器不支持此分辨率，请在「其他分辨率」中选择", "The remote display does not support this resolution. Choose an option under Other resolutions."));
                followLocalItem.Click += (_, _) =>
                {
                    preferredLocalDisplay.Add(active.Index);
                    ConfigureRemoteDisplay(active.Index, width: local.Width, height: local.Height);
                };
                PrepareMenuRow(followLocalItem); items.Add(followLocalItem);
            }
            if (native.IsValid)
            {
                var followRemoteItem = new RadioMenuFlyoutItem
                {
                    Text = L.Format("跟随被控端 ({0})", "Use remote resolution ({0})", native),
                    GroupName = menuScope + "display-res",
                    IsChecked = nativeChecked,
                    IsEnabled = enabled
                };
                AutomationProperties.SetAutomationId(followRemoteItem, "Menu.Display.FollowRemote");
                followRemoteItem.Click += (_, _) =>
                {
                    preferredLocalDisplay.Remove(active.Index);
                    ConfigureRemoteDisplay(active.Index, width: 0, height: 0);
                };
                PrepareMenuRow(followRemoteItem); items.Add(followRemoteItem);
            }
            var otherRes = new MenuFlyoutSubItem { Text = L.Text("其他分辨率", "Other resolutions"), IsEnabled = enabled && active.AvailableModes.Length > 0 };
            AutomationProperties.SetAutomationId(otherRes, "Menu.Display.OtherResolutions");
            controlCenterBranches["display-resolutions"] = otherRes;
            PrepareMenuRow(otherRes);
            foreach (var mode in active.AvailableModes)
            {
                var modeItem = new RadioMenuFlyoutItem
                {
                    Text = mode.ToString(),
                    GroupName = menuScope + "display-res-other",
                    IsChecked = !localChecked && !nativeChecked && current == mode,
                    IsEnabled = enabled
                };
                AutomationProperties.SetAutomationId(modeItem, $"Menu.Display.Resolution.{mode.Width}x{mode.Height}");
                modeItem.Click += (_, _) =>
                {
                    preferredLocalDisplay.Remove(active.Index);
                    ConfigureRemoteDisplay(active.Index, width: mode.Width, height: mode.Height);
                };
                PrepareMenuRow(modeItem); otherRes.Items.Add(modeItem);
            }
            items.Add(otherRes);
        }
        else if (current.IsValid)
        {
            var fixedItem = new RadioMenuFlyoutItem
            {
                Text = L.Format("跟随被控端 ({0})", "Use remote resolution ({0})", current),
                GroupName = menuScope + "display-res",
                IsChecked = true,
                IsEnabled = false
            };
            ToolTipService.SetToolTip(fixedItem, L.Text("对端暂不支持远程修改系统桌面分辨率；可在「画质 → 传输分辨率」调整视频流清晰度", "The remote device does not support changing its desktop resolution remotely. Choose Quality → Stream resolution to adjust video size."));
            PrepareMenuRow(fixedItem); items.Add(fixedItem);
        }

        if (active.SupportsScaleChange)
        {
            var (primaryScales, extraScales) = active.PartitionScales();
            if (primaryScales.Length > 0 || extraScales.Length > 0)
            {
                items.Add(new MenuFlyoutSeparator());
                foreach (int scale in primaryScales)
                {
                    var scaleItem = new RadioMenuFlyoutItem
                    {
                        Text = active.FormatScaleChoice(scale),
                        GroupName = menuScope + "display-scale",
                        IsChecked = active.ScalePercent == scale,
                        IsEnabled = enabled
                    };
                    AutomationProperties.SetAutomationId(scaleItem, "Menu.Display.Scale." + scale);
                    scaleItem.Click += (_, _) => ConfigureRemoteDisplay(active.Index, scalePercent: scale);
                    PrepareMenuRow(scaleItem); items.Add(scaleItem);
                }
                if (extraScales.Length > 0)
                {
                    var otherScales = new MenuFlyoutSubItem { Text = L.Text("其他缩放", "Other scaling options"), IsEnabled = enabled };
                    AutomationProperties.SetAutomationId(otherScales, "Menu.Display.OtherScales");
                    controlCenterBranches["display-scales"] = otherScales;
                    PrepareMenuRow(otherScales);
                    foreach (int scale in extraScales)
                    {
                        var scaleItem = new RadioMenuFlyoutItem
                        {
                            Text = active.FormatScaleChoice(scale),
                            GroupName = menuScope + "display-scale",
                            IsChecked = active.ScalePercent == scale,
                            IsEnabled = enabled
                        };
                        AutomationProperties.SetAutomationId(scaleItem, "Menu.Display.Scale." + scale);
                        scaleItem.Click += (_, _) => ConfigureRemoteDisplay(active.Index, scalePercent: scale);
                        PrepareMenuRow(scaleItem); otherScales.Items.Add(scaleItem);
                    }
                    items.Add(otherScales);
                }
            }
        }
    }
    private void RefreshDisplayChrome()
    {
        SizeSessionChromeColumns();
        string caption = displays.Caption;
        displayText.Text = caption;
        if (displayTabs is null) return;
        updatingDisplayTabs = true;
        try
        {
            var removed = displayTabItems.Keys.Where(index => !displays.Displays.Any(d => d.Index == index)).ToArray();
            foreach (int index in removed) { displayTabs.TabItems.Remove(displayTabItems[index].Item); displayTabItems.Remove(index); }
            foreach (var monitor in displays.Displays)
            {
                if (!displayTabItems.TryGetValue(monitor.Index, out var tab))
                {
                    var header = new Grid
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        // Center the content in the titlebar while the tab surface meets the bottom edge.
                        RenderTransform = new TranslateTransform
                        {
                            Y = (SessionChromeLayout.TabViewHeight - SessionChromeLayout.TitleHeight) / 2
                        }
                    };
                    header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    header.ColumnDefinitions.Add(new ColumnDefinition());
                    var iconSlot = new Grid { Width = 15, Height = 15, VerticalAlignment = VerticalAlignment.Center };
                    var icon = Ui.Icon("display", 15);
                    var label = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                        TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
                    var progress = new ProgressRing { Width = 13, Height = 13, IsActive = false, Visibility = Visibility.Collapsed };
                    iconSlot.Children.Add(icon); iconSlot.Children.Add(progress); header.Children.Add(iconSlot);
                    Grid.SetColumn(label, 1); header.Children.Add(label);
                    var item = new TabViewItem
                    {
                        Tag = monitor.Index,
                        Header = header,
                        Height = SessionChromeLayout.TabViewHeight,
                        MinWidth = 40,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        VerticalContentAlignment = VerticalAlignment.Center,
                        IsClosable = false
                    };
                    AutomationProperties.SetAutomationId(item, "Session.Display." + monitor.Index);
                    tab = (item, header, icon, label, progress); displayTabItems.Add(monitor.Index, tab);
                }
                int position = displays.Position(monitor.Index);
                string text = L.Format("屏幕 {0}", "Screen {0}", position) + (monitor.Primary && displays.Displays.Length > 1 ? L.Text(" · 主屏", " · Primary") : "");
                tab.Label.Text = text;
                string description = L.Format("显示器 {0}：{1} · {2} × {3}", "Display {0}: {1} · {2} × {3}", position, monitor.Name, monitor.Width, monitor.Height) + (monitor.Primary ? L.Text(" · 主屏", " · Primary") : "");
                bool pending = displays.Pending == monitor.Index || IsDisplayWarming(monitor.Index) || IsDisplayRestoringQuality(monitor.Index) || (videoSurfaces.HasCandidate || !displayPreparationTask.IsCompleted) && Volatile.Read(ref displaySwitchMeasurement) is { Complete: false } switching && switching.Display == monitor.Index;
                tab.Progress.IsActive = pending; tab.Progress.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
                tab.Icon.Visibility = pending ? Visibility.Collapsed : Visibility.Visible;
                tab.Item.IsEnabled = SessionId != 0;
                string warmStatus = WarmDescription(monitor.Index);
                ToolTipService.SetToolTip(tab.Item, description + (warmStatus.Length > 0 ? " · " + warmStatus : pending ? L.Text(" · 切换中", " · Switching") : ""));
                AutomationProperties.SetName(tab.Item, description + (pending ? L.Text("，切换中", ", switching") : ""));
                int desired = position - 1;
                int old = displayTabs.TabItems.IndexOf(tab.Item);
                if (old != desired) { if (old >= 0) displayTabs.TabItems.RemoveAt(old); displayTabs.TabItems.Insert(desired, tab.Item); }
            }
            int? selected = displays.Pending ?? displays.ActiveMonitor?.Index;
            displayTabs.SelectedItem = selected is int selectedIndex && displayTabItems.TryGetValue(selectedIndex, out var active) ? active.Item : null;
            displayTabs.IsEnabled = SessionId != 0;
            displayTabs.Visibility = displays.Displays.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetHelpText(displayTabs, displays.Displays.Length > 1
                ? caption + L.Text("。使用左右方向键移动焦点，Enter 或空格选择。屏幕较多时使用原生滚动箭头。", ". Use the left and right arrow keys to move focus and Enter or Space to select. Use the scroll buttons to see more screens.")
                : caption);
        }
        finally { updatingDisplayTabs = false; }
        LayoutDisplayTabs();
    }
    private void LayoutDisplayTabs()
    {
        if (displayTabs is null || sessionToolbar is null || displayTabItems.Count == 0) return;
        // Keep a continuous caption drag area even when the tabs need to scroll.
        var toolbar = sessionToolbar;
        double available = toolbar.ActualWidth - toolbar.Padding.Left - toolbar.Padding.Right -
            (sessionIdentity?.ActualWidth ?? 0) - toolbar.ColumnDefinitions[2].Width.Value -
            toolbar.ColumnDefinitions[3].Width.Value - 3 * toolbar.ColumnSpacing - SessionCaptionWidth - SessionChromeLayout.DragWidth;
        double maxWidth = displayTabItems.Count == 1 ? SessionChromeLayout.SingleTabWidth : displayTabItems.Count * 180d + 4;
        double width = Math.Clamp(available, 0, maxWidth);
        displayTabs.Width = width;
        bool iconsOnly = (width - 4) / displayTabItems.Count < SessionChromeLayout.TabLabelMinWidth;
        foreach (var tab in displayTabItems.Values)
        {
            tab.Label.Visibility = iconsOnly ? Visibility.Collapsed : Visibility.Visible;
            tab.Header.ColumnSpacing = iconsOnly ? 0 : 8;
            tab.Header.HorizontalAlignment = iconsOnly ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        }
    }
    private void SelectNextDisplay() { if (displays.Next() is int index) SelectDisplay(index); }
    private void SelectDisplay(int index)
    {
        if (!closed && SessionId != 0 && SelectWarmDisplay(index)) return;
        bool recovering = failedDisplay.HasValue;
        if (closed || SessionId == 0 || !displays.Request(index, recovering)) return;
        failedDisplay = null; displayFailureReason = null;
        Volatile.Read(ref displaySwitchMeasurement)?.End("superseded");
        var measurement = new DisplaySwitchMeasurement(index);
        Volatile.Write(ref displaySwitchMeasurement, measurement);
        SessionInputGeneration.Invalidate(ref inputEpoch); ReleaseInput(); allowInput = false; videoReady = false; displayFrameFence = true;
        SyncCorePresenters();
        measurement.Emit("input-released");
        statsTimer.Interval = TimeSpan.FromMilliseconds(16);
        int version = ++displayRequestVersion; RefreshDisplayChrome(); RefreshStreamOverlay();
        measurement.Emit("chrome-refreshed");
        displayPreparationCancel?.Cancel();
        AbortSurfaceCandidate();
        var preparation = CancellationTokenSource.CreateLinkedTokenSource(inputStop.Token);
        displayPreparationCancel = preparation;
        TrackSurfacePreparation(PrepareAndSendAsync());
        async Task PrepareAndSendAsync()
        {
            DisplayRequestFence.Ticket? sent = null;
            try
            {
                // Observe an earlier command's real result before sending a new
                // one. No protocol nonce is invented and old acknowledgements
                // cannot flush a newly prepared container out of order.
                await displayCommands.WaitAsync(preparation.Token);
                if (closed || version != displayRequestVersion) return;
                await PrepareSurfaceAsync(version, measurement, preparation.Token);
                if (closed || version != displayRequestVersion) return;
                if (displayCommands.CanReuseCurrent && displays.Current == index)
                {
                    // A rapid selection returned to the already confirmed
                    // remote screen. Request a fresh keyframe for the new local
                    // container, without waiting for a duplicate display ACK.
                    displays.Cancel(); measurement.Emit("using-current-confirmed-display");
                    measurement.MetadataReceived(); measurement.UiConfirmed();
                    ActivatePreparedDisplay(measurement);
                }
                else
                {
                    sent = displayCommands.Begin(index);
                    RemoteAction?.Invoke("display:" + index); measurement.Emit("request-submitted");
                }
                _ = WaitForConfirmationAsync(sent);
            }
            catch (OperationCanceledException) { measurement.End("container-preparation-cancelled"); }
            catch (Exception error)
            {
                if (sent is not null) displayCommands.Fail(sent);
                measurement.End("request-failed", error.HResult);
                if (closed || version != displayRequestVersion) return;
                AbortSurfaceCandidate(); statsTimer.Interval = TimeSpan.FromMilliseconds(250); displays.Cancel(); displayFrameFence = true;
                SyncCorePresenters();
                FailDisplaySwitch(index, () => L.Text("切换请求失败", "Switch request failed"));
            }
            finally { if (ReferenceEquals(displayPreparationCancel, preparation)) displayPreparationCancel = null; preparation.Dispose(); }
        }
        async Task WaitForConfirmationAsync(DisplayRequestFence.Ticket? sent)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(8), inputStop.Token);
                if (sent is not null) displayCommands.Fail(sent);
                if (closed || version != displayRequestVersion) return;
                statsTimer.Interval = TimeSpan.FromMilliseconds(250);
                if (measurement.Complete) return;
                bool awaitingConfirmation = displays.Pending.HasValue;
                measurement.End(awaitingConfirmation ? "confirmation-timeout" : "first-frame-timeout");
                AbortSurfaceCandidate();
                FailDisplaySwitch(index, () => awaitingConfirmation ? L.Text("未收到远端确认", "No confirmation from remote device") : L.Text("未收到可呈现的新画面", "No new frame ready to display"));
            }
            catch (OperationCanceledException) { }
        }
    }
    private void ReceiveDisplays(JsonElement value)
    {
        if (failedDisplay.HasValue)
        {
            // Late or duplicate metadata cannot unfreeze input on the retained old surface.
            displays.Read(value); displayCommands.Observe(displays.Current);
            RefreshDisplayChrome(); RefreshStreamOverlay(); return;
        }
        if (ReceiveWarmMetadata(value)) return;
        int? before = displays.Current, requested = displays.Pending; bool pending = requested.HasValue;
        displays.Read(value);
        displayCommands.Observe(displays.Current);
        if (requested is int missing && displays.Position(missing) == 0)
        {
            ++displayRequestVersion; displayPreparationCancel?.Cancel(); displayCommands.Reset(); AbortSurfaceCandidate();
            Volatile.Read(ref displaySwitchMeasurement)?.End("display-removed");
            FailDisplaySwitch(missing, () => L.Text("目标显示器已移除", "Target display was removed")); return;
        }
        // An older command may confirm the newly selected target while its
        // container is still being created. Keep the old picture frozen; the
        // preparation continuation will use this confirmed state and ask for a
        // fresh keyframe AFTER the new container is attached.
        if (!displayPreparationTask.IsCompleted)
        {
            displayFrameFence = true; SyncCorePresenters(); allowInput = false; RefreshDisplayChrome(); return;
        }
        if (Volatile.Read(ref displaySwitchMeasurement) is { } timing && displays.Current == timing.Display && displays.Pending is null) timing.UiConfirmed();
        // A superseded remote confirmation is not permission to flush the old
        // visible container while the latest target is still being prepared.
        if (SessionId != 0 && displays.Pending is null && (before.HasValue && before != displays.Current || pending))
        {
            // The protocol confirms the selected display; local decoder work is
            // flushed before accepting a new keyframe. Input waits for Present.
            try
            {
                if (Volatile.Read(ref displaySwitchMeasurement) is { } activeSwitch) ActivatePreparedDisplay(activeSwitch);
                else { BeginStream((ulong)Interlocked.Read(ref inputRoute)); RemoteAction?.Invoke("keyframe"); }
            }
            catch (Exception error) { Volatile.Read(ref displaySwitchMeasurement)?.End("stream-reset-failed", error.HResult); displayFrameFence = true; SyncCorePresenters(); SetSessionStatus(() => L.Text("显示器画面恢复失败：", "Could not restore the display: ") + error.Message); return; }
        }
        displayFrameFence = displays.Pending.HasValue; SyncCorePresenters(); allowInput = captureInput && SessionId != 0 && displays.Current.HasValue && !displayFrameFence;
        UpdateCursorVisual();
        RefreshDisplayChrome();
    }
    internal void ResetRemoteMetadata()
    {
        ReleaseInput(); remoteCursor.Reset(); ResetPointerMode(); inputLayer.ClearCursorShapes(); touchSupported = false; pointerInside = false;
        peerFeedbackItems.Clear(); RenderPeerFeedback();
        ResetPrivacyMetadata();
        StopWarmVideo(restoreSingle: false);
        warmDisabledForSession = AutomationLease.Active; warmPeerMaxStreams = 1;
        warmFallbackReason = "";
        Volatile.Read(ref displaySwitchMeasurement)?.End("session-reset");
        displayCommands.Reset();
        displayPreparationCancel?.Cancel(); AbortSurfaceCandidate();
        Volatile.Write(ref displaySwitchMeasurement, null); statsTimer.Interval = TimeSpan.FromMilliseconds(250);
        ++displayRequestVersion; failedDisplay = null; displayFailureReason = null; lastVisibleDisplay = null;
        displays.Reset(); preferredLocalDisplay.Clear(); displayFrameFence = false; SyncCorePresenters(); telemetry.Reset(); peerCodecs.Clear(); reportedDeviceName = null;
        linkText.Text = telemetry.Link; encoderTag.Text = ""; UpdateStatisticsDescription(); RefreshDisplayChrome();
    }
    internal void NoteDisplayMetadata(JsonElement value)
    {
        if (Volatile.Read(ref displaySwitchMeasurement) is { } timing && value.TryGetProperty("current", out var current) && current.TryGetInt32(out int index) && timing.Display == index) timing.MetadataReceived();
    }
    internal void NoteDisplayFrameDropped(bool key) => Volatile.Read(ref displaySwitchMeasurement)?.Drop(key);
}
