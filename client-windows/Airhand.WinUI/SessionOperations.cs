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
    private string fileStatus = "尚未准备文件。";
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
        fileStatus = activeFetches.Count > 0 ? $"正在处理远端的 {activeFetches.Count} 个文件读取请求。" :
            interruptedFetches != 0 ? "文件传输失败或中断，请在远端检查后重新粘贴。" :
            "本机已写完远端请求的数据；未收到远端保存回执。";
        ShowLocalNotice(fileStatus);
    }
    private void FileSessionClosed()
    {
        if (fileOffer == 0) return;
        ++fileOffer; activeFetches.Clear(); fileStatus = "会话已断开，之前准备的文件不再可用；远端保存结果未知。";
    }

    private async Task RunSessionOperationAsync(string label, Func<uint, ulong, Task<string?>> action)
    {
        if (closed || SessionId == 0 || RequestCore is null) { ShowLocalNotice("连接尚未就绪。"); return; }
        if (sessionOperationBusy) { ShowLocalNotice("请等待当前操作完成。"); return; }
        ReleaseInput(); sessionOperationBusy = true;
        uint sid = SessionId; ulong route = (ulong)Interlocked.Read(ref inputRoute);
        try
        {
            string? result = await action(sid, route);
            if (!closed && SessionId == sid && (ulong)Interlocked.Read(ref inputRoute) == route && result is not null) ShowLocalNotice(result);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!closed) ShowLocalNotice(label + "失败：" + error.Message); }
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
        if (!StreamOperable) { ShowLocalNotice("画面和输入映射尚未就绪，未发送文本。"); return; }
        int expectedInputEpoch = Volatile.Read(ref inputEpoch);
        if (AutomationLease.Active) throw new InvalidOperationException("Validation cannot read the user's clipboard");
        await RunSessionOperationAsync("发送文本", async (sid, route) =>
        {
            var data = Clipboard.GetContent();
            if (!data.Contains(StandardDataFormats.Text)) return "剪贴板里没有文本。";
            string text = await data.GetTextAsync(); if (text.Length == 0) return "剪贴板里没有文本。";
            int sent = 0;
            try
            {
                foreach (string chunk in SessionTextInput.Chunks(text))
                {
                    if (!StreamOperable || expectedInputEpoch != Volatile.Read(ref inputEpoch)) return $"显示目标发生变化，已提交 {sent} 个字符，剩余未发送。";
                    await SessionRequestAsync(sid, route, new { op = "input", window = route, @event = new { type = "text", text = chunk } });
                    sent += chunk.EnumerateRunes().Count();
                }
            }
            catch (Exception error) when (error is not OperationCanceledException) { throw new InvalidOperationException($"已提交 {sent} 个字符，剩余未发送：{error.Message}", error); }
            return $"已提交 {sent} 个字符到对端输入队列。";
        });
    }
    private async Task SetClipboardSyncAsync(bool enabled)
    {
        await RunSessionOperationAsync("剪贴板同步", async (sid, route) =>
        {
            await SessionRequestAsync(sid, route, new { op = "command", command = new { cmd = "clipboardSync", sid, enabled } });
            clipboardEnabled = enabled;
            ControlSettingsChanged?.Invoke();
            return enabled ? "当前连接的剪贴板同步已启用。" : "当前连接的剪贴板同步已关闭。";
        });
    }
    private async Task AnnouncePathsAsync(string[] paths, int unavailable = 0)
    {
        if (!clipboardEnabled) { ShowLocalNotice("请先启用当前连接的剪贴板同步。"); return; }
        if (paths.Length == 0) { if (unavailable != 0) ShowLocalNotice($"未能准备 {unavailable} 项，请先保存到本机磁盘。"); return; }
        await RunSessionOperationAsync("准备文件", async (sid, route) =>
        {
            long offer = ++fileOffer; activeFetches.Clear(); interruptedFetches = 0;
            fileStatus = "正在准备所选文件…";
            JsonElement result;
            try { result = await SessionRequestAsync(sid, route, new { op = "offerFiles", window = route, offer, paths }); }
            catch { if (fileOffer == offer) fileStatus = "准备失败，请重新选择文件。"; throw; }
            int count = result.GetProperty("count").GetInt32(), skipped = result.GetProperty("skipped").GetInt32() + unavailable;
            string prepared = count == 0 ? "没有可准备的文件。" : $"已准备 {count} 个文件或文件夹，请在远端目标文件夹粘贴。";
            if (skipped > 0) prepared += $"未能准备 {skipped} 项。";
            if (fileStatus == "正在准备所选文件…") fileStatus = prepared;
            return fileStatus;
        });
    }
    private async Task PickSessionFilesAsync(bool folder)
    {
        if (AutomationLease.Active) throw new InvalidOperationException("Validation cannot open a physical file picker");
        if (closed || SessionId == 0 || !clipboardEnabled || sessionOperationBusy) { ShowLocalNotice("请先连接并启用剪贴板同步。"); return; }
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
        catch (Exception error) { if (!closed) ShowLocalNotice("选择文件失败：" + error.Message); }
    }
    private void ConfigureFileDrop()
    {
        inputLayer.AllowDrop = !AutomationLease.Active;
        inputLayer.DragOver += (_, args) =>
        {
            ReleaseInput();
            if (closed || SessionId == 0 || !clipboardEnabled || sessionOperationBusy || !args.DataView.Contains(StandardDataFormats.StorageItems)) return;
            args.AcceptedOperation = DataPackageOperation.Copy; args.DragUIOverride.Caption = "准备文件，等待远端粘贴"; args.Handled = true;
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
            catch (Exception error) { if (!closed) ShowLocalNotice("拖放准备失败：" + error.Message); }
            finally { deferral.Complete(); }
        };
    }
    private async Task SendComboAsync(string[] keys)
    {
        if (!StreamOperable) { ShowLocalNotice("画面和输入映射尚未就绪，未发送快捷键。"); return; }
        await RunSessionOperationAsync("快捷键", async (sid, route) =>
        {
            await SessionRequestAsync(sid, route, new { op = "command", command = new { cmd = "input", sid, events = SessionTextInput.Combo(keys) } });
            return "快捷键已提交到对端输入队列。";
        });
    }
    private async Task SendSystemActionAsync(string action, string label)
    {
        if (!peerActions.Contains(action) || SessionId == 0) return;
        uint expectedSid = SessionId; ulong expectedRoute = (ulong)Interlocked.Read(ref inputRoute); await sessionDialogs.WaitAsync(inputStop.Token);
        try
        {
            ReleaseInput();
            var dialog = new ContentDialog { XamlRoot = ((FrameworkElement)Content).XamlRoot, RequestedTheme = ((FrameworkElement)Content).ActualTheme,
                Title = label, Content = "此操作将发送到当前远端设备。是否继续？", PrimaryButtonText = "发送到远端", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary || closed || SessionId != expectedSid || (ulong)Interlocked.Read(ref inputRoute) != expectedRoute) return;
            await RunSessionOperationAsync(label, async (sid, route) => { await SessionRequestAsync(sid, route, new { op = "input", window = route, @event = new { type = "system", action } }); return "系统操作已提交到对端。"; });
        }
        finally { sessionDialogs.Release(); }
    }
    private async Task ConfirmComboAsync(string label, string[] keys)
    {
        uint sid = SessionId; ulong route = (ulong)Interlocked.Read(ref inputRoute);
        await sessionDialogs.WaitAsync(inputStop.Token);
        try
        {
            if (closed || SessionId != sid) return;
            ReleaseInput();
            var dialog = new ContentDialog { XamlRoot = ((FrameworkElement)Content).XamlRoot, RequestedTheme = ((FrameworkElement)Content).ActualTheme,
                Title = label, Content = "此快捷键可能关闭或锁定远端窗口。未保存的工作可能受影响。", PrimaryButtonText = "发送到远端", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && !closed && SessionId == sid && (ulong)Interlocked.Read(ref inputRoute) == route) await SendComboAsync(keys);
        }
        finally { sessionDialogs.Release(); }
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
        var clipboard = new MenuFlyoutSubItem { Text = "剪贴板与文件", Icon = Ui.Icon("copy"), IsEnabled = SessionId != 0 && !sessionOperationBusy }; PrepareMenuRow(clipboard);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(clipboard, "Menu.Clipboard");
        var sync = new ToggleMenuFlyoutItem { Text = "当前连接剪贴板同步", IsChecked = clipboardEnabled }; PrepareMenuRow(sync);
        sync.Click += async (_, _) => { bool previous = clipboardEnabled; await SetClipboardSyncAsync(sync.IsChecked); if (clipboardEnabled == previous) sync.IsChecked = previous; };
        clipboard.Items.Add(sync);
        void Action(MenuFlyoutSubItem parent, string text, string id, Func<Task> operation, bool enabled = true)
        {
            var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled }; Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, id);
            item.Click += async (_, _) =>
            {
                try { await operation(); }
                catch (OperationCanceledException) { }
                catch (Exception error) { if (!closed) ShowLocalNotice("操作未完成：" + error.Message); }
            };
            PrepareMenuRow(item); parent.Items.Add(item);
        }
        Action(clipboard, "将剪贴板文本输入到远端", "Menu.Clipboard.TypeText", SendClipboardTextAsync);
        clipboard.Items.Add(new MenuFlyoutSeparator());
        clipboard.Items.Add(new MenuFlyoutItem { Text = fileStatus, IsEnabled = false });
        Action(clipboard, "准备文件（远端粘贴）…", "Menu.Files.PickFiles", () => PickSessionFilesAsync(false), clipboardEnabled);
        Action(clipboard, "准备文件夹（远端粘贴）…", "Menu.Files.PickFolder", () => PickSessionFilesAsync(true), clipboardEnabled);
        menu.Items.Add(clipboard);
        var tools = new MenuFlyoutSubItem { Text = "工具快捷键", Icon = Ui.Icon("keyboard"), IsEnabled = SessionId != 0 && !sessionOperationBusy }; PrepareMenuRow(tools);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(tools, "Menu.Tools");
        var combos = peerPlatform == "mac" ? new[] { ("切换应用 ⌘Tab", new[] { "MetaLeft", "Tab" }), ("聚焦搜索 ⌘Space", new[] { "MetaLeft", "Space" }), ("调度中心 Ctrl+↑", new[] { "ControlLeft", "ArrowUp" }), ("强制退出 ⌘⌥Esc", new[] { "MetaLeft", "AltLeft", "Escape" }), ("屏幕截图 ⌘⇧5", new[] { "MetaLeft", "ShiftLeft", "Digit5" }) }
            : peerPlatform == "linux" ? new[] { ("应用菜单 Super", new[] { "MetaLeft" }), ("切换窗口 Alt+Tab", new[] { "AltLeft", "Tab" }), ("显示桌面 Super+D", new[] { "MetaLeft", "KeyD" }), ("打开终端 Ctrl+Alt+T", new[] { "ControlLeft", "AltLeft", "KeyT" }), ("运行 Alt+F2", new[] { "AltLeft", "F2" }), ("截屏 PrintScreen", new[] { "PrintScreen" }) }
            : new[] { ("开始菜单 Win", new[] { "MetaLeft" }), ("切换窗口 Alt+Tab", new[] { "AltLeft", "Tab" }), ("显示桌面 Win+D", new[] { "MetaLeft", "KeyD" }), ("资源管理器 Win+E", new[] { "MetaLeft", "KeyE" }), ("剪贴板历史 Win+V", new[] { "MetaLeft", "KeyV" }), ("运行 Win+R", new[] { "MetaLeft", "KeyR" }), ("任务管理器 Ctrl+Shift+Esc", new[] { "ControlLeft", "ShiftLeft", "Escape" }), ("截屏 PrintScreen", new[] { "PrintScreen" }) };
        if (peerPlatform is not ("android" or "ios"))
        {
            foreach (var (label, keys) in combos) Action(tools, label, "Menu.Tools." + string.Join('.', keys), () => SendComboAsync(keys));
            if (peerPlatform == "mac")
            {
                Action(tools, "退出应用 ⌘Q…", "Menu.Tools.QuitApp", () => ConfirmComboAsync("退出远端应用", ["MetaLeft", "KeyQ"]));
                Action(tools, "锁定屏幕 Ctrl+⌘Q…", "Menu.Tools.LockCombo", () => ConfirmComboAsync("锁定远端", ["ControlLeft", "MetaLeft", "KeyQ"]));
            }
            else
            {
                Action(tools, "关闭窗口 Alt+F4…", "Menu.Tools.CloseWindow", () => ConfirmComboAsync("关闭远端窗口", ["AltLeft", "F4"]));
                if (peerPlatform == "linux") Action(tools, "锁定屏幕 Super+L…", "Menu.Tools.LockCombo", () => ConfirmComboAsync("锁定远端", ["MetaLeft", "KeyL"]));
            }
        }
        foreach (var (action, label) in new[] { ("back", "返回"), ("home", "主屏幕"), ("recents", "最近任务"), ("notifications", "通知"), ("quickSettings", "快捷设置"), ("screenshot", "系统截图"), ("lockScreen", "锁定远端"), ("powerMenu", "电源菜单") })
            if (peerActions.Contains(action)) Action(tools, label, "Menu.System." + action, () => SendSystemActionAsync(action, label));
        if (tools.Items.Count > 0) menu.Items.Add(tools);
    }
}
