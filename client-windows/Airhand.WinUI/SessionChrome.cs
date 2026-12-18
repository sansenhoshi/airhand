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
    private readonly TextBlock remoteName = new() { Text = L.Text("正在连接…", "Connecting…"), FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap };
    private string? reportedDeviceName;
    private bool hasReportedDeviceName;
    private readonly TextBlock remoteCode = ChromeText("", true);
    private readonly StackPanel metricFields = new() { Orientation = Orientation.Horizontal, Spacing = SessionChromeLayout.MetricGap, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock fpsField = MetricField(SessionChromeLayout.FpsWidth, "— FPS"), rateField = MetricField(SessionChromeLayout.RateWidth, "—Mbps"), rttField = MetricField(SessionChromeLayout.RttWidth, "—ms");
    private static TextBlock MetricField(double width, string initial)
    {
        var field = ChromeText(initial, secondary: true);
        field.Width = width; field.TextAlignment = TextAlignment.Center;
        field.TextWrapping = TextWrapping.NoWrap; field.TextTrimming = TextTrimming.CharacterEllipsis;
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(field, FontNumeralAlignment.Tabular);
        return field;
    }
    private readonly TextBlock encoderTag = ChromeText("", true);
    private readonly TextBlock linkText = ChromeText(L.Text("协商中", "Negotiating"));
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
    private readonly TextBlock overlayText = new() { Text = L.Text("正在连接远程设备…", "Connecting to the remote device…"), FontSize = 15, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 320 };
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
    private FullscreenControl? fullscreenControl;
    private Button? ActiveControlCenterButton => isFullScreen ? fullscreenControl : controlCenterTrigger;
    private readonly BitmapIcon controlCenterIcon = Ui.Icon("wrench", 15);
    private readonly TextBlock controlCenterLabel = ChromeText(L.Text("控制中心", "Control Center"));
    private MenuFlyout? controlCenterFlyout;
    private Action? refreshOpenDetails;
    private static double FullControlCenterWidth => L.IsChinese ? SessionChromeLayout.FullControlsWidth : SessionChromeLayout.FullControlsWidthEnglish;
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
        var values = new[] { tipDeviceValue, tipCodeValue, tipLinkValue, tipPerfValue, tipEncoderValue, tipLossValue };
        var labels = MetricLabels();
        for (int i = 0; i < values.Length; ++i)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = Ui.Text(labels[i], 12, muted: true);
            label.TextWrapping = TextWrapping.NoWrap;
            Grid.SetRow(label, i); grid.Children.Add(label);
            Grid.SetRow(values[i], i); Grid.SetColumn(values[i], 1); grid.Children.Add(values[i]);
        }
        return grid;
    }

    private static string[] MetricLabels() =>
    [
        L.Text("设备", "Device"),
        L.Text("连接码", "Access code"),
        L.Text("连接方式", "Connection"),
        L.Text("性能", "Performance"),
        L.Text("编码方式", "Encoding"),
        L.Text("丢包影响", "Packet loss")
    ];

    private void RefreshSessionChromeLanguage()
    {
        if (!hasReportedDeviceName) remoteName.Text = L.Text("正在连接…", "Connecting…");
        controlCenterLabel.Text = L.Text("控制中心", "Control Center");
        if (controlCenterTrigger is not null)
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(controlCenterTrigger, controlCenterLabel.Text);
            ToolTipService.SetToolTip(controlCenterTrigger, controlCenterLabel.Text);
        }
        fullscreenControl?.RefreshLanguage();
        if (sessionIdentity is not null && hasReportedDeviceName)
            ToolTipService.SetToolTip(sessionIdentity, SessionTelemetry.FormatDeviceSummary(remoteName.Text, reportedDeviceName));
        if (metricsToolTip.Content is Grid card)
        {
            var labels = MetricLabels();
            foreach (var label in card.Children.OfType<TextBlock>().Where(label => Grid.GetColumn(label) == 0))
                label.Text = labels[Grid.GetRow(label)];
        }
        RefreshIdentityTooltip();
        RefreshTransportTooltip();
        encoderTag.Text = telemetry.Encoder;
        if (chromeMenuOpen && controlCenterFlyout is { IsOpen: true } menu) menu.Hide();
        RefreshDisplayChrome();
        UpdateStatisticsDescription();
    }

    private Grid BuildRemoteChrome()
    {
        var caption = sessionCaptionBackground = new Grid
        {
            Style = (Style)Application.Current.Resources["SessionTitleStripStyle"],
            Height = SessionChromeLayout.TitleHeight
        };
        var chrome = new Grid { Padding = new Thickness(10, 0, 0, 0), ColumnSpacing = 6 };
        caption.Children.Add(chrome);
        chrome.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foreach (double width in new[] { -1, SessionChromeLayout.FullMetricsWidth, FullControlCenterWidth })
            chrome.ColumnDefinitions.Add(new ColumnDefinition { Width = width < 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(width) });
        chrome.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3 * SessionChromeLayout.CaptionButtonWidth) });
        var identityButton = new Button { Style = (Style)Application.Current.Resources["SubtleButtonStyle"], Height = SessionChromeLayout.ControlHeight, MinHeight = SessionChromeLayout.ControlHeight, MinWidth = 0,
            CornerRadius = new CornerRadius(5), Padding = new Thickness(4, 0, 4, 0), MaxWidth = SessionChromeLayout.MaxIdentityWidth,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        sessionIdentity = identityButton;
        identityButton.SizeChanged += (_, _) => LayoutDisplayTabs();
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
        var trigger = controlCenterTrigger = Ui.Button(L.Text("控制中心", "Control Center"));
        var triggerContent = Ui.Row(controlCenterIcon, controlCenterLabel); triggerContent.Spacing = 6;
        trigger.Content = triggerContent;
        trigger.Height = trigger.MinHeight = SessionChromeLayout.ControlHeight; trigger.CornerRadius = new CornerRadius(5);
        trigger.Width = FullControlCenterWidth; trigger.MinWidth = SessionChromeLayout.IconButtonWidth;
        trigger.HorizontalContentAlignment = HorizontalAlignment.Center; trigger.VerticalContentAlignment = VerticalAlignment.Center;
        trigger.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(trigger, 3); chrome.Children.Add(trigger);
        var flyout = controlCenterFlyout = new MenuFlyout { MenuFlyoutPresenterStyle = controlMenuPresenterStyle };
        flyout.Opening += (_, _) => { chromeMenuOpen = true; HideNativeViewport(); ReleaseInput(); BuildControlCenter(flyout); };
        flyout.Closed += (_, _) =>
        {
            chromeMenuOpen = false;
            ReleaseInput();
            if (!disconnectPromptPending && !closed && activeWindow) ActiveControlCenterButton?.Focus(FocusState.Programmatic);
            UpdateNativeViewport();
        };
        trigger.Flyout = flyout;
        // Anchor the window buttons directly to the outer edge, independent of the tab and metric columns.
        caption.Children.Add(BuildSessionCaptionButtons());
        ConfigureSessionWindowFrame();
        InitializeSessionCaptionInput();
        chrome.LayoutUpdated += (_, _) => UpdateSessionCaptionRegions();
        chrome.ActualThemeChanged += (_, _) => { if (chromeMenuOpen) flyout.Hide(); metricsToolTip.RequestedTheme = chrome.ActualTheme; RefreshDisplayChrome(); };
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
        sessionToolbar = chrome; return caption;
    }
    private void SetFullscreenChrome(bool enabled)
    {
        if (enabled) UpdateSessionCaptionRegions();
        if (sessionCaptionBackground is not null) sessionCaptionBackground.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        fullscreenControl?.ShowControl(enabled);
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
        if (displays.Displays.Length > 1) menu.Items.Add(Action(L.Text("切换下一个屏幕", "Switch to next screen"), "arrow-right", SelectNextDisplay));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Action(isFullScreen ? L.Text("退出全屏", "Exit full screen") : L.Text("全屏", "Full screen"),
            isFullScreen ? "chevrons-collapse-from-lines" : "square-dashed", ToggleSessionFullscreen));
        menu.Items.Add(new MenuFlyoutSeparator());
        var quality = BuildQualityMenu((key, label, iconName, enabled) => Branch(key, label, iconName, enabled));
        var window = Branch("window", L.Text("窗口", "Window"), "layout-header");
        BuildViewportMenu(window);
        var audio = Branch("audio", L.Text("声音", "Audio"), "volume", SessionId != 0);
        var audioOn = new ToggleMenuFlyoutItem { Text = L.Text("播放远端声音", "Play remote audio"), IsChecked = audioEnabled };
        var audioTip = new ToolTip(); audioTip.SetBinding(ContentControl.ContentProperty, new Microsoft.UI.Xaml.Data.Binding { Source = audioStatus, Path = new PropertyPath("Text") }); ToolTipService.SetToolTip(audioOn, audioTip);
        PrepareMenuRow(audioOn); audio.Items.Add(audioOn);
        var volume = Branch("volume", L.Text("音量", "Volume"), "volume", audioEnabled);
        menuVolume = new Slider { Minimum = 0, Maximum = 100, Value = playbackVolume, StepFrequency = 1, MinWidth = 160, IsEnabled = audioEnabled };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(menuVolume, L.Text("本机播放音量", "Local playback volume"));
        var percent = Ui.Text(playbackVolume.ToString("0") + "%", 11, true); percent.MinWidth = 30; percent.VerticalAlignment = VerticalAlignment.Center; percent.TextAlignment = TextAlignment.Right;
        var volumeRow = new Grid { ColumnSpacing = 8 }; volumeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); volumeRow.ColumnDefinitions.Add(new ColumnDefinition()); volumeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var volumeLabel = Ui.Text(L.Text("音量", "Volume"), 12); volumeLabel.VerticalAlignment = VerticalAlignment.Center; volumeRow.Children.Add(volumeLabel); Grid.SetColumn(menuVolume, 1); volumeRow.Children.Add(menuVolume); Grid.SetColumn(percent, 2); volumeRow.Children.Add(percent);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(menuVolume, "Menu.Volume.Slider");
        menuVolume.ValueChanged += (_, e) =>
        {
            playbackVolume = e.NewValue;
            percent.Text = e.NewValue.ToString("0") + "%";
            RemoteAction?.Invoke("volume:" + (e.NewValue / 100).ToString(System.Globalization.CultureInfo.InvariantCulture));
            ControlSettingsChanged?.Invoke();
        };
        var volumeItem = new MenuFlyoutControlItem(volumeRow, menuVolume, L.Text("本机播放音量", "Local playback volume")); PrepareMenuRow(volumeItem); volume.Items.Add(volumeItem); audio.Items.Add(volume);
        audioOn.Click += (_, _) =>
        {
            audioEnabled = audioOn.IsChecked;
            volume.IsEnabled = menuVolume.IsEnabled = audioEnabled;
            RemoteAction?.Invoke(audioEnabled ? "audio:on" : "audio:off");
            ControlSettingsChanged?.Invoke();
        };
        audio.Items.Add(new MenuFlyoutSeparator());
        var microphone = new ToggleMenuFlyoutItem { Text = L.Text("发送本机麦克风", "Forward local microphone") };
        microphone.SetBinding(ToggleMenuFlyoutItem.IsCheckedProperty, new Microsoft.UI.Xaml.Data.Binding { Source = micToggle, Path = new PropertyPath("IsOn"), Mode = Microsoft.UI.Xaml.Data.BindingMode.TwoWay });
        microphone.SetBinding(Control.IsEnabledProperty, new Microsoft.UI.Xaml.Data.Binding { Source = micToggle, Path = new PropertyPath("IsEnabled"), Mode = Microsoft.UI.Xaml.Data.BindingMode.OneWay });
        var micTip = new ToolTip(); micTip.SetBinding(ContentControl.ContentProperty, new Microsoft.UI.Xaml.Data.Binding { Source = micStatus, Path = new PropertyPath("Text") }); ToolTipService.SetToolTip(microphone, micTip);
        microphone.SetBinding(Microsoft.UI.Xaml.Automation.AutomationProperties.HelpTextProperty, new Microsoft.UI.Xaml.Data.Binding { Source = micStatus, Path = new PropertyPath("Text") });
        PrepareMenuRow(microphone); audio.Items.Add(microphone);
        var session = Branch("session", L.Text("会话", "Session"), "plug-connection");
        session.Items.Add(Action(L.Text("返回控制台", "Back to console"), "house", () => RemoteAction?.Invoke("console")));
        session.Items.Add(Action(L.Text("释放键鼠", "Release keyboard and mouse"), "keyboard", () => ReleaseInput()));
        session.Items.Add(Action(L.Text("重新连接", "Reconnect"), "arrows-rotate-right", () => RemoteAction?.Invoke("reconnect")));
        foreach (var branch in new[] { quality, window, audio, session }) menu.Items.Add(branch);
        BuildSessionUtilityMenus(menu);
        BuildPrivacyMenu(menu);
        BuildPointerMenu(menu);
        menu.Items.Add(new MenuFlyoutSeparator());
        var disconnect = Action(L.Text("断开连接", "Disconnect"), "link-slash", RequestDisconnect); disconnect.Foreground = Ui.Brush("C84040"); menu.Items.Add(disconnect);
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
        ReleaseInput();
        bool enteringFullscreen = !isFullScreen;
        isFullScreen = enteringFullscreen;
        if (enteringFullscreen)
        {
            windowSizeMemory?.BeginTemporaryFullscreen();
            AppWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen);
        }
        else if (windowSizeMemory is not null) windowSizeMemory.EndTemporaryFullscreen();
        else AppWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.Default);
        SetFullscreenChrome(isFullScreen);
        LayoutSessionChrome();
        UpdateNativeViewport();
    }
    internal void SetIdentity(string code, string? safety)
    {
        connectionSafety = safety;
        remoteCode.Text = code.Length == 6 ? code[..3] + " " + code[3..] : code;
        RefreshIdentityTooltip();
        UpdateStatisticsDescription();
    }
    private void RefreshIdentityTooltip()
    {
        ToolTipService.SetToolTip(remoteCode, connectionSafety is null ? L.Text("控制码", "Access code") : L.Text("安全码 ", "Safety code ") + connectionSafety + L.Text(" · 请与被控端核对，此码不是控制码或配对码。", " · Verify with the remote user. The safety code is separate from access and pairing codes."));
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
        if (type == "fileError")
        {
            string? name = value.TryGetProperty("name", out var offered) ? offered.GetString() : null;
            string? error = value.TryGetProperty("error", out var reason) ? reason.ToString() : null;
            fileStatus = () => L.Format("文件传输失败：{0}（{1}）", "File transfer failed: {0} ({1})",
                name ?? L.Text("所选文件", "Selected file"), error ?? L.Text("未知错误", "Unknown error"));
            ShowLocalNotice(fileStatus());
        }
        if (type == "hello" && value.TryGetProperty("codecs", out var codecs)) { peerCodecs.Clear(); foreach (var codec in codecs.EnumerateArray()) peerCodecs.Add(CodecPolicy.Canonical(codec.GetString())); FitRequestedCodec(); }
        if (type is "hello" or "displays") ReceiveDisplays(value);
        if (type == "stats")
        {
            telemetry.ReadStats(WarmStats(value));
            RefreshTransportTooltip();
            UpdateStatisticsDescription();
        }
        else if (type == "encoder" && !ReadWarmEncoder(value) && (!value.TryGetProperty("stream", out var stream) || stream.GetUInt32() == 0))
        {
            telemetry.ReadEncoder(value); encoderTag.Text = telemetry.Encoder; ToolTipService.SetToolTip(encoderTag, telemetry.EncoderName);
            UpdateStatisticsDescription();
        }
    }
    private void RefreshTransportTooltip()
    {
        linkText.Text = telemetry.Link;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(linkText, L.Text("媒体连接方式：", "Media transport: ") + telemetry.Link);
        ToolTipService.SetToolTip(linkText, telemetry.Direct switch
        {
            true => L.Text("媒体通过设备间直连传输", "Media travels directly between devices"),
            false => L.Text("媒体通过中继服务器传输", "Media travels through a relay server"),
            _ => L.Text("等待实际媒体链路状态", "Waiting for media transport status")
        });
    }
    private void LayoutSessionChrome() => RefreshDisplayChrome();
    private void SizeSessionChromeColumns()
    {
        if (sessionToolbar is null) return;
        double width = sessionToolbar.ActualWidth;
        var layout = SessionChromeLayout.Measure(width, sessionToolbar.Padding.Left + sessionToolbar.Padding.Right + SessionCaptionWidth,
            sessionToolbar.ColumnSpacing, displays.Displays.Length, FullControlCenterWidth);
        encoderTag.Visibility = remoteCode.Visibility = linkText.Visibility = Visibility.Collapsed;
        fpsField.Visibility = layout.MetricTier == SessionMetricTier.Full ? Visibility.Visible : Visibility.Collapsed;
        rateField.Visibility = layout.MetricTier >= SessionMetricTier.RateAndRtt ? Visibility.Visible : Visibility.Collapsed;
        rttField.Visibility = layout.MetricTier >= SessionMetricTier.RttOnly ? Visibility.Visible : Visibility.Collapsed;
        metricFields.Visibility = layout.MetricTier == SessionMetricTier.None ? Visibility.Collapsed : Visibility.Visible;
        if (sessionIdentity is not null) sessionIdentity.MaxWidth = layout.IdentityWidth;
        sessionToolbar.ColumnDefinitions[2].Width = new GridLength(layout.MetricsWidth);
        sessionToolbar.ColumnDefinitions[3].Width = new GridLength(layout.ControlsWidth);
        sessionToolbar.ColumnDefinitions[4].Width = new GridLength(isFullScreen ? 0 : 3 * SessionChromeLayout.CaptionButtonWidth);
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
        refreshOpenDetails?.Invoke();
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
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(scroll, L.Text("连接详情", "Connection details"));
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
        var diagnostics = new StackPanel { Spacing = 6 };
        var expander = new Expander { Content = diagnostics, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var rows = new List<(TextBlock Row, Func<string?> Value)>();
        void AddRow(StackPanel section, Func<string?> value, double size = 13)
        {
            var row = Ui.Text("", size);
            section.Children.Add(row);
            rows.Add((row, value));
        }

        AddRow(body, () => SessionTelemetry.FormatDeviceSummary(remoteName.Text, reportedDeviceName), 16);
        AddRow(body, () => string.IsNullOrWhiteSpace(remoteCode.Text) ? null : L.Text("控制码：", "Access code: ") + remoteCode.Text);
        AddRow(body, ConnectionDetailsStatus);
        AddRow(body, () => L.Text("连接方式：", "Connection: ") + telemetry.Link);
        AddRow(body, () => L.Format("性能：{0} · 丢包影响 {1}", "Performance: {0} · Packet loss {1}", telemetry.HoverStatistics, telemetry.LossSummary));
        AddRow(body, () => L.Format("画面：{0} · {1}", "Video: {0} · {1}", telemetry.Resolution, telemetry.Encoder));
        AddRow(body, () => privacyStatus is { } privacy ? L.Text("防窥模式：", "Privacy mode: ") + privacy.Caption : null);
        AddRow(body, () => string.IsNullOrWhiteSpace(connectionSafety) ? null : L.Text("连接安全码：", "Connection safety code: ") + connectionSafety);
        body.Children.Add(expander);

        string CodecList(IEnumerable<string> codecs) => string.Join(L.Text("、", ", "), CodecPolicy.Priority.Where(codecs.Contains).Select(CodecPolicy.Label));
        AddRow(diagnostics, () => telemetry.Statistics);
        AddRow(diagnostics, StreamTimingDescription);
        AddRow(diagnostics, () => L.Text("请求编码：", "Requested codec: ") + CodecPolicy.Label(requestedQuality.Codec));
        AddRow(diagnostics, () => L.Text("本机可解码：", "Local decoders: ") + CodecList(localCodecs));
        AddRow(diagnostics, () => L.Text("对端可编码：", "Remote encoders: ") + (peerCodecs.Count == 0 ? L.Text("待报告", "Awaiting report") : CodecList(peerCodecs)));
        AddRow(diagnostics, () => telemetry.EncoderName);
        AddRow(diagnostics, () => displays.Caption);
        AddRow(diagnostics, () => L.Text("触控：", "Touch: ") + TouchCapabilityCaption + L.Text("。暂不支持笔压、倾角和橡皮擦。", ". Pen pressure, tilt, and eraser are currently unsupported."));
        AddRow(diagnostics, () => displays.Displays.Length > 1 ? L.Text("多屏切换：", "Display switching: ") + WarmModeDescription : null);
        AddRow(diagnostics, () => privacyStatus?.Describe(peerPlatform == "mac"));
        AddRow(diagnostics, () => Volatile.Read(ref displaySwitchMeasurement) is { } timing
            ? L.Text("最近一次切屏耗时\n", "Most recent display switch\n") + timing.Describe() : null);

        void Refresh()
        {
            expander.Header = L.Text("诊断详情", "Diagnostics");
            foreach (var (row, value) in rows)
            {
                string current = value() ?? "";
                if (row.Text != current) row.Text = current;
                row.Visibility = current.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
        }
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) => Refresh();
        body.Loaded += (_, _) => { refreshOpenDetails = Refresh; timer.Start(); };
        body.Unloaded += (_, _) => { timer.Stop(); if (refreshOpenDetails == Refresh) refreshOpenDetails = null; };
        Refresh();
        return body;
    }
}
