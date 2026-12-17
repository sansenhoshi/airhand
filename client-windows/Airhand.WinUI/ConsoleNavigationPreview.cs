using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Airhand.WinUI;

internal sealed partial class ConsoleWindow
{
    private async Task<string[]> VerifyConsoleNavigationForPreviewAsync(string evidence)
    {
        if (!uiPreview || !offscreenConsolePreview || !AutomationLease.Active || shell.IsReady) throw new InvalidOperationException("Core-free offscreen console fixture required");
        var checks = new List<string>(); var nav = workspaceNavigation!;
        void Check(bool valid, string text) { if (!valid) throw new InvalidOperationException(text); checks.Add(text); }
        bool HasSectionIcon(Panel heading, string name) =>
            heading.Children[0] is Border { Width: 38, Height: 38, Background: Microsoft.UI.Xaml.Media.SolidColorBrush,
                Child: BitmapIcon { Width: 20, Foreground: Microsoft.UI.Xaml.Media.SolidColorBrush } icon } &&
            icon.UriSource?.AbsolutePath == $"/Assets/Icons/{name}.png";
        if (Environment.GetCommandLineArgs().Contains("--snapshot-only"))
        {
            await VerifySnapshotPreviewAsync(evidence, Check);
            return checks.ToArray();
        }
        Check(!temporaryControl.IsOn && temporaryHint.Visibility == Visibility.Collapsed, "temporary control is off by default");
        root.UpdateLayout();
        double previousCardHeight = connectCard!.ActualHeight;
        temporaryControl.IsOn = true;
        root.UpdateLayout();
        Check(temporaryHint.Visibility == Visibility.Visible && Math.Abs(connectCard.ActualHeight - previousCardHeight) < 1,
            "temporary control shows its hint without moving the card");
        Check(AutomationProperties.GetName(temporaryControl) == "临时控制" && AutomationProperties.GetHelpText(temporaryControl).Contains("我的设备"),
            "temporary control exposes its meaning to assistive technology");
        await Task.Delay(250);
        await CaptureSettingsPreviewAsync(Path.ChangeExtension(evidence, ".temporary.png"));
        void Devices(params (string Code, string Name)[] list)
        {
            deviceList = JsonSerializer.SerializeToElement(list.Select(d => new { code = d.Code, alias = d.Name, name = d.Name, os = "Windows", lastUsed = 0 }).ToArray()); RenderDevices();
        }
        Check(nav.PaneDisplayMode == NavigationViewPaneDisplayMode.Left && nav.IsPaneOpen && nav.IsSettingsVisible, "one native left NavigationView owns remote connection, devices and settings");
        Check(nav.MenuItems.OfType<NavigationViewItem>().All(i => i.Content?.ToString() != "本机") &&
            nav.MenuItems.OfType<NavigationViewItemHeader>().All(h => h.Content?.ToString() != "已打开的连接"),
            "standalone local-machine navigation and opened-connections sidebar group were removed");
        Check(nav.SettingsItem is NavigationViewItem settings && settings.Content?.ToString() == "设置", "settings is the platform navigation settings item");
        Devices(("123456", "设计工作站"), ("234567", "很长的设备名称，用来核对导航中的省略与完整提示"));
        Check(deviceNavigationItems.Count == 2 && deviceNavigationItems.Values.All(nav.MenuItems.Contains), "saved devices are NavigationViewItem instances in the native collection");
        code.Text = "654321"; pairing.Text = "123456"; string draft = code.Text;
        var device = deviceNavigationItems["123456"];
        root.UpdateLayout();
        Check(device.Margin.Left == 0 && emptyDeviceNavigation.Margin.Left == 0 &&
            Math.Abs(device.TransformToVisual(nav).TransformPoint(new Windows.Foundation.Point()).X -
                connectNavigation!.TransformToVisual(nav).TransformPoint(new Windows.Foundation.Point()).X) < 1,
            "device rows align flush with top-level navigation without tree indentation");
        Check(device.ContextFlyout is MenuFlyout contextMenu &&
            contextMenu.Items.OfType<MenuFlyoutItem>().Where(i => i.Visibility == Visibility.Visible).Select(i => i.Text).SequenceEqual(new[] { "重命名", "置顶设备", "移除设备" }) &&
            contextMenu.Items.OfType<MenuFlyoutItem>().All(i => !i.IsEnabled),
            "idle device rows expose a native right-click context menu for rename, pin and remove without disconnect");
        var firstRow = (Grid)device.Content;
        var firstIcon = firstRow.Children.OfType<BitmapIcon>().First();
        var secondIcon = ((Grid)deviceNavigationItems["234567"].Content).Children.OfType<BitmapIcon>().First();
        Check(firstRow.Children[0] is Microsoft.UI.Xaml.Shapes.Ellipse && Grid.GetColumn(firstIcon) == 1,
            "device presence lamp precedes the platform icon");
        var savedOrder = deviceList.EnumerateArray().ToArray();
        var defaults = new UserPreferences();
        string firstKey = DevicePinKey(savedOrder[0]), secondKey = DevicePinKey(savedOrder[1]);
        var pinned = defaults.WithPin(secondKey, true);
        var roundTrip = JsonSerializer.Deserialize<UserPreferences>(JsonSerializer.Serialize(pinned))!;
        Check(String(OrderedNavigationDevices(roundTrip).First(), "code") == "234567", "pin restores to the top after serialization");
        Check(roundTrip.WithPin(firstKey, true).PinnedDevices.SequenceEqual(new[] { firstKey, secondKey }) &&
            String(OrderedNavigationDevices(roundTrip.WithPin(secondKey, false)).First(), "code") == "123456",
            "newest pin comes first; unpin restores the original order");
        Check(firstIcon?.UriSource?.AbsolutePath == "/Assets/Icons/logo-windows.png" &&
            secondIcon?.UriSource == firstIcon.UriSource && !ReferenceEquals(firstIcon, secondIcon),
            "two Windows rows each own their icon and use the same Windows asset");
        nav.SelectedItem = device;
        Check(selectedDevice == "123456" && selectedPage == "device", "native device selection opens details without connecting");
        Check(HasSectionIcon((Panel)((Panel)page.Children[0]).Children[0], "logo-windows"),
            "device detail gives the platform icon a colored badge");
        Check(!shell.IsReady && shell.SessionCount == 0, "device selection starts no core or remote session");
        Check(code.Text == draft && pairing.Text == "123456", "switching to device details preserves the connection draft");
        nav.SelectedItem = nav.SettingsItem;
        Check(selectedPage == "settings" && selectedDevice is null && ReferenceEquals(nav.SelectedItem, nav.SettingsItem), "native settings selection opens settings and clears the device selection");
        Check(((NavigationViewItem)nav.SettingsItem).IsSelected && !connectNavigation!.IsSelected && !device.IsSelected, "settings has the single native selected state");
        Check(HasSectionIcon((Panel)((Panel)((Border)page.Children[1]).Child).Children[0], "palette"),
            "settings cards use the same colored section heading as the connection cards");
        Check(Equals(terminalSetting?.Header, L.Text("允许远程终端", "Allow remote terminal")),
            "local settings expose the remote-terminal toggle");
        Check(settingsStopSharingButton is { Visibility: Visibility.Visible, IsEnabled: false } stopSharing &&
            ReferenceEquals(stopSharing.Parent, terminalSetting?.Parent) &&
            AutomationProperties.GetName(stopSharing) == L.Text("停止共享", "Stop sharing"),
            "local settings show stop sharing next to the terminal setting, disabled with no incoming controllers");
        nav.SelectedItem = connectNavigation;
        Check(selectedPage == "connect" && homeCards is not null && ReferenceEquals(connectCard!.Parent, homeCards) && ReferenceEquals(hostCard!.Parent, homeCards), "remote connection page contains both the connection and local-machine cards");
        Check(HasSectionIcon((Panel)((Panel)connectCard!.Child).Children[0], "thunderbolt") &&
            HasSectionIcon((Panel)((Panel)hostCard!.Child).Children[0], "display"),
            "connection and local-machine cards use the Tauri lightning and monitor motifs");
        Check(ReferenceEquals(code.Parent, connect.Parent) && !qualityExpander.IsExpanded && terminal is MenuFlyoutItem,
            "desktop action sits next to the draft while presets and terminal are secondary");
        Check(temporaryControl.IsOn, "navigation preserves the temporary connection draft");
        // RadioButtons realizes its items when the expander is first shown.
        qualityExpander.IsExpanded = true;
        root.UpdateLayout();
        await Task.Delay(250);
        int previousPreset = qualityChoices.SelectedIndex;
        qualityChoices.SelectedIndex = 0;
        qualityExpander.IsExpanded = false;
        Check(draftQuality == ConnectionQuality.Presets[0] && qualityExpander.Header.ToString()!.Contains(draftQuality.DisplayName), "native radio selection updates the collapsed quality summary");
        qualityChoices.SelectedIndex = previousPreset;
        nav.SelectedItem = device;
        Devices(("123456", "重命名后的设计工作站"), ("234567", "第二台设备"));
        Check(ReferenceEquals(device, deviceNavigationItems["123456"]) && ReferenceEquals(nav.SelectedItem, device), "device refresh preserves the native navigation container and selected identity");
        Check(Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(device) == "重命名后的设计工作站，状态未知", "device rename updates its accessible navigation name and presence");
        Devices(("234567", "第二台设备"));
        Check(selectedPage == "connect" && selectedDevice is null && ReferenceEquals(nav.SelectedItem, connectNavigation), "removing the selected device returns to the merged connection page");
        Devices();
        Check(deviceNavigationItems.Count == 0 && nav.MenuItems.Contains(emptyDeviceNavigation) && !emptyDeviceNavigation.IsEnabled, "empty devices use a non-interactive native navigation item");
        Devices(("123456", "设计工作站"), ("234567", "很长的设备名称，用来核对导航中的省略与完整提示"));
        foreach (var (width, height, theme) in new[] { (1200, 850, ElementTheme.Light), (950, 650, ElementTheme.Light), (900, 820, ElementTheme.Light), (720, 820, ElementTheme.Dark) })
        {
            Ui.SetTheme(theme); Ui.Resize(this, width, height); await Task.Delay(180); root.UpdateLayout(); LayoutWorkspace(); root.UpdateLayout();
            Check(Math.Abs(root.ActualWidth - width) < 1, $"{width} DIP console client size is measured");
            Check(nav.IsPaneOpen && Math.Abs(nav.OpenPaneLength - (width <= 850 ? 190 : 224)) < 1, $"{width} DIP native navigation retains the requested sidebar width");
            Check(homeCards is { Orientation: Orientation.Vertical } &&
                hostCard!.TransformToVisual(homeCards).TransformPoint(new Windows.Foundation.Point()).Y >= connectCard!.ActualHeight,
                $"{width} DIP local access stays below the connection card");
            Check(connectCard!.ActualWidth > 250 && hostCard!.ActualWidth > 250, $"{width} DIP connection cards retain readable content widths");
            var connectOrigin = connect.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point());
            var switchOrigin = temporaryControl.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point());
            Check(switchOrigin.Y >= connectOrigin.Y + connect.ActualHeight &&
                Math.Abs(switchOrigin.X + temporaryControl.ActualWidth - connectOrigin.X - connect.ActualWidth) < 1.5,
                $"{width} DIP temporary control stays right aligned under Connect");
            Check(connectOrigin.Y >= 0 && connectOrigin.Y + connect.ActualHeight <= height, $"{width} DIP desktop connection is visible without scrolling");
            await CaptureSettingsPreviewAsync(Path.ChangeExtension(evidence, $".{width}.png"));
        }
        nav.SelectedItem = nav.SettingsItem; root.UpdateLayout(); await Task.Delay(350); root.UpdateLayout();
        Check(!connectNavigation!.IsSelected && ((NavigationViewItem)nav.SettingsItem).IsSelected, "returning to settings clears the old connection selection");
        Check(!page.Children.OfType<Button>().Any(), "settings omits redundant bottom lifecycle buttons");
        await CaptureSettingsPreviewAsync(Path.ChangeExtension(evidence, ".settings.png"));
        nav.SelectedItem = deviceNavigationItems["123456"]; root.UpdateLayout(); await Task.Delay(120);
        await CaptureSettingsPreviewAsync(Path.ChangeExtension(evidence, ".device.png"));
        Devices(Enumerable.Range(0, 60).Select(i => ((100000 + i).ToString(), "设备 " + (i + 1))).ToArray());
        Check(deviceNavigationItems.Count == 50, "native device navigation preserves the 50-device display limit");
        nav.SelectedItem = connectNavigation; root.UpdateLayout(); await Task.Delay(150);
        await CaptureSettingsPreviewAsync(Path.ChangeExtension(evidence, ".many.png"));
        Check(!shell.IsReady && shell.SessionCount == 0, "navigation fixture performed no authenticated connection or data write");
        notice.Text = "只读验证：这是一个虚构错误提示。"; root.UpdateLayout(); await Task.Delay(100);
        double bannerY = notice.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point()).Y;
        Check(notice.Visibility == Visibility.Visible && notice.Severity == InfoBarSeverity.Error && Grid.GetRow(notice) == 0, "native error feedback occupies the fixed status row instead of the page bottom");
        home!.ChangeView(null, home.ScrollableHeight, null, true); await Task.Delay(100);
        Check(Math.Abs(notice.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point()).Y - bannerY) < 1, "scrolling settings does not hide the status banner");
        notice.Success("只读验证：这是一个虚构成功提示。");
        Check(notice.Severity == InfoBarSeverity.Success, "successful settings feedback is not styled as an error");
        await CaptureSettingsPreviewAsync(Path.ChangeExtension(evidence, ".feedback.png"));
        notice.Text = ""; Check(notice.Visibility == Visibility.Collapsed, "clearing feedback releases its layout space");
        await VerifySnapshotPreviewAsync(evidence, Check);
        var pairedHost = JsonSerializer.SerializeToElement(new { pairingsAvailable = true, pairedControllers = new[] { new { key = new string('a', 64), name = "同名测试控制端", since = 1000L }, new { key = new string('b', 64), name = "同名测试控制端", since = 2000L } } });
        shell.SetHostMetadataForPreview(pairedHost);
        nav.SelectedItem = nav.SettingsItem; root.UpdateLayout();
        Check(selectedPage == "settings" && authorizedDevices?.Children.Count == 2, "settings lists both authorized controllers with matching names");
        await CaptureSettingsPreviewAsync(Path.ChangeExtension(evidence, ".paired.png"));
        var noPairings = JsonSerializer.SerializeToElement(new { pairingsAvailable = false, pairedControllers = Array.Empty<object>() });
        shell.SetHostMetadataForPreview(noPairings); RefreshAuthorizedDevices(noPairings);
        Check(selectedPage == "settings" && authorizedDevices?.Children.Single() is TextBlock, "unavailable pairings leave settings open");
        Check(!shell.IsReady && shell.SessionCount == 0, "metadata fixture used no real subscriptions, screenshots or revocations");
        return checks.ToArray();
    }

    private async Task VerifySnapshotPreviewAsync(string evidence, Action<bool, string> Check)
    {
        deviceList = JsonSerializer.SerializeToElement(new[] { new { code = "123456", alias = "快照测试设备", name = "虚构设备", os = "Android", hostKey = new string('a', 64) } });
        shell.DeviceMetadata.ReplaceDevices(deviceList); shell.DeviceMetadata.SetConnected(true);
        shell.DeviceMetadata.ApplyStatus(JsonSerializer.SerializeToElement(new { code = 123456, state = "online", preview = true, lastSeenMs = 1000 }));
        RenderDevices(); workspaceNavigation!.SelectedItem = deviceNavigationItems["123456"]; root.UpdateLayout();
        Check(devicePresence!.Text.StartsWith("在线", StringComparison.Ordinal) && snapshotEntry!.IsEnabled, "online status controls the detail entry and visible metadata");
        Check(snapshotImage!.Source is null && snapshotAction!.Text == "进入桌面 →" && snapshotAction.Visibility == Visibility.Visible &&
            snapshotEntry!.IsTabStop && Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(snapshotEntry) == "进入桌面：快照测试设备" &&
            deviceTerminal is { IsEnabled: true }, "empty online snapshot remains a named desktop button and the terminal is a menu command");
        using (var pngStream = new Windows.Storage.Streams.InMemoryRandomAccessStream())
        {
            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, pngStream);
            const int width = 90, height = 180;
            var pixels = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int offset = (y * width + x) * 4;
                    pixels[offset] = (byte)(y < height / 2 ? 200 : 70);
                    pixels[offset + 1] = (byte)(x < width / 2 ? 150 : 80);
                    pixels[offset + 2] = (byte)(y < height / 2 ? 40 : 210);
                    pixels[offset + 3] = 255;
                }
            encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied, width, height, 96, 96, pixels);
            await encoder.FlushAsync();
            pngStream.Seek(0); using var reader = new Windows.Storage.Streams.DataReader(pngStream.GetInputStreamAt(0)); await reader.LoadAsync((uint)pngStream.Size); byte[] png = new byte[(int)pngStream.Size]; reader.ReadBytes(png);
            shell.DeviceMetadata.ApplyPreview("123456", JsonSerializer.SerializeToElement(new { width, height, capturedMs = 1000, png = Convert.ToBase64String(png) }));
        }
        DeviceMetadataChanged();
        var hover = snapshotHoverImage!;
        var caption = snapshotAction!;
        for (int attempt = 0; attempt < 100 && (snapshotImage!.Source is null || hover.Source is null); attempt++) await Task.Delay(20);
        Check(snapshotImage!.Source is not null && snapshotImage.Visibility == Visibility.Visible, "real PNG bytes decode into the native device snapshot image");
        root.UpdateLayout();
        var previewFrame = (Grid)snapshotEntry!.Content;
        var at = snapshotImage.TransformToVisual(previewFrame).TransformPoint(new Windows.Foundation.Point());
        Check(snapshotImage.Stretch == Microsoft.UI.Xaml.Media.Stretch.Uniform && snapshotImage.ActualWidth > 0 &&
            Math.Abs(snapshotImage.ActualHeight - 2 * snapshotImage.ActualWidth) <= 2 &&
            Math.Abs(at.X * 2 + snapshotImage.ActualWidth - previewFrame.ActualWidth) <= 2 &&
            at.Y >= 7 && at.Y + snapshotImage.ActualHeight <= previewFrame.ActualHeight - 7 &&
            snapshotPlaceholder!.Visibility == Visibility.Collapsed,
            "portrait preview is centered, uncropped and does not show the skeleton through its side margins");
        // The fixture has a vertical green-channel edge halfway across every row.
        static int EdgeContrast(WriteableBitmap bitmap)
        {
            using var reader = Windows.Storage.Streams.DataReader.FromBuffer(bitmap.PixelBuffer);
            byte[] pixels = new byte[checked((int)reader.UnconsumedBufferLength)];
            reader.ReadBytes(pixels);
            int contrast = 0;
            for (int y = 0; y < bitmap.PixelHeight; y++)
            {
                int right = (y * bitmap.PixelWidth + bitmap.PixelWidth / 2) * 4 + 1;
                contrast += Math.Abs(pixels[right] - pixels[right - 4]);
            }
            return contrast;
        }
        Check(snapshotImage.Source is WriteableBitmap still && hover.Source is WriteableBitmap blurred &&
            still.PixelWidth == blurred.PixelWidth && still.PixelHeight == blurred.PixelHeight && EdgeContrast(blurred) < EdgeContrast(still),
            "hover bitmap softens the fixture edge without changing its pixel dimensions");
        Check(hover.Opacity == 0 && caption.Translation.Y == 0 && caption.Scale.X == 1, "snapshot starts with no hover emphasis");
        await CaptureSettingsPreviewAsync(Path.ChangeExtension(evidence, ".presence.png"));
        SetSnapshotEmphasis(hover, caption, true, true);
        await Task.Delay(SnapshotMotionDuration + TimeSpan.FromMilliseconds(100));
        root.UpdateLayout();
        var hoverAt = hover.TransformToVisual(previewFrame).TransformPoint(new Windows.Foundation.Point());
        Check(hover.Visibility == Visibility.Visible && hover.Opacity == 1 && Math.Abs(hoverAt.X - at.X) < 1 && Math.Abs(hoverAt.Y - at.Y) < 1 &&
            Math.Abs(hover.ActualWidth - snapshotImage.ActualWidth) < 1 && Math.Abs(hover.ActualHeight - snapshotImage.ActualHeight) < 1,
            "emphasis overlays the same portrait bounds without a crop or jump");
        Check(caption.Translation.Y == -2 && Math.Abs(caption.Scale.X - 1.04f) < .001f, "emphasis lifts and enlarges the action text");
        await CaptureSettingsPreviewAsync(Path.ChangeExtension(evidence, ".presence-hover.png"));
        SetSnapshotEmphasis(hover, caption, false, true);
        await Task.Delay(SnapshotMotionDuration + TimeSpan.FromMilliseconds(100));
        Check(hover.Opacity == 0 && caption.Translation.Y == 0 && caption.Scale.X == 1, "ending emphasis restores the still image and action text");
        SetSnapshotEmphasis(hover, caption, true, false);
        Check(hover.Opacity == 1 && caption.Translation.Y == 0 && caption.Scale.X == 1 &&
            hover.OpacityTransition is null && caption.TranslationTransition is null && caption.ScaleTransition is null,
            "reduced motion emphasizes the image immediately without moving the caption");
        SetSnapshotEmphasis(hover, caption, false, false);
        shell.SetDeviceControlStateForPreview("123456", OutgoingDeviceControlState.Controlling);
        root.UpdateLayout();
        Check(deviceControlBanner is { Visibility: Visibility.Visible } &&
            deviceControlTitle?.Text == "本机正在控制此设备" &&
            deviceDisconnect is { Visibility: Visibility.Visible, IsEnabled: true },
            "controlling device detail page shows the active control prompt and disconnect button");
        Check(Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(deviceNavigationItems["123456"]) == "快照测试设备，本机正在操控" &&
            ((Grid)deviceNavigationItems["123456"].Content).Children.OfType<Border>().Any(b => b.Child is TextBlock { Text: "操控中" }) &&
            deviceNavigationItems["123456"].ContextFlyout is MenuFlyout activeContextMenu &&
            activeContextMenu.Items.OfType<MenuFlyoutItem>().Where(i => i.Visibility == Visibility.Visible).Select(i => i.Text).SequenceEqual(new[] { "断开连接", "重命名", "置顶设备", "移除设备" }),
            "controlling device row shows the active control badge and exposes disconnect in its context menu");
        shell.SetDeviceControlStateForPreview("123456", OutgoingDeviceControlState.None);
        root.UpdateLayout();
        Check(deviceControlBanner?.Visibility == Visibility.Collapsed &&
            deviceNavigationItems["123456"].ContextFlyout is MenuFlyout restoredContextMenu &&
            restoredContextMenu.Items.OfType<MenuFlyoutItem>().Where(i => i.Visibility == Visibility.Visible).Select(i => i.Text).SequenceEqual(new[] { "重命名", "置顶设备", "移除设备" }),
            "ending control hides the detail banner and removes disconnect from the sidebar context menu");

        var controlledHost = JsonSerializer.SerializeToElement(new { code = 888888, controllers = 1, desktopControllers = 1, server = new { state = "connected" } });
        shell.SetHostMetadataForPreview(controlledHost);
        UpdateState();
        root.UpdateLayout();
        Check(deviceOutgoingBlockedBar is { IsOpen: true, Visibility: Visibility.Visible } &&
            !snapshotEntry!.IsEnabled && snapshotAction!.Text.Contains("本机正在被远程控制") &&
            deviceTerminal is { IsEnabled: false },
            "incoming desktop control disables outgoing device desktop and terminal initiation on detail view");
        workspaceNavigation!.SelectedItem = connectNavigation;
        UpdateState();
        root.UpdateLayout();
        Check(outgoingBlockedBar is { IsOpen: true, Visibility: Visibility.Visible } &&
            !connect.IsEnabled && !terminal.IsEnabled && !code.IsEnabled,
            "incoming desktop control shows warning banner and blocks outgoing connection draft controls");
        var idleHost = JsonSerializer.SerializeToElement(new { code = 888888, controllers = 0, desktopControllers = 0, server = new { state = "connected" } });
        shell.SetHostMetadataForPreview(idleHost);
        UpdateState();
        workspaceNavigation.SelectedItem = deviceNavigationItems["123456"];
        root.UpdateLayout();

        deviceList = JsonSerializer.SerializeToElement(new[]
        {
            new { code = "123456", alias = "重命名后的快照测试设备", name = "虚构设备", os = "Android", hostKey = new string('a', 64) },
            new { code = "654321", alias = "另一台设备", name = "虚构设备二", os = "Windows", hostKey = new string('b', 64) }
        });
        shell.DeviceMetadata.ReplaceDevices(deviceList); RenderDevices(); DeviceMetadataChanged(); root.UpdateLayout();
        Check(snapshotImage!.Visibility == Visibility.Visible &&
            deviceNavigationItems["123456"].Content is Grid renamedRow && renamedRow.Children.OfType<TextBlock>().Any(text => text.Text == "重命名后的快照测试设备"),
            "renaming a device keeps its cached snapshot and updates the navigation name");
        workspaceNavigation!.SelectedItem = connectNavigation; root.UpdateLayout(); await Task.Delay(80);
        workspaceNavigation.SelectedItem = deviceNavigationItems["123456"];
        for (int attempt = 0; attempt < 100 && snapshotImage!.Source is null; attempt++) await Task.Delay(20);
        Check(snapshotImage!.Source is not null && snapshotImage.Visibility == Visibility.Visible && snapshotPlaceholder!.Visibility == Visibility.Collapsed,
            "switching away and back restores the cached snapshot instead of the skeleton");
        shell.DeviceMetadata.ApplyStatus(JsonSerializer.SerializeToElement(new { code = 123456, state = "offline", preview = false, lastSeenMs = 1000 })); DeviceMetadataChanged();
        Check(!snapshotEntry!.IsEnabled && snapshotImage.Visibility == Visibility.Visible && devicePresence!.Text.StartsWith("离线", StringComparison.Ordinal), "offline transition retains the cached snapshot and disables new connections");
        Check(snapshotAction!.Text.Contains("离线") && !snapshotAction.Text.Contains('→') && !deviceTerminal!.IsEnabled,
            "offline snapshot explains why it cannot open and exposes no actionable arrow");
        foreach (var control in new[] { OutgoingDeviceControlState.None, OutgoingDeviceControlState.Controlling })
        {
            shell.SetDeviceControlStateForPreview("123456", control);
            workspaceNavigation.SelectedItem = deviceNavigationItems["654321"];
            root.UpdateLayout();
            Check(selectedDevice == "654321" && snapshotImage!.Source is null, $"switching devices does not reuse another device's image ({control})");
            workspaceNavigation.SelectedItem = deviceNavigationItems["123456"];
            root.UpdateLayout();
            Check(selectedDevice == "123456" && snapshotImage!.Source is not null && snapshotImage.ActualWidth > 0 &&
                snapshotImage.Visibility == Visibility.Visible && snapshotPlaceholder!.Visibility == Visibility.Collapsed,
                $"switching directly back restores the decoded snapshot immediately ({control})");
        }
        shell.DeviceMetadata.SetConnected(false); DeviceMetadataChanged();
        Check(devicePresence!.Text.StartsWith("状态未知", StringComparison.Ordinal), "relay disconnect does not claim the device went offline");
    }
}
