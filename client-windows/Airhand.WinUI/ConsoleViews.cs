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
    private readonly TextBlock hostState = Ui.Text("正在连接服务器…", 11, true);
    private readonly Button stopSharingButton = Ui.Button("停止共享", "xmark");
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
                Title = "停止共享本机？",
                Content = $"当前有 {shell.HostControllers} 个控制端正在连接本机，停止共享将立即断开全部远控会话。",
                PrimaryButtonText = "停止共享",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close
            };
            confirmed = await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally { consoleDialogOpen = false; }
        if (confirmed && !disposed) await shell.StopSharingAsync();
    }
    private readonly TextBlock qualityDescription = Ui.Text("", 11, true);
    private readonly StackPanel pairingArea = new() { Spacing = 6, Visibility = Visibility.Collapsed };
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
        brandText.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "  远程桌面", FontSize = 12 });
        var brand = Ui.Row(Ui.Logo(22), brandText);
        brand.Margin = new Thickness(16, 0, 0, 0); titlebar.Children.Add(brand);
        var serverButton = new Button { Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Content = Ui.Row(Ui.Icon("globe", 14), server), Height = 32, MinHeight = 0, Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(serverButton, "服务器连接状态");
        Grid.SetColumn(serverButton, 2); titlebar.Children.Add(serverButton);
        var minimize = ConsoleCaptionButton("minus", "最小化");
        var closeWindow = ConsoleCaptionButton("xmark", "收起控制台");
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
            content.Children.Add(Ui.Text("服务器连接", 16));
            var state = Ui.Text(server.Text, 13); content.Children.Add(state);
            var latency = Ui.Text("—", 13);
            var latencyRow = new Grid { ColumnSpacing = 12 };
            latencyRow.ColumnDefinitions.Add(new ColumnDefinition());
            latencyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            latencyRow.Children.Add(Ui.Text("本机到中转延迟", 13));
            Grid.SetColumn(latency, 1); latencyRow.Children.Add(latency); content.Children.Add(latencyRow);
            if (shell.ServerStatus.TechnicalDetail is { } detail) content.Children.Add(new Expander { Header = "技术详情（含服务器地址）", Content = new TextBox { Text = detail, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true }, HorizontalAlignment = HorizontalAlignment.Stretch });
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
                        latency.Text = ms is not double measured ? "暂无数据" : measured < 1 ? "<1 ms" : $"{measured:0} ms";
                }
                catch (Exception) { if (open && !disposed) latency.Text = shell.ServerConnected ? "暂无数据" : "未连接"; }
                finally { reading = false; }
            }
            void ConnectionChanged()
            {
                state.Text = shell.IsReady ? shell.ServerStatus.Caption : "尚未启动连接核心";
                if (!shell.ServerConnected) latency.Text = "未连接";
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
    private static Button ConsoleCaptionButton(string iconName, string name)
    {
        var button = new Button { Content = Ui.Icon(iconName, 12), Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Width = 46, Height = ConsoleTitleHeight, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), CornerRadius = new CornerRadius(0),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(button, name); AutomationProperties.SetName(button, name);
        return button;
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
        var text = new StackPanel { Spacing = 3 }; var name = Ui.Text(title, 16); name.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; text.Children.Add(name); text.Children.Add(Ui.Text(description, 12, true));
        var grid = new Grid { ColumnSpacing = 12 }; grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(SectionIcon(iconName)); Grid.SetColumn(text, 1); grid.Children.Add(text); return grid;
    }
    private void BuildConnectionCard()
    {
        var stack = new StackPanel { Spacing = 12 };
        stack.Children.Add(SectionHeading("thunderbolt", "连接到远程电脑", "输入对方的控制码，或粘贴连接邀请。"));
        outgoingBlockedBar = new InfoBar { IsClosable = false, IsOpen = false, Severity = InfoBarSeverity.Warning, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(outgoingBlockedBar, "Console.OutgoingBlocked");
        stack.Children.Add(outgoingBlockedBar);
        var field = new Grid { ColumnSpacing = 8 };
        field.ColumnDefinitions.Add(new ColumnDefinition());
        field.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        code.PlaceholderText = "6 位控制码或连接邀请";
        AutomationProperties.SetName(code, "控制码或连接邀请");
        AutomationProperties.SetHelpText(code, "输入 6 位控制码或粘贴邀请，按 Enter 连接桌面。");
        connect.Style = (Style)Application.Current.Resources["AccentButtonStyle"]; connect.Height = 40;
        Ui.SetButtonLabel(connect, "连接桌面", "display");
        field.Children.Add(code); Grid.SetColumn(connect, 1); field.Children.Add(connect); stack.Children.Add(field);
        AutomationProperties.SetLiveSetting(importFeedback, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        importFeedback.Visibility = Visibility.Collapsed;
        var expand = Ui.Button("填写配对码（可选）"); expand.FontSize = 12; expand.BorderThickness = new Thickness(0); expand.Padding = new Thickness(0, 2, 0, 2); expand.Background = new SolidColorBrush(Colors.Transparent);
        expand.Click += (_, _) => { pairingArea.Visibility = Visibility.Visible; pairing.Focus(FocusState.Programmatic); }; draftButtons.Add(expand);
        stack.Children.Add(expand); stack.Children.Add(importFeedback);
        pairing.Header = null; AutomationProperties.SetName(pairing, "配对码");
        pairingArea.Children.Add(Ui.Text("配对码", 12)); pairingArea.Children.Add(pairing); pairingArea.Children.Add(Ui.Text("首次连接时，填写对方提供的 6 位配对码。", 11, true)); stack.Children.Add(pairingArea);
        var quality = new StackPanel { Spacing = 8 };
        qualityChoices.ItemsSource = ConnectionQuality.Presets.Select(p => p.Name).Append("自定义").ToArray();
        qualityChoices.SelectedIndex = customSelected ? ConnectionQuality.Presets.Length : ConnectionQuality.MatchPreset(draftQuality);
        qualityChoices.SelectionChanged += (_, _) =>
        {
            int index = qualityChoices.SelectedIndex;
            if (index < 0 || syncingQuality) return;
            draftQualityEdited = true;
            customSelected = index == ConnectionQuality.Presets.Length;
            draftQuality = customSelected ? lastCustom : ConnectionQuality.Presets[index];
            RenderQuality();
        };
        quality.Children.Add(qualityChoices); quality.Children.Add(qualityDescription); BuildCustomQuality(); quality.Children.Add(customQuality);
        qualityExpander.Content = quality; stack.Children.Add(qualityExpander); RenderQuality();
        var more = Ui.Button("更多操作", "ellipsis-vertical"); more.Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
        var menu = new MenuFlyout(); menu.Items.Add(terminal); more.Flyout = menu; stack.Children.Add(more);
        connectCard = Surface(stack, true);
    }
    private readonly RadioButtons qualityChoices = new() { MaxColumns = 3, Header = "画质预设" };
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
        var resolution = new ComboBox { Header = "传输分辨率上限", ItemsSource = ConnectionQuality.DraftResolutionLabels, SelectedIndex = Array.IndexOf(ConnectionQuality.Resolutions, lastCustom.MaxShort), HorizontalAlignment = HorizontalAlignment.Stretch };
        int[] dimensions = [720, 1080, 1440, 2160, 0];
        var fps = new NumberBox { Header = "帧率 (fps)", Minimum = 1, Maximum = 120, Value = lastCustom.Fps, SmallChange = 1 };
        var bitrate = new NumberBox { Header = "码率上限 (Mbps)", Minimum = .1, Maximum = 100, Value = lastCustom.BitrateKbps / 1000d, SmallChange = .1 };
        var adaptive = new ToggleSwitch { Header = "自适应码率", IsOn = lastCustom.Adaptive };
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
        qualityExpander.Header = "画质：" + draftQuality.Name;
        customQuality.Visibility = customSelected ? Visibility.Visible : Visibility.Collapsed;
        var (quality, preserveCodec) = CurrentDraft();
        var effective = CodecPolicy.ForConnection(quality, shell.Decoders, preserveCodec);
        qualityDescription.Text = draftQuality.Description + (shell.IsReady ? " · 首选 " + CodecPolicy.Label(effective.Codec) : "");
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
        importFeedback.Text = "已填入控制码和配对信息，确认后点击连接。"; importFeedback.Visibility = Visibility.Visible; if (!offscreenConsolePreview) code.Focus(FocusState.Programmatic);
    }
    private void ShowInvitationError(string reason)
    {
        importFeedback.Text = reason;
        importFeedback.Visibility = Visibility.Visible;
    }
    private void ClearInvitationError()
    {
        importFeedback.Text = "";
        importFeedback.Visibility = Visibility.Collapsed;
    }
    private void BuildHostCard()
    {
        var stack = new StackPanel { Spacing = 14 }; stack.Children.Add(SectionHeading("display", "允许连接本机", "将下面的号码提供给需要连接本机的人"));
        Border Number(string title, TextBlock number, params Button[] buttons)
        {
            var body = new StackPanel { Spacing = 4 }; body.Children.Add(Ui.Text(title, 12, true)); number.FontSize = 28; number.FontFamily = new FontFamily("Cascadia Mono, Consolas"); number.Height = 44; number.VerticalAlignment = VerticalAlignment.Center; body.Children.Add(number); body.Children.Add(Ui.Row(buttons));
            foreach (var button in buttons) { hostButtons.Add(button); button.FontSize = 11; button.Padding = new Thickness(7, 4, 7, 4); button.MinHeight = 28; }
            return new Border { Child = body, Padding = new Thickness(16, 12, 16, 12), CornerRadius = new CornerRadius(8), Style = (Style)Application.Current.Resources["ConsoleInsetStyle"] };
        }
        var copy = Ui.Button("复制", "copy"); copy.Click += async (_, _) => await CopyFeedbackAsync(copy, () => shell.HostCode?.ToString("000000") ?? throw new InvalidOperationException("控制码暂不可用"));
        var show = Ui.Button("显示", "eye"); show.Click += (_, _) => { revealPairing = !revealPairing; shell.RevealPairing(revealPairing); localPairing.Text = revealPairing ? shell.HostPairing ?? "正在读取…" : "••• •••"; Ui.SetButtonLabel(show, revealPairing ? "隐藏" : "显示", revealPairing ? "eye-slash" : "eye"); };
        var copyPairing = Ui.Button("复制", "copy"); copyPairing.Click += async (_, _) => await CopyPairingAsync(copyPairing, false);
        stack.Children.Add(Number("本机控制码", localCode, copy)); stack.Children.Add(Number("配对码", localPairing, show, copyPairing));
        stopSharingButton.Visibility = shell.HostControllers > 0 ? Visibility.Visible : Visibility.Collapsed;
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
        var share = Ui.Button("复制连接码", "link"); hostButtons.Add(share); share.Click += async (_, _) => await CopyPairingAsync(share, true); stack.Children.Add(share); stack.Children.Add(Ui.Text("仅向你信任的人分享控制码和配对码。", 11, true));
        hostCard = Surface(stack, true);
    }
    private async Task CopyFeedbackAsync(Button button, Func<string> value)
    {
        if (!copying.Add(button)) return;
        object previous = button.Content; button.IsEnabled = false;
        try { var data = new DataPackage(); data.SetText(value()); Clipboard.SetContent(data); button.Content = Ui.Row(Ui.Icon("check", 15), Ui.Text("已复制")); await Task.Delay(2000); }
        catch (Exception error) { if (!disposed) notice.Text = "复制失败：" + error.Message; }
        finally { copying.Remove(button); if (!disposed) { button.Content = previous; button.IsEnabled = true; UpdateState(); if (!uiPreview) UpdateSettingsHost(shell.HostSnapshot); } }
    }
    private async Task CopyPairingAsync(Button button, bool invitation)
    {
        if (!copying.Add(button)) return;
        object previous = button.Content; button.IsEnabled = false;
        try
        {
            var info = await shell.ReadPairingAsync(revealPairing); if (disposed) return;
            var data = new DataPackage(); data.SetText(invitation ? $"airhand://connect?code={info.Code}&pairing={info.Pairing}" : info.Pairing); Clipboard.SetContent(data); button.Content = Ui.Row(Ui.Icon("check", 15), Ui.Text("已复制")); await Task.Delay(2000);
        }
        catch (Exception error) { if (!disposed) notice.Text = "复制失败：" + error.Message; }
        finally { copying.Remove(button); if (!disposed) { button.Content = previous; button.IsEnabled = true; UpdateState(); if (!uiPreview) UpdateSettingsHost(shell.HostSnapshot); } }
    }
    private void LayoutWorkspace()
    {
        double width = root.ActualWidth; double sidebarWidth = width <= 850 ? 190 : 224;
        root.ColumnDefinitions[0].Width = new GridLength(terminalFullscreen ? 0 : sidebarWidth);
        if (workspaceTitlebar is not null) workspaceTitlebar.ColumnDefinitions[0].Width = new GridLength(sidebarWidth);
        if (workspaceNavigation is not null) { workspaceNavigation.OpenPaneLength = sidebarWidth; workspaceNavigation.IsPaneVisible = !terminalFullscreen; }
    }
    private static void Detach(FrameworkElement? element) { if (element?.Parent is Panel parent) parent.Children.Remove(element); }
    private void RenderWorkspacePage()
    {
        if (selectedPage == "local") selectedPage = "connect";
        detailMenuRefresh = null;
        if (settingsReveal) { settingsReveal = false; shell.RevealPairing(false); if (settingsPairing is not null) settingsPairing.Text = "••• •••"; }
        terminalHost.Visibility = Visibility.Collapsed; if (home is not null) home.Visibility = Visibility.Visible;
        if (home is not null) home.Style = selectedDevice is not null ? (Style)Application.Current.Resources["ConsoleDevicePageStyle"] : null;
        foreach (var item in terminalHost.Children.OfType<TerminalPane>()) item.SetSelected(false);
        homeCards?.Children.Clear();
        Detach(connectCard); Detach(hostCard); Detach(setupCard); page.Children.Clear(); homeCards = null;
        SyncConsoleNavigation();
        string title = selectedDevice is not null ? DeviceName(SelectedDevice()) : selectedPage == "settings" ? "设置" : "远程连接";
        var heading = new StackPanel { Spacing = 9, Margin = new Thickness(0, 0, 0, 6) }; var headingText = Ui.Text(title, selectedPage == "settings" ? 24 : 27); headingText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; heading.Children.Add(headingText);
        if (selectedDevice is null) heading.Children.Add(Ui.Text( selectedPage == "settings" ? "管理 Airhand 的外观与本机设置。" : "连接你的设备，或让其他设备连接本机。", 13, true)); page.Children.Add(heading);
        if (!uiPreview && !shell.Development && !shell.IsReady) page.Children.Add(BuildSetupCard());
        if (selectedDevice is not null) RenderDeviceDetail(heading, headingText);
        else if (selectedPage == "connect")
        {
            homeCards = new StackPanel { Orientation = Orientation.Vertical, Spacing = 16 };
            homeCards.Children.Add(connectCard!); homeCards.Children.Add(hostCard!); page.Children.Add(homeCards); LayoutWorkspace(); page.Children.Add(Ui.Text("连接过的设备会出现在左侧，下次选择设备即可连接。", 11, true));
        }
        else RenderSettings();
        hostCard!.MaxWidth = double.PositiveInfinity;
        UpdateState();
    }
    private Border BuildSetupCard()
    {
        if (setupCard is not null) return setupCard;
        var stack = new StackPanel { Spacing = 12 }; stack.Children.Add(Ui.Text("配置与身份", 16)); stack.Children.Add(config);
        var browse = Ui.Button("选择已有配置文件", "folder-open"); browse.Click += async (_, _) =>
        {
            try { var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(AppWindow.Id); picker.FileTypeFilter.Add(".toml"); var file = await picker.PickSingleFileAsync(); if (!disposed && file is not null) config.Text = file.Path; }
            catch (Exception error) { if (!disposed) notice.Text = error.Message; }
        };
        var load = Ui.Button("加载配置并启动", null, true); load.IsEnabled = !shell.IsReady;
        load.Click += async (_, _) => { load.IsEnabled = false; config.IsReadOnly = true; browse.IsEnabled = false; try { await shell.LoadAsync(config.Text); if (!disposed) RenderPage(); } catch (Exception error) { if (!disposed) { notice.Text = error.Message; load.IsEnabled = true; config.IsReadOnly = false; browse.IsEnabled = true; } } };
        config.IsReadOnly = shell.IsReady; if (shell.IsReady) config.Text = shell.ConfigPath;
        stack.Children.Add(Ui.Row(browse, load)); stack.Children.Add(Ui.Text("复用现有 config.toml 中的身份与配对，不创建另一套身份。", 12, true)); setupCard = Surface(stack, true); return setupCard;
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
                PrimaryButtonText = "断开连接",
                CloseButtonText = "取消",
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
        catch (Exception error) { if (!disposed) OnError("断开连接失败：" + error.Message); }
        finally { busyDevices.Remove(number); }
    }
    private MenuFlyout BuildDeviceManagementMenu(string number, FrameworkElement renameAnchor,
        Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode renamePlacement, bool sidebarMenu, MenuFlyoutItem? leadingItem = null)
    {
        var disconnect = new MenuFlyoutItem { Text = "断开连接", Icon = Ui.Icon("link-slash") };
        var disconnectSeparator = new MenuFlyoutSeparator();
        var rename = new MenuFlyoutItem { Text = "重命名", Icon = Ui.Icon("pencil") };
        var pinDevice = new MenuFlyoutItem();
        var remove = new MenuFlyoutItem { Text = "移除设备", Icon = Ui.Icon("trash-bin") };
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
        var alias = new TextBox { Header = "设备名称", MaxLength = 60 };
        var save = Ui.Button("保存", null, true);
        var cancel = Ui.Button("取消");
        var feedback = Ui.Text("", 12, true);
        feedback.TextWrapping = TextWrapping.Wrap;
        feedback.Visibility = Visibility.Collapsed;
        var editor = new StackPanel { Width = 248, Spacing = 10 };
        editor.Children.Add(alias); editor.Children.Add(feedback); editor.Children.Add(Ui.Row(save, cancel));
        var renameFlyout = new Flyout { Content = editor, Placement = renamePlacement };
        bool openRename = false;
        void RefreshMenuState()
        {
            bool exists = TryGetDevice(number, out var current);
            bool busy = busyDevices.Contains(number);
            bool controlling = DeviceControlPolicy.CanDisconnect(shell.DeviceControlState(number));
            bool pinned = exists && UserPreferences.Current.PinRank(DevicePinKey(current)) != int.MaxValue;
            disconnect.Visibility = disconnectSeparator.Visibility = controlling ? Visibility.Visible : Visibility.Collapsed;
            disconnect.IsEnabled = controlling && !busy && !consoleDialogOpen && shell.IsReady && !uiPreview;
            pinDevice.Text = pinned ? "取消置顶" : "置顶设备";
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
            catch (Exception error) { if (!disposed) OnError("置顶设置未保存：" + error.Message); }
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
                    feedback.Text = "保存失败：" + error.Message;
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
            catch (Exception error) { if (!disposed) OnError("移除失败：" + error.Message); }
            finally { busyDevices.Remove(number); if (!disposed) RefreshMenuState(); }
        };
        return menu;
    }
    private void RenderDeviceDetail(StackPanel heading, TextBlock title)
    {
        var item = SelectedDevice(); var body = new StackPanel { Spacing = 16 }; string number = String(item, "code");
        body.Children.Add(Ui.Text(string.Join(" · ", new[] { String(item, "name"), String(item, "os"), number.Length == 6 ? number[..3] + " " + number[3..] : number }.Where(x => x.Length > 0)), 13, true));
        body.Children.Add(BuildDeviceSnapshot(item));
        var term = deviceTerminal = new MenuFlyoutItem { Text = "远程终端", Icon = Ui.Icon("terminal") }; term.Click += async (_, _) => await OpenMetadataDeviceAsync(true);
        var more = new Button { Content = Ui.Icon("ellipsis-vertical") };
        more.Flyout = BuildDeviceManagementMenu(number, more, Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom, sidebarMenu: false, leadingItem: term);
        ToolTipService.SetToolTip(more, "更多操作");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(more, "更多操作");
        heading.Children.Remove(title);
        title.VerticalAlignment = VerticalAlignment.Center;
        heading.Children.Insert(0, Ui.Row(SectionIcon(DevicePlatformIcon(String(item, "os"))), title, more));
        page.Children.Add(Surface(body));
        RefreshDeviceMetadataView();
    }
    private ContentDialog RemovalDialog(string name) => new() { XamlRoot = root.XamlRoot, Title = "移除设备？", Content = $"将“{name}”从我的设备中移除。", PrimaryButtonText = "移除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };

}
