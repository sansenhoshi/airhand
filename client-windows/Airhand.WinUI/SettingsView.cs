using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Airhand.WinUI;

internal sealed partial class ConsoleWindow
{
    private int settingsGeneration;
    private ToggleSwitch? autostartSetting, lockOnEndSetting, terminalSetting;
    private TextBlock? settingsCode, settingsPairing, settingsHostState;
    private readonly List<Button> settingsHostButtons = [];
    private readonly List<RadioButton> settingsSourceChoices = [];
    private ComboBox? settingsQualityChoice;
    private NumberBox? settingsDefaultFps, settingsDefaultBitrate;
    private TextBlock? settingsServerAddress;
    private TextBlock? settingsNetworkState;
    private bool updatingSettings, settingsHostBusy, settingsLoaded, settingsReveal;
    private bool SettingsAlive(int generation) => !disposed && selectedPage == "settings" && generation == settingsGeneration;
    private StackPanel SettingsCard(string iconName, string title, string detail)
    {
        var stack = new StackPanel { Spacing = 14 }; stack.Children.Add(SectionHeading(iconName, title, detail)); page.Children.Add(Surface(stack, true)); return stack;
    }
    private void RenderSettings()
    {
        int generation = ++settingsGeneration; settingsLoaded = false; settingsHostBusy = false; settingsReveal = false; settingsHostButtons.Clear(); settingsSourceChoices.Clear();
        var appearance = SettingsCard("palette", "外观", "主题同步到所有 Airhand 窗口，下次启动继续使用");
        var themes = new ComboBox { Header = "主题", IsEnabled = !uiPreview, HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = new[] { "跟随系统", "浅色", "深色" }, SelectedIndex = Ui.Theme == ElementTheme.Light ? 1 : Ui.Theme == ElementTheme.Dark ? 2 : 0 };
        appearance.Children.Add(themes); bool restoringTheme = false;
        themes.SelectionChanged += async (_, _) =>
        {
            if (restoringTheme || themes.SelectedIndex < 0) return;
            var previous = Ui.Theme; var next = themes.SelectedIndex == 1 ? ElementTheme.Light : themes.SelectedIndex == 2 ? ElementTheme.Dark : ElementTheme.Default;
            themes.IsEnabled = false; Ui.SetTheme(next);
            try { await UserPreferences.SaveAsync(p => p with { Theme = next == ElementTheme.Light ? "light" : next == ElementTheme.Dark ? "dark" : "system" }); }
            catch (Exception error) { Ui.SetTheme(previous); restoringTheme = true; themes.SelectedIndex = previous == ElementTheme.Light ? 1 : previous == ElementTheme.Dark ? 2 : 0; restoringTheme = false; if (SettingsAlive(generation)) notice.Text = "主题保存失败：" + error.Message; }
            finally { themes.IsEnabled = true; }
        };
        if (UserPreferences.LoadError is { } problem) appearance.Children.Add(Ui.Text(problem, 12, true));
        var releaseKeys = new ComboBox { Header = "将远程键鼠释放到本机", ItemsSource = UserPreferences.ReleaseKeys.Select(key => "Ctrl+Alt+" + key).ToArray(),
            SelectedIndex = Array.IndexOf(UserPreferences.ReleaseKeys, UserPreferences.Current.ReleaseKey), IsEnabled = !uiPreview };
        AutomationProperties.SetAutomationId(releaseKeys, "Settings.ReleaseShortcut");
        appearance.Children.Add(releaseKeys);
        bool savingShortcut = false;
        releaseKeys.SelectionChanged += async (_, _) =>
        {
            if (savingShortcut || releaseKeys.SelectedIndex < 0 || uiPreview) return;
            savingShortcut = true; releaseKeys.IsEnabled = false;
            string key = UserPreferences.ReleaseKeys[releaseKeys.SelectedIndex];
            try { await UserPreferences.SaveAsync(p => p with { ReleaseKey = key }); }
            catch (Exception error) { releaseKeys.SelectedIndex = Array.IndexOf(UserPreferences.ReleaseKeys, UserPreferences.Current.ReleaseKey); if (SettingsAlive(generation)) notice.Text = "释放快捷键未保存：" + error.Message; }
            finally { savingShortcut = false; releaseKeys.IsEnabled = true; }
        };
        if (shell.Development || uiPreview) BuildSourceSettings(generation);

        var local = SettingsCard("display", "本机", "本机名称只读；运行设置以被控端实际保存的结果为准");
        var hostName = Ui.Text(Environment.MachineName, 13); local.Children.Add(hostName);
        if (!shell.Development)
        {
            autostartSetting = new ToggleSwitch { Header = "开机自动启动", IsEnabled = false };
            local.Children.Add(autostartSetting);
            autostartSetting.Toggled += async (_, _) => await SaveAutostartToggleAsync(generation);
        }
        else autostartSetting = null;
        lockOnEndSetting = new ToggleSwitch { Header = "结束远程后锁屏", IsEnabled = false };
        terminalSetting = new ToggleSwitch { Header = "允许远程终端", IsEnabled = false };
        local.Children.Add(lockOnEndSetting); local.Children.Add(terminalSetting);
        settingsHostState = Ui.Text(shell.IsReady ? "正在读取本机状态…" : "选择运行模式并启动后，可读取本机设置。", 12, true); local.Children.Add(settingsHostState);
        local.Children.Add(Ui.Text("已授权设备", 16));
        authorizedDevices = new StackPanel { Spacing = 10 };
        local.Children.Add(authorizedDevices);
        RefreshAuthorizedDevices(shell.HostSnapshot);
        lockOnEndSetting.Toggled += async (_, _) => await SaveHostToggleAsync(lockOnEndSetting, false, generation);
        terminalSetting.Toggled += async (_, _) => await SaveHostToggleAsync(terminalSetting, true, generation);

        var numbers = SettingsCard("key", "号码管理", "配对码仅提供给你信任的人；更换控制码需要再次确认");
        settingsCode = Ui.Text("— — —", 25); settingsCode.IsTextSelectionEnabled = true;
        numbers.Children.Add(Ui.Text("本机控制码", 12, true)); numbers.Children.Add(settingsCode);
        var copyCode = Ui.Button("复制控制码", "copy"); copyCode.Click += async (_, _) => await CopyFeedbackAsync(copyCode, () => shell.HostCode?.ToString("000000") ?? throw new InvalidOperationException("控制码不可用"));
        var newCode = Ui.Button("更换控制码"); newCode.Click += async (_, _) => await ChangeHostNumberAsync(false, generation);
        numbers.Children.Add(Ui.Row(copyCode, newCode));
        settingsPairing = Ui.Text("••• •••", 22); numbers.Children.Add(Ui.Text("配对码", 12, true)); numbers.Children.Add(settingsPairing);
        var reveal = Ui.Button("显示", "eye"); reveal.Click += async (_, _) =>
        {
            if (settingsReveal) { settingsReveal = false; shell.RevealPairing(false); settingsPairing.Text = "••• •••"; Ui.SetButtonLabel(reveal, "显示", "eye"); return; }
            reveal.IsEnabled = false;
            try { var info = await shell.ReadPairingAsync(true); if (SettingsAlive(generation)) { settingsReveal = true; settingsPairing.Text = info.Pairing; Ui.SetButtonLabel(reveal, "隐藏", "eye-slash"); } else shell.RevealPairing(false); }
            catch (Exception error) { if (SettingsAlive(generation)) notice.Text = error.Message; }
            finally { if (SettingsAlive(generation)) UpdateSettingsHost(shell.HostSnapshot); }
        };
        var copyPairing = Ui.Button("复制配对码", "copy"); copyPairing.Click += async (_, _) => { bool visible = revealPairing; revealPairing = settingsReveal; try { await CopyPairingAsync(copyPairing, false); } finally { revealPairing = visible; } };
        var newPairing = Ui.Button("更换配对码"); newPairing.Click += async (_, _) => await ChangeHostNumberAsync(true, generation);
        numbers.Children.Add(Ui.Row(reveal, copyPairing)); numbers.Children.Add(newPairing);
        settingsHostButtons.AddRange(new Button[] { copyCode, newCode, reveal, copyPairing, newPairing });
        foreach (var b in settingsHostButtons) b.IsEnabled = false;

        BuildDefaultQualitySettings(generation);
        var network = SettingsCard("globe", "网络", "服务器变更会同时影响本机被控端与此控制台；强制中转影响当前及之后的连接");
        network.Children.Add(Ui.Text(shell.IsReady ? "正在读取网络设置…" : "启动所选模式后可配置服务器和强制中转。", 12, true));
        var about = SettingsCard("circle-info", "版本与更新", "点击按钮手动检查 GitHub 新版本，不会在后台自动检测");
        var version = Ui.Text(shell.Development ? "Airhand · WinUI 源码测试版" : "版本：正在读取…", 13);
        var checkUpdate = Ui.Button("检查更新", "arrows-rotate-right"); checkUpdate.IsEnabled = false;
        var updateStatus = Ui.Text("尚未检查更新。", 12, true);
        var openDownload = Ui.Button("前往下载", null, true); openDownload.Visibility = Visibility.Collapsed;
        string? currentVersion = null;
        string updateRepo = "sansenhoshi/airhand";
        Uri? pendingDownload = null;
        about.Children.Add(version); about.Children.Add(Ui.Row(checkUpdate, openDownload)); about.Children.Add(updateStatus);
        openDownload.Click += async (_, _) =>
        {
            if (pendingDownload is null || !SettingsAlive(generation)) return;
            try
            {
                if (!await Windows.System.Launcher.LaunchUriAsync(pendingDownload) && SettingsAlive(generation))
                    updateStatus.Text = "无法打开浏览器。";
            }
            catch (Exception error)
            {
                if (SettingsAlive(generation)) updateStatus.Text = "无法打开浏览器：" + error.Message;
            }
        };
        checkUpdate.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(currentVersion) || shell.Development || uiPreview || !SettingsAlive(generation)) return;
            checkUpdate.IsEnabled = false; openDownload.Visibility = Visibility.Collapsed; updateStatus.Text = "正在检查更新…";
            pendingDownload = null;
            try
            {
                var result = await UpdateChecker.CheckLatestAsync(updateRepo, currentVersion);
                if (!SettingsAlive(generation)) return;
                if (result.HasUpdate)
                {
                    pendingDownload = result.DownloadUri;
                    updateStatus.Text = $"发现新版本 {result.LatestTag}，点击“前往下载”查看。";
                    openDownload.Visibility = Visibility.Visible;
                }
                else updateStatus.Text = $"未发现比当前版本更新的发布（最新发布 {result.LatestTag}）。";
            }
            catch (OperationCanceledException) { if (SettingsAlive(generation)) updateStatus.Text = "检查更新超时，请重试。"; }
            catch (Exception error) { if (SettingsAlive(generation)) updateStatus.Text = "检查更新失败：" + error.Message; }
            finally { if (SettingsAlive(generation)) checkUpdate.IsEnabled = !shell.Development && !uiPreview; }
        };
        if (uiPreview)
        {
            Apply(JsonSerializer.SerializeToElement(new { version = "UI fixture", hostName = "UI-PREVIEW", lockOnEnd = true, remoteTerminal = false, forceRelay = false, server = new { server = "127.0.0.1:4433", fingerprint = "", remembered = (string?)null, defaultServer = "127.0.0.1:4433", defaultFingerprint = "" } }));
        }
        else if (shell.IsReady) _ = Load(); else version.Text = "版本信息将在核心启动后显示";
        async Task Load()
        {
            try { var value = await shell.ReadSettingsAsync(); if (SettingsAlive(generation)) Apply(value); }
            catch (Exception error)
            {
                if (!SettingsAlive(generation)) return;
                while (network.Children.Count > 1) network.Children.RemoveAt(1);
                network.Children.Add(Ui.Text("设置读取失败：" + error.Message, 12, true));
            }
        }
        void Apply(JsonElement value)
        {
            hostName.Text = value.GetProperty("hostName").GetString() is { Length: > 0 } name ? name : "本机";
            currentVersion = value.GetProperty("version").GetString(); version.Text = "Airhand " + currentVersion;
            if (value.TryGetProperty("updateRepo", out var repo) && repo.ValueKind == JsonValueKind.String)
                updateRepo = repo.GetString() ?? updateRepo;
            checkUpdate.IsEnabled = !shell.Development && !uiPreview && !string.IsNullOrWhiteSpace(currentVersion);
            updatingSettings = true;
            if (autostartSetting is not null) autostartSetting.IsOn = NullableBool(value, "autostart") == true;
            lockOnEndSetting.IsOn = NullableBool(value, "lockOnEnd") == true; terminalSetting.IsOn = NullableBool(value, "remoteTerminal") == true; updatingSettings = false;
            settingsLoaded = true; UpdateSettingsHost(uiPreview ? value : shell.HostSnapshot);
            BuildNetworkSettings(network, value, generation);
        }
    }
    private static bool? NullableBool(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) && item.ValueKind is JsonValueKind.True or JsonValueKind.False ? item.GetBoolean() : null;
    private void UpdateSettingsHost(JsonElement value)
    {
        if (selectedPage != "settings" || lockOnEndSetting is null || terminalSetting is null || !settingsLoaded) return;
        bool? auto = NullableBool(value, "autostart"), locked = NullableBool(value, "lockOnEnd"), remote = NullableBool(value, "remoteTerminal");
        if (!settingsHostBusy)
        {
            updatingSettings = true;
            if (autostartSetting is not null && auto.HasValue) autostartSetting.IsOn = auto.Value;
            lockOnEndSetting.IsOn = locked == true; terminalSetting.IsOn = remote == true;
            updatingSettings = false;
        }
        if (autostartSetting is not null) autostartSetting.IsEnabled = auto.HasValue && !shell.Development && !settingsHostBusy && !uiPreview;
        lockOnEndSetting.IsEnabled = locked.HasValue && !settingsHostBusy && !uiPreview;
        terminalSetting.IsEnabled = remote.HasValue && !settingsHostBusy && !uiPreview;
        foreach (var button in settingsHostButtons) button.IsEnabled = locked.HasValue && shell.HostCode.HasValue && !settingsHostBusy && !copying.Contains(button) && !uiPreview;
        if (settingsCode is not null) settingsCode.Text = shell.HostCode?.ToString("000 000") ?? "— — —";
        if (settingsPairing is not null) settingsPairing.Text = settingsReveal ? shell.HostPairing ?? "正在读取…" : "••• •••";
        if (settingsHostState is not null) settingsHostState.Text = !locked.HasValue ? "本机设置暂不可用：可能未启用被控端，或尚未收到服务状态。" : NullableBool(value, "pairingLocked") == true ? "配对已暂停；更换配对码后恢复。" : shell.HostConnected ? "本机被控端在线" : "本机被控端正在连接服务器…";
    }
    private async Task SaveAutostartToggleAsync(int generation)
    {
        if (autostartSetting is null || updatingSettings || !settingsLoaded || settingsHostBusy || uiPreview || shell.Development || !SettingsAlive(generation)) return;
        bool on = autostartSetting.IsOn; settingsHostBusy = true; UpdateSettingsHost(shell.HostSnapshot);
        try { await shell.SetAutostartAsync(on); }
        catch (Exception error) { if (SettingsAlive(generation)) notice.Text = "开机自动启动保存失败：" + error.Message; }
        finally { if (SettingsAlive(generation)) { settingsHostBusy = false; UpdateSettingsHost(shell.HostSnapshot); } }
    }
    private async Task SaveHostToggleAsync(ToggleSwitch toggle, bool terminal, int generation)
    {
        if (updatingSettings || !settingsLoaded || settingsHostBusy || uiPreview || !SettingsAlive(generation)) return;
        bool on = toggle.IsOn; settingsHostBusy = true; UpdateSettingsHost(shell.HostSnapshot);
        try { if (terminal) await shell.SetRemoteTerminalAsync(on); else await shell.SetLockOnEndAsync(on); }
        catch (Exception error) { if (SettingsAlive(generation)) notice.Text = "保存失败：" + error.Message; }
        finally { if (SettingsAlive(generation)) { settingsHostBusy = false; UpdateSettingsHost(shell.HostSnapshot); } }
    }
    private async Task ChangeHostNumberAsync(bool pairing, int generation)
    {
        if (settingsHostBusy || uiPreview) return;
        settingsHostBusy = true; UpdateSettingsHost(shell.HostSnapshot);
        try
        {
            if (!pairing)
            {
                var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = "更换本机控制码？", Content = "旧控制码将失效，需要将新控制码告知其他设备。身份密钥不会因此更换。", PrimaryButtonText = "更换控制码", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            }
            await shell.HostActionAsync(pairing ? "newPairing" : "newCode");
            if (settingsReveal) shell.RevealPairing(true);
        }
        catch (Exception error) { if (SettingsAlive(generation)) notice.Text = "更换失败：" + error.Message; }
        finally { if (SettingsAlive(generation)) { settingsHostBusy = false; UpdateSettingsHost(shell.HostSnapshot); } }
    }
    private void BuildSourceSettings(int generation)
    {
        var body = SettingsCard("triangle-exclamation", "源码测试模式", "原配置的被控端密钥由旧系统服务加密；在此选择测试方式。未选择前不启动连接核心。");
        string? mode = shell.NextSourceChoice?.Mode ?? shell.SourceChoice?.Mode; string group = "source-" + generation;
        var controller = new RadioButton { GroupName = group, Content = "仅控制其他设备", IsChecked = mode == "controllerOnly" };
        var host = new RadioButton { GroupName = group, Content = "同时测试本机被控端（独立测试身份）", IsChecked = mode == "testHost" };
        settingsSourceChoices.AddRange(new RadioButton[] { controller, host });
        if (uiPreview) controller.IsEnabled = host.IsEnabled = false;
        body.Children.Add(controller); body.Children.Add(Ui.Text("复用当前账户的控制端身份、设备和配对记录；不启动本机被控端。", 12, true));
        body.Children.Add(host); body.Children.Add(Ui.Text("单独创建测试配置，本机将获得新的测试控制码与配对身份。原身份和原配对数据保留在导入快照中，不会覆盖。", 12, true));
        var apply = Ui.Button(shell.SourceStarted ? "保存为下次启动模式" : "应用并启动", null, true); apply.IsEnabled = mode is not null && !uiPreview;
        var status = Ui.Text(shell.SourceStarted ? "当前进程已选择配置；更换模式后需手动退出再运行启动脚本。" : "请选择一种模式，再点击应用。", 12, true);
        controller.Checked += (_, _) => { mode = "controllerOnly"; apply.IsEnabled = !uiPreview; }; host.Checked += (_, _) => { mode = "testHost"; apply.IsEnabled = !uiPreview; };
        apply.Click += async (_, _) =>
        {
            if (mode is null || uiPreview) return;
            apply.IsEnabled = controller.IsEnabled = host.IsEnabled = false;
            try
            {
                if (mode == "testHost" && !File.Exists(new SourceRuntimeChoice(mode).Config))
                {
                    var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = "创建独立测试被控端？", Content = "新测试身份需要重新配对。原安装配置和导入快照保持不变；控制其他设备仍复用原控制端身份。", PrimaryButtonText = "创建并使用测试身份", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
                    if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                }
                bool started = await shell.ChooseSourceAsync(mode);
                if (!disposed) notice.Text = started ? "已启动所选源码测试模式。" : "已保存。请从托盘退出本源码实例，再运行项目启动脚本。";
            }
            catch (Exception error) { if (SettingsAlive(generation)) status.Text = "未启动：" + error.Message; }
            finally { if (SettingsAlive(generation)) { apply.IsEnabled = controller.IsEnabled = host.IsEnabled = true; } }
        };
        body.Children.Add(apply); body.Children.Add(status);
    }
    private void BuildDefaultQualitySettings(int generation)
    {
        var body = SettingsCard("sliders", "连接画质", "默认值仅用于新建连接草稿，不会改变现有草稿或正在连接的设备");
        var current = uiPreview ? new ConnectionQuality("自定义", 60, 8000, 1080, "UI fixture") : UserPreferences.Current.DefaultQuality; int preset = uiPreview ? -1 : ConnectionQuality.MatchPreset(current);
        var choice = new ComboBox { Header = "默认画质", ItemsSource = ConnectionQuality.Presets.Select(p => p.Name).Append("自定义").ToArray(), SelectedIndex = preset >= 0 ? preset : 5, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(choice, "默认连接画质"); body.Children.Add(choice);
        var custom = new StackPanel { Spacing = 12, Visibility = preset < 0 ? Visibility.Visible : Visibility.Collapsed };
        var resolution = new ComboBox { Header = "传输分辨率上限", ItemsSource = ConnectionQuality.DraftResolutionLabels, SelectedIndex = Array.IndexOf(ConnectionQuality.Resolutions, current.MaxShort), HorizontalAlignment = HorizontalAlignment.Stretch };
        var fps = new NumberBox { Header = "帧率 (fps)", Minimum = 1, Maximum = 120, SmallChange = 1, Value = current.Fps };
        var bitrate = new NumberBox { Header = "码率上限 (Mbps)", Minimum = .1, Maximum = 100, SmallChange = .1, Value = current.BitrateKbps / 1000d };
        settingsQualityChoice = choice; settingsDefaultFps = fps; settingsDefaultBitrate = bitrate;
        if (uiPreview) foreach (var control in new Control[] { choice, resolution, fps, bitrate }) control.IsEnabled = false;
        var adaptive = new ToggleSwitch { Header = "自适应码率", IsOn = current.Adaptive };
        adaptive.IsEnabled = !uiPreview;
        custom.Children.Add(resolution); custom.Children.Add(fps); custom.Children.Add(bitrate); custom.Children.Add(adaptive); body.Children.Add(custom);
        var feedback = Ui.Text("自动保存；码率范围 0.1–100 Mbps。", 12, true); body.Children.Add(feedback);
        body.Children.Add(Ui.Text(shell.IsReady ? "本机解码器：" + string.Join(" · ", shell.Decoders.Select(c => c.ToUpperInvariant())) : "启动后显示本机解码器能力。", 12, true));
        int revision = 0;
        async Task Save()
        {
            if (uiPreview || choice.SelectedIndex < 0) return;
            custom.Visibility = choice.SelectedIndex == 5 ? Visibility.Visible : Visibility.Collapsed;
            ConnectionQuality value;
            if (choice.SelectedIndex < 5) value = ConnectionQuality.Presets[choice.SelectedIndex];
            else
            {
                if (!double.IsFinite(fps.Value) || !double.IsFinite(bitrate.Value) || resolution.SelectedIndex < 0) return;
                value = new("自定义", (int)Math.Clamp(Math.Round(fps.Value), 1, 120), (int)Math.Round(Math.Clamp(bitrate.Value, .1, 100) * 10) * 100, ConnectionQuality.Resolutions[resolution.SelectedIndex], "自定义默认画质", adaptive.IsOn);
            }
            int expected = ++revision;
            try { await UserPreferences.SaveAsync(p => p with { DefaultQuality = value }); if (SettingsAlive(generation) && revision == expected) feedback.Text = "已保存，将用于新连接草稿。"; }
            catch (Exception error) { if (SettingsAlive(generation) && revision == expected) feedback.Text = "保存失败：" + error.Message; }
        }
        choice.SelectionChanged += async (_, _) => await Save(); resolution.SelectionChanged += async (_, _) => await Save(); fps.ValueChanged += async (_, _) => await Save(); bitrate.ValueChanged += async (_, _) => await Save(); adaptive.Toggled += async (_, _) => await Save();
        fps.LostFocus += (_, _) => fps.Value = double.IsFinite(fps.Value) ? Math.Clamp(Math.Round(fps.Value), 1, 120) : UserPreferences.Current.DefaultQuality.Fps;
        bitrate.LostFocus += (_, _) => bitrate.Value = double.IsFinite(bitrate.Value) ? Math.Round(Math.Clamp(bitrate.Value, .1, 100) * 10) / 10 : UserPreferences.Current.DefaultQuality.BitrateKbps / 1000d;
    }
    private void BuildNetworkSettings(StackPanel body, JsonElement value, int generation)
    {
        while (body.Children.Count > 1) body.Children.RemoveAt(1);
        settingsNetworkState = Ui.Text(shell.ServerStatus.Caption, 13); body.Children.Add(settingsNetworkState);
        var serverConfig = value.GetProperty("server"); string address = serverConfig.GetProperty("server").GetString()!, fingerprint = serverConfig.GetProperty("fingerprint").GetString()!;
        var shown = Ui.Text("服务器地址：••••••", 13); settingsServerAddress = shown; var show = Ui.Button("显示地址"); bool revealed = false;
        show.Click += (_, _) => { revealed = !revealed; shown.Text = "服务器地址：" + (revealed ? address : "••••••"); show.Content = revealed ? "隐藏地址" : "显示地址"; };
        body.Children.Add(shown); body.Children.Add(Ui.Text(fingerprint.Length == 0 ? "未固定证书指纹；首次连接后记住证书，变化时拒绝连接。" : "已固定服务器证书指纹。", 12, true)); body.Children.Add(show);
        var force = new ToggleSwitch { Header = "强制中转", IsOn = value.GetProperty("forceRelay").GetBoolean(), IsEnabled = !uiPreview };
        bool networkBusy = false, restoring = false, validChange = false; int validationRevision = 0;
        var feedback = Ui.Text("优先使用健康直连；开启后当前及新连接均使用中转。", 12, true);
        var editor = new StackPanel { Spacing = 12, Visibility = Visibility.Collapsed };
        var edit = Ui.Button("编辑服务器"); edit.IsEnabled = !uiPreview;
        var serverInput = new TextBox { Header = "服务器地址 (host:port)", Text = address, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
        var fpInput = new TextBox { Header = "证书 SHA-256 指纹（可选）", Text = fingerprint, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
        var save = Ui.Button("保存服务器", null, true); save.IsEnabled = false; var cancel = Ui.Button("取消"); var defaults = Ui.Button("恢复默认");
        var editable = new List<Control> { serverInput, fpInput, save, cancel, defaults };
        defaults.Click += (_, _) => { serverInput.Text = serverConfig.GetProperty("defaultServer").GetString()!; fpInput.Text = serverConfig.GetProperty("defaultFingerprint").GetString()!; };
        edit.Click += (_, _) => { serverInput.Text = address; fpInput.Text = fingerprint; editor.Visibility = Visibility.Visible; edit.Visibility = Visibility.Collapsed; serverInput.Focus(FocusState.Programmatic); };
        cancel.Click += (_, _) => { editor.Visibility = Visibility.Collapsed; edit.Visibility = Visibility.Visible; feedback.Text = "已取消，服务器设置未更改。"; };
        void Busy(bool busy) { networkBusy = busy; foreach (var control in editable) control.IsEnabled = !busy && !uiPreview; force.IsEnabled = edit.IsEnabled = !busy && !uiPreview; save.IsEnabled = validChange && !busy && !uiPreview; }
        async Task Validate()
        {
            int expected = ++validationRevision; validChange = false; save.IsEnabled = false;
            if (uiPreview || networkBusy) return;
            try
            {
                await Task.Delay(250); if (expected != validationRevision || !SettingsAlive(generation)) return;
                var normalized = await shell.ValidateServerAsync(serverInput.Text, fpInput.Text);
                if (expected != validationRevision || !SettingsAlive(generation) || networkBusy) return;
                validChange = normalized.GetProperty("server").GetString() != address || normalized.GetProperty("fingerprint").GetString() != fingerprint;
                feedback.Text = validChange ? "格式有效，保存后切换服务器。" : "服务器设置未改变。"; save.IsEnabled = validChange;
            }
            catch { if (expected == validationRevision && SettingsAlive(generation)) feedback.Text = "请输入有效的 host:port；证书指纹可为空或 64 位十六进制。"; }
        }
        serverInput.TextChanged += async (_, _) => await Validate(); fpInput.TextChanged += async (_, _) => await Validate();
        force.Toggled += async (_, _) =>
        {
            if (networkBusy || restoring || uiPreview) return; bool on = force.IsOn; Busy(true);
            try { var actual = await shell.SetForceRelayAsync(on); restoring = true; force.IsOn = actual.GetBoolean(); restoring = false; feedback.Text = "网络策略已保存并应用。"; }
            catch { restoring = true; force.IsOn = !on; restoring = false; feedback.Text = "网络策略保存失败；保留原值，请检查核心或服务状态后重试。"; }
            finally { if (SettingsAlive(generation)) Busy(false); }
        };
        save.Click += async (_, _) =>
        {
            if (networkBusy || !validChange) return; Busy(true);
            try
            {
                var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = "切换服务器？", Content = "会影响本机被控端与此控制台的全部连接，现有连接将断开后重试。", PrimaryButtonText = "保存并切换", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                var actual = await shell.SetServerAsync(serverInput.Text, fpInput.Text);
                if (!SettingsAlive(generation)) return;
                var next = System.Text.Json.Nodes.JsonNode.Parse(value.GetRawText())!; next["server"] = System.Text.Json.Nodes.JsonNode.Parse(actual.GetRawText()); next["forceRelay"] = force.IsOn;
                BuildNetworkSettings(body, JsonSerializer.SerializeToElement(next), generation);
            }
            catch { if (SettingsAlive(generation)) feedback.Text = "服务器保存失败。请检查 host:port 和 64 位十六进制指纹，或核心/服务状态；输入已保留。"; }
            finally { if (SettingsAlive(generation)) Busy(false); }
        };
        editor.Children.Add(serverInput); editor.Children.Add(fpInput);
        if (serverConfig.TryGetProperty("remembered", out var remembered) && remembered.ValueKind == JsonValueKind.String)
        {
            string rememberedAddress = address, rememberedFp = remembered.GetString()!; var use = Ui.Button("使用记住的证书");
            editable.Add(use);
            use.Click += (_, _) => { if (serverInput.Text.Trim() == rememberedAddress && string.IsNullOrWhiteSpace(fpInput.Text)) fpInput.Text = rememberedFp; };
            void RefreshRemembered() => use.Visibility = serverInput.Text.Trim() == rememberedAddress && string.IsNullOrWhiteSpace(fpInput.Text) ? Visibility.Visible : Visibility.Collapsed;
            serverInput.TextChanged += (_, _) => RefreshRemembered(); fpInput.TextChanged += (_, _) => RefreshRemembered(); editor.Children.Add(use); RefreshRemembered();
        }
        editor.Children.Add(defaults); editor.Children.Add(Ui.Row(save, cancel)); body.Children.Add(edit); body.Children.Add(editor); body.Children.Add(force); body.Children.Add(feedback);
    }
}
