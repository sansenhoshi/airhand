using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;

namespace Airhand.WinUI;

// C09/D06 exception: only this VT rendering/input surface uses WebView2.
// Credentials, authenticated sessions, resume tokens and ACK policy stay native.
internal sealed class TerminalPane : UserControl, IAsyncDisposable
{
    private const string Origin = "terminal.airhand.local";
    private static Task<CoreWebView2Environment>? sharedEnvironment;
    private static string? userData;
    private readonly CoreClient core;
    private readonly Func<ulong> nextRoute;
    private readonly DispatcherQueue ui;
    private readonly Func<bool> canFocus;
    private readonly WebView2 web = new();
    private readonly TextBlock state = new() { Text = "正在初始化终端…", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock title = new() { FontSize = 16 };
    private readonly TextBlock terminalRtt = Ui.Text("— ms", 11, true);
    private readonly Button smaller = Ui.IconButton("magnifier-minus", "减小字号");
    private readonly Button larger = Ui.IconButton("magnifier-plus", "增大字号");
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource stop = new();
    private readonly Dictionary<string, (ulong Route, uint Term, ulong Offset)> writes = new();
    private readonly Dictionary<string, TaskCompletionSource<string>> snapshots = new();
    private static readonly int[] FontSizes = [11, 12, 13, 14, 15, 16, 18, 20, 22, 24];
    private ulong route, received, processed, acked;
    private uint sid, term;
    private string? token;
    private string? pairing;
    private uint cols = 80, rows = 24;
    private int retry, font = 3;
    private long ticket;
    private bool initialized, disposed, connecting, live, retryScheduled, preparing = true;
    private bool selected, previewingPaste;
    private string terminalState = "opening";
    private CancellationTokenSource? ackTimer, resizeTimer, openTimer;
    internal string Code { get; }
    internal string HostName { get; private set; }
    internal bool Active => !disposed && (preparing || connecting || live || retryScheduled);
    internal bool Live => !disposed && live;
    internal bool IsOpen => live && terminalState == "open";
    internal ulong ReceivedBytes => received;
    internal ulong ConsumedBytes => processed;
    internal ulong AckedBytes => acked;
    internal Task Ready => ready.Task;
    internal event Action? Connected;
    internal event Action? Changed;
    internal event Action? CloseRequested;
    internal event Action? FullscreenRequested;

    internal TerminalPane(CoreClient core, Func<ulong> nextRoute, string code, string? pairing, Func<bool> canFocus)
    {
        this.core = core; this.nextRoute = nextRoute; Code = code; HostName = code; this.pairing = pairing;
        this.canFocus = canFocus;
        ui = DispatcherQueue; title.Text = "终端 · " + code;
        var root = new Grid(); root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); root.RowDefinitions.Add(new RowDefinition());
        var toolbar = new Grid { Height = 40, Padding = new Thickness(10, 0, 8, 0), ColumnSpacing = 8, Background = Ui.Resource("LayerFillColorDefaultBrush") };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition()); toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        title.FontSize = 13; title.TextTrimming = TextTrimming.CharacterEllipsis; title.MaxWidth = 180; title.VerticalAlignment = VerticalAlignment.Center;
        var codeLabel = Ui.Text(code.Length == 6 ? code[..3] + " " + code[3..] : code, 11, true);
        toolbar.Children.Add(Ui.Row(Ui.Icon("terminal", 15), title, codeLabel, terminalRtt));
        var help = Ui.IconButton("circle-info", "终端快捷键帮助");
        ToolTipService.SetToolTip(help, "终端复制、粘贴和中断快捷键");
        help.Flyout = new Flyout { Content = Ui.Text("有选区 Ctrl+C：复制；无选区：发送中断\nCtrl+Shift+C：仅复制\nCtrl+V / Ctrl+Shift+V：粘贴，多行先预览\n右键：复制／粘贴菜单，可在终端连接操作中开启快速粘贴", 12) };
        var fullscreen = Ui.IconButton("arrows-expand", "全屏 / 退出全屏"); fullscreen.Click += (_, _) => FullscreenRequested?.Invoke();
        var more = Ui.IconButton("ellipsis-vertical", "终端连接操作"); var menu = new MenuFlyout();
        var reconnect = new MenuFlyoutItem { Text = "重新连接" }; reconnect.Click += async (_, _) => await ConnectAsync(true); menu.Items.Add(reconnect);
        var quickPaste = new ToggleMenuFlyoutItem { Text = "右键快速粘贴", IsChecked = UserPreferences.Current.TerminalQuickPaste };
        menu.Opening += (_, _) => quickPaste.IsChecked = UserPreferences.Current.TerminalQuickPaste;
        quickPaste.Click += async (_, _) =>
        {
            bool enabled = quickPaste.IsChecked;
            try { await UserPreferences.SaveAsync(p => p with { TerminalQuickPaste = enabled }); }
            catch (Exception error) { quickPaste.IsChecked = UserPreferences.Current.TerminalQuickPaste; state.Text = "快速粘贴设置未保存：" + error.Message; }
        };
        menu.Items.Add(quickPaste);
        var restart = new MenuFlyoutItem { Text = "重新打开终端" }; restart.Click += (_, _) => Restart(); menu.Items.Add(restart); more.Flyout = menu;
        var close = Ui.IconButton("link-slash", "断开终端"); close.Click += (_, _) => CloseRequested?.Invoke();
        foreach (var (button, name) in new[] { (smaller, "减小字号"), (larger, "增大字号") })
        {
            button.Height = 30; button.MinHeight = 30; button.Padding = new Thickness(7, 3, 7, 3); button.FontSize = 12; button.BorderThickness = new Thickness(0); button.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name); ToolTipService.SetToolTip(button, name);
        }
        smaller.Click += (_, _) => SetFont(font - 1); larger.Click += (_, _) => SetFont(font + 1);
        var actions = Ui.Row(help, smaller, larger, fullscreen, more, close); actions.Spacing = 2; Grid.SetColumn(actions, 1); toolbar.Children.Add(actions);
        root.Children.Add(toolbar); Grid.SetRow(state, 1); state.FontSize = 12; state.Margin = new Thickness(12, 4, 12, 4); root.Children.Add(state); Grid.SetRow(web, 2); root.Children.Add(web); Content = root;
        state.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => state.Visibility = state.Text.StartsWith("已连接", StringComparison.Ordinal) ? Visibility.Collapsed : Visibility.Visible);
        core.Event += CoreEvent;
        Loaded += async (_, _) => { if (!initialized) { initialized = true; await InitializeAsync(); } else FocusTerminal(); };
        SetFont(font);
    }
    private static async Task<CoreWebView2Environment> EnvironmentAsync()
    {
        await Task.Run(SweepStaleData);
        userData = Path.Combine(Path.GetTempPath(), "Airhand.WinUI.Terminal-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N"));
        await Task.Run(() => Directory.CreateDirectory(userData));
        return await CoreWebView2Environment.CreateWithOptionsAsync(null, userData, new CoreWebView2EnvironmentOptions());
    }
    private async Task InitializeAsync()
    {
        try
        {
            var environment = await (sharedEnvironment ??= EnvironmentAsync()); if (disposed) return;
            var options = environment.CreateCoreWebView2ControllerOptions(); options.IsInPrivateModeEnabled = true; options.ProfileName = "AirhandTerminal";
            await web.EnsureCoreWebView2Async(environment, options); if (disposed) { web.Close(); return; }
            var browser = web.CoreWebView2;
            browser.Settings.AreDefaultContextMenusEnabled = false; browser.Settings.AreDevToolsEnabled = false;
            browser.Settings.AreDefaultScriptDialogsEnabled = false; browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.AreBrowserAcceleratorKeysEnabled = false; browser.Settings.IsStatusBarEnabled = false; browser.Settings.IsZoomControlEnabled = false;
            browser.SetVirtualHostNameToFolderMapping(Origin, Path.Combine(AppContext.BaseDirectory, "terminal"), CoreWebView2HostResourceAccessKind.DenyCors);
            browser.NavigationStarting += (_, args) => { if (!Trusted(args.Uri)) args.Cancel = true; };
            browser.NewWindowRequested += (_, args) => args.Handled = true;
            browser.DownloadStarting += (_, args) => args.Cancel = true;
            browser.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            browser.WebMessageReceived += WebMessage;
            browser.NavigationCompleted += (_, args) => { if (!args.IsSuccess && !disposed) { preparing = false; state.Text = "终端本地页面加载失败：" + args.WebErrorStatus; ready.TrySetException(new InvalidOperationException(state.Text)); } };
            browser.Navigate("https://" + Origin + "/index.html");
        }
        catch (Exception error) { if (!disposed) { preparing = false; state.Text = "终端初始化失败：" + error.Message; ready.TrySetException(error); } }
    }
    private static bool Trusted(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.Host == Origin && uri.Port == 443;
    private void Post(object value) { if (!disposed && web.CoreWebView2 is not null) web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(value)); }
    private async void WebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (disposed || !Trusted(args.Source)) return;
        try
        {
            if (args.WebMessageAsJson.Length > 32 * 1024 * 1024) throw new InvalidDataException("Terminal message exceeds limit");
            using var document = JsonDocument.Parse(args.WebMessageAsJson); var message = document.RootElement;
            switch (message.GetProperty("kind").GetString())
            {
                case "ready": cols = Dimension(message, "cols"); rows = Dimension(message, "rows"); SetFont(font); preparing = false; ready.TrySetResult(); break;
                case "resize": cols = Dimension(message, "cols"); rows = Dimension(message, "rows"); ScheduleResize(); break;
                case "input": if (IsOpen) { string text = message.GetProperty("data").GetString() ?? ""; if (text.Length <= 64 * 1024 + 2) Command(new { cmd = "terminalInput", sid, term, data = text }); } break;
                case "consumed":
                    if (writes.Remove(message.GetProperty("ticket").GetString() ?? "", out var write) && write.Route == route && write.Term == term && live) { processed = Math.Max(processed, write.Offset); ScheduleAck(); } break;
                case "copy":
                    var content = new DataPackage(); content.SetText(message.GetProperty("text").GetString() ?? ""); Clipboard.SetContent(content); Post(new { kind = "copied" }); break;
                case "context":
                    if (TerminalPastePolicy.QuickPasteOnContext(UserPreferences.Current.TerminalQuickPaste, message.GetProperty("selection").GetBoolean())) await PasteAsync();
                    else Post(new { kind = "showMenu" });
                    break;
                case "paste": await PasteAsync(); break;
                case "pasteText": await PasteAsync(message.GetProperty("text").GetString()); break;
                case "snapshot": if (snapshots.Remove(message.GetProperty("ticket").GetString() ?? "", out var snapshot)) snapshot.TrySetResult(message.GetProperty("text").GetString() ?? ""); break;
            }
        }
        catch (Exception error) { if (!disposed) state.Text = "终端操作失败：" + error.Message; }
    }
    private static uint Dimension(JsonElement value, string key) => Math.Clamp(value.GetProperty(key).GetUInt32(), 1, 1000);
    private async Task PasteAsync(string? supplied = null)
    {
        if (disposed || !selected || !IsOpen || previewingPaste || AutomationLease.Active) return;
        ulong targetRoute = route; uint targetTerm = term;
        bool SameTarget() => !disposed && selected && IsOpen && route == targetRoute && term == targetTerm;
        previewingPaste = true;
        try
        {
            if (supplied is null)
            {
                var clip = Clipboard.GetContent();
                if (!clip.Contains(StandardDataFormats.Text)) return;
                supplied = await clip.GetTextAsync();
            }
            if (!SameTarget() || string.IsNullOrEmpty(supplied)) return;
            if (System.Text.Encoding.UTF8.GetByteCount(supplied) > 512 * 1024)
            { state.Text = "粘贴内容超过 512 KiB，请分段粘贴。"; return; }
            async Task<bool> ConfirmMultilineAsync()
            {
                var preview = new TextBox { Text = supplied, IsReadOnly = true, AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap, MaxHeight = 240, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas") };
                var dialog = new ContentDialog { XamlRoot = XamlRoot, RequestedTheme = ActualTheme,
                    Title = "粘贴多行内容到远程终端？", Content = new StackPanel { Spacing = 8, Children = {
                        Ui.Text("目标主机：" + HostName + "（" + Code + "）", 13), preview } },
                    PrimaryButtonText = "粘贴到远端", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
                return await dialog.ShowAsync() == ContentDialogResult.Primary;
            }
            if (!await TerminalPastePolicy.CanSendAsync(supplied, ConfirmMultilineAsync, SameTarget)) return;
            Post(new { kind = "paste", text = supplied }); FocusTerminal();
        }
        finally { previewingPaste = false; }
    }
    private void CoreEvent(ulong window, JsonElement message)
    {
        ulong current = route;
        if (window != current || current == 0) return;
        ui.TryEnqueue(() => { if (!disposed && route == current) Handle(message); });
    }
    private void Handle(JsonElement message)
    {
        switch (message.GetProperty("type").GetString())
        {
            case "connected":
                var info = message.GetProperty("info"); sid = info.GetProperty("sid").GetUInt32(); HostName = info.GetProperty("hostName").GetString() ?? Code;
                title.Text = HostName; ToolTipService.SetToolTip(title, "控制码 " + Code + " · 安全码 " + info.GetProperty("safety").GetString());
                live = true; retry = 0; state.Text = "正在打开/恢复终端…"; OpenTerminal(); Connected?.Invoke(); Changed?.Invoke(); break;
            case "session": HandleSession(message.GetProperty("event")); break;
            case "saveError": state.Text = "设备保存失败：" + message.GetProperty("error").GetString(); break;
        }
    }
    private void HandleSession(JsonElement value)
    {
        string? type = value.GetProperty("type").GetString();
        if (type == "stats") { terminalRtt.Text = value.TryGetProperty("rttMs", out var rtt) && rtt.ValueKind == JsonValueKind.Number ? Math.Round(rtt.GetDouble()) + " ms" : "— ms"; return; }
        if (type == "hello") { Post(new { kind = "windows", value = value.GetProperty("platform").GetString() == "windows" }); return; }
        if (type == "closed") { Disconnected(value.GetProperty("reason").GetRawText(), value.GetProperty("retry").GetBoolean()); return; }
        if (!value.TryGetProperty("term", out var id) || id.GetUInt32() != term) return;
        switch (type)
        {
            case "terminalOpened":
                openTimer?.Cancel(); ulong before = received; ulong offset = value.GetProperty("offset").GetUInt64();
                if (value.GetProperty("resumed").GetBoolean() && offset > before) WriteLocal("\r\n\x1b[2m断线期间有一段输出未被保留。\x1b[0m\r\n");
                token = value.GetProperty("token").GetString(); received = processed = acked = offset; terminalState = "open";
                state.Text = "已连接 · Ctrl+C 中断/复制，右键复制/粘贴"; Post(new { kind = "enabled", value = true }); SendResize(); FocusTerminal(); break;
            case "terminalOutput":
                received += value.GetProperty("bytes").GetUInt32(); string key = (++ticket).ToString(); writes[key] = (route, term, received);
                Post(new { kind = "write", data = value.GetProperty("data").GetString(), ticket = key }); return;
            case "terminalExited":
                terminalState = "exited"; token = null; Post(new { kind = "enabled", value = false }); state.Text = "远程程序已退出，退出码：" + value.GetProperty("code"); break;
            case "terminalFailed":
                openTimer?.Cancel(); terminalState = "failed"; Post(new { kind = "enabled", value = false }); state.Text = "终端未能打开：" + value.GetProperty("error") + " " + value.GetProperty("detail"); break;
        }
        Changed?.Invoke();
    }
    internal async Task ConnectAsync(bool fresh = false)
    {
        if (disposed || connecting) return;
        if (!ready.Task.IsCompletedSuccessfully) { state.Text = "终端控件尚未就绪，请稍后或关闭后重新打开。"; return; }
        connecting = true; retryScheduled = false; live = false; Post(new { kind = "enabled", value = false });
        if (route != 0) core.Send(new { op = "closeWindow", window = route });
        ulong expected = nextRoute(); route = expected; Changed?.Invoke();
        try { await core.RequestAsync(new { op = "connect", window = expected, code = Code, fresh, options = new { terminal = true, pairing = string.IsNullOrWhiteSpace(pairing) ? null : pairing, audio = false } }); }
        catch (Exception error) { if (!disposed && route == expected) Disconnected(error.Message, true); }
        finally { if (route == expected) connecting = false; Changed?.Invoke(); }
    }
    private void OpenTerminal()
    {
        if (!live || terminalState is "exited" or "failed") return;
        terminalState = "opening"; ++term;
        Command(new { cmd = "terminalOpen", sid, term, size = new { cols, rows }, resume = token is null ? null : new { token, offset = received } });
        openTimer?.Cancel(); openTimer = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); var timer = openTimer;
        _ = WaitForOpenAsync();
        async Task WaitForOpenAsync() { try { await Task.Delay(15000, timer.Token); if (!disposed && terminalState == "opening") { terminalState = "failed"; state.Text = "终端打开超时，远端版本可能不支持。"; } } catch (OperationCanceledException) { } finally { if (ReferenceEquals(openTimer, timer)) openTimer = null; timer.Dispose(); } }
    }
    private void Restart() { if (disposed) return; token = null; received = processed = acked = 0; writes.Clear(); terminalState = "opening"; Post(new { kind = "reset" }); OpenTerminal(); FocusTerminal(); }
    private void Disconnected(string reason, bool retryable)
    {
        bool policyBlocked = reason.Contains("incomingControlActive", StringComparison.OrdinalIgnoreCase) || reason.Contains("selfControl", StringComparison.OrdinalIgnoreCase);
        live = false; sid = 0; openTimer?.Cancel(); ackTimer?.Cancel(); Post(new { kind = "enabled", value = false });
        state.Text = policyBlocked ? DesktopRetryPolicy.Describe(reason).Message : "连接中断：" + reason;
        string[] stopReasons = ["pairing", "hostkey", "invalidcode", "kicked", "incompatible", "terminalunavailable", "ratelimited", "codenotfound", "codechanged", "nonretryable", "incomingcontrolactive", "selfcontrol"];
        if (!retryable || stopReasons.Any(x => reason.Contains(x, StringComparison.OrdinalIgnoreCase))) retryScheduled = false;
        if (retryable && !retryScheduled && retry < 30 && !stopReasons.Any(x => reason.Contains(x, StringComparison.OrdinalIgnoreCase)))
        {
            retryScheduled = true; int attempt = ++retry;
            ulong expected = route;
            _ = LaterAsync();
            async Task LaterAsync() { try { await Task.Delay(TimeSpan.FromSeconds(reason.Contains("hostoffline", StringComparison.OrdinalIgnoreCase) ? 60 : reason.Contains("notconnected", StringComparison.OrdinalIgnoreCase) ? 5 : Math.Min(8, Math.Pow(2, attempt - 1))), stop.Token); if (!disposed && retryScheduled && route == expected) await ConnectAsync(); } catch (OperationCanceledException) { } }
        }
        Changed?.Invoke();
    }
    internal void StopPendingByIncomingControl()
    {
        if (disposed || live || (!connecting && !retryScheduled)) return;
        if (route != 0) core.Send(new { op = "closeWindow", window = route });
        route = 0; connecting = false; retryScheduled = false;
        Post(new { kind = "enabled", value = false });
        state.Text = DeviceControlPolicy.IncomingControlBlockedMessage;
        Changed?.Invoke();
    }
    private void ScheduleAck()
    {
        if (processed - acked >= 32 * 1024) { SendAck(); return; }
        if (ackTimer is { IsCancellationRequested: false }) return;
        ackTimer = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); var timer = ackTimer;
        _ = LaterAsync();
        async Task LaterAsync() { try { await Task.Delay(30, timer.Token); ackTimer = null; SendAck(); } catch (OperationCanceledException) { } finally { if (ReferenceEquals(ackTimer, timer)) ackTimer = null; timer.Dispose(); } }
    }
    private void SendAck() { ackTimer?.Cancel(); ackTimer = null; if (disposed || !live || processed <= acked) return; acked = processed; Command(new { cmd = "terminalAck", sid, term, offset = acked }); }
    private void ScheduleResize()
    {
        resizeTimer?.Cancel(); resizeTimer = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); var timer = resizeTimer;
        _ = LaterAsync();
        async Task LaterAsync() { try { await Task.Delay(80, timer.Token); SendResize(); } catch (OperationCanceledException) { } finally { if (ReferenceEquals(resizeTimer, timer)) resizeTimer = null; timer.Dispose(); } }
    }
    private void SendResize() { if (live && terminalState == "open") Command(new { cmd = "terminalResize", sid, term, size = new { cols, rows } }); }
    private void Command(object command) { if (!disposed && sid != 0) core.Send(new { op = "command", command }); }
    private void WriteLocal(string text) => Post(new { kind = "write", data = text, ticket = "local" });
    private void SetFont(int index) { font = Math.Clamp(index, 0, FontSizes.Length - 1); smaller.IsEnabled = font > 0; larger.IsEnabled = font < FontSizes.Length - 1; Post(new { kind = "font", size = FontSizes[font] }); }
    internal void SetSelected(bool value) { selected = value; }
    internal void FocusTerminal() { if (disposed || !selected || !canFocus()) return; web.Focus(FocusState.Programmatic); Post(new { kind = "focus" }); }
    internal void ServerConnected() { if (!disposed && !live && !connecting && retryScheduled) { retryScheduled = false; _ = ConnectAsync(); } }
    internal void ServerChanged() { if (disposed) return; live = false; sid = 0; if (route != 0) core.Send(new { op = "closeWindow", window = route }); route = 0; connecting = false; retryScheduled = true; Post(new { kind = "enabled", value = false }); }
    internal void SendForTest(string text) { if (IsOpen) Command(new { cmd = "terminalInput", sid, term, data = text }); }
    internal async Task<string> SnapshotForTestAsync()
    {
        string key = (++ticket).ToString(); var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously); snapshots[key] = done;
        Post(new { kind = "snapshot", ticket = key }); try { return await done.Task.WaitAsync(TimeSpan.FromSeconds(5)); } finally { snapshots.Remove(key); }
    }
    internal async Task CaptureForTestAsync(string path)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var folder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(directory);
        var file = await folder.CreateFileAsync(Path.GetFileName(path), Windows.Storage.CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(Windows.Storage.FileAccessMode.ReadWrite);
        await web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
    }
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        if (sid != 0) Command(new { cmd = "terminalClose", sid, term });
        disposed = true; stop.Cancel(); ackTimer?.Cancel(); resizeTimer?.Cancel(); openTimer?.Cancel();
        core.Event -= CoreEvent; if (route != 0) core.Send(new { op = "closeWindow", window = route });
        ready.TrySetCanceled(); foreach (var snapshot in snapshots.Values) snapshot.TrySetCanceled(); writes.Clear(); snapshots.Clear(); web.Close();
        await Task.CompletedTask;
    }
    private static bool DeleteOwnData(string folder)
    {
        string full = Path.GetFullPath(folder), temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(full), @"^Airhand\.WinUI\.Terminal-[0-9]+-[a-f0-9]{32}$")) return false;
        try
        {
            if (!Directory.Exists(full)) return true;
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) return false;
            Directory.Delete(full, true); return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
    private static void SweepStaleData()
    {
        foreach (string folder in Directory.EnumerateDirectories(Path.GetTempPath(), "Airhand.WinUI.Terminal-*").Take(32))
        {
            var match = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(folder), @"^Airhand\.WinUI\.Terminal-([0-9]+)-[a-f0-9]{32}$");
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out int pid) || pid == Environment.ProcessId) continue;
            try { using var process = System.Diagnostics.Process.GetProcessById(pid); if (!process.HasExited) continue; } catch (ArgumentException) { } catch { continue; }
            DeleteOwnData(folder);
        }
    }
    internal static async Task ShutdownAsync()
    {
        string? folder = userData; sharedEnvironment = null;
        if (folder is null) return;
        for (int i = 0; i < 10; ++i) { if (await Task.Run(() => DeleteOwnData(folder))) break; await Task.Delay(200); }
    }
}
