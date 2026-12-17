using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace Airhand.WinUI;

internal sealed partial class ConsoleWindow : Window
{
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    internal bool IsForeground => !disposed && GetForegroundWindow() == WinRT.Interop.WindowNative.GetWindowHandle(this);
    private readonly ClientShell shell;
    private readonly Grid root = new();
    private readonly StackPanel page = new() { Spacing = 20, Padding = new Thickness(28) };
    private readonly TextBlock server = new() { FontSize = 12, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly StatusNotice notice = new() { Margin = new Thickness(24, 8, 24, 0) };
    private readonly TextBox config = new() { Header = L.Text("现有 Airhand 配置文件", "Existing Airhand configuration file"), PlaceholderText = L.Text("选择已有安装目录中的 config.toml", "Select config.toml from an existing installation") };
    private readonly TextBox code = CreateNumberInput();
    private readonly TextBox pairing = CreateNumberInput("000 000");
    private static TextBox CreateNumberInput(string placeholder = "") => new()
    {
        MaxLength = 6,
        FontSize = 18,
        Height = 40,
        Padding = new Thickness(12, 6, 12, 6),
        VerticalContentAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.NoWrap,
        PlaceholderText = placeholder,
        InputScope = new Microsoft.UI.Xaml.Input.InputScope
        {
            Names = { new Microsoft.UI.Xaml.Input.InputScopeName { NameValue = Microsoft.UI.Xaml.Input.InputScopeNameValue.Number } }
        }
    };
    private readonly Button connect = new() { Content = L.Text("远程桌面", "Remote Desktop"), HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly MenuFlyoutItem terminal = new() { Text = L.Text("远程终端", "Remote terminal"), Icon = Ui.Icon("terminal") };
    private readonly Grid terminalHost = new() { Visibility = Visibility.Collapsed };
    private ScrollViewer? home;
    private bool terminalFullscreen;
    private readonly TextBlock localCode = new() { Text = "— — —", FontSize = 30 };
    private readonly TextBlock localPairing = new() { Text = "••• •••", FontSize = 22 };
    private bool allowClose, closing, revealPairing;
    private bool disposed;
    private string selectedPage = "connect";
    private JsonElement deviceList = JsonSerializer.SerializeToElement(Array.Empty<object>());
    private bool lastReady;
    private int draftRevision;
    private bool connectingDesktopDraft;
    private TemporaryControl? pendingTemporary;

    internal ConsoleWindow(ClientShell shell, bool startupProbe = false)
    {
        uiPreview |= startupProbe;
        allowClose = startupProbe;
        this.shell = shell; Title = "Airhand";
        Ui.ApplyWindowIcon(this);
        draftQuality = UserPreferences.Current.DefaultQuality;
        customSelected = ConnectionQuality.MatchPreset(draftQuality) < 0;
        if (customSelected) lastCustom = draftQuality;
        config.Text = uiPreview ? "" : shell.ConfigPath.Length != 0 ? shell.ConfigPath : ClientShell.FindExistingConfiguration() ?? "";
        lastReady = shell.IsReady;
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(224) });
        root.ColumnDefinitions.Add(new ColumnDefinition());
        BuildWorkspace();
        ConfigureConsoleFrame();
        Ui.Resize(this, 1000, 725);
        code.BeforeTextChanging += (_, args) => args.Cancel = args.NewText.Length > 6 || args.NewText.Any(c => !char.IsAsciiDigit(c));
        code.TextChanged += (_, _) =>
        {
            if (pendingTemporary is not null && pendingTemporary.Code != code.Text) temporaryControl.IsOn = false;
            ++draftRevision; ClearInvitationError(); UpdateState();
        };
        code.Paste += async (_, args) =>
        {
            args.Handled = true;
            int revision = draftRevision;
            try
            {
                var clipboard = Clipboard.GetContent();
                if (!clipboard.Contains(StandardDataFormats.Text)) return;
                string text = await clipboard.GetTextAsync();
                if (disposed || revision != draftRevision) return;
                if (text.Length > 8192) throw new FormatException(L.Text("连接信息过长", "The connection information is too long"));
                string partial = new(text.Where(char.IsAsciiDigit).ToArray());
                if (partial.Length is > 0 and < 6 && text.All(c => char.IsAsciiDigit(c) || char.IsWhiteSpace(c) || c == '-'))
                {
                    if (code.Text.Length - code.SelectionLength + partial.Length > code.MaxLength)
                        throw new FormatException(L.Text("控制码最多为 6 位数字。", "The control code can contain up to 6 digits."));
                    int start = code.SelectionStart; code.SelectedText = partial; code.SelectionStart = Math.Min(start + partial.Length, code.Text.Length); ClearInvitationError(); return;
                }
                TryFillInvitation(text);
            }
            catch (Exception error) { if (!disposed && revision == draftRevision) ShowInvitationError(error.Message); }
        };
        pairing.TextChanged += (_, _) => { ++draftRevision; ClearInvitationError(); UpdateState(); };
        pairing.BeforeTextChanging += (_, args) => args.Cancel = args.NewText.Length > 6 || args.NewText.Any(c => !char.IsAsciiDigit(c));
        pairing.Paste += async (_, args) =>
        {
            args.Handled = true;
            int revision = draftRevision;
            try
            {
                var clipboard = Clipboard.GetContent();
                if (!clipboard.Contains(StandardDataFormats.Text)) return;
                string text = await clipboard.GetTextAsync();
                if (disposed || revision != draftRevision) return;
                if (text.Length > 8192) throw new FormatException(L.Text("连接信息过长", "The connection information is too long"));
                string trimmed = text.Trim();
                if (trimmed.Contains("airhand://", StringComparison.OrdinalIgnoreCase))
                {
                    TryFillInvitation(trimmed);
                    return;
                }
                string digits = new(trimmed.Where(char.IsAsciiDigit).ToArray());
                if (digits.Length == 0 || !trimmed.All(c => char.IsAsciiDigit(c) || char.IsWhiteSpace(c) || c == '-'))
                    throw new FormatException(L.Text("配对码应为 6 位数字。", "The pairing code must contain 6 digits."));
                if (digits.Length == 6)
                {
                    pairing.Text = digits;
                    pairing.SelectionStart = digits.Length;
                    ClearInvitationError();
                    return;
                }
                if (digits.Length > 6)
                {
                    TryFillInvitation(trimmed);
                    return;
                }
                if (pairing.Text.Length - pairing.SelectionLength + digits.Length > pairing.MaxLength)
                    throw new FormatException(L.Text("配对码最多为 6 位数字。", "The pairing code can contain up to 6 digits."));
                int start = pairing.SelectionStart;
                pairing.SelectedText = digits;
                pairing.SelectionStart = Math.Min(start + digits.Length, pairing.Text.Length);
                ClearInvitationError();
            }
            catch (Exception error) { if (!disposed && revision == draftRevision) ShowInvitationError(error.Message); }
        };
        connect.Click += async (_, _) => await ConnectAsync();
        terminal.Click += async (_, _) => { await ConnectDraftAsync(true); };
        code.KeyDown += async (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) { args.Handled = true; await ConnectAsync(); } };
        pairing.KeyDown += async (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) { args.Handled = true; await ConnectAsync(); } };
        shell.Changed += UpdateState; shell.HostChanged += HostChanged; shell.Error += OnError; shell.DeviceMetadataChanged += DeviceMetadataChanged;
        L.Changed += RefreshConsoleLanguage;
        AppWindow.Closing += async (_, args) =>
        {
            if (allowClose) return;
            args.Cancel = true;
            await RequestConsoleCloseAsync();
        };
        Closed += (_, _) => { disposed = true; shell.Changed -= UpdateState; shell.HostChanged -= HostChanged; shell.Error -= OnError; shell.DeviceMetadataChanged -= DeviceMetadataChanged; L.Changed -= RefreshConsoleLanguage; };
        root.Loaded += (_, _) =>
        {
            if (selectedPage == "connect" && !offscreenConsolePreview) code.Focus(FocusState.Programmatic);
        };
        RenderPage(); UpdateState();
        if (shell.IsReady && shell.HostSnapshot.ValueKind == JsonValueKind.Object) HostChanged(shell.HostSnapshot);
    }
    private void ConfigureConsoleFrame()
    {
        if (AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter presenter) return;
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.SetBorderAndTitleBar(true, false);
    }
    private Task RequestConsoleCloseAsync()
    {
        if (closing || disposed) return Task.CompletedTask;
        closing = true;
        try
        {
            shell.RevealPairing(false); localPairing.Text = "••• •••";
            revealPairing = false; settingsReveal = false;
            if (settingsPairing is not null) settingsPairing.Text = "••• •••";
            if (shell.CanHideConsole) AppWindow.Hide();
            else { allowClose = true; Close(); }
        }
        catch (Exception error) { notice.Text = error.Message; }
        finally { closing = false; }
        return Task.CompletedTask;
    }
    internal void CloseForTest()
    {
        if (!shell.Isolated) throw new InvalidOperationException("Test close requires isolated mode.");
        allowClose = true; Close();
    }
    internal async Task<bool> ConfirmLifecycleAsync(string action, string impact)
    {
        if (consoleDialogOpen) return false;
        if (root.XamlRoot is null)
        {
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnLoaded(object sender, RoutedEventArgs args) => loaded.TrySetResult();
            root.Loaded += OnLoaded;
            try { if (root.XamlRoot is null) await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
            finally { root.Loaded -= OnLoaded; }
        }
        consoleDialogOpen = true;
        try
        {
            var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = action + L.Text("？", "?"), Content = impact,
                PrimaryButtonText = action, CloseButtonText = L.Text("取消", "Cancel"), DefaultButton = ContentDialogButton.Close };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally { consoleDialogOpen = false; }
    }
    private void RenderPage() => RenderWorkspacePage();
    internal void ShowSettings() { selectedDevice = null; selectedPage = "settings"; RenderPage(); }
    internal void EditConnection(string targetCode, bool temporary)
    {
        selectedDevice = null; selectedPage = "connect"; RenderPage();
        pendingTemporary = null;
        code.Text = targetCode; pairing.Text = ""; pairingArea.Visibility = Visibility.Visible;
        temporaryControl.IsOn = temporary;
        pairing.Focus(FocusState.Keyboard);
    }
    internal void TemporaryConnectionStarted(TemporaryControl session)
    {
        if (!disposed && pendingTemporary == session && code.Text == session.Code) temporaryControl.IsOn = false;
    }
    private void UpdateState()
    {
        if (lastReady != shell.IsReady) { lastReady = shell.IsReady; if (setupCard?.Child is Panel oldSetup) oldSetup.Children.Remove(config); setupCard = null; RenderPage(); return; }
        if (!shell.IsReady) hostState.Text = L.Text("尚未加载本机服务", "The local service has not started");
        server.Text = shell.IsReady ? shell.ServerStatus.Caption : L.Text("尚未启动连接核心", "Connection service has not started");
        if (!uiPreview && selectedPage == "settings" && settingsNetworkState is not null) settingsNetworkState.Text = server.Text;
        string? draftTarget = code.Text.Length == 6 ? code.Text : null;
        SyncDraftToTargetDevice();
        string? blockReason = shell.OutgoingBlockReason(draftTarget);
        if (outgoingBlockedBar is not null)
        {
            outgoingBlockedBar.Message = blockReason ?? "";
            if (blockReason is not null) outgoingBlockedBar.IconSource = Ui.IconSource("triangle-exclamation");
            outgoingBlockedBar.IsOpen = blockReason is not null;
            outgoingBlockedBar.Visibility = blockReason is not null ? Visibility.Visible : Visibility.Collapsed;
        }
        bool validDraft = code.Text.Length == 6 && code.Text[0] != '0' && (pairing.Text.Length is 0 or 6) && !connectingDraft;
        bool existingDesktop = code.Text.Length == 6 && shell.HasDesktopWindow(code.Text);
        connect.IsEnabled = validDraft && shell.IsReady && (existingDesktop || (blockReason is null && shell.ServerConnected));
        terminal.IsEnabled = validDraft && shell.IsReady && blockReason is null && shell.ServerConnected;
        code.IsEnabled = pairing.IsEnabled = temporaryControl.IsEnabled = !connectingDraft && !shell.OutgoingControlBlocked;
        qualityChoices.IsEnabled = !connectingDraft && !shell.OutgoingControlBlocked;
        customQuality.IsEnabled = !connectingDraft && !shell.OutgoingControlBlocked;
        foreach (var button in draftButtons) button.IsEnabled = !connectingDraft && !shell.OutgoingControlBlocked;
        foreach (var button in hostButtons) button.IsEnabled = shell.IsReady && shell.HostCode.HasValue && !copying.Contains(button);
        notice.Visibility = string.IsNullOrEmpty(notice.Text) ? Visibility.Collapsed : Visibility.Visible;
        RefreshDevicePresenceNavigation();
        RefreshDeviceMetadataView();
    }
    private async Task ConnectAsync() => await ConnectDraftAsync(false);
    private async Task ConnectDraftAsync(bool isTerminal)
    {
        if (!(isTerminal ? terminal.IsEnabled : connect.IsEnabled) || connectingDraft) return;
        notice.Text = ""; connectingDraft = true;
        connectingDesktopDraft = !isTerminal;
        UpdateConnectButtonLabel();
        UpdateState();
        try
        {
            var temporary = pendingTemporary = temporaryControl.IsOn ? new TemporaryControl(code.Text) : null;
            if (isTerminal) await shell.ConnectTerminalAsync(code.Text, pairing.Text, temporary);
            else
            {
                var (quality, preserveCodec) = CurrentDraft();
                await shell.ConnectAsync(code.Text, pairing.Text, quality, preserveCodec, temporary);
            }
        }
        catch (Exception error) { if (!disposed) OnError(error.Message); }
        finally
        {
            connectingDraft = connectingDesktopDraft = false;
            if (!disposed) { UpdateConnectButtonLabel(); UpdateState(); }
        }
    }
    private int deviceListRevision;
    internal async Task RefreshDevicesAsync(string? forgottenCode = null)
    {
        int revision = ++deviceListRevision;
        if (forgottenCode is not null)
        {
            deviceList = DeviceMetadata.MergeDevices(deviceList, JsonSerializer.SerializeToElement(Array.Empty<object>()), forgottenCode);
            SyncDraftToTargetDevice();
            RenderDevices();
        }
        try
        {
            var loaded = await shell.DevicesAsync();
            if (disposed || revision != deviceListRevision) return;
            deviceList = DeviceMetadata.MergeDevices(deviceList, loaded);
            SyncDraftToTargetDevice();
            shell.UpdateDeviceWatch(deviceList, loaded);
            RenderDevices();
        }
        catch (Exception error) { if (!disposed) notice.Text = L.Text("设备读取失败：", "Could not read devices: ") + error.Message; }
    }
    private void HostChanged(JsonElement value)
    {
        localCode.Text = value.GetProperty("code").ValueKind == JsonValueKind.Number ? value.GetProperty("code").GetUInt32().ToString("000 000") : "— — —";
        if (revealPairing && value.GetProperty("pairing").ValueKind == JsonValueKind.String) localPairing.Text = value.GetProperty("pairing").GetString();
        hostState.Text = shell.SharingStatus;
        stopSharingButton.Visibility = shell.HostControllers > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSettingsHost(value);
        RefreshAuthorizedDevices(value);
        UpdateState();
    }
    private void OnError(string error)
    {
        string text = error.StartsWith('{') || error.StartsWith("nonRetryable ", StringComparison.OrdinalIgnoreCase)
            ? DesktopRetryPolicy.Describe(error).Message
            : error;
        notice.Text = text;
        notice.Visibility = Visibility.Visible;
        if (error.Contains("pairing", StringComparison.OrdinalIgnoreCase) || error.Contains("hostkey", StringComparison.OrdinalIgnoreCase)) pairingArea.Visibility = Visibility.Visible;
    }
    internal void ShowTerminal(TerminalPane pane)
    {
        if (disposed) return;
        if (!terminalHost.Children.Contains(pane)) terminalHost.Children.Add(pane);
        foreach (var other in terminalHost.Children.OfType<TerminalPane>()) { other.Visibility = other == pane ? Visibility.Visible : Visibility.Collapsed; other.SetSelected(other == pane); }
        if (home is not null) home.Visibility = Visibility.Collapsed;
        terminalHost.Visibility = Visibility.Visible; pane.FocusTerminal();
    }
    internal void RemoveTerminal(TerminalPane pane)
    {
        bool selected = pane.Visibility == Visibility.Visible;
        terminalHost.Children.Remove(pane);
        if (terminalHost.Children.Count == 0) { if (terminalFullscreen) ToggleTerminalFullscreen(); RenderPage(); }
        else if (selected && terminalHost.Children.LastOrDefault() is TerminalPane remaining) ShowTerminal(remaining);
    }
    internal void ToggleTerminalFullscreen()
    {
        terminalFullscreen = !terminalFullscreen;
        AppWindow.SetPresenter(terminalFullscreen ? Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen : Microsoft.UI.Windowing.AppWindowPresenterKind.Default);
        if (!terminalFullscreen) ConfigureConsoleFrame();
        if (workspaceNavigation is not null) workspaceNavigation.IsPaneVisible = !terminalFullscreen;
        LayoutWorkspace();
    }
}
