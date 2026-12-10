using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private static TextBlock ChromeText(string text, bool secondary = false) => new() { Text = text, Style = (Style)Application.Current.Resources[secondary ? "SessionSecondaryTextStyle" : "SessionTextStyle"] };
    private readonly TextBlock remoteName = new() { Text = "正在连接…", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap };
    private string? reportedDeviceName;
    private readonly TextBlock remoteCode = ChromeText("", true);
    private readonly StackPanel metricFields = new() { Orientation = Orientation.Horizontal, Spacing = SessionChromeLayout.MetricGap, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock fpsField = MetricField(SessionChromeLayout.FpsWidth, "— FPS"), rateField = MetricField(SessionChromeLayout.RateWidth, "—Mbps"), rttField = MetricField(SessionChromeLayout.RttWidth, "—ms");
    private static TextBlock MetricField(double width, string initial)
    {
        var field = ChromeText(initial);
        field.Width = width; field.TextAlignment = TextAlignment.Center;
        field.TextWrapping = TextWrapping.NoWrap; field.TextTrimming = TextTrimming.CharacterEllipsis;
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(field, FontNumeralAlignment.Tabular);
        return field;
    }
    private readonly TextBlock encoderTag = ChromeText("", true);
    private readonly TextBlock linkText = ChromeText("协商中");
    private readonly SessionTelemetry telemetry = new();
    private string? connectionSafety;
    private Border? sessionMetrics;
    private readonly ToolTip metricsToolTip = new();
    private readonly TextBlock tipDeviceValue = MetricTooltipValue(), tipCodeValue = MetricTooltipValue(), tipLinkValue = MetricTooltipValue(),
        tipPerfValue = MetricTooltipValue(), tipEncoderValue = MetricTooltipValue(), tipLossValue = MetricTooltipValue();
    private static TextBlock MetricTooltipValue()
    {
        var value = Ui.Text("—", 12);
        value.TextWrapping = TextWrapping.NoWrap;
        value.TextTrimming = TextTrimming.CharacterEllipsis;
        value.MaxWidth = 280;
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(value, FontNumeralAlignment.Tabular);
        return value;
    }
    private readonly TextBlock overlayText = new() { Text = "正在连接远程设备…", FontSize = 15, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 320 };
    private readonly Grid sessionOverlay = new();
    private Grid? sessionToolbar;
    private Grid? sessionCaptionBackground;
    private FrameworkElement? sessionIdentity;
    private bool chromeMenuOpen, isFullScreen;
    private readonly Dictionary<string, MenuFlyoutSubItem> controlCenterBranches = [];
    private Slider? menuVolume;
    private readonly HashSet<MenuFlyoutPresenter> preparedMenuPresenters = [];
    private readonly Style controlMenuPresenterStyle = (Style)Application.Current.Resources["SessionControlMenuPresenterStyle"];
    private Button? controlCenterTrigger;
    private readonly BitmapIcon controlCenterIcon = Ui.Icon("gear", 15);
    private readonly TextBlock controlCenterLabel = ChromeText("控制中心");
    private MenuFlyout? controlCenterFlyout;
    internal void PreviewControlCenter()
    {
        if (!Environment.GetCommandLineArgs().Contains("--ui-preview")) throw new InvalidOperationException("UI fixture only");
        controlCenterFlyout!.ShowAt(controlCenterTrigger!);
    }

    private Grid BuildMetricsHoverCard()
    {
        var grid = new Grid { RowSpacing = 4, ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var rows = new (string Label, TextBlock Value)[]
        {
            ("设备", tipDeviceValue),
            ("连接码", tipCodeValue),
            ("连接方式", tipLinkValue),
            ("性能", tipPerfValue),
            ("编码方式", tipEncoderValue),
            ("丢包影响", tipLossValue)
        };
        for (int i = 0; i < rows.Length; ++i)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = Ui.Text(rows[i].Label, 12, muted: true);
            label.TextWrapping = TextWrapping.NoWrap;
            Grid.SetRow(label, i); grid.Children.Add(label);
            Grid.SetRow(rows[i].Value, i); Grid.SetColumn(rows[i].Value, 1); grid.Children.Add(rows[i].Value);
        }
        return grid;
    }

    private Grid BuildRemoteChrome()
    {
        var chrome = new Grid { Style = (Style)Application.Current.Resources["SessionTitleStripStyle"], Padding = new Thickness(10, 0, 146, 0), ColumnSpacing = 6 };
        chrome.RowDefinitions.Add(new RowDefinition { Height = new GridLength(SessionChromeLayout.TitleHeight) });
        foreach (double width in new[] { SessionChromeLayout.MaxIdentityWidth, -1, SessionChromeLayout.FullMetricsWidth, SessionChromeLayout.FullControlsWidth })
            chrome.ColumnDefinitions.Add(new ColumnDefinition { Width = width < 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(width) });
        var caption = sessionCaptionBackground = new Grid { Background = new SolidColorBrush(Colors.Transparent) };
        Grid.SetColumnSpan(caption, 4); chrome.Children.Add(caption);
        var identityButton = new Button { Style = (Style)Application.Current.Resources["SubtleButtonStyle"], Height = SessionChromeLayout.ControlHeight, MinHeight = SessionChromeLayout.ControlHeight, MinWidth = 0,
            CornerRadius = new CornerRadius(5), Padding = new Thickness(4, 0, 4, 0), HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center };
        sessionIdentity = identityButton;
        var identity = new Grid { ColumnSpacing = 5, IsHitTestVisible = false };
        identity.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); identity.ColumnDefinitions.Add(new ColumnDefinition());
        identity.Children.Add(Ui.Icon("display", 15)); Grid.SetColumn(remoteName, 1); identity.Children.Add(remoteName); identityButton.Content = identity; chrome.Children.Add(identityButton);
        identityButton.SetBinding(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty, new Microsoft.UI.Xaml.Data.Binding { Source = remoteName, Path = new PropertyPath("Text") });
        identityButton.Click += (_, _) => ShowConnectionDetails(identityButton);
        remoteCode.Visibility = linkText.Visibility = Visibility.Collapsed;
        var tabs = BuildDisplayTabs(); Grid.SetColumn(tabs, 1); chrome.Children.Add(tabs);
        metricFields.Children.Add(fpsField); metricFields.Children.Add(rateField); metricFields.Children.Add(rttField);
        var metrics = sessionMetrics = new Border
        {
            Height = SessionChromeLayout.ControlHeight,
            Width = SessionChromeLayout.FullMetricsWidth,
            Padding = new Thickness(SessionChromeLayout.MetricPadding, 0, SessionChromeLayout.MetricPadding, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Colors.Transparent),
            Child = metricFields
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(metrics, "Session.Metrics");
        metricsToolTip.Content = BuildMetricsHoverCard();
        metricsToolTip.Opened += (_, _) => metricsToolTip.RequestedTheme = chrome.ActualTheme;
        ToolTipService.SetToolTip(metrics, metricsToolTip);
        Grid.SetColumn(metrics, 2); chrome.Children.Add(metrics);
        var trigger = controlCenterTrigger = Ui.Button("控制中心");
        var triggerContent = Ui.Row(controlCenterIcon, controlCenterLabel); triggerContent.Spacing = 6;
        trigger.Content = triggerContent;
        trigger.Height = trigger.MinHeight = SessionChromeLayout.ControlHeight; trigger.CornerRadius = new CornerRadius(5);
        trigger.Width = SessionChromeLayout.FullControlsWidth; trigger.MinWidth = SessionChromeLayout.IconButtonWidth;
        trigger.HorizontalContentAlignment = HorizontalAlignment.Center; trigger.VerticalContentAlignment = VerticalAlignment.Center;
        trigger.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(trigger, 3); chrome.Children.Add(trigger);
        var flyout = controlCenterFlyout = new MenuFlyout { MenuFlyoutPresenterStyle = controlMenuPresenterStyle };
        flyout.Opening += (_, _) => { chromeMenuOpen = true; HideNativeViewport(); ReleaseInput(); BuildControlCenter(flyout); };
        flyout.Closed += (_, _) => { chromeMenuOpen = false; ReleaseInput(); if (!disconnectPromptPending && !closed) trigger.Focus(FocusState.Programmatic); UpdateNativeViewport(); };
        // Use AppWindow's native standard 32 DIP caption and explicit passthrough regions.
        // Do not mix this with Window.SetTitleBar's separate XAML region tracker.
        trigger.Flyout = flyout; ExtendsContentIntoTitleBar = true; AppWindow.TitleBar.PreferredHeightOption = Microsoft.UI.Windowing.TitleBarHeightOption.Standard;
        InitializeSessionCaptionInput();
        chrome.LayoutUpdated += (_, _) => UpdateSessionCaptionRegions();
        chrome.ActualThemeChanged += (_, _) => { if (chromeMenuOpen) flyout.Hide(); metricsToolTip.RequestedTheme = chrome.ActualTheme; AppWindow.TitleBar.ButtonForegroundColor = chrome.ActualTheme == ElementTheme.Dark ? Colors.White : Colors.Black; AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent; AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent; AppWindow.TitleBar.ButtonInactiveForegroundColor = chrome.ActualTheme == ElementTheme.Dark ? Colors.LightGray : Colors.DimGray; RefreshDisplayChrome(); };
        chrome.SizeChanged += (_, _) =>
        {
            LayoutSessionChrome();
        };
        UpdateStatisticsDescription();
        var overlay = new StackPanel { Spacing = 18, HorizontalAlignment = HorizontalAlignment.Center }; overlay.Children.Add(Ui.Icon("display", 28)); overlay.Children.Add(overlayText);
        overlay.Children.Add(BuildRetryButtons());
        sessionOverlay.Children.Add(new Border
        {
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(128, 0, 0, 0)),
            IsHitTestVisible = false
        });
        sessionOverlay.Children.Add(new Border
        {
            Style = (Style)Application.Current.Resources["SessionNoticeSurfaceStyle"],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(28),
            MaxWidth = 400,
            Child = overlay
        });
        sessionToolbar = chrome; return chrome;
    }
    private void PrepareMenuRow(MenuFlyoutItemBase item)
    {
        item.Loaded += (_, _) =>
        {
            for (DependencyObject? parent = item; parent is not null; parent = VisualTreeHelper.GetParent(parent))
            {
                if (parent is not MenuFlyoutPresenter presenter || !preparedMenuPresenters.Add(presenter)) continue;
                presenter.RequestedTheme = ((FrameworkElement)Content).ActualTheme;
                // The SDK acrylic brush is transparent without its system backdrop.
                presenter.Style = controlMenuPresenterStyle;
                presenter.SystemBackdrop = null;
                // Bounds only. Width and Height deliberately remain Auto for
                // every native presenter, including second/third level menus.
                presenter.MaxWidth = Math.Max(96, ((FrameworkElement)Content).ActualWidth - 24);
                presenter.MaxHeight = Math.Max(96, ((FrameworkElement)Content).ActualHeight - 64);
                break;
            }
        };
    }
    private void BuildControlCenter(MenuFlyout menu)
    {
        menu.Items.Clear(); controlCenterBranches.Clear(); preparedMenuPresenters.Clear();
        MenuFlyoutItem Action(string label, string iconName, Action action)
        {
            var item = new MenuFlyoutItem { Text = label, Icon = Ui.Icon(iconName) };
            item.Click += (_, _) => action(); PrepareMenuRow(item); return item;
        }
        MenuFlyoutSubItem Branch(string key, string label, string iconName, bool enabled = true)
        {
            var branch = new MenuFlyoutSubItem { Text = label, Icon = Ui.Icon(iconName), IsEnabled = enabled };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(branch, "Menu." + key);
            controlCenterBranches.Add(key, branch); PrepareMenuRow(branch); return branch;
        }
        var display = Branch("displays", displays.MenuTitle, "display", SessionId != 0 && displays.Displays.Length > 0); PopulateDisplayMenu(display.Items);
        menu.Items.Add(display);
        if (displays.Displays.Length > 1) menu.Items.Add(Action("切换下一个屏幕", "arrow-right", SelectNextDisplay));
        menu.Items.Add(new MenuFlyoutSeparator());
        var quality = BuildQualityMenu((key, label, iconName, enabled) => Branch(key, label, iconName, enabled));
        var window = Branch("window", "窗口", "layout-header");
        BuildViewportMenu(window);
        window.Items.Add(Action(isFullScreen ? "退出全屏" : "全屏", isFullScreen ? "chevrons-collapse-from-lines" : "arrows-expand", ToggleSessionFullscreen));
        var audio = Branch("audio", "声音", "volume", SessionId != 0);
        var audioOn = new ToggleMenuFlyoutItem { Text = "播放远端声音", IsChecked = audioEnabled };
        var audioTip = new ToolTip(); audioTip.SetBinding(ContentControl.ContentProperty, new Microsoft.UI.Xaml.Data.Binding { Source = audioStatus, Path = new PropertyPath("Text") }); ToolTipService.SetToolTip(audioOn, audioTip);
        PrepareMenuRow(audioOn); audio.Items.Add(audioOn);
        var volume = Branch("volume", "音量", "volume", audioEnabled);
        menuVolume = new Slider { Minimum = 0, Maximum = 100, Value = playbackVolume, StepFrequency = 1, MinWidth = 160, IsEnabled = audioEnabled };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(menuVolume, "本机播放音量");
        var percent = Ui.Text(playbackVolume.ToString("0") + "%", 11, true); percent.MinWidth = 30; percent.VerticalAlignment = VerticalAlignment.Center; percent.TextAlignment = TextAlignment.Right;
        var volumeRow = new Grid { ColumnSpacing = 8 }; volumeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); volumeRow.ColumnDefinitions.Add(new ColumnDefinition()); volumeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var volumeLabel = Ui.Text("音量", 12); volumeLabel.VerticalAlignment = VerticalAlignment.Center; volumeRow.Children.Add(volumeLabel); Grid.SetColumn(menuVolume, 1); volumeRow.Children.Add(menuVolume); Grid.SetColumn(percent, 2); volumeRow.Children.Add(percent);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(menuVolume, "Menu.Volume.Slider");
        menuVolume.ValueChanged += (_, e) =>
        {
            playbackVolume = e.NewValue;
            percent.Text = e.NewValue.ToString("0") + "%";
            RemoteAction?.Invoke("volume:" + (e.NewValue / 100).ToString(System.Globalization.CultureInfo.InvariantCulture));
            ControlSettingsChanged?.Invoke();
        };
        var volumeItem = new MenuFlyoutControlItem(volumeRow, menuVolume, "本机播放音量"); PrepareMenuRow(volumeItem); volume.Items.Add(volumeItem); audio.Items.Add(volume);
        audioOn.Click += (_, _) =>
        {
            audioEnabled = audioOn.IsChecked;
            volume.IsEnabled = menuVolume.IsEnabled = audioEnabled;
            RemoteAction?.Invoke(audioEnabled ? "audio:on" : "audio:off");
            ControlSettingsChanged?.Invoke();
        };
        audio.Items.Add(new MenuFlyoutSeparator());
        var microphone = new ToggleMenuFlyoutItem { Text = "发送本机麦克风" };
        microphone.SetBinding(ToggleMenuFlyoutItem.IsCheckedProperty, new Microsoft.UI.Xaml.Data.Binding { Source = micToggle, Path = new PropertyPath("IsOn"), Mode = Microsoft.UI.Xaml.Data.BindingMode.TwoWay });
        microphone.SetBinding(Control.IsEnabledProperty, new Microsoft.UI.Xaml.Data.Binding { Source = micToggle, Path = new PropertyPath("IsEnabled"), Mode = Microsoft.UI.Xaml.Data.BindingMode.OneWay });
        var micTip = new ToolTip(); micTip.SetBinding(ContentControl.ContentProperty, new Microsoft.UI.Xaml.Data.Binding { Source = micStatus, Path = new PropertyPath("Text") }); ToolTipService.SetToolTip(microphone, micTip);
        microphone.SetBinding(Microsoft.UI.Xaml.Automation.AutomationProperties.HelpTextProperty, new Microsoft.UI.Xaml.Data.Binding { Source = micStatus, Path = new PropertyPath("Text") });
        PrepareMenuRow(microphone); audio.Items.Add(microphone);
        var session = Branch("session", "会话", "plug-connection");
        session.Items.Add(Action("返回控制台", "house", () => RemoteAction?.Invoke("console")));
        session.Items.Add(Action("释放键鼠", "keyboard", () => ReleaseInput()));
        session.Items.Add(Action("重新连接", "arrows-rotate-right", () => RemoteAction?.Invoke("reconnect")));
        foreach (var branch in new[] { quality, window, audio, session }) menu.Items.Add(branch);
        BuildSessionUtilityMenus(menu);
        BuildPrivacyMenu(menu);
        BuildPointerMenu(menu);
        menu.Items.Add(new MenuFlyoutSeparator());
        var disconnect = Action("断开连接", "link-slash", RequestDisconnect); disconnect.Foreground = Ui.Brush("C84040"); menu.Items.Add(disconnect);
        AlignSubmenuMarkers(menu.Items);
    }

    private static void AlignSubmenuMarkers(IList<MenuFlyoutItemBase> items)
    {
        foreach (var branch in items.OfType<MenuFlyoutSubItem>())
        {
            var children = branch.Items;
            var choices = children.OfType<MenuFlyoutItem>().Where(child => child is ToggleMenuFlyoutItem or RadioMenuFlyoutItem).ToArray();
            bool hasCommandIcon = children.Any(child => child is MenuFlyoutSubItem { Icon: not null }
                || (child is MenuFlyoutItem { Icon: not null } && child is not ToggleMenuFlyoutItem and not RadioMenuFlyoutItem));
            if (choices.Length > 0 && hasCommandIcon && choices.All(choice => choice.Icon is null))
            {
                // These siblings use either a check or an icon, never both on one row.
                // Toggle/radio templates already allocate 28 DIPs for their check glyph.
                foreach (var child in children)
                {
                    if (child is MenuFlyoutSeparator or MenuFlyoutControlItem) continue;
                    child.Resources["MenuFlyoutItemPlaceholderThemeThickness"] = new Thickness(0);
                    child.Resources["MenuFlyoutItemDoublePlaceholderThemeThickness"] = new Thickness(28, 0, 0, 0);
                }
            }
            AlignSubmenuMarkers(children);
        }
    }
    private bool audioEnabled = true;
    private double playbackVolume = 100;
    internal event Action? ControlSettingsChanged;
    internal ControlCenterSettings ControlSettings => new(audioEnabled, (int)Math.Round(playbackVolume),
        viewportFit, viewportZoom, mouseMode, clipboardEnabled, showCursorInFrame);
    internal void RestoreControlSettings(ControlCenterSettings value)
    {
        audioEnabled = value.Audio; playbackVolume = value.Volume;
        clipboardEnabled = value.ClipboardSync;
        viewportFit = value.Fit; viewportZoom = value.Fit ? 1 : value.Zoom;
        mouseMode = value.Mouse; ResetPointerMode();
        showCursorInFrame = value.ShowCursorInFrame;
        UpdateCursorVisual();
        ApplyVideoViewport();
    }
    private void ToggleSessionFullscreen()
    {
        ReleaseInput(); isFullScreen = !isFullScreen; AppWindow.SetPresenter(isFullScreen ? Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen : Microsoft.UI.Windowing.AppWindowPresenterKind.Default);
        LayoutSessionChrome();
        UpdateNativeViewport();
    }
    internal void SetIdentity(string code, string? safety)
    {
        connectionSafety = safety;
        remoteCode.Text = code.Length == 6 ? code[..3] + " " + code[3..] : code;
        ToolTipService.SetToolTip(remoteCode, safety is null ? "控制码" : "安全码 " + safety + " · 请与被控端核对，此码不是控制码或配对码。");
        UpdateStatisticsDescription();
    }
    internal void MediaStatus(JsonElement value)
    {
        string? type = value.GetProperty("type").GetString();
        if (type == "hello") ReadWarmCapabilities(value);
        if (type == "hello") ReadSessionCapabilities(value);
        if (type == "privacy") ReadPrivacyStatus(value);
        if (type == "notice" && value.TryGetProperty("notice", out var notice)) ReadPeerFeedback(notice);
        if (type == "offeredFileActivity") ReadFileActivity(value);
        if (type == "closed") FileSessionClosed();
        if (type == "fileError") { fileStatus = "文件传输失败：" + (value.TryGetProperty("name", out var name) ? name.GetString() : "所选文件") + "（" + (value.TryGetProperty("error", out var error) ? error.ToString() : "未知错误") + "）"; ShowLocalNotice(fileStatus); }
        if (type == "hello" && value.TryGetProperty("codecs", out var codecs)) { peerCodecs.Clear(); foreach (var codec in codecs.EnumerateArray()) peerCodecs.Add(CodecPolicy.Canonical(codec.GetString())); FitRequestedCodec(); }
        if (type is "hello" or "displays") ReceiveDisplays(value);
        if (type == "stats")
        {
            telemetry.ReadStats(WarmStats(value)); linkText.Text = telemetry.Link; UpdateStatisticsDescription();
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(linkText, "媒体连接方式：" + telemetry.Link);
            ToolTipService.SetToolTip(linkText, telemetry.Direct == true ? "媒体通过设备间直连传输" : telemetry.Direct == false ? "媒体通过中继服务器传输" : "等待实际媒体链路状态");
        }
        else if (type == "encoder" && !ReadWarmEncoder(value) && (!value.TryGetProperty("stream", out var stream) || stream.GetUInt32() == 0))
        {
            telemetry.ReadEncoder(value); encoderTag.Text = telemetry.Encoder; ToolTipService.SetToolTip(encoderTag, telemetry.EncoderName);
            UpdateStatisticsDescription();
        }
    }
    private void LayoutSessionChrome() => RefreshDisplayChrome();
    private void SizeSessionChromeColumns()
    {
        if (sessionToolbar is null) return;
        double width = sessionToolbar.ActualWidth;
        var shownPanel = videoSurfaces.Displayed.Panel;
        double scale = shownPanel.CompositionScaleX > 0 ? shownPanel.CompositionScaleX : 1;
        double reserved = isFullScreen ? 0 : AppWindow.TitleBar.RightInset / scale;
        sessionToolbar.Padding = new Thickness(10, 0, 8 + reserved, 0);
        var layout = SessionChromeLayout.Measure(width, sessionToolbar.Padding.Left + sessionToolbar.Padding.Right, sessionToolbar.ColumnSpacing, displays.Displays.Length);
        encoderTag.Visibility = remoteCode.Visibility = linkText.Visibility = Visibility.Collapsed;
        fpsField.Visibility = layout.MetricTier == SessionMetricTier.Full ? Visibility.Visible : Visibility.Collapsed;
        rateField.Visibility = layout.MetricTier >= SessionMetricTier.RateAndRtt ? Visibility.Visible : Visibility.Collapsed;
        rttField.Visibility = layout.MetricTier >= SessionMetricTier.RttOnly ? Visibility.Visible : Visibility.Collapsed;
        metricFields.Visibility = layout.MetricTier == SessionMetricTier.None ? Visibility.Collapsed : Visibility.Visible;
        sessionToolbar.ColumnDefinitions[0].Width = new GridLength(layout.IdentityWidth);
        sessionToolbar.ColumnDefinitions[2].Width = new GridLength(layout.MetricsWidth);
        sessionToolbar.ColumnDefinitions[3].Width = new GridLength(layout.ControlsWidth);
        if (sessionMetrics is not null)
        {
            sessionMetrics.Visibility = layout.MetricTier == SessionMetricTier.None ? Visibility.Collapsed : Visibility.Visible;
            sessionMetrics.Width = layout.MetricsWidth;
        }
        if (controlCenterTrigger is not null)
        {
            controlCenterLabel.Visibility = layout.CompactControls ? Visibility.Collapsed : Visibility.Visible;
            controlCenterTrigger.Padding = layout.CompactControls ? new Thickness(0) : new Thickness(8, 0, 8, 0);
            controlCenterTrigger.Width = layout.ControlsWidth;
        }
    }
    private void UpdateStatisticsDescription()
    {
        fpsField.Text = telemetry.HeaderFps;
        rateField.Text = telemetry.HeaderRate;
        rttField.Text = telemetry.HeaderRtt;
        tipDeviceValue.Text = SessionTelemetry.FormatDeviceSummary(remoteName.Text, reportedDeviceName);
        tipCodeValue.Text = string.IsNullOrWhiteSpace(remoteCode.Text) ? "—" : remoteCode.Text;
        tipLinkValue.Text = telemetry.Link;
        tipPerfValue.Text = telemetry.HoverStatistics;
        tipEncoderValue.Text = telemetry.Encoder;
        tipLossValue.Text = telemetry.LossSummary;
        if (sessionMetrics is null) return;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(sessionMetrics, telemetry.FormatHoverSummary(remoteName.Text, reportedDeviceName, remoteCode.Text));
    }
    private void ShowConnectionDetails(Control target)
    {
        ReleaseInput();
        var host = (FrameworkElement)Content;
        var frame = BuildConnectionDetailsPanel();
        void FitPanel() => FitConnectionDetailsPanel(frame, host.ActualWidth, host.ActualHeight);
        void OnHostSizeChanged(object sender, SizeChangedEventArgs args) => FitPanel();
        var flyout = new Flyout
        {
            Content = frame,
            FlyoutPresenterStyle = (Style)Application.Current.Resources["SessionDetailsPresenterStyle"]
        };
        flyout.Opening += (_, _) =>
        {
            chromeMenuOpen = true;
            HideNativeViewport();
            ReleaseInput();
            FitPanel();
            host.SizeChanged += OnHostSizeChanged;
        };
        flyout.Closed += (_, _) =>
        {
            host.SizeChanged -= OnHostSizeChanged;
            chromeMenuOpen = false;
            ReleaseInput();
            if (!disconnectPromptPending && !closed) target.Focus(FocusState.Programmatic);
        };
        flyout.ShowAt(target);
    }
    private Border BuildConnectionDetailsPanel()
    {
        var scroll = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            ZoomMode = ZoomMode.Disabled, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = BuildConnectionDetailsContent()
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(scroll, "连接详情");
        return new Border
        {
            Style = (Style)Application.Current.Resources["AirhandStreamNoticeStyle"],
            CornerRadius = new CornerRadius(8), Padding = new Thickness(16, 12, 16, 12), Child = scroll
        };
    }
    private static void FitConnectionDetailsPanel(Border frame, double windowWidth, double windowHeight)
    {
        frame.Width = Math.Clamp(windowWidth - 24, 1, 560);
        frame.MaxHeight = Math.Max(1, windowHeight - 72);
    }
    private StackPanel BuildConnectionDetailsContent()
    {
        var body = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Stretch };
        var readiness = Ui.Text(StreamReadinessDescription(), 14);
        var timer = DispatcherQueue.CreateTimer(); timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) => readiness.Text = StreamReadinessDescription();
        readiness.Loaded += (_, _) => timer.Start(); readiness.Unloaded += (_, _) => timer.Stop();
        body.Children.Add(readiness);
        body.Children.Add(Ui.Text(remoteName.Text, 14));
        if (!string.IsNullOrWhiteSpace(reportedDeviceName) && !string.Equals(remoteName.Text.Trim(), reportedDeviceName.Trim(), StringComparison.Ordinal))
            body.Children.Add(Ui.Text("原设备名：" + reportedDeviceName.Trim(), 12, true));
        body.Children.Add(Ui.Text("控制码：" + remoteCode.Text, 13));
        body.Children.Add(Ui.Text("连接与画面", 16)); body.Children.Add(Ui.Text("连接方式：" + telemetry.Link, 14));
        body.Children.Add(Ui.Text("性能：" + telemetry.Statistics, 13));
        body.Children.Add(Ui.Text("丢包影响：" + telemetry.LossSummary, 13));
        body.Children.Add(Ui.Text("画面尺寸：" + telemetry.Resolution, 13));
        body.Children.Add(Ui.Text("实际编码：" + telemetry.Encoder, 13));
        body.Children.Add(Ui.Text("请求编码：" + CodecPolicy.Label(requestedQuality.Codec), 13));
        body.Children.Add(Ui.Text("本机可解码：" + string.Join("、", CodecPolicy.Priority.Where(localCodecs.Contains).Select(CodecPolicy.Label)), 12, true));
        body.Children.Add(Ui.Text("对端可编码：" + (peerCodecs.Count == 0 ? "待报告" : string.Join("、", CodecPolicy.Priority.Where(peerCodecs.Contains).Select(CodecPolicy.Label))), 12, true));
        if (telemetry.EncoderName.Length > 0) body.Children.Add(Ui.Text(telemetry.EncoderName, 12, true));
        body.Children.Add(Ui.Text("显示器：" + displays.Caption, 13));
        body.Children.Add(Ui.Text("触控：" + TouchCapabilityCaption + "；暂不支持笔压、倾角和橡皮擦。", 12, true));
        body.Children.Add(Ui.Text("多屏切换：" + WarmModeDescription, 12, true));
        if (privacyStatus is { } privacy) { body.Children.Add(Ui.Text("防窥模式：" + privacy.Caption, 14)); body.Children.Add(Ui.Text(privacy.Describe(peerPlatform == "mac"), 13)); }
        if (connectionSafety is not null) body.Children.Add(Ui.Text("连接安全码：" + connectionSafety + "。可与被控端核对，此码不是配对码。", 12, true));
        if (Volatile.Read(ref displaySwitchMeasurement) is { } timing)
        {
            body.Children.Add(Ui.Text("最近一次切屏耗时", 14)); body.Children.Add(Ui.Text(timing.Describe(), 12, true));
        }
        return body;
    }
}
