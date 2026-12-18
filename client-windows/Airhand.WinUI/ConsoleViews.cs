using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace Airhand.WinUI;

internal sealed partial class ConsoleWindow
{
    private Grid? workspaceTitlebar;
    private const int ConsoleTitleHeight = 40;
    private readonly TextBlock hostState = Ui.Text(L.Text("正在连接服务器…", "Connecting to server…"), 11, true);
    private readonly Button stopSharingButton = Ui.Button(L.Text("停止共享", "Stop sharing"), "xmark");
    private async void StopSharingClicked(object sender, RoutedEventArgs args)
    {
        if (disposed || shell.HostControllers == 0 || consoleDialogOpen) return;
        consoleDialogOpen = true;
        bool confirmed = false;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = root.XamlRoot,
                Title = L.Text("停止共享本机？", "Stop sharing this computer?"),
                Content = L.Format("将立即断开接入本机的 {0} 个控制端。", "This immediately disconnects all controllers connected to this device ({0}).", shell.HostControllers),
                PrimaryButtonText = L.Text("停止共享", "Stop sharing"),
                CloseButtonText = L.Text("取消", "Cancel"),
                DefaultButton = ContentDialogButton.Close
            };
            confirmed = await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally { consoleDialogOpen = false; }
        if (confirmed && !disposed) await shell.StopSharingAsync();
    }
    private readonly TextBlock qualityDescription = Ui.Text("", 11, true);
    private readonly StackPanel pairingArea = new() { Spacing = 6, Visibility = Visibility.Collapsed };
    private readonly ToggleSwitch temporaryControl = new()
    {
        MinWidth = 0, Width = 40, OnContent = null, OffContent = null, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock temporaryHint = Ui.Text("", 12, true);
    private readonly TextBlock importFeedback = Ui.Text("", 11, true);
    private Border? connectCard, hostCard, setupCard;
    private InfoBar? outgoingBlockedBar;
    private StackPanel? homeCards;
    private string? selectedDevice;
    private ConnectionQuality draftQuality = ConnectionQuality.Presets[1];
    private bool connectingDraft;
    private readonly List<Button> draftButtons = [];
    private readonly List<Button> hostButtons = [];
    private readonly HashSet<Button> copying = [];
    private Action? refreshWorkspaceLabels;
    private Action? refreshSetupLabels;
    private bool invitationFilled;
    private static string InvitationFilledMessage => L.Text("已填入控制码和配对信息，确认后点击连接。", "Code and pairing details filled in. Review them and select Connect.");

    private void BuildWorkspace()
    {
        Ui.Register(root);
        root.Style = (Style)Application.Current.Resources["ConsoleShellStyle"];
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(ConsoleTitleHeight) });
        root.RowDefinitions.Add(new RowDefinition());
        root.ColumnDefinitions[0].Width = new GridLength(224);
        var titlebar = workspaceTitlebar = new Grid { Height = ConsoleTitleHeight, UseLayoutRounding = true };
        titlebar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(224) });
        titlebar.ColumnDefinitions.Add(new ColumnDefinition());
        titlebar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titlebar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var brandText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap };
        brandText.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "Airhand", FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var brandSubtitle = new Microsoft.UI.Xaml.Documents.Run { FontSize = 12 };
        brandText.Inlines.Add(brandSubtitle);
        var brand = Ui.Row(Ui.Logo(22), brandText);
        brand.Margin = new Thickness(16, 0, 0, 0); titlebar.Children.Add(brand);
        var serverButton = new Button { Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = Ui.Row(Ui.Icon("globe", 14), server), Height = 32, MinHeight = 0, Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        Grid.SetColumn(serverButton, 2); titlebar.Children.Add(serverButton);
        var minimize = ConsoleCaptionButton("minus");
        var closeWindow = ConsoleCaptionButton("xmark");
        LocalizeWorkspace(() =>
        {
            brandSubtitle.Text = L.Text("  远程桌面", "  Remote Desktop");
            AutomationProperties.SetName(serverButton, L.Text("服务器连接状态", "Server connection status"));
            SetCaptionLabel(minimize, L.Text("最小化", "Minimize"));
            SetCaptionLabel(closeWindow, L.Text("收起控制台", "Hide console"));
        });
        minimize.Click += (_, _) =>
        {
            if (terminalFullscreen) ToggleTerminalFullscreen();
            if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter) presenter.Minimize();
        };
        closeWindow.Click += async (_, _) => await RequestConsoleCloseAsync();
        var buttons = Ui.Row(minimize, closeWindow); buttons.Spacing = 0;
        Grid.SetColumn(buttons, 3); titlebar.Children.Add(buttons);
        serverButton.Click += (_, _) =>
        {
            var content = new StackPanel { Spacing = 10, Width = 260 };
            content.Children.Add(Ui.Text(L.Text("服务器连接", "Server connection"), 16));
            var state = Ui.Text(server.Text, 13); content.Children.Add(state);
            var latency = Ui.Text("—", 13);
            var latencyRow = new Grid { ColumnSpacing = 12 };
            latencyRow.ColumnDefinitions.Add(new ColumnDefinition());
            latencyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            latencyRow.Children.Add(Ui.Text(L.Text("本机到中转延迟", "Latency to relay"), 13));
            Grid.SetColumn(latency, 1); latencyRow.Children.Add(latency); content.Children.Add(latencyRow);
            if (shell.ServerStatus.TechnicalDetail is { } detail) content.Children.Add(new Expander { Header = L.Text("技术详情（含服务器地址）", "Technical details (includes server address)"), Content = new TextBox { Text = detail, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true }, HorizontalAlignment = HorizontalAlignment.Stretch });
            var flyout = new Flyout { Content = content };
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(2);
            bool open = false, reading = false;
            async Task RefreshLatencyAsync()
            {
                if (!open || disposed || reading || !shell.ServerConnected) return;
                var connection = shell.ServerStatus;
                reading = true;
                try
                {
                    double? ms = await shell.ReadRelayRttAsync();
                    if (open && !disposed && ReferenceEquals(connection, shell.ServerStatus) && shell.ServerConnected)
                        latency.Text = ms is not double measured ? L.Text("暂无数据", "No data yet") : measured < 1 ? "<1 ms" : $"{measured:0} ms";
                }
                catch (Exception) { if (open && !disposed) latency.Text = shell.ServerConnected ? L.Text("暂无数据", "No data yet") : L.Text("未连接", "Disconnected"); }
                finally { reading = false; }
            }
            void ConnectionChanged()
            {
                state.Text = shell.IsReady ? shell.ServerStatus.Caption : L.Text("尚未启动连接核心", "Connection service has not started");
                if (!shell.ServerConnected) latency.Text = L.Text("未连接", "Disconnected");
            }
            timer.Tick += async (_, _) => await RefreshLatencyAsync();
            flyout.Opened += async (_, _) => { open = true; shell.Changed += ConnectionChanged; ConnectionChanged(); timer.Start(); await RefreshLatencyAsync(); };
            flyout.Closed += (_, _) => { open = false; timer.Stop(); shell.Changed -= ConnectionChanged; };
            flyout.ShowAt(serverButton);
        };
        Grid.SetColumnSpan(titlebar, 2); root.Children.Add(titlebar);
        var captionInput = Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        Windows.Graphics.RectInt32? lastDrag = null;
        titlebar.LayoutUpdated += (_, _) =>
        {
            if (disposed || !titlebar.IsLoaded || root.XamlRoot is null) return;
            double scale = root.XamlRoot.RasterizationScale;
            double dragWidth = titlebar.ColumnDefinitions[0].ActualWidth + titlebar.ColumnDefinitions[1].ActualWidth;
            var region = new Windows.Graphics.RectInt32(0, 0, (int)Math.Floor(dragWidth * scale), (int)Math.Round(ConsoleTitleHeight * scale));
            if (terminalFullscreen || region.Width <= 0)
            {
                if (lastDrag.HasValue) captionInput.ClearRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption);
                lastDrag = null;
            }
            else if (!lastDrag.HasValue || !lastDrag.Value.Equals(region))
            {
                captionInput.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption, [region]); lastDrag = region;
            }
        };
        var content = new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }; home = content;
        page.Padding = new Thickness(30, 24, 30, 24); page.Spacing = 20; page.MaxWidth = 1204; page.HorizontalAlignment = HorizontalAlignment.Stretch;
        var body = new Grid(); body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); body.RowDefinitions.Add(new RowDefinition());
        body.Children.Add(notice); Grid.SetRow(content, 1); Grid.SetRow(terminalHost, 1); body.Children.Add(content); body.Children.Add(terminalHost);
        var navigation = BuildConsoleNavigation(body); Grid.SetRow(navigation, 1); Grid.SetColumnSpan(navigation, 2); root.Children.Add(navigation); Content = root;
        root.SizeChanged += (_, _) => LayoutWorkspace();
        BuildConnectionCard(); BuildHostCard();
    }
    private static Button ConsoleCaptionButton(string iconName) =>
        new() { Content = Ui.CaptionIcon(iconName, 12), Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Width = 46, Height = ConsoleTitleHeight, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), CornerRadius = new CornerRadius(0),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
    private static void SetCaptionLabel(Button button, string name)
    {
        ToolTipService.SetToolTip(button, name);
        AutomationProperties.SetName(button, name);
    }
    private void RefreshConsoleLanguage()
    {
        if (disposed) return;
        double scroll = home?.VerticalOffset ?? 0;
        refreshWorkspaceLabels?.Invoke();
        if (setupCard is not null) refreshSetupLabels?.Invoke();
        RefreshNavigationLanguage();

        config.Header = L.Text("现有 Airhand 配置文件", "Existing Airhand configuration file");
        config.PlaceholderText = L.Text("选择已有安装目录中的 config.toml", "Select config.toml from an existing installation");
        if (invitationFilled) importFeedback.Text = InvitationFilledMessage;
        if (revealPairing) localPairing.Text = shell.HostPairing ?? L.Text("正在读取…", "Loading…");
        if (shell.IsReady) hostState.Text = shell.SharingStatus;
        if (selectedPage == "settings") PreserveSettingsDrafts();
        RenderWorkspacePage(preserveTerminal: true);
        if (home is not null && scroll > 0)
        {
            root.UpdateLayout();
            home.ChangeView(null, scroll, null, true);
        }
    }
    private void UpdateConnectButtonLabel()
    {
        if (connectingDesktopDraft)
            connect.Content = Ui.Row(new ProgressRing { IsActive = true, Width = 16, Height = 16 }, new TextBlock { Text = L.Text("正在连接…", "Connecting…"), FontSize = 13 });
        else Ui.SetButtonLabel(connect, L.Text("连接桌面", "Connect"), "display");
    }
    private void LocalizeWorkspace(Action update)
    {
        update();
        refreshWorkspaceLabels += update;
    }

    private TextBlock WorkspaceText(string chinese, string english, double size, bool muted = false)
    {
        var text = Ui.Text("", size, muted);
        LocalizeWorkspace(() => text.Text = L.Text(chinese, english));
        return text;
    }
    private Border Surface(StackPanel content, bool compact = false)
    {
        return new Border { Child = content, Padding = new Thickness(compact ? 20 : 26), Style = (Style)Application.Current.Resources["ConsoleCardStyle"], VerticalAlignment = VerticalAlignment.Top };
    }
    private static Border SectionIcon(string name)
    {
        var icon = Ui.Icon(name, 20);
        icon.Style = (Style)Application.Current.Resources["ConsoleSectionIconStyle"];
        return new Border
        {
            Style = (Style)Application.Current.Resources["ConsoleSectionIconBadgeStyle"],
            Child = icon,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
    }
    private static UIElement SectionHeading(string iconName, string title, string description)
    {
        return SectionHeading(iconName, Ui.Text(title, 16), Ui.Text(description, 12, true));
    }
    private UIElement WorkspaceHeading(string iconName, string chineseTitle, string englishTitle, string chineseDescription, string englishDescription)
    {
        return SectionHeading(iconName, WorkspaceText(chineseTitle, englishTitle, 16), WorkspaceText(chineseDescription, englishDescription, 12, true));
    }
    private static UIElement SectionHeading(string iconName, TextBlock title, TextBlock description)
    {
        var text = new StackPanel { Spacing = 3 };
        title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        text.Children.Add(title);
        text.Children.Add(description);
        var grid = new Grid { ColumnSpacing = 12 }; grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(SectionIcon(iconName)); Grid.SetColumn(text, 1); grid.Children.Add(text); return grid;
    }
    private void BuildConnectionCard()
    {
        var stack = new StackPanel { Spacing = 12 };
        stack.Children.Add(WorkspaceHeading("thunderbolt", "连接到远程电脑", "Connect to a remote computer",
            "输入对方的控制码，或粘贴连接邀请。", "Enter the remote computer’s control code or paste an invitation."));
        outgoingBlockedBar = new InfoBar { IsClosable = false, IsOpen = false, Severity = InfoBarSeverity.Warning, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(outgoingBlockedBar, "Console.OutgoingBlocked");
        stack.Children.Add(outgoingBlockedBar);
        var field = new Grid { ColumnSpacing = 8 };
        field.ColumnDefinitions.Add(new ColumnDefinition());
        field.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        LocalizeWorkspace(() =>
        {
            code.PlaceholderText = L.Text("6 位控制码或连接邀请", "6-digit code or invite");
            AutomationProperties.SetName(code, L.Text("控制码或连接邀请", "Control code or invitation"));
            AutomationProperties.SetHelpText(code, L.Text("输入 6 位控制码或粘贴邀请，按 Enter 连接桌面。", "Enter a 6-digit control code or paste an invite. Press Enter to connect to the desktop."));
            AutomationProperties.SetName(pairing, L.Text("配对码", "Pairing code"));
            UpdateConnectButtonLabel();
        });
        connect.Style = (Style)Application.Current.Resources["AccentButtonStyle"]; connect.Height = 40;
        field.Children.Add(code); Grid.SetColumn(connect, 1); field.Children.Add(connect); stack.Children.Add(field);
        AutomationProperties.SetLiveSetting(importFeedback, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        importFeedback.Visibility = Visibility.Collapsed;
        var expand = Ui.Button(""); expand.FontSize = 12; expand.BorderThickness = new Thickness(0); expand.Padding = new Thickness(0, 2, 0, 2); expand.Background = new SolidColorBrush(Colors.Transparent);
        LocalizeWorkspace(() => Ui.SetButtonLabel(expand, L.Text("填写配对码（可选）", "Enter pairing code (optional)"), null));
        expand.Click += (_, _) => { pairingArea.Visibility = Visibility.Visible; pairing.Focus(FocusState.Programmatic); }; draftButtons.Add(expand);
        stack.Children.Add(ConnectionOptions(expand)); stack.Children.Add(importFeedback);
        pairing.Header = null;
        pairingArea.Children.Add(WorkspaceText("配对码", "Pairing code", 12)); pairingArea.Children.Add(pairing);
        pairingArea.Children.Add(WorkspaceText("首次连接时，填写对方提供的 6 位配对码。", "For your first connection, enter the 6-digit pairing code from the remote computer.", 11, true)); stack.Children.Add(pairingArea);
        var quality = new StackPanel { Spacing = 8 };
        LocalizeWorkspace(() =>
        {
            syncingQuality = true;
            try
            {
                qualityChoices.Header = L.Text("画质预设", "Quality presets");
                qualityChoices.ItemsSource = ConnectionQuality.Presets.Select(p => p.DisplayName).Append(L.Text("自定义", "Custom")).ToArray();
                qualityChoices.SelectedIndex = customSelected ? ConnectionQuality.Presets.Length : ConnectionQuality.MatchPreset(draftQuality);
                RenderQuality();
            }
            finally { syncingQuality = false; }
        });
        qualityChoices.SelectionChanged += DraftPresetSelectionChanged;
        quality.Children.Add(qualityChoices); quality.Children.Add(qualityDescription); BuildCustomQuality(); quality.Children.Add(customQuality);
        qualityExpander.Content = quality; stack.Children.Add(qualityExpander); RenderQuality();
        var more = Ui.Button(""); more.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
        LocalizeWorkspace(() =>
        {
            Ui.SetButtonLabel(more, L.Text("更多操作", "More actions"), "ellipsis-vertical");
            terminal.Text = L.Text("远程终端", "Remote terminal");
        });
        var menu = new MenuFlyout(); menu.Items.Add(terminal); more.Flyout = menu; stack.Children.Add(more);
        connectCard = Surface(stack, true);
    }
    private Grid ConnectionOptions(Button expand)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(expand);
        temporaryHint.HorizontalAlignment = HorizontalAlignment.Right;
        temporaryHint.VerticalAlignment = VerticalAlignment.Center;
        temporaryHint.Visibility = Visibility.Collapsed;
        Grid.SetColumn(temporaryHint, 1); row.Children.Add(temporaryHint);
        var label = WorkspaceText("临时控制", "Temporary control", 14);
        label.VerticalAlignment = VerticalAlignment.Center;
        var toggle = Ui.Row(label, temporaryControl);
        Grid.SetColumn(toggle, 2); row.Children.Add(toggle);
        AutomationProperties.SetAutomationId(temporaryControl, "Console.TemporaryControl");
        LocalizeWorkspace(() =>
        {
            temporaryHint.Text = L.Text("本次不加入「我的设备」", "Won’t add to My devices");
            string help = L.Text("本次连接不新增或更新「我的设备」中的记录。", "This connection won’t add or update an entry in My devices.");
            AutomationProperties.SetName(temporaryControl, label.Text);
            AutomationProperties.SetHelpText(temporaryControl, help);
            ToolTipService.SetToolTip(toggle, help);
        });
        temporaryControl.Toggled += (_, _) =>
        {
            temporaryHint.Visibility = temporaryControl.IsOn ? Visibility.Visible : Visibility.Collapsed;
            pendingTemporary = null;
        };
        return row;
    }
    private readonly RadioButtons qualityChoices = new() { MaxColumns = 3 };
    private void DraftPresetSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        int index = qualityChoices.SelectedIndex;
        if (index < 0 || syncingQuality) return;
        draftQualityEdited = true;
        customSelected = index == ConnectionQuality.Presets.Length;
        draftQuality = customSelected ? lastCustom : ConnectionQuality.Presets[index];
        RenderQuality();
    }
    private readonly Expander qualityExpander = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly UserControl customQuality = new() { Visibility = Visibility.Collapsed };
    private bool customSelected;
    private bool draftQualityEdited;
    /// 连接页正在按目标设备同步画质（不把程序化改动当成用户的选择）
    private bool syncingQuality;
    internal ConnectionQuality? SavedDeviceQuality(string targetCode)
    {
        string normalized = new(targetCode.Where(char.IsAsciiDigit).ToArray());
        if (normalized.Length != 6 || deviceList.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in deviceList.EnumerateArray())
        {
            if (String(item, "code") == normalized) return ConnectionQuality.FromSavedDevice(item);
        }
        return null;
    }
    /// 连接页要显示真正会发出去的画质：控制码指向已保存设备时用设备的记忆值，新设备用全局默认；
    /// 用户动过预设 / 自定义后以这次的选择为准，不再随控制码变化。
    private (ConnectionQuality Quality, bool PreserveCodec) CurrentDraft() =>
        ConnectionQuality.ResolveDraft(SavedDeviceQuality(code.Text), UserPreferences.Current.DefaultQuality, draftQuality, draftQualityEdited);

    private void SyncDraftToTargetDevice()
    {
        if (draftQualityEdited) return;
        var target = CurrentDraft().Quality;
        if (target == draftQuality) return;
        bool custom = ConnectionQuality.MatchPreset(target) < 0;
        draftQuality = target;
        if (custom) lastCustom = target;
        syncingQuality = true;
        try
        {
            customSelected = custom;
            if (custom) LoadCustomQuality(lastCustom);
            qualityChoices.SelectedIndex = custom ? ConnectionQuality.Presets.Length : ConnectionQuality.MatchPreset(target);
            RenderQuality();
        }
        finally { syncingQuality = false; }
    }
    private ConnectionQuality lastCustom = new("自定义", 60, 8000, 1080, "1080p · 60fps · 8 Mbps");
    private ComboBox? customResolution;
    private NumberBox? customFps;
    private NumberBox? customBitrate;
    private ToggleSwitch? customAdaptive;
    private void LoadCustomQuality(ConnectionQuality value)
    {
        if (customResolution is not null) customResolution.SelectedIndex = Array.IndexOf(ConnectionQuality.Resolutions, value.MaxShort);
        if (customFps is not null) customFps.Value = value.Fps;
        if (customBitrate is not null) customBitrate.Value = value.BitrateKbps / 1000d;
        if (customAdaptive is not null) customAdaptive.IsOn = value.Adaptive;
    }
    private void BuildCustomQuality()
    {
        var body = new StackPanel { Spacing = 10 };
        var resolution = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        int[] dimensions = [720, 1080, 1440, 2160, 0];
        var fps = new NumberBox { Minimum = 1, Maximum = 120, Value = lastCustom.Fps, SmallChange = 1 };
        var bitrate = new NumberBox { Minimum = .1, Maximum = 100, Value = lastCustom.BitrateKbps / 1000d, SmallChange = .1 };
        var adaptive = new ToggleSwitch { IsOn = lastCustom.Adaptive };
        LocalizeWorkspace(() =>
        {
            syncingQuality = true;
            try
            {
                resolution.Header = L.Text("传输分辨率上限", "Maximum resolution");
                resolution.ItemsSource = ConnectionQuality.DraftResolutionLabels;
                resolution.SelectedIndex = Array.IndexOf(ConnectionQuality.Resolutions, lastCustom.MaxShort);
            }
            finally { syncingQuality = false; }
            fps.Header = L.Text("帧率 (fps)", "Frame rate (fps)");
            bitrate.Header = L.Text("码率上限 (Mbps)", "Maximum bitrate (Mbps)");
            adaptive.Header = L.Text("自适应码率", "Adaptive bitrate");
            adaptive.OnContent = L.Text("开", "On");
            adaptive.OffContent = L.Text("关", "Off");
        });
        customResolution = resolution; customFps = fps; customBitrate = bitrate; customAdaptive = adaptive;
        void Update()
        {
            if (syncingQuality || resolution.SelectedIndex < 0 || double.IsNaN(fps.Value) || double.IsNaN(bitrate.Value)) return;
            int f = (int)Math.Clamp(Math.Round(fps.Value), 1, 120), kbps = (int)Math.Round(Math.Clamp(bitrate.Value, .1, 100) * 10) * 100, max = dimensions[resolution.SelectedIndex];
            lastCustom = new ConnectionQuality("自定义", f, kbps, max, $"{(max == 0 ? "原始分辨率" : max + "p")} · {f}fps · {kbps / 1000.0:0.0} Mbps", adaptive.IsOn);
            if (customSelected) { draftQualityEdited = true; draftQuality = lastCustom; RenderQuality(); }
        }
        resolution.SelectionChanged += (_, _) => Update(); fps.ValueChanged += (_, _) => Update(); bitrate.ValueChanged += (_, _) => Update(); adaptive.Toggled += (_, _) => Update();
        body.Children.Add(resolution); body.Children.Add(fps); body.Children.Add(bitrate); body.Children.Add(adaptive); customQuality.Content = body; customQuality.Visibility = customSelected ? Visibility.Visible : Visibility.Collapsed;
    }
    private void RenderQuality()
    {
        qualityExpander.Header = L.Text("画质：", "Quality: ") + draftQuality.DisplayName;
        customQuality.Visibility = customSelected ? Visibility.Visible : Visibility.Collapsed;
        var (quality, preserveCodec) = CurrentDraft();
        var effective = CodecPolicy.ForConnection(quality, shell.Decoders, preserveCodec);
        qualityDescription.Text = draftQuality.DisplayDescription + (shell.IsReady ? L.Text(" · 首选 ", " · Preferred ") + CodecPolicy.Label(effective.Codec) : "");
    }
    internal void OpenWithInvitation(string invitation)
    {
        if (disposed || string.IsNullOrWhiteSpace(invitation)) return;
        selectedDevice = null;
        selectedPage = "connect";
        RenderPage();
        TryFillInvitation(invitation);
    }
    private void TryFillInvitation(string text)
    {
        if (disposed) return;
        ConnectionShare parsed;
        try { parsed = ConnectionShare.Parse(text.Trim()); }
        catch (FormatException error) { ShowInvitationError(error.Message); return; }
        code.Text = parsed.Code; pairing.Text = parsed.Pairing ?? "";
        if (pairing.Text.Length != 0) pairingArea.Visibility = Visibility.Visible;
        invitationFilled = true;
        importFeedback.Text = InvitationFilledMessage; importFeedback.Visibility = Visibility.Visible; if (!offscreenConsolePreview) code.Focus(FocusState.Programmatic);
    }
    private void ShowInvitationError(string reason)
    {
        invitationFilled = false;
        importFeedback.Text = reason;
        importFeedback.Visibility = Visibility.Visible;
    }
    private void ClearInvitationError()
    {
        invitationFilled = false;
        importFeedback.Text = "";
        importFeedback.Visibility = Visibility.Collapsed;
    }
    private void BuildHostCard()
    {
        var stack = new StackPanel { Spacing = 14 };
        stack.Children.Add(WorkspaceHeading("display", "允许连接本机", "Share this computer", "将下面的号码提供给需要连接本机的人",
            "Give these codes to the person connecting to this computer."));
        Border Number(TextBlock title, TextBlock number, params Button[] buttons)
        {
            var body = new StackPanel { Spacing = 4 }; body.Children.Add(title); number.FontSize = 28; number.FontFamily = new FontFamily("Cascadia Mono, Consolas"); number.Height = 44; number.VerticalAlignment = VerticalAlignment.Center; body.Children.Add(number); body.Children.Add(Ui.Row(buttons));
            foreach (var button in buttons) { hostButtons.Add(button); button.FontSize = 11; button.Padding = new Thickness(7, 4, 7, 4); button.MinHeight = 28; }
            return new Border { Child = body, Padding = new Thickness(16, 12, 16, 12), CornerRadius = new CornerRadius(8), Style = (Style)Application.Current.Resources["ConsoleInsetStyle"] };
        }
        var copy = Ui.Button("");
        void LabelCopy() => Ui.SetButtonLabel(copy, L.Text("复制", "Copy"), "copy");
        LocalizeWorkspace(LabelCopy);
        copy.Click += async (_, _) => await CopyFeedbackAsync(copy, () => shell.HostCode?.ToString("000000") ?? throw new InvalidOperationException(L.Text("控制码暂不可用", "The control code is unavailable")), LabelCopy);
        var show = Ui.Button("");
        void LabelShow() => Ui.SetButtonLabel(show, revealPairing ? L.Text("隐藏", "Hide") : L.Text("显示", "Show"), revealPairing ? "eye-slash" : "eye");
        LocalizeWorkspace(LabelShow);
        show.Click += (_, _) =>
        {
            revealPairing = !revealPairing;
            shell.RevealPairing(revealPairing);
            localPairing.Text = revealPairing ? shell.HostPairing ?? L.Text("正在读取…", "Loading…") : "••• •••";
            LabelShow();
        };
        var copyPairing = Ui.Button("");
        void LabelCopyPairing() => Ui.SetButtonLabel(copyPairing, L.Text("复制", "Copy"), "copy");
        LocalizeWorkspace(LabelCopyPairing);
        copyPairing.Click += async (_, _) => await CopyPairingAsync(copyPairing, false, LabelCopyPairing);
        stack.Children.Add(Number(WorkspaceText("本机控制码", "Your control code", 12, true), localCode, copy));
        stack.Children.Add(Number(WorkspaceText("配对码", "Pairing code", 12, true), localPairing, show, copyPairing));
        stopSharingButton.Visibility = shell.HostControllers > 0 ? Visibility.Visible : Visibility.Collapsed;
        LocalizeWorkspace(() => Ui.SetButtonLabel(stopSharingButton, L.Text("停止共享", "Stop sharing"), "xmark"));
        stopSharingButton.FontSize = 11; stopSharingButton.Padding = new Thickness(10, 4, 10, 4); stopSharingButton.MinHeight = 28;
        stopSharingButton.Click -= StopSharingClicked; stopSharingButton.Click += StopSharingClicked;
        var sharingRow = new Grid { ColumnSpacing = 10 };
        sharingRow.ColumnDefinitions.Add(new ColumnDefinition());
        sharingRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        hostState.VerticalAlignment = VerticalAlignment.Center;
        sharingRow.Children.Add(hostState);
        Grid.SetColumn(stopSharingButton, 1); sharingRow.Children.Add(stopSharingButton);
        var sharingBanner = new Border
        {
            Child = sharingRow,
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(8),
            Style = (Style)Application.Current.Resources["ConsoleInsetStyle"]
        };
        stack.Children.Add(sharingBanner); stack.Children.Add(Ui.Divider());
        var share = Ui.Button("");
        void LabelShare() => Ui.SetButtonLabel(share, L.Text("复制连接码", "Copy invitation"), "link");
        LocalizeWorkspace(LabelShare);
        hostButtons.Add(share);
        share.Click += async (_, _) => await CopyPairingAsync(share, true, LabelShare);
        stack.Children.Add(share);
        stack.Children.Add(WorkspaceText("仅向你信任的人分享控制码和配对码。",
            "Share your control and pairing codes only with people you trust.", 11, true));
        hostCard = Surface(stack, true);
    }
    private async Task CopyFeedbackAsync(Button button, Func<string> value, Action? restoreLabel = null)
    {
        if (!copying.Add(button)) return;
        object previous = button.Content; button.IsEnabled = false;
        try { var data = new DataPackage(); data.SetText(value()); Clipboard.SetContent(data); button.Content = Ui.Row(Ui.Icon("check", 15), Ui.Text(L.Text("已复制", "Copied"))); await Task.Delay(2000); }
        catch (Exception error) { if (!disposed) notice.Text = L.Text("复制失败：", "Could not copy: ") + error.Message; }
        finally { copying.Remove(button); if (!disposed) { if (restoreLabel is null) button.Content = previous; else restoreLabel(); button.IsEnabled = true; UpdateState(); if (!uiPreview) UpdateSettingsHost(shell.HostSnapshot); } }
    }
    private async Task CopyPairingAsync(Button button, bool invitation, Action? restoreLabel = null)
    {
        if (!copying.Add(button)) return;
        object previous = button.Content; button.IsEnabled = false;
        try
        {
            var info = await shell.ReadPairingAsync(revealPairing); if (disposed) return;
            var data = new DataPackage(); data.SetText(invitation ? $"airhand://connect?code={info.Code}&pairing={info.Pairing}" : info.Pairing); Clipboard.SetContent(data); button.Content = Ui.Row(Ui.Icon("check", 15), Ui.Text(L.Text("已复制", "Copied"))); await Task.Delay(2000);
        }
        catch (Exception error) { if (!disposed) notice.Text = L.Text("复制失败：", "Could not copy: ") + error.Message; }
        finally { copying.Remove(button); if (!disposed) { if (restoreLabel is null) button.Content = previous; else restoreLabel(); button.IsEnabled = true; UpdateState(); if (!uiPreview) UpdateSettingsHost(shell.HostSnapshot); } }
    }
    private void LayoutWorkspace()
    {
        double width = root.ActualWidth; double sidebarWidth = width <= 850 ? 190 : 224;
        root.ColumnDefinitions[0].Width = new GridLength(terminalFullscreen ? 0 : sidebarWidth);
        if (workspaceTitlebar is not null) workspaceTitlebar.ColumnDefinitions[0].Width = new GridLength(sidebarWidth);
        if (workspaceNavigation is not null) { workspaceNavigation.OpenPaneLength = sidebarWidth; workspaceNavigation.IsPaneVisible = !terminalFullscreen; }
    }
    private static void Detach(FrameworkElement? element) { if (element?.Parent is Panel parent) parent.Children.Remove(element); }
    private void RenderWorkspacePage(bool preserveTerminal = false)
    {
        if (selectedPage == "local") selectedPage = "connect";
        detailMenuRefresh = null;
        if (settingsReveal) { settingsReveal = false; shell.RevealPairing(false); if (settingsPairing is not null) settingsPairing.Text = "••• •••"; }
        if (!preserveTerminal)
        {
            terminalHost.Visibility = Visibility.Collapsed;
            if (home is not null) home.Visibility = Visibility.Visible;
            foreach (var item in terminalHost.Children.OfType<TerminalPane>()) item.SetSelected(false);
        }
        if (home is not null) home.Style = selectedDevice is not null ? (Style)Application.Current.Resources["ConsoleDevicePageStyle"] : null;
        homeCards?.Children.Clear();
        Detach(connectCard); Detach(hostCard); Detach(setupCard); page.Children.Clear(); homeCards = null;
        SyncConsoleNavigation();
        string title = selectedDevice is not null ? DeviceName(SelectedDevice()) : selectedPage == "settings" ? L.Text("设置", "Settings") : L.Text("远程连接", "Remote access");
        var heading = new StackPanel { Spacing = 9, Margin = new Thickness(0, 0, 0, 6) }; var headingText = Ui.Text(title, selectedPage == "settings" ? 24 : 27); headingText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; heading.Children.Add(headingText);
        if (selectedDevice is null) heading.Children.Add(Ui.Text( selectedPage == "settings" ? L.Text("管理 Airhand 的外观与本机设置。", "Manage Airhand’s appearance and local settings.") : L.Text("连接你的设备，或让其他设备连接本机。", "Connect to your devices or share this computer."), 13, true)); page.Children.Add(heading);
        if (!uiPreview && !shell.Development && !shell.IsReady) page.Children.Add(BuildSetupCard());
        if (selectedDevice is not null) RenderDeviceDetail(heading, headingText);
        else if (selectedPage == "connect")
        {
            homeCards = new StackPanel { Orientation = Orientation.Vertical, Spacing = 16 };
            homeCards.Children.Add(connectCard!); homeCards.Children.Add(hostCard!); page.Children.Add(homeCards); LayoutWorkspace(); page.Children.Add(Ui.Text(L.Text("已保存的设备会出现在左侧，下次选择设备即可连接。", "Saved devices appear on the left for quick access."), 11, true));
        }
        else RenderSettings();
        hostCard!.MaxWidth = double.PositiveInfinity;
        UpdateState();
    }
    private Border BuildSetupCard()
    {
        if (setupCard is not null) return setupCard;
        var stack = new StackPanel { Spacing = 12 };
        var heading = Ui.Text("", 16);
        var explanation = Ui.Text("", 12, true);
        stack.Children.Add(heading); stack.Children.Add(config);
        var browse = Ui.Button(""); browse.Click += async (_, _) =>
        {
            try { var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(AppWindow.Id); picker.FileTypeFilter.Add(".toml"); var file = await picker.PickSingleFileAsync(); if (!disposed && file is not null) config.Text = file.Path; }
            catch (Exception error) { if (!disposed) notice.Text = error.Message; }
        };
        var load = Ui.Button("", null, true); load.IsEnabled = !shell.IsReady;
        load.Click += async (_, _) => { load.IsEnabled = false; config.IsReadOnly = true; browse.IsEnabled = false; try { await shell.LoadAsync(config.Text); if (!disposed) RenderPage(); } catch (Exception error) { if (!disposed) { notice.Text = error.Message; load.IsEnabled = true; config.IsReadOnly = false; browse.IsEnabled = true; } } };
        config.IsReadOnly = shell.IsReady; if (shell.IsReady) config.Text = shell.ConfigPath;
        refreshSetupLabels = () =>
        {
            heading.Text = L.Text("配置与身份", "Configuration and identity");
            explanation.Text = L.Text("复用现有 config.toml 中的身份与配对，不创建另一套身份。", "Keep the identity and pairings from an existing config.toml.");
            Ui.SetButtonLabel(browse, L.Text("选择已有配置文件", "Choose existing configuration"), "folder-open");
            Ui.SetButtonLabel(load, L.Text("加载配置并启动", "Load and start"), null);
        };
        refreshSetupLabels();
        stack.Children.Add(Ui.Row(browse, load)); stack.Children.Add(explanation); setupCard = Surface(stack, true); return setupCard;
    }
    private static string String(JsonElement item, string property) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    private static string DeviceName(JsonElement item) => String(item, "alias") is { Length: > 0 } alias ? alias : String(item, "name") is { Length: > 0 } name ? name : String(item, "code");
    private JsonElement SelectedDevice() => deviceList.EnumerateArray().FirstOrDefault(item => String(item, "code") == selectedDevice);
    private void RenderDevices()
    {
        RefreshDeviceNavigation();
    }
    private readonly HashSet<string> busyDevices = [];
    private bool consoleDialogOpen;
    private bool TryGetDevice(string code, out JsonElement device)
    {
        foreach (var candidate in deviceList.EnumerateArray())
            if (String(candidate, "code") == code) { device = candidate; return true; }
        device = default; return false;
    }
    private async Task ConfirmAndDisconnectDeviceAsync(string number)
    {
        if (disposed || uiPreview || consoleDialogOpen || busyDevices.Contains(number)) return;
        if (!DeviceControlPolicy.CanDisconnect(shell.DeviceControlState(number))) return;
        string displayName = TryGetDevice(number, out var current) ? DeviceName(current)
            : (number.Length == 6 ? number[..3] + " " + number[3..] : number);
        var (dialogTitle, dialogBody) = DeviceControlPolicy.FormatDisconnectDialog(displayName);
        consoleDialogOpen = true;
        bool confirmed = false;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = root.XamlRoot,
                RequestedTheme = root.ActualTheme,
                Title = dialogTitle,
                Content = dialogBody,
                PrimaryButtonText = L.Text("断开连接", "Disconnect"),
                CloseButtonText = L.Text("取消", "Cancel"),
                DefaultButton = ContentDialogButton.Close
            };
            confirmed = await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally { consoleDialogOpen = false; }
        if (!confirmed || disposed || !DeviceControlPolicy.CanDisconnect(shell.DeviceControlState(number)) || !busyDevices.Add(number)) return;
        try
        {
            await shell.DisconnectDeviceAsync(number);
            if (!disposed) { RefreshDevicePresenceNavigation(); RefreshDeviceMetadataView(); UpdateState(); }
        }
        catch (Exception error) { if (!disposed) OnError(L.Text("断开连接失败：", "Could not disconnect: ") + error.Message); }
        finally { busyDevices.Remove(number); }
    }
    private MenuFlyout BuildDeviceManagementMenu(string number, FrameworkElement renameAnchor,
        Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode renamePlacement, bool sidebarMenu, MenuFlyoutItem? leadingItem = null)
    {
        var disconnect = new MenuFlyoutItem { Text = L.Text("断开连接", "Disconnect"), Icon = Ui.Icon("link-slash") };
        var disconnectSeparator = new MenuFlyoutSeparator();
        var rename = new MenuFlyoutItem { Text = L.Text("重命名", "Rename"), Icon = Ui.Icon("pencil") };
        var pinDevice = new MenuFlyoutItem();
        var remove = new MenuFlyoutItem { Text = L.Text("移除设备", "Remove device"), Icon = Ui.Icon("trash-bin") };
        if (sidebarMenu)
        {
            AutomationProperties.SetAutomationId(disconnect, "Console.DeviceMenu.Disconnect." + number);
            AutomationProperties.SetAutomationId(rename, "Console.DeviceMenu.Rename." + number);
            AutomationProperties.SetAutomationId(pinDevice, "Console.DeviceMenu.Pin." + number);
            AutomationProperties.SetAutomationId(remove, "Console.DeviceMenu.Remove." + number);
        }
        else
        {
            AutomationProperties.SetAutomationId(disconnect, "Device.Menu.Disconnect");
            AutomationProperties.SetAutomationId(rename, "Device.Rename");
            AutomationProperties.SetAutomationId(pinDevice, "Device.Pin");
            AutomationProperties.SetAutomationId(remove, "Device.Remove");
        }
        var menu = new MenuFlyout();
        menu.Items.Add(disconnect); menu.Items.Add(disconnectSeparator);
        if (leadingItem is not null) { menu.Items.Add(leadingItem); menu.Items.Add(new MenuFlyoutSeparator()); }
        menu.Items.Add(rename); menu.Items.Add(pinDevice); menu.Items.Add(new MenuFlyoutSeparator()); menu.Items.Add(remove);
        var alias = new TextBox { Header = L.Text("设备名称", "Device name"), MaxLength = 60 };
        var save = Ui.Button(L.Text("保存", "Save"), null, true);
        var cancel = Ui.Button(L.Text("取消", "Cancel"));
        var feedback = Ui.Text("", 12, true);
        feedback.TextWrapping = TextWrapping.Wrap;
        feedback.Visibility = Visibility.Collapsed;
        var editor = new StackPanel { Width = 248, Spacing = 10 };
        editor.Children.Add(alias); editor.Children.Add(feedback); editor.Children.Add(Ui.Row(save, cancel));
        var renameFlyout = new Flyout { Content = editor, Placement = renamePlacement };
        bool openRename = false;
        string menuLanguage = L.LanguageTag;
        void RefreshMenuState()
        {
            bool exists = TryGetDevice(number, out var current);
            bool busy = busyDevices.Contains(number);
            bool controlling = DeviceControlPolicy.CanDisconnect(shell.DeviceControlState(number));
            bool pinned = exists && UserPreferences.Current.PinRank(DevicePinKey(current)) != int.MaxValue;
            if (menuLanguage != L.LanguageTag)
            {
                menuLanguage = L.LanguageTag;
                disconnect.Text = L.Text("断开连接", "Disconnect");
                rename.Text = L.Text("重命名", "Rename");
                remove.Text = L.Text("移除设备", "Remove device");
                alias.Header = L.Text("设备名称", "Device name");
                Ui.SetButtonLabel(save, L.Text("保存", "Save"), null);
                Ui.SetButtonLabel(cancel, L.Text("取消", "Cancel"), null);
            }
            disconnect.Visibility = disconnectSeparator.Visibility = controlling ? Visibility.Visible : Visibility.Collapsed;
            disconnect.IsEnabled = controlling && !busy && !consoleDialogOpen && shell.IsReady && !uiPreview;
            pinDevice.Text = pinned ? L.Text("取消置顶", "Unpin device") : L.Text("置顶设备", "Pin device");
            pinDevice.Icon = Ui.Icon(pinned ? "pin-slash" : "pin");
            pinDevice.IsEnabled = exists && !busy && shell.IsReady && !uiPreview && !shell.Isolated;
            rename.IsEnabled = exists && !busy && shell.IsReady && !uiPreview;
            remove.IsEnabled = exists && !busy && !consoleDialogOpen && shell.IsReady && !uiPreview;
        }
        RefreshMenuState();
        if (sidebarMenu) deviceMenuRefreshers[number] = RefreshMenuState;
        else detailMenuRefresh = RefreshMenuState;
        menu.Opening += (_, _) => RefreshMenuState();
        disconnect.Click += async (_, _) => await ConfirmAndDisconnectDeviceAsync(number);
        pinDevice.Click += async (_, _) =>
        {
            if (disposed || !TryGetDevice(number, out var current) || !busyDevices.Add(number)) return;
            string pinKey = DevicePinKey(current);
            bool nextPinned = UserPreferences.Current.PinRank(pinKey) == int.MaxValue;
            RefreshMenuState();
            try
            {
                await UserPreferences.SaveAsync(p => p.WithPin(pinKey, nextPinned));
                if (!disposed) RefreshDeviceNavigation();
            }
            catch (Exception error) { if (!disposed) OnError(L.Text("置顶设置未保存：", "Could not save pin setting: ") + error.Message); }
            finally { busyDevices.Remove(number); if (!disposed) RefreshMenuState(); }
        };
        rename.Click += (_, _) => { openRename = true; menu.Hide(); };
        menu.Closed += (_, _) =>
        {
            if (!openRename) return;
            openRename = false;
            if (disposed || busyDevices.Contains(number) || !renameAnchor.IsLoaded || !TryGetDevice(number, out var current)) return;
            alias.Text = DeviceName(current);
            feedback.Visibility = Visibility.Collapsed;
            renameFlyout.ShowAt(renameAnchor);
        };
        renameFlyout.Opened += (_, _) => { alias.Focus(FocusState.Programmatic); alias.SelectAll(); };
        cancel.Click += (_, _) => renameFlyout.Hide();
        renameAnchor.Unloaded += (_, _) => { menu.Hide(); renameFlyout.Hide(); };
        async Task SaveAsync()
        {
            if (disposed || !busyDevices.Add(number)) return;
            if (!TryGetDevice(number, out var current)) { busyDevices.Remove(number); renameFlyout.Hide(); return; }
            save.IsEnabled = cancel.IsEnabled = alias.IsEnabled = false;
            RefreshMenuState();
            try
            {
                await shell.EditDeviceAsync(number, String(current, "hostKey") is { Length: > 0 } key ? key : null, alias.Text, false);
                renameFlyout.Hide();
                if (!disposed && selectedPage == "device" && selectedDevice == number) RenderPage();
            }
            catch (Exception error)
            {
                if (!disposed)
                {
                    feedback.Text = L.Text("保存失败：", "Could not save: ") + error.Message;
                    feedback.Visibility = Visibility.Visible;
                    if (!editor.IsLoaded) OnError(feedback.Text);
                }
            }
            finally
            {
                busyDevices.Remove(number);
                save.IsEnabled = cancel.IsEnabled = alias.IsEnabled = true;
                if (!disposed) RefreshMenuState();
            }
        }
        save.Click += async (_, _) => await SaveAsync();
        alias.KeyDown += async (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) { args.Handled = true; await SaveAsync(); } };
        remove.Click += async (_, _) =>
        {
            if (disposed || consoleDialogOpen || busyDevices.Contains(number) || !TryGetDevice(number, out var current)) return;
            consoleDialogOpen = true;
            RefreshMenuState();
            bool confirmed = false;
            try { confirmed = await RemovalDialog(DeviceName(current)).ShowAsync() == ContentDialogResult.Primary; }
            finally { consoleDialogOpen = false; if (!disposed) RefreshMenuState(); }
            if (!confirmed || disposed || !busyDevices.Add(number)) return;
            if (!TryGetDevice(number, out var latest)) { busyDevices.Remove(number); return; }
            RefreshMenuState();
            try
            {
                await shell.EditDeviceAsync(number, String(latest, "hostKey") is { Length: > 0 } key ? key : null, null, true);
                if (!disposed && selectedDevice == number) { selectedDevice = null; selectedPage = "connect"; RenderPage(); }
            }
            catch (Exception error) { if (!disposed) OnError(L.Text("移除失败：", "Could not remove: ") + error.Message); }
            finally { busyDevices.Remove(number); if (!disposed) RefreshMenuState(); }
        };
        return menu;
    }
    private void RenderDeviceDetail(StackPanel heading, TextBlock title)
    {
        var item = SelectedDevice(); var body = new StackPanel { Spacing = 16 }; string number = String(item, "code");
        body.Children.Add(Ui.Text(string.Join(" · ", new[] { String(item, "name"), String(item, "os"), number.Length == 6 ? number[..3] + " " + number[3..] : number }.Where(x => x.Length > 0)), 13, true));
        body.Children.Add(BuildDeviceSnapshot(item));
        var term = deviceTerminal = new MenuFlyoutItem { Text = L.Text("远程终端", "Remote terminal"), Icon = Ui.Icon("terminal") }; term.Click += async (_, _) => await OpenMetadataDeviceAsync(true);
        var more = new Button { Content = Ui.Icon("ellipsis-vertical") };
        more.Flyout = BuildDeviceManagementMenu(number, more, Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom, sidebarMenu: false, leadingItem: term);
        ToolTipService.SetToolTip(more, L.Text("更多操作", "More actions"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(more, L.Text("更多操作", "More actions"));
        heading.Children.Remove(title);
        title.VerticalAlignment = VerticalAlignment.Center;
        heading.Children.Insert(0, Ui.Row(SectionIcon(DevicePlatformIcon(String(item, "os"))), title, more));
        page.Children.Add(Surface(body));
        RefreshDeviceMetadataView();
    }
    private ContentDialog RemovalDialog(string name) => new() { XamlRoot = root.XamlRoot, Title = L.Text("移除设备？", "Remove device?"), Content = L.Format("将“{0}”从我的设备中移除。", "Remove “{0}” from My devices.", name), PrimaryButtonText = "移除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };

}
