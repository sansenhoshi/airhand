using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace Airhand.WinUI;

internal sealed partial class ConsoleWindow
{
    private int settingsGeneration;
    private ComboBox? settingsLanguageChoice;
    private ToggleSwitch? autostartSetting, lockOnEndSetting, terminalSetting, debugModeSetting;
    private TextBlock? settingsCode, settingsPairing, settingsHostState, diagnosticsHostState;
    private Button? settingsStopSharingButton, exportDiagnosticsButton;
    private readonly List<Button> settingsHostButtons = [];
    private readonly List<RadioButton> settingsSourceChoices = [];
    private ComboBox? settingsQualityChoice;
    private NumberBox? settingsDefaultFps, settingsDefaultBitrate;
    private TextBlock? settingsServerAddress;
    private TextBlock? settingsNetworkState;
    private bool updatingSettings, settingsHostBusy, settingsLoaded, settingsReveal, debugModeBusy;
    private sealed record ServerDraft(string Address, string Fingerprint);
    private sealed record SettingsDraft(string? SourceMode, ServerDraft? Server, ReleaseCheckResult? Release);
    private SettingsDraft? settingsDraft;
    private Func<ServerDraft?>? captureServerDraft;
    private ReleaseCheckResult? lastRelease;
    private bool SettingsAlive(int generation) => !disposed && selectedPage == "settings" && generation == settingsGeneration;
    private void PreserveSettingsDrafts()
    {
        string? sourceMode = settingsSourceChoices.Count != 2 ? null :
            settingsSourceChoices[0].IsChecked == true ? "controllerOnly" :
            settingsSourceChoices[1].IsChecked == true ? "testHost" : null;
        settingsDraft = new SettingsDraft(sourceMode, captureServerDraft?.Invoke(), lastRelease);
    }
    private static ToggleSwitch SettingsToggle(string header, bool isOn = false, bool isEnabled = true) => new()
    {
        Header = header, OnContent = L.Text("开", "On"), OffContent = L.Text("关", "Off"),
        IsOn = isOn, IsEnabled = isEnabled
    };
    private StackPanel SettingsCard(string iconName, string title, string detail)
    {
        var stack = new StackPanel { Spacing = 14 }; stack.Children.Add(SectionHeading(iconName, title, detail)); page.Children.Add(Surface(stack, true)); return stack;
    }
    private void RenderSettings()
    {
        int generation = ++settingsGeneration; settingsLoaded = false; settingsHostBusy = false; settingsReveal = false; settingsHostButtons.Clear(); settingsSourceChoices.Clear();
        var draft = settingsDraft;
        settingsDraft = null;
        captureServerDraft = draft?.Server is { } serverDraft ? () => serverDraft : null;
        lastRelease = draft?.Release;
        var appearance = SettingsCard("palette", L.Text("外观", "Appearance"), L.Text("主题同步到所有 Airhand 窗口，下次启动继续使用", "Your theme applies to all Airhand windows and is saved for next time."));
        var themes = new ComboBox { Header = L.Text("主题", "Theme"), IsEnabled = !uiPreview, HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = new[] { L.Text("跟随系统", "System default"), L.Text("浅色", "Light"), L.Text("深色", "Dark") }, SelectedIndex = Ui.Theme == ElementTheme.Light ? 1 : Ui.Theme == ElementTheme.Dark ? 2 : 0 };
        appearance.Children.Add(themes); bool restoringTheme = false;
        themes.SelectionChanged += async (_, _) =>
        {
            if (restoringTheme || themes.SelectedIndex < 0) return;
            var previous = Ui.Theme; var next = themes.SelectedIndex == 1 ? ElementTheme.Light : themes.SelectedIndex == 2 ? ElementTheme.Dark : ElementTheme.Default;
            themes.IsEnabled = false; Ui.SetTheme(next);
            try { await UserPreferences.SaveAsync(p => p with { Theme = next == ElementTheme.Light ? "light" : next == ElementTheme.Dark ? "dark" : "system" }); }
            catch (Exception error) { Ui.SetTheme(previous); restoringTheme = true; themes.SelectedIndex = previous == ElementTheme.Light ? 1 : previous == ElementTheme.Dark ? 2 : 0; restoringTheme = false; if (SettingsAlive(generation)) notice.Text = L.Text("主题保存失败：", "Could not save the theme: ") + error.Message; }
            finally { themes.IsEnabled = true; }
        };
        BuildLanguageSettings(appearance, generation);
        if (UserPreferences.LoadError is { } problem) appearance.Children.Add(Ui.Text(problem, 12, true));
        var releaseKeys = new ComboBox { Header = L.Text("将远程键鼠释放到本机", "Release remote keyboard and mouse"), ItemsSource = UserPreferences.ReleaseKeys.Select(key => "Ctrl+Alt+" + key).ToArray(),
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
            catch (Exception error) { releaseKeys.SelectedIndex = Array.IndexOf(UserPreferences.ReleaseKeys, UserPreferences.Current.ReleaseKey); if (SettingsAlive(generation)) notice.Text = L.Text("释放快捷键未保存：", "Could not save the release shortcut: ") + error.Message; }
            finally { savingShortcut = false; releaseKeys.IsEnabled = true; }
        };
        if (shell.Development || uiPreview) BuildSourceSettings(generation, draft?.SourceMode);

        var local = SettingsCard("display", L.Text("本机", "This device"), L.Text("本机名称只读；运行设置以被控端实际保存的结果为准", "The device name is read-only. The host confirms changes to these settings."));
        var hostName = Ui.Text(Environment.MachineName, 13); local.Children.Add(hostName);
        if (!shell.Development)
        {
            autostartSetting = SettingsToggle(L.Text("开机自动启动", "Start automatically at boot"), isEnabled: false);
            local.Children.Add(autostartSetting);
            autostartSetting.Toggled += async (_, _) => await SaveAutostartToggleAsync(generation);
        }
        else autostartSetting = null;
        lockOnEndSetting = SettingsToggle(L.Text("结束远程后锁屏", "Lock this device when remote control ends"), isEnabled: false);
        terminalSetting = SettingsToggle(L.Text("允许远程终端", "Allow remote terminal"), isEnabled: false);
        bool debugSettingEditable = shell.IsReady && !uiPreview && !AutomationLease.Active && !shell.Isolated && !shell.Development;
        debugModeSetting = SettingsToggle(L.Text("调试模式", "Debug mode"), UserPreferences.Current.DebugModeEnabled, debugSettingEditable);
        AutomationProperties.SetAutomationId(terminalSetting, "Settings.RemoteTerminal");
        AutomationProperties.SetAutomationId(debugModeSetting, "Settings.DebugMode");
        local.Children.Add(lockOnEndSetting); local.Children.Add(terminalSetting); local.Children.Add(debugModeSetting);
        local.Children.Add(Ui.Text(L.Text("更改后会重启 Airhand，并断开当前控制端会话。日志包只包含诊断记录，不包含画面、剪贴板或本机配置。", "Changing this setting restarts Airhand and disconnects current controller sessions. The archive contains diagnostic records, without screen images, clipboard data, or local configuration."), 12, true));
        diagnosticsHostState = Ui.Text(L.Text("正在读取被控端日志状态…", "Reading host diagnostic status…"), 12, true);
        local.Children.Add(diagnosticsHostState);
        exportDiagnosticsButton = Ui.Button(L.Text("导出调试日志", "Export debug logs"), "folder-open");
        AutomationProperties.SetAutomationId(exportDiagnosticsButton, "Settings.ExportDiagnostics");
        exportDiagnosticsButton.IsEnabled = !uiPreview && !AutomationLease.Active;
        local.Children.Add(exportDiagnosticsButton);
        debugModeSetting.Toggled += async (_, _) => await ChangeDebugModeAsync(generation);
        exportDiagnosticsButton.Click += async (_, _) => await ExportDiagnosticsAsync(generation);
        settingsHostState = Ui.Text(shell.IsReady ? L.Text("正在读取本机状态…", "Reading local device status…") : L.Text("选择运行模式并启动后，可读取本机设置。", "Select and start a runtime mode to view local device settings."), 12, true); local.Children.Add(settingsHostState);
        settingsStopSharingButton = Ui.Button(L.Text("停止共享", "Stop sharing"), "xmark");
        settingsStopSharingButton.IsEnabled = !uiPreview && shell.HostControllers > 0;
        settingsStopSharingButton.Click += StopSharingClicked;
        AutomationProperties.SetAutomationId(settingsStopSharingButton, "Settings.StopSharing");
        local.Children.Add(settingsStopSharingButton);
        local.Children.Add(Ui.Text(L.Text("已授权设备", "Authorized devices"), 16));
        authorizedDevices = new StackPanel { Spacing = 10 };
        local.Children.Add(authorizedDevices);
        RefreshAuthorizedDevices(shell.HostSnapshot);
        lockOnEndSetting.Toggled += async (_, _) => await SaveHostToggleAsync(lockOnEndSetting, false, generation);
        terminalSetting.Toggled += async (_, _) => await SaveHostToggleAsync(terminalSetting, true, generation);

        var numbers = SettingsCard("key", L.Text("号码管理", "Control and pairing codes"), L.Text("配对码仅提供给你信任的人；更换控制码需要再次确认", "Share your pairing code only with people you trust. Changing the control code requires confirmation."));
        settingsCode = Ui.Text("— — —", 25); settingsCode.IsTextSelectionEnabled = true;
        numbers.Children.Add(Ui.Text(L.Text("本机控制码", "Local control code"), 12, true)); numbers.Children.Add(settingsCode);
        var copyCode = Ui.Button(L.Text("复制控制码", "Copy control code"), "copy"); copyCode.Click += async (_, _) => await CopyFeedbackAsync(copyCode, () => shell.HostCode?.ToString("000000") ?? throw new InvalidOperationException(L.Text("控制码不可用", "Control code unavailable")));
        var newCode = Ui.Button(L.Text("更换控制码", "Change control code")); newCode.Click += async (_, _) => await ChangeHostNumberAsync(false, generation);
        numbers.Children.Add(Ui.Row(copyCode, newCode));
        settingsPairing = Ui.Text("••• •••", 22); numbers.Children.Add(Ui.Text(L.Text("配对码", "Pairing code"), 12, true)); numbers.Children.Add(settingsPairing);
        var reveal = Ui.Button(L.Text("显示", "Show"), "eye"); reveal.Click += async (_, _) =>
        {
            if (settingsReveal) { settingsReveal = false; shell.RevealPairing(false); settingsPairing.Text = "••• •••"; Ui.SetButtonLabel(reveal, L.Text("显示", "Show"), "eye"); return; }
            reveal.IsEnabled = false;
            try { var info = await shell.ReadPairingAsync(true); if (SettingsAlive(generation)) { settingsReveal = true; settingsPairing.Text = info.Pairing; Ui.SetButtonLabel(reveal, L.Text("隐藏", "Hide"), "eye-slash"); } else shell.RevealPairing(false); }
            catch (Exception error) { if (SettingsAlive(generation)) notice.Text = error.Message; }
            finally { if (SettingsAlive(generation)) UpdateSettingsHost(shell.HostSnapshot); }
        };
        var copyPairing = Ui.Button(L.Text("复制配对码", "Copy pairing code"), "copy"); copyPairing.Click += async (_, _) => { bool visible = revealPairing; revealPairing = settingsReveal; try { await CopyPairingAsync(copyPairing, false); } finally { revealPairing = visible; } };
        var newPairing = Ui.Button(L.Text("更换配对码", "Change pairing code")); newPairing.Click += async (_, _) => await ChangeHostNumberAsync(true, generation);
        numbers.Children.Add(Ui.Row(reveal, copyPairing)); numbers.Children.Add(newPairing);
        settingsHostButtons.AddRange(new Button[] { copyCode, newCode, reveal, copyPairing, newPairing });
        foreach (var b in settingsHostButtons) b.IsEnabled = false;

        BuildDefaultQualitySettings(generation);
        var network = SettingsCard("globe", L.Text("网络", "Network"), L.Text("服务器变更会同时影响本机被控端与此控制台；强制中转影响当前及之后的连接", "Changing the server affects both the local host and this console. Forcing relay affects current and future connections."));
        network.Children.Add(Ui.Text(shell.IsReady ? L.Text("正在读取网络设置…", "Reading network settings…") : L.Text("启动所选模式后可配置服务器和强制中转。", "Start the selected runtime mode to configure the server and relay settings."), 12, true));
        var about = SettingsCard("circle-info", L.Text("版本与更新", "Version and updates"), L.Text("点击按钮手动检查 GitHub 新版本，不会在后台自动检测", "Check GitHub for new releases on demand."));
        var version = Ui.Text(shell.Development ? L.Text("Airhand · WinUI 源码测试版", "Airhand · WinUI development build") : L.Text("版本：正在读取…", "Reading version…"), 13);
        var checkUpdate = Ui.Button(L.Text("检查更新", "Check for updates"), "arrows-rotate-right"); checkUpdate.IsEnabled = false;
        var updateStatus = Ui.Text("", 12, true);
        var openDownload = Ui.Button(L.Text("前往下载", "Open downloads"), null, true); openDownload.Visibility = Visibility.Collapsed;
        string? currentVersion = null;
        string updateRepo = "sansenhoshi/airhand";
        about.Children.Add(version); about.Children.Add(Ui.Row(checkUpdate, openDownload)); about.Children.Add(updateStatus);
        ShowRelease(lastRelease);
        void ShowRelease(ReleaseCheckResult? result)
        {
            openDownload.Visibility = result?.HasUpdate == true ? Visibility.Visible : Visibility.Collapsed;
            updateStatus.Text = result switch
            {
                null => L.Text("尚未检查更新。", "No update check yet."),
                { HasUpdate: true } => L.Format("发现新版本 {0}，点击“前往下载”查看。", "Version {0} is available. Select Open downloads to view it.", result.LatestTag),
                _ => L.Format("未发现比当前版本更新的发布（最新发布 {0}）。", "Airhand is up to date. The latest release is {0}.", result.LatestTag)
            };
        }
        openDownload.Click += async (_, _) =>
        {
            if (lastRelease is not { HasUpdate: true } result || !SettingsAlive(generation)) return;
            try
            {
                if (!await Windows.System.Launcher.LaunchUriAsync(result.DownloadUri) && SettingsAlive(generation))
                    updateStatus.Text = L.Text("无法打开浏览器。", "Could not open the browser.");
            }
            catch (Exception error)
            {
                if (SettingsAlive(generation)) updateStatus.Text = L.Text("无法打开浏览器：", "Could not open the browser: ") + error.Message;
            }
        };
        checkUpdate.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(currentVersion) || shell.Development || uiPreview || !SettingsAlive(generation)) return;
            checkUpdate.IsEnabled = false; openDownload.Visibility = Visibility.Collapsed; updateStatus.Text = L.Text("正在检查更新…", "Checking for updates…");
            lastRelease = null;
            try
            {
                var result = await UpdateChecker.CheckLatestAsync(updateRepo, currentVersion);
                if (!SettingsAlive(generation)) return;
                lastRelease = result;
                ShowRelease(result);
            }
            catch (OperationCanceledException) { if (SettingsAlive(generation)) updateStatus.Text = L.Text("检查更新超时，请重试。", "The update check timed out. Try again."); }
            catch (Exception error) { if (SettingsAlive(generation)) updateStatus.Text = L.Text("检查更新失败：", "Could not check for updates: ") + error.Message; }
            finally { if (SettingsAlive(generation)) checkUpdate.IsEnabled = !shell.Development && !uiPreview; }
        };
        if (uiPreview)
        {
            Apply(JsonSerializer.SerializeToElement(new { version = "UI fixture", hostName = "UI-PREVIEW", lockOnEnd = true, remoteTerminal = false, diagnosticsEnabled = false, forceRelay = false, server = new { server = "127.0.0.1:4433", fingerprint = "", remembered = (string?)null, defaultServer = "127.0.0.1:4433", defaultFingerprint = "" } }));
        }
        else if (shell.IsReady) _ = Load(); else version.Text = L.Text("版本信息将在核心启动后显示", "Version information is available after the connection core starts.");
        async Task Load()
        {
            try { var value = await shell.ReadSettingsAsync(); if (SettingsAlive(generation)) Apply(value); }
            catch (Exception error)
            {
                if (!SettingsAlive(generation)) return;
                while (network.Children.Count > 1) network.Children.RemoveAt(1);
                network.Children.Add(Ui.Text(L.Text("设置读取失败：", "Could not read settings: ") + error.Message, 12, true));
            }
        }
        void Apply(JsonElement value)
        {
            hostName.Text = value.GetProperty("hostName").GetString() is { Length: > 0 } name ? name : L.Text("本机", "This device");
            currentVersion = value.GetProperty("version").GetString(); version.Text = "Airhand " + currentVersion;
            if (value.TryGetProperty("updateRepo", out var repo) && repo.ValueKind == JsonValueKind.String)
                updateRepo = repo.GetString() ?? updateRepo;
            checkUpdate.IsEnabled = !shell.Development && !uiPreview && !string.IsNullOrWhiteSpace(currentVersion);
            updatingSettings = true;
            if (autostartSetting is not null) autostartSetting.IsOn = NullableBool(value, "autostart") == true;
            lockOnEndSetting.IsOn = NullableBool(value, "lockOnEnd") == true; terminalSetting.IsOn = NullableBool(value, "remoteTerminal") == true; updatingSettings = false;
            settingsLoaded = true; UpdateSettingsHost(uiPreview ? value : shell.HostSnapshot);
            BuildNetworkSettings(network, value, generation, draft?.Server);
        }
    }
    private void BuildLanguageSettings(StackPanel appearance, int generation)
    {
        string[] languages = [L.SystemLanguage, L.Chinese, L.English];
        var choice = new ComboBox
        {
            Header = L.Text("界面语言", "Display language"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { L.Text("跟随系统", "System default"), "简体中文", "English" },
            SelectedIndex = Array.IndexOf(languages, UserPreferences.Current.Language),
            IsEnabled = !uiPreview
        };
        settingsLanguageChoice = choice;
        AutomationProperties.SetAutomationId(choice, "Settings.Language");
        appearance.Children.Add(choice);

        bool saving = false;
        choice.SelectionChanged += async (_, _) =>
        {
            if (saving || uiPreview || choice.SelectedIndex < 0 || !SettingsAlive(generation)) return;
            string language = languages[choice.SelectedIndex];
            saving = true;
            choice.IsEnabled = false;
            try
            {
                await UserPreferences.SaveAsync(p => p with { Language = language });
            }
            catch (Exception error)
            {
                choice.SelectedIndex = Array.IndexOf(languages, UserPreferences.Current.Language);
                if (SettingsAlive(generation)) notice.Text = L.Format("界面语言未保存：{0}", "Could not save the display language: {0}", error.Message);
                return;
            }
            finally
            {
                saving = false;
                choice.IsEnabled = true;
            }
            L.Apply(language);
        };
    }
    private static bool? NullableBool(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) && item.ValueKind is JsonValueKind.True or JsonValueKind.False ? item.GetBoolean() : null;
    private void UpdateSettingsHost(JsonElement value)
    {
        if (selectedPage != "settings") return;
        if (settingsStopSharingButton is { } stopSharing)
            stopSharing.IsEnabled = !uiPreview && shell.HostControllers > 0;
        if (diagnosticsHostState is not null)
            diagnosticsHostState.Text = NullableBool(value, "diagnosticsEnabled") switch
            {
                true => L.Text("被控端日志已启用", "Host diagnostics are enabled"),
                false when shell.StartupHostDiagnosticsFailed && UserPreferences.Current.DebugModeEnabled =>
                    L.Text("未能恢复被控端调试日志。", "Could not restore host diagnostic logging."),
                false => L.Text("被控端日志已关闭", "Host diagnostics are disabled"),
                null => L.Text("被控端服务当前不可用；仍可记录本机控制端日志。", "The local host service is unavailable. Controller-side logging can still be enabled.")
            };
        if (lockOnEndSetting is null || terminalSetting is null || !settingsLoaded) return;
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
        if (debugModeSetting is not null) debugModeSetting.IsEnabled = shell.IsReady && !debugModeBusy && !uiPreview && !AutomationLease.Active && !shell.Isolated && !shell.Development;
        if (exportDiagnosticsButton is not null) exportDiagnosticsButton.IsEnabled = !debugModeBusy && !uiPreview && !AutomationLease.Active;
        if (settingsCode is not null) settingsCode.Text = shell.HostCode?.ToString("000 000") ?? "— — —";
        if (settingsPairing is not null) settingsPairing.Text = settingsReveal ? shell.HostPairing ?? L.Text("正在读取…", "Reading…") : "••• •••";
        if (settingsHostState is not null) settingsHostState.Text = !locked.HasValue ? L.Text("本机设置暂不可用：可能未启用被控端，或尚未收到服务状态。", "Local settings are unavailable. The host may be disabled or may still be reporting its status.") : NullableBool(value, "pairingLocked") == true ? L.Text("配对已暂停；更换配对码后恢复。", "Pairing is paused. Change the pairing code to resume it.") : shell.HostConnected ? L.Text("本机被控端在线", "Local host is online") : L.Text("本机被控端正在连接服务器…", "Local host is connecting to the server…");
    }
    private async Task SaveAutostartToggleAsync(int generation)
    {
        if (autostartSetting is null || updatingSettings || !settingsLoaded || settingsHostBusy || uiPreview || shell.Development || !SettingsAlive(generation)) return;
        bool on = autostartSetting.IsOn; settingsHostBusy = true; UpdateSettingsHost(shell.HostSnapshot);
        try { await shell.SetAutostartAsync(on); }
        catch (Exception error) { if (SettingsAlive(generation)) notice.Text = L.Text("开机自动启动保存失败：", "Could not save automatic startup: ") + error.Message; }
        finally { if (SettingsAlive(generation)) { settingsHostBusy = false; UpdateSettingsHost(shell.HostSnapshot); } }
    }
    private async Task ChangeDebugModeAsync(int generation)
    {
        if (debugModeSetting is null || updatingSettings || debugModeBusy || uiPreview || AutomationLease.Active || shell.Isolated || shell.Development || !SettingsAlive(generation)) return;
        bool previous = UserPreferences.Current.DebugModeEnabled;
        bool on = debugModeSetting.IsOn;
        if (on == previous) return;
        DateTimeOffset? previousStarted = UserPreferences.Current.DebugModeStartedUtc;
        debugModeBusy = true;
        debugModeSetting.IsEnabled = false;
        if (exportDiagnosticsButton is not null) exportDiagnosticsButton.IsEnabled = false;
        bool? previousHost = null;
        bool hostChanged = false;
        bool preferenceChanged = false;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = root.XamlRoot,
                RequestedTheme = root.ActualTheme,
                Title = on ? L.Text("开启调试模式并重启？", "Enable debug mode and restart?") : L.Text("关闭调试模式并重启？", "Disable debug mode and restart?"),
                Content = L.Text("Airhand 将立即重启，当前控制端的远程桌面和终端会话会断开。", "Airhand will restart now. Current remote desktop and terminal sessions controlled by this app will disconnect."),
                PrimaryButtonText = on ? L.Text("开启并重启", "Enable and restart") : L.Text("关闭并重启", "Disable and restart"),
                CloseButtonText = L.Text("取消", "Cancel"),
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                updatingSettings = true;
                debugModeSetting.IsOn = previous;
                updatingSettings = false;
                return;
            }

            // The host writes its startup record during the command and timestamps it in milliseconds.
            DateTimeOffset startedUtc = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            previousHost = NullableBool(await shell.ReadSettingsForDebugModeChangeAsync(), "diagnosticsEnabled");
            if (shell.IsReady && previousHost is bool hostOn && hostOn != on)
            {
                JsonElement result = await shell.SetDiagnosticsAsync(on);
                hostChanged = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("hostConfigured", out var configured) && configured.ValueKind == JsonValueKind.True;
            }
            await UserPreferences.SaveAsync(p => p with
            {
                DebugModeEnabled = on,
                DebugModeStartedUtc = on ? startedUtc : p.DebugModeStartedUtc
            });
            preferenceChanged = true;
            await shell.RestartAsync();
        }
        catch (Exception error)
        {
            if (hostChanged && previousHost is bool hostOn && shell.IsReady)
            {
                try { await shell.SetDiagnosticsAsync(hostOn); }
                catch { }
            }
            if (preferenceChanged)
            {
                try { await UserPreferences.SaveAsync(p => p with { DebugModeEnabled = previous, DebugModeStartedUtc = previousStarted }); }
                catch { }
            }
            if (SettingsAlive(generation))
            {
                updatingSettings = true;
                debugModeSetting.IsOn = previous;
                updatingSettings = false;
                notice.Text = L.Text("调试模式未能应用：", "Could not apply debug mode: ") + error.Message;
            }
        }
        finally
        {
            debugModeBusy = false;
            if (SettingsAlive(generation))
            {
                debugModeSetting.IsEnabled = shell.IsReady && !uiPreview && !AutomationLease.Active && !shell.Isolated && !shell.Development;
                if (exportDiagnosticsButton is not null) exportDiagnosticsButton.IsEnabled = !uiPreview && !AutomationLease.Active;
            }
        }
    }
    private async Task ExportDiagnosticsAsync(int generation)
    {
        if (exportDiagnosticsButton is null || debugModeBusy || uiPreview || AutomationLease.Active || !SettingsAlive(generation)) return;
        exportDiagnosticsButton.IsEnabled = false;
        try
        {
            var picker = new FolderPicker(AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                CommitButtonText = L.Text("选择文件夹", "Select folder"),
                ViewMode = PickerViewMode.List
            };
            Microsoft.Windows.Storage.Pickers.PickFolderResult? folder = await picker.PickSingleFolderAsync();
            if (folder is null || !SettingsAlive(generation)) return;
            string controllerDirectory = shell.Development
                ? Path.Combine(SourceRuntimeChoice.Root, "diagnostics")
                : Path.Combine(DisplaySwitchLog.TestRoot, "diagnostics");
            string hostDirectory;
            if (shell.Development) hostDirectory = Path.Combine(AppContext.BaseDirectory, "diagnostics");
            else
            {
                string? configPath = ClientShell.FindExistingConfiguration() ?? (string.IsNullOrWhiteSpace(shell.ConfigPath) ? null : shell.ConfigPath);
                string installDirectory = configPath is null ? AppContext.BaseDirectory : Path.GetDirectoryName(configPath) ?? AppContext.BaseDirectory;
                hostDirectory = Path.Combine(installDirectory, "diagnostics");
            }
            string archiveName = "Airhand-diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture) + ".zip";
            string destination = Path.Combine(folder.Path, archiveName);
            string exported = await DiagnosticArchive.ExportAsync(destination, controllerDirectory, hostDirectory, UserPreferences.Current.DebugModeStartedUtc);
            if (SettingsAlive(generation)) notice.Text = L.Text("调试日志已导出：", "Debug logs exported to: ") + exported;
        }
        catch (Exception error)
        {
            if (SettingsAlive(generation)) notice.Text = L.Text("导出调试日志失败：", "Could not export debug logs: ") + error.Message;
        }
        finally
        {
            if (SettingsAlive(generation)) exportDiagnosticsButton.IsEnabled = !uiPreview && !AutomationLease.Active;
        }
    }
    private async Task SaveHostToggleAsync(ToggleSwitch toggle, bool terminal, int generation)
    {
        if (updatingSettings || !settingsLoaded || settingsHostBusy || uiPreview || !SettingsAlive(generation)) return;
        bool on = toggle.IsOn; settingsHostBusy = true; UpdateSettingsHost(shell.HostSnapshot);
        try { if (terminal) await shell.SetRemoteTerminalAsync(on); else await shell.SetLockOnEndAsync(on); }
        catch (Exception error) { if (SettingsAlive(generation)) notice.Text = L.Text("保存失败：", "Could not save: ") + error.Message; }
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
                var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = L.Text("更换本机控制码？", "Change this device’s control code?"), Content = L.Text("旧控制码将失效，需要将新控制码告知其他设备。身份密钥不会因此更换。", "The old code will expire. Share the new code with the other devices. Your identity key stays the same."), PrimaryButtonText = L.Text("更换控制码", "Change control code"), CloseButtonText = L.Text("取消", "Cancel"), DefaultButton = ContentDialogButton.Close };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            }
            await shell.HostActionAsync(pairing ? "newPairing" : "newCode");
            if (settingsReveal) shell.RevealPairing(true);
        }
        catch (Exception error) { if (SettingsAlive(generation)) notice.Text = L.Text("更换失败：", "Could not change the code: ") + error.Message; }
        finally { if (SettingsAlive(generation)) { settingsHostBusy = false; UpdateSettingsHost(shell.HostSnapshot); } }
    }
    private void BuildSourceSettings(int generation, string? draftMode)
    {
        var body = SettingsCard("triangle-exclamation", L.Text("源码测试模式", "Development test mode"), L.Text("原配置的被控端密钥由旧系统服务加密；在此选择测试方式。未选择前不启动连接核心。", "The previous system service encrypted the host key in the imported configuration. Select a test mode to start the connection core."));
        string? mode = draftMode ?? shell.NextSourceChoice?.Mode ?? shell.SourceChoice?.Mode; string group = "source-" + generation;
        var controller = new RadioButton { GroupName = group, Content = L.Text("仅控制其他设备", "Only control other devices"), IsChecked = mode == "controllerOnly" };
        var host = new RadioButton { GroupName = group, Content = L.Text("同时测试本机被控端（独立测试身份）", "Also test the local host (separate test identity)"), IsChecked = mode == "testHost" };
        settingsSourceChoices.AddRange(new RadioButton[] { controller, host });
        if (uiPreview) controller.IsEnabled = host.IsEnabled = false;
        body.Children.Add(controller); body.Children.Add(Ui.Text(L.Text("复用当前账户的控制端身份、设备和配对记录；不启动本机被控端。", "Use this account’s existing controller identity, devices, and pairings. Leave the local host stopped."), 12, true));
        body.Children.Add(host); body.Children.Add(Ui.Text(L.Text("单独创建测试配置，本机将获得新的测试控制码与配对身份。原身份和原配对数据保留在导入快照中，不会覆盖。", "Create a separate configuration with a new test control code and pairing identity. The imported snapshot keeps the original identity and pairings."), 12, true));
        var apply = Ui.Button(shell.SourceStarted ? L.Text("保存为下次启动模式", "Save for next launch") : L.Text("应用并启动", "Apply and start"), null, true); apply.IsEnabled = mode is not null && !uiPreview;
        var status = Ui.Text(shell.SourceStarted ? L.Text("当前进程已选择配置；更换模式后需手动退出再运行启动脚本。", "This instance already has a configuration. To switch modes, quit Airhand and run the launch script again.") : L.Text("请选择一种模式，再点击应用。", "Select a mode, then apply it."), 12, true);
        controller.Checked += (_, _) => { mode = "controllerOnly"; apply.IsEnabled = !uiPreview; }; host.Checked += (_, _) => { mode = "testHost"; apply.IsEnabled = !uiPreview; };
        apply.Click += async (_, _) =>
        {
            if (mode is null || uiPreview) return;
            apply.IsEnabled = controller.IsEnabled = host.IsEnabled = false;
            try
            {
                if (mode == "testHost" && !File.Exists(new SourceRuntimeChoice(mode).Config))
                {
                    var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = L.Text("创建独立测试被控端？", "Create a separate test host?"), Content = L.Text("新测试身份需要重新配对。原安装配置和导入快照保持不变；控制其他设备仍复用原控制端身份。", "Pair devices again for the new test identity. The original installation and imported snapshot are preserved. Outgoing connections keep using the original controller identity."), PrimaryButtonText = L.Text("创建并使用测试身份", "Create and use test identity"), CloseButtonText = L.Text("取消", "Cancel"), DefaultButton = ContentDialogButton.Close };
                    if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                }
                bool started = await shell.ChooseSourceAsync(mode);
                if (!disposed) notice.Text = started ? L.Text("已启动所选源码测试模式。", "Started the selected development test mode.") : L.Text("已保存。请从托盘退出本源码实例，再运行项目启动脚本。", "Saved. Quit this development instance from the tray, then run the project’s launch script again.");
            }
            catch (Exception error) { if (SettingsAlive(generation)) status.Text = L.Text("未启动：", "Could not start: ") + error.Message; }
            finally { if (SettingsAlive(generation)) { apply.IsEnabled = controller.IsEnabled = host.IsEnabled = true; } }
        };
        body.Children.Add(apply); body.Children.Add(status);
    }
    private void BuildDefaultQualitySettings(int generation)
    {
        var body = SettingsCard("sliders", L.Text("连接画质", "Connection quality"), L.Text("默认值仅用于新建连接草稿，不会改变现有草稿或正在连接的设备", "These defaults apply to new connection drafts."));
        var current = uiPreview ? new ConnectionQuality("自定义", 60, 8000, 1080, "UI fixture") : UserPreferences.Current.DefaultQuality; int preset = uiPreview ? -1 : ConnectionQuality.MatchPreset(current);
        var choice = new ComboBox { Header = L.Text("默认画质", "Default quality"), ItemsSource = ConnectionQuality.Presets.Select(p => p.DisplayName).Append(L.Text("自定义", "Custom")).ToArray(), SelectedIndex = preset >= 0 ? preset : 5, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(choice, L.Text("默认连接画质", "Default connection quality")); body.Children.Add(choice);
        var custom = new StackPanel { Spacing = 12, Visibility = preset < 0 ? Visibility.Visible : Visibility.Collapsed };
        var resolution = new ComboBox { Header = L.Text("传输分辨率上限", "Maximum stream resolution"), ItemsSource = ConnectionQuality.DraftResolutionLabels, SelectedIndex = Array.IndexOf(ConnectionQuality.Resolutions, current.MaxShort), HorizontalAlignment = HorizontalAlignment.Stretch };
        var fps = new NumberBox { Header = L.Text("帧率 (fps)", "Frame rate (fps)"), Minimum = 1, Maximum = 120, SmallChange = 1, Value = current.Fps };
        var bitrate = new NumberBox { Header = L.Text("码率上限 (Mbps)", "Maximum bitrate (Mbps)"), Minimum = .1, Maximum = 100, SmallChange = .1, Value = current.BitrateKbps / 1000d };
        settingsQualityChoice = choice; settingsDefaultFps = fps; settingsDefaultBitrate = bitrate;
        if (uiPreview) foreach (var control in new Control[] { choice, resolution, fps, bitrate }) control.IsEnabled = false;
        var adaptive = SettingsToggle(L.Text("自适应码率", "Adaptive bitrate"), current.Adaptive, !uiPreview);
        custom.Children.Add(resolution); custom.Children.Add(fps); custom.Children.Add(bitrate); custom.Children.Add(adaptive); body.Children.Add(custom);
        var feedback = Ui.Text(L.Text("自动保存；码率范围 0.1–100 Mbps。", "Changes save automatically. Bitrate range is 0.1–100 Mbps."), 12, true); body.Children.Add(feedback);
        body.Children.Add(Ui.Text(shell.IsReady ? L.Text("本机解码器：", "Local decoders: ") + string.Join(" · ", shell.Decoders.Select(c => c.ToUpperInvariant())) : L.Text("启动后显示本机解码器能力。", "Local decoder capabilities appear after startup."), 12, true));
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
            try { await UserPreferences.SaveAsync(p => p with { DefaultQuality = value }); if (SettingsAlive(generation) && revision == expected) feedback.Text = L.Text("已保存，将用于新连接草稿。", "Saved for new connection drafts."); }
            catch (Exception error) { if (SettingsAlive(generation) && revision == expected) feedback.Text = L.Text("保存失败：", "Could not save: ") + error.Message; }
        }
        choice.SelectionChanged += async (_, _) => await Save(); resolution.SelectionChanged += async (_, _) => await Save(); fps.ValueChanged += async (_, _) => await Save(); bitrate.ValueChanged += async (_, _) => await Save(); adaptive.Toggled += async (_, _) => await Save();
        fps.LostFocus += (_, _) => fps.Value = double.IsFinite(fps.Value) ? Math.Clamp(Math.Round(fps.Value), 1, 120) : UserPreferences.Current.DefaultQuality.Fps;
        bitrate.LostFocus += (_, _) => bitrate.Value = double.IsFinite(bitrate.Value) ? Math.Round(Math.Clamp(bitrate.Value, .1, 100) * 10) / 10 : UserPreferences.Current.DefaultQuality.BitrateKbps / 1000d;
    }
    private void BuildNetworkSettings(StackPanel body, JsonElement value, int generation, ServerDraft? draft = null)
    {
        while (body.Children.Count > 1) body.Children.RemoveAt(1);
        settingsNetworkState = Ui.Text(shell.ServerStatus.Caption, 13); body.Children.Add(settingsNetworkState);
        var serverConfig = value.GetProperty("server"); string address = serverConfig.GetProperty("server").GetString()!, fingerprint = serverConfig.GetProperty("fingerprint").GetString()!;
        var shown = Ui.Text(L.Format("服务器地址：{0}", "Server address: {0}", "••••••"), 13); settingsServerAddress = shown; var show = Ui.Button(L.Text("显示地址", "Show address")); bool revealed = false;
        show.Click += (_, _) => { revealed = !revealed; shown.Text = L.Format("服务器地址：{0}", "Server address: {0}", revealed ? address : "••••••"); show.Content = revealed ? L.Text("隐藏地址", "Hide address") : L.Text("显示地址", "Show address"); };
        body.Children.Add(shown); body.Children.Add(Ui.Text(fingerprint.Length == 0 ? L.Text("未固定证书指纹；首次连接后记住证书，变化时拒绝连接。", "On first connection, Airhand remembers the certificate and rejects subsequent connections if it changes.") : L.Text("已固定服务器证书指纹。", "The server certificate fingerprint is pinned."), 12, true)); body.Children.Add(show);
        var force = SettingsToggle(L.Text("强制中转", "Force relay"), value.GetProperty("forceRelay").GetBoolean(), !uiPreview);
        bool networkBusy = false, restoring = false, validChange = false; int validationRevision = 0;
        var feedback = Ui.Text(L.Text("优先使用健康直连；开启后当前及新连接均使用中转。", "Airhand uses a direct connection when available. Turn this on to relay current and future connections."), 12, true);
        var editor = new StackPanel { Spacing = 12, Visibility = draft is null ? Visibility.Collapsed : Visibility.Visible };
        var edit = Ui.Button(L.Text("编辑服务器", "Edit server")); edit.IsEnabled = !uiPreview; edit.Visibility = draft is null ? Visibility.Visible : Visibility.Collapsed;
        var serverInput = new TextBox { Header = L.Text("服务器地址 (host:port)", "Server address (host:port)"), Text = draft?.Address ?? address, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
        var fpInput = new TextBox { Header = L.Text("证书 SHA-256 指纹（可选）", "Certificate SHA-256 fingerprint (optional)"), Text = draft?.Fingerprint ?? fingerprint, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
        captureServerDraft = () => editor.Visibility == Visibility.Visible ? new ServerDraft(serverInput.Text, fpInput.Text) : null;
        var save = Ui.Button(L.Text("保存服务器", "Save server"), null, true); save.IsEnabled = false; var cancel = Ui.Button(L.Text("取消", "Cancel")); var defaults = Ui.Button(L.Text("恢复默认", "Restore defaults"));
        var editable = new List<Control> { serverInput, fpInput, save, cancel, defaults };
        defaults.Click += (_, _) => { serverInput.Text = serverConfig.GetProperty("defaultServer").GetString()!; fpInput.Text = serverConfig.GetProperty("defaultFingerprint").GetString()!; };
        edit.Click += (_, _) => { serverInput.Text = address; fpInput.Text = fingerprint; editor.Visibility = Visibility.Visible; edit.Visibility = Visibility.Collapsed; serverInput.Focus(FocusState.Programmatic); };
        cancel.Click += (_, _) => { editor.Visibility = Visibility.Collapsed; edit.Visibility = Visibility.Visible; feedback.Text = L.Text("已取消，服务器设置未更改。", "Canceled. Server settings were preserved."); };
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
                feedback.Text = validChange ? L.Text("格式有效，保存后切换服务器。", "Valid settings. Save to switch servers.") : L.Text("服务器设置未改变。", "Server settings are unchanged."); save.IsEnabled = validChange;
            }
            catch { if (expected == validationRevision && SettingsAlive(generation)) feedback.Text = L.Text("请输入有效的 host:port；证书指纹可为空或 64 位十六进制。", "Enter a valid host:port. The fingerprint takes 64 hexadecimal characters and can be left blank."); }
        }
        serverInput.TextChanged += async (_, _) => await Validate(); fpInput.TextChanged += async (_, _) => await Validate();
        force.Toggled += async (_, _) =>
        {
            if (networkBusy || restoring || uiPreview) return; bool on = force.IsOn; Busy(true);
            try { var actual = await shell.SetForceRelayAsync(on); restoring = true; force.IsOn = actual.GetBoolean(); restoring = false; feedback.Text = L.Text("网络策略已保存并应用。", "Network policy saved and applied."); }
            catch { restoring = true; force.IsOn = !on; restoring = false; feedback.Text = L.Text("网络策略保存失败；保留原值，请检查核心或服务状态后重试。", "Could not save the network policy. Check the connection core or service status and try again."); }
            finally { if (SettingsAlive(generation)) Busy(false); }
        };
        save.Click += async (_, _) =>
        {
            if (networkBusy || !validChange) return; Busy(true);
            try
            {
                var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = L.Text("切换服务器？", "Switch servers?"), Content = L.Text("会影响本机被控端与此控制台的全部连接，现有连接将断开后重试。", "This affects all connections for the local host and this console. Active connections will disconnect and retry."), PrimaryButtonText = L.Text("保存并切换", "Save and switch"), CloseButtonText = L.Text("取消", "Cancel"), DefaultButton = ContentDialogButton.Close };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                var actual = await shell.SetServerAsync(serverInput.Text, fpInput.Text);
                if (!SettingsAlive(generation)) return;
                var next = System.Text.Json.Nodes.JsonNode.Parse(value.GetRawText())!; next["server"] = System.Text.Json.Nodes.JsonNode.Parse(actual.GetRawText()); next["forceRelay"] = force.IsOn;
                BuildNetworkSettings(body, JsonSerializer.SerializeToElement(next), generation);
            }
            catch { if (SettingsAlive(generation)) feedback.Text = L.Text("服务器保存失败。请检查 host:port 和 64 位十六进制指纹，或核心/服务状态；输入已保留。", "Could not save the server settings. Check the host:port, 64-character hexadecimal fingerprint, or connection core and service status. Your entries are still available."); }
            finally { if (SettingsAlive(generation)) Busy(false); }
        };
        editor.Children.Add(serverInput); editor.Children.Add(fpInput);
        if (serverConfig.TryGetProperty("remembered", out var remembered) && remembered.ValueKind == JsonValueKind.String)
        {
            string rememberedAddress = address, rememberedFp = remembered.GetString()!; var use = Ui.Button(L.Text("使用记住的证书", "Use remembered certificate"));
            editable.Add(use);
            use.Click += (_, _) => { if (serverInput.Text.Trim() == rememberedAddress && string.IsNullOrWhiteSpace(fpInput.Text)) fpInput.Text = rememberedFp; };
            void RefreshRemembered() => use.Visibility = serverInput.Text.Trim() == rememberedAddress && string.IsNullOrWhiteSpace(fpInput.Text) ? Visibility.Visible : Visibility.Collapsed;
            serverInput.TextChanged += (_, _) => RefreshRemembered(); fpInput.TextChanged += (_, _) => RefreshRemembered(); editor.Children.Add(use); RefreshRemembered();
        }
        editor.Children.Add(defaults); editor.Children.Add(Ui.Row(save, cancel)); body.Children.Add(edit); body.Children.Add(editor); body.Children.Add(force); body.Children.Add(feedback);
        if (draft is not null) _ = Validate();
    }
}
