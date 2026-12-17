using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    internal Func<ulong, object, Task<JsonElement>>? RequestCore;
    private bool clipboardEnabled = true, sessionOperationBusy;
    private string peerPlatform = "windows";
    private readonly HashSet<string> peerActions = [];
    private readonly SemaphoreSlim sessionDialogs = new(1, 1);
    internal bool ClipboardEnabled => clipboardEnabled;
    private long fileOffer;
    private readonly HashSet<uint> activeFetches = [];
    private int interruptedFetches;
    private Func<string> fileStatus = () => L.Text("尚未准备文件。", "No files prepared.");
    private void ReadFileActivity(JsonElement value)
    {
        if (value.GetProperty("offer").GetInt64() != fileOffer) return;
        uint fetch = value.GetProperty("fetch").GetUInt32();
        string? phase = value.GetProperty("phase").GetString();
        if (phase == "requested") activeFetches.Add(fetch);
        else
        {
            activeFetches.Remove(fetch);
            if (phase is "failed" or "interrupted") ++interruptedFetches;
        }
        fileStatus = () => activeFetches.Count > 0 ? L.Format("正在处理远端的 {0} 个文件读取请求。", "Processing remote file requests: {0}.", activeFetches.Count) :
            interruptedFetches != 0 ? L.Text("文件传输失败或中断，请在远端检查后重新粘贴。", "File transfer failed or was interrupted. Check the remote device, then paste again.") :
            L.Text("本机已写完远端请求的数据；未收到远端保存回执。", "The requested data has been sent. The remote device has yet to confirm it was saved.");
        ShowLocalNotice(fileStatus());
    }
    private void FileSessionClosed()
    {
        if (fileOffer == 0) return;
        ++fileOffer; activeFetches.Clear(); fileStatus = () => L.Text("会话已断开，之前准备的文件不再可用；远端保存结果未知。", "Session disconnected. Previously prepared files are unavailable and the remote save status is unknown.");
    }

    private async Task RunSessionOperationAsync(Func<string> label, Func<uint, ulong, Task<string?>> action)
    {
        if (closed || SessionId == 0 || RequestCore is null) { ShowLocalNotice(L.Text("连接尚未就绪。", "The connection is still getting ready.")); return; }
        if (sessionOperationBusy) { ShowLocalNotice(L.Text("请等待当前操作完成。", "Wait for the current operation to finish.")); return; }
        ReleaseInput(); sessionOperationBusy = true;
        uint sid = SessionId; ulong route = (ulong)Interlocked.Read(ref inputRoute);
        try
        {
            string? result = await action(sid, route);
            if (!closed && SessionId == sid && (ulong)Interlocked.Read(ref inputRoute) == route && result is not null) ShowLocalNotice(result);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!closed) ShowLocalNotice(label() + L.Text("失败：", " failed: ") + error.Message); }
        finally { sessionOperationBusy = false; }
    }
    private async Task<JsonElement> SessionRequestAsync(uint sid, ulong route, object payload)
    {
        if (closed || SessionId != sid || (ulong)Interlocked.Read(ref inputRoute) != route || RequestCore is null)
            throw new OperationCanceledException("Session changed before the operation completed.");
        var result = await RequestCore(route, payload).WaitAsync(inputStop.Token);
        if (closed || SessionId != sid || (ulong)Interlocked.Read(ref inputRoute) != route)
            throw new OperationCanceledException("Session changed while the operation was being submitted.");
        return result;
    }
    private async Task SendClipboardTextAsync()
    {
        if (!StreamOperable) { ShowLocalNotice(L.Text("画面和输入映射尚未就绪，未发送文本。", "Text was not sent because video and input mapping are still getting ready.")); return; }
        int expectedInputEpoch = Volatile.Read(ref inputEpoch);
        if (AutomationLease.Active) throw new InvalidOperationException("Validation cannot read the user's clipboard");
        await RunSessionOperationAsync(() => L.Text("发送文本", "Send text"), async (sid, route) =>
        {
            var data = Clipboard.GetContent();
            if (!data.Contains(StandardDataFormats.Text)) return L.Text("剪贴板里没有文本。", "There is no text on the clipboard.");
            string text = await data.GetTextAsync(); if (text.Length == 0) return L.Text("剪贴板里没有文本。", "There is no text on the clipboard.");
            int sent = 0;
            try
            {
                foreach (string chunk in SessionTextInput.Chunks(text))
                {
                    if (!StreamOperable || expectedInputEpoch != Volatile.Read(ref inputEpoch)) return L.Format("显示目标发生变化，已提交 {0} 个字符，剩余未发送。", "The target display changed. Characters queued: {0}. Remaining text was not sent.", sent);
                    await SessionRequestAsync(sid, route, new { op = "input", window = route, @event = new { type = "text", text = chunk } });
                    sent += chunk.EnumerateRunes().Count();
                }
            }
            catch (Exception error) when (error is not OperationCanceledException) { throw new InvalidOperationException(L.Format("已提交 {0} 个字符，剩余未发送：{1}", "Characters queued: {0}. The remaining text was not sent: {1}", sent, error.Message), error); }
            return L.Format("已提交 {0} 个字符到对端输入队列。", "Characters queued on the remote device: {0}.", sent);
        });
    }
    private async Task SetClipboardSyncAsync(bool enabled)
    {
        await RunSessionOperationAsync(() => L.Text("剪贴板同步", "Clipboard sync"), async (sid, route) =>
        {
            await SessionRequestAsync(sid, route, new { op = "command", command = new { cmd = "clipboardSync", sid, enabled } });
            clipboardEnabled = enabled;
            ControlSettingsChanged?.Invoke();
            return enabled ? L.Text("当前连接的剪贴板同步已启用。", "Clipboard sync is on for this connection.") : L.Text("当前连接的剪贴板同步已关闭。", "Clipboard sync is off for this connection.");
        });
    }
    private async Task AnnouncePathsAsync(string[] paths, int unavailable = 0)
    {
        if (!clipboardEnabled) { ShowLocalNotice(L.Text("请先启用当前连接的剪贴板同步。", "Turn on clipboard sync for this connection first.")); return; }
        if (paths.Length == 0) { if (unavailable != 0) ShowLocalNotice(L.Format("未能准备 {0} 项，请先保存到本机磁盘。", "Items unavailable: {0}. Save them to your local disk first.", unavailable)); return; }
        await RunSessionOperationAsync(() => L.Text("准备文件", "Prepare files"), async (sid, route) =>
        {
            long offer = ++fileOffer; activeFetches.Clear(); interruptedFetches = 0;
            Func<string> preparing = () => L.Text("正在准备所选文件…", "Preparing selected files…");
            fileStatus = preparing;
            JsonElement result;
            try { result = await SessionRequestAsync(sid, route, new { op = "offerFiles", window = route, offer, paths }); }
            catch { if (fileOffer == offer) fileStatus = () => L.Text("准备失败，请重新选择文件。", "Could not prepare the files. Select them again."); throw; }
            int count = result.GetProperty("count").GetInt32(), skipped = result.GetProperty("skipped").GetInt32() + unavailable;
            string Prepared()
            {
                string text = count == 0 ? L.Text("没有可准备的文件。", "No files could be prepared.") : L.Format("已准备 {0} 个文件或文件夹，请在远端目标文件夹粘贴。", "Items ready to paste: {0}. Paste them in the destination folder on the remote device.", count);
                return skipped > 0 ? text + L.Format("未能准备 {0} 项。", " Items skipped: {0}.", skipped) : text;
            }
            if (ReferenceEquals(fileStatus, preparing)) fileStatus = Prepared;
            return fileStatus();
        });
    }
    private async Task PickSessionFilesAsync(bool folder)
    {
        if (AutomationLease.Active) throw new InvalidOperationException("Validation cannot open a physical file picker");
        if (closed || SessionId == 0 || !clipboardEnabled || sessionOperationBusy) { ShowLocalNotice(L.Text("请先连接并启用剪贴板同步。", "Connect and turn on clipboard sync first.")); return; }
        ReleaseInput(); uint sid = SessionId; ulong route = (ulong)Interlocked.Read(ref inputRoute);
        try
        {
            string[] paths;
            if (folder)
            {
                var picker = new Microsoft.Windows.Storage.Pickers.FolderPicker(AppWindow.Id);
                var selected = await picker.PickSingleFolderAsync(); paths = selected is null ? [] : [selected.Path];
            }
            else
            {
                var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(AppWindow.Id); picker.FileTypeFilter.Add("*");
                paths = (await picker.PickMultipleFilesAsync()).Select(item => item.Path).ToArray();
            }
            if (!closed && SessionId == sid && (ulong)Interlocked.Read(ref inputRoute) == route) await AnnouncePathsAsync(paths);
        }
        catch (Exception error) { if (!closed) ShowLocalNotice(L.Text("选择文件失败：", "Could not select files: ") + error.Message); }
    }
    private void ConfigureFileDrop()
    {
        inputLayer.AllowDrop = !AutomationLease.Active;
        inputLayer.DragOver += (_, args) =>
        {
            ReleaseInput();
            if (closed || SessionId == 0 || !clipboardEnabled || sessionOperationBusy || !args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            args.AcceptedOperation = DataPackageOperation.Copy; args.DragUIOverride.Caption = L.Text("准备文件，等待远端粘贴", "Preparing files to paste on the remote device"); args.Handled = true;
        };
        inputLayer.Drop += async (_, args) =>
        {
            if (closed || SessionId == 0 || !clipboardEnabled || sessionOperationBusy || AutomationLease.Active) return;
            var deferral = args.GetDeferral(); uint sid = SessionId; ulong route = (ulong)Interlocked.Read(ref inputRoute);
            try
            {
                var items = await args.DataView.GetStorageItemsAsync();
                if (closed || SessionId != sid || (ulong)Interlocked.Read(ref inputRoute) != route) return;
                string[] paths = items.Select(item => item.Path).Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
                await AnnouncePathsAsync(paths, items.Count - paths.Length); args.Handled = true;
            }
            catch (Exception error) { if (!closed) ShowLocalNotice(L.Text("拖放准备失败：", "Could not prepare dropped files: ") + error.Message); }
            finally { deferral.Complete(); }
        };
    }
    private async Task SendComboAsync(string[] keys)
    {
        if (!StreamOperable) { ShowLocalNotice(L.Text("画面和输入映射尚未就绪，未发送快捷键。", "The shortcut was not sent because video and input mapping are still getting ready.")); return; }
        await RunSessionOperationAsync(() => L.Text("快捷键", "Keyboard shortcut"), async (sid, route) =>
        {
            await SessionRequestAsync(sid, route, new { op = "command", command = new { cmd = "input", sid, events = SessionTextInput.Combo(keys) } });
            return L.Text("快捷键已提交到对端输入队列。", "Shortcut queued on the remote device.");
        });
    }
    private async Task SendSystemActionAsync(string action, Func<string> label)
    {
        if (!peerActions.Contains(action) || SessionId == 0) return;
        uint expectedSid = SessionId; ulong expectedRoute = (ulong)Interlocked.Read(ref inputRoute); await sessionDialogs.WaitAsync(inputStop.Token);
        try
        {
            ReleaseInput();
            var dialog = BuildSessionCommandDialog(label,
                () => L.Text("此操作将发送到当前远端设备。是否继续？", "Send this command to the current remote device?"));
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed || SessionId != expectedSid || (ulong)Interlocked.Read(ref inputRoute) != expectedRoute) return;
            await RunSessionOperationAsync(label, async (sid, route) => { await SessionRequestAsync(sid, route, new { op = "input", window = route, @event = new { type = "system", action } }); return L.Text("系统操作已提交到对端。", "System command sent to the remote device."); });
        }
        finally { refreshSessionDialogLanguage = null; sessionDialogs.Release(); }
    }
    private async Task ConfirmComboAsync(Func<string> label, string[] keys)
    {
        uint sid = SessionId; ulong route = (ulong)Interlocked.Read(ref inputRoute);
        await sessionDialogs.WaitAsync(inputStop.Token);
        try
        {
            if (closed || SessionId != sid) return;
            ReleaseInput();
            var dialog = BuildSessionCommandDialog(label,
                () => L.Text("此快捷键可能关闭或锁定远端窗口。未保存的工作可能受影响。", "This shortcut may close a remote window or lock the device. Unsaved work may be affected."));
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && !closed && SessionId == sid && (ulong)Interlocked.Read(ref inputRoute) == route) await SendComboAsync(keys);
        }
        finally { refreshSessionDialogLanguage = null; sessionDialogs.Release(); }
    }
    private ContentDialog BuildSessionCommandDialog(Func<string> title, Func<string> description)
    {
        var root = (FrameworkElement)Content;
        var dialog = new ContentDialog
        {
            XamlRoot = root.XamlRoot, RequestedTheme = root.ActualTheme,
            DefaultButton = ContentDialogButton.Close
        };
        refreshSessionDialogLanguage = () =>
        {
            dialog.Title = title();
            dialog.Content = description();
            dialog.PrimaryButtonText = L.Text("发送到远端", "Send to remote device");
            dialog.CloseButtonText = L.Text("取消", "Cancel");
        };
        refreshSessionDialogLanguage();
        return dialog;
    }

    private void ReadSessionCapabilities(JsonElement value)
    {
        if (string.IsNullOrWhiteSpace(reportedDeviceName) && value.TryGetProperty("hostname", out var host) && host.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(host.GetString()))
        {
            reportedDeviceName = host.GetString();
            UpdateStatisticsDescription();
        }
        touchSupported = value.TryGetProperty("touch", out var touch) && touch.ValueKind == JsonValueKind.True;
        peerPlatform = value.TryGetProperty("platform", out var platform) && platform.ValueKind == JsonValueKind.String ? platform.GetString() ?? "windows" : "windows";
        peerActions.Clear();
        if (value.TryGetProperty("actions", out var actions) && actions.ValueKind == JsonValueKind.Array)
            foreach (var action in actions.EnumerateArray()) if (action.ValueKind == JsonValueKind.String) peerActions.Add(action.GetString()!);
    }
    private void BuildSessionUtilityMenus(MenuFlyout menu)
    {
        var clipboard = new MenuFlyoutSubItem { Text = L.Text("剪贴板与文件", "Clipboard and files"), Icon = Ui.Icon("copy"), IsEnabled = SessionId != 0 && !sessionOperationBusy }; PrepareMenuRow(clipboard);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(clipboard, "Menu.Clipboard");
        var sync = new ToggleMenuFlyoutItem { Text = L.Text("当前连接剪贴板同步", "Sync clipboard for this connection"), IsChecked = clipboardEnabled }; PrepareMenuRow(sync);
        sync.Click += async (_, _) => { bool previous = clipboardEnabled; await SetClipboardSyncAsync(sync.IsChecked); if (clipboardEnabled == previous) sync.IsChecked = previous; };
        clipboard.Items.Add(sync);
        void Action(MenuFlyoutSubItem parent, string text, string id, Func<Task> operation, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled }; Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, id);
            item.Click += async (_, _) =>
            {
                try { await operation(); }
                catch (OperationCanceledException) { }
                catch (Exception error) { if (!closed) ShowLocalNotice(L.Text("操作未完成：", "Could not complete the operation: ") + error.Message); }
            };
            PrepareMenuRow(item); parent.Items.Add(item);
        }
        Action(clipboard, L.Text("将剪贴板文本输入到远端", "Type clipboard text on remote device"), "Menu.Clipboard.TypeText", SendClipboardTextAsync);
        clipboard.Items.Add(new MenuFlyoutSeparator());
        clipboard.Items.Add(new MenuFlyoutItem { Text = fileStatus(), IsEnabled = false });
        Action(clipboard, L.Text("准备文件（远端粘贴）…", "Prepare files to paste remotely…"), "Menu.Files.PickFiles", () => PickSessionFilesAsync(false), clipboardEnabled);
        Action(clipboard, L.Text("准备文件夹（远端粘贴）…", "Prepare folder to paste remotely…"), "Menu.Files.PickFolder", () => PickSessionFilesAsync(true), clipboardEnabled);
        menu.Items.Add(clipboard);
        var tools = new MenuFlyoutSubItem { Text = L.Text("工具快捷键", "System shortcuts"), Icon = Ui.Icon("keyboard"), IsEnabled = SessionId != 0 && !sessionOperationBusy }; PrepareMenuRow(tools);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(tools, "Menu.Tools");
        var combos = peerPlatform == "mac" ? new[] { (L.Text("切换应用 ⌘Tab", "Switch apps ⌘Tab"), new[] { "MetaLeft", "Tab" }), (L.Text("聚焦搜索 ⌘Space", "Spotlight ⌘Space"), new[] { "MetaLeft", "Space" }), (L.Text("调度中心 Ctrl+↑", "Mission Control Ctrl+↑"), new[] { "ControlLeft", "ArrowUp" }), (L.Text("强制退出 ⌘⌥Esc", "Force Quit ⌘⌥Esc"), new[] { "MetaLeft", "AltLeft", "Escape" }), (L.Text("屏幕截图 ⌘⇧5", "Screenshot ⌘⇧5"), new[] { "MetaLeft", "ShiftLeft", "Digit5" }) }
            : peerPlatform == "linux" ? new[] { (L.Text("应用菜单 Super", "Application menu Super"), new[] { "MetaLeft" }), (L.Text("切换窗口 Alt+Tab", "Switch windows Alt+Tab"), new[] { "AltLeft", "Tab" }), (L.Text("显示桌面 Super+D", "Show desktop Super+D"), new[] { "MetaLeft", "KeyD" }), (L.Text("打开终端 Ctrl+Alt+T", "Open terminal Ctrl+Alt+T"), new[] { "ControlLeft", "AltLeft", "KeyT" }), (L.Text("运行 Alt+F2", "Run Alt+F2"), new[] { "AltLeft", "F2" }), (L.Text("截屏 PrintScreen", "Screenshot PrintScreen"), new[] { "PrintScreen" }) }
            : new[] { (L.Text("开始菜单 Win", "Start menu Win"), new[] { "MetaLeft" }), (L.Text("切换窗口 Alt+Tab", "Switch windows Alt+Tab"), new[] { "AltLeft", "Tab" }), (L.Text("显示桌面 Win+D", "Show desktop Win+D"), new[] { "MetaLeft", "KeyD" }), (L.Text("资源管理器 Win+E", "File Explorer Win+E"), new[] { "MetaLeft", "KeyE" }), (L.Text("剪贴板历史 Win+V", "Clipboard history Win+V"), new[] { "MetaLeft", "KeyV" }), (L.Text("运行 Win+R", "Run Win+R"), new[] { "MetaLeft", "KeyR" }), (L.Text("任务管理器 Ctrl+Shift+Esc", "Task Manager Ctrl+Shift+Esc"), new[] { "ControlLeft", "ShiftLeft", "Escape" }), (L.Text("截屏 PrintScreen", "Screenshot PrintScreen"), new[] { "PrintScreen" }) };
        if (peerPlatform is not ("android" or "ios"))
        {
            foreach (var (label, keys) in combos) Action(tools, label, "Menu.Tools." + string.Join('.', keys), () => SendComboAsync(keys));
            if (peerPlatform == "mac")
            {
                Action(tools, L.Text("退出应用 ⌘Q…", "Quit app ⌘Q…"), "Menu.Tools.QuitApp", () => ConfirmComboAsync(() => L.Text("退出远端应用", "Quit remote app"), ["MetaLeft", "KeyQ"]));
                Action(tools, L.Text("锁定屏幕 Ctrl+⌘Q…", "Lock screen Ctrl+⌘Q…"), "Menu.Tools.LockCombo", () => ConfirmComboAsync(() => L.Text("锁定远端", "Lock remote device"), ["ControlLeft", "MetaLeft", "KeyQ"]));
            }
            else
            {
                Action(tools, L.Text("关闭窗口 Alt+F4…", "Close window Alt+F4…"), "Menu.Tools.CloseWindow", () => ConfirmComboAsync(() => L.Text("关闭远端窗口", "Close remote window"), ["AltLeft", "F4"]));
                if (peerPlatform == "linux") Action(tools, L.Text("锁定屏幕 Super+L…", "Lock screen Super+L…"), "Menu.Tools.LockCombo", () => ConfirmComboAsync(() => L.Text("锁定远端", "Lock remote device"), ["MetaLeft", "KeyL"]));
            }
        }
        foreach (var (action, chinese, english) in new[]
        {
            ("back", "返回", "Back"), ("home", "主屏幕", "Home"), ("recents", "最近任务", "Recent apps"),
            ("notifications", "通知", "Notifications"), ("quickSettings", "快捷设置", "Quick settings"),
            ("screenshot", "系统截图", "Screenshot"), ("lockScreen", "锁定远端", "Lock remote device"),
            ("powerMenu", "电源菜单", "Power menu")
        })
            if (peerActions.Contains(action)) Action(tools, L.Text(chinese, english), "Menu.System." + action,
                () => SendSystemActionAsync(action, () => L.Text(chinese, english)));
        if (tools.Items.Count > 0) menu.Items.Add(tools);
    }
}
