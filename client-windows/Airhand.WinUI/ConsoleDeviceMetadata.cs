using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Airhand.WinUI;

internal sealed partial class ConsoleWindow
{
    private TextBlock? devicePresence, deviceControlTitle;
    private Border? deviceControlBanner;
    private Button? snapshotEntry, deviceRepair, deviceDisconnect, deviceFocusTerminal;
    private InfoBar? deviceOutgoingBlockedBar;
    private Image? snapshotImage, snapshotHoverImage;
    private Grid? snapshotPicture;
    private BitmapIcon? snapshotPlaceholder;
    private bool mobileSnapshot;
    private MenuFlyoutItem? deviceTerminal;
    private TextBlock? snapshotAction;
    private string? metadataDevice;
    private DeviceSnapshot? displayedSnapshot, decodingSnapshot;
    private int snapshotRevision;
    private readonly Dictionary<DeviceSnapshot, (WriteableBitmap Normal, WriteableBitmap Hover)> snapshotBitmapCache = [];
    private StackPanel? authorizedDevices;

    private UIElement BuildDeviceSnapshot(JsonElement device)
    {
        metadataDevice = String(device, "code"); displayedSnapshot = decodingSnapshot = null; ++snapshotRevision;
        mobileSnapshot = DevicePlatformIcon(String(device, "os")) is "logo-android" or "logo-apple";
        devicePresence = Ui.Text("", 13);
        var image = snapshotImage = new Image { Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
        var placeholder = new Grid { Background = Ui.Resource("ControlAltFillColorSecondaryBrush"), HorizontalAlignment = HorizontalAlignment.Stretch };
        var skeleton = snapshotPlaceholder = Ui.Icon(mobileSnapshot ? "smartphone" : "display", mobileSnapshot ? 48 : 64);
        skeleton.HorizontalAlignment = HorizontalAlignment.Center;
        skeleton.Foreground = Ui.Resource("ControlStrongFillColorDefaultBrush");
        var hover = snapshotHoverImage = new Image { Stretch = image.Stretch, Opacity = 0, IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(hover, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        var picture = snapshotPicture = new Grid();
        picture.Children.Add(image);
        picture.Children.Add(hover);
        var media = new Grid();
        media.Children.Add(skeleton);
        media.Children.Add(picture);
        placeholder.Children.Add(media);
        var entry = snapshotEntry = new Button { Content = placeholder, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch };
        // Clip the content, not the button: the keyboard focus ring stays outside the preview.
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(placeholder);
        var outline = visual.Compositor.CreateRoundedRectangleGeometry();
        visual.Clip = visual.Compositor.CreateGeometricClip(outline);
        placeholder.SizeChanged += (_, args) =>
        {
            float inset = (float)entry.BorderThickness.Left;
            float radius = Math.Max(0f, (float)entry.CornerRadius.TopLeft - inset);
            outline.CornerRadius = new System.Numerics.Vector2(radius);
            outline.Size = new System.Numerics.Vector2((float)args.NewSize.Width, (float)args.NewSize.Height);
            if (args.NewSize.Width <= 0) return;
            double height = args.NewSize.Width * 9 / 16;
            placeholder.Height = height;
            if (image.Tag is DeviceSnapshot shown && image.Stretch == Stretch.Uniform)
                FitSnapshotInside(picture, shown, args.NewSize.Width, height);
        };
        AutomationProperties.SetAutomationId(entry, "Device.Preview");
        entry.Click += async (_, _) => { await OpenMetadataDeviceAsync(false); };
        var hint = snapshotAction = Ui.Text("", 16);
        hint.Style = (Style)Application.Current.Resources["SnapshotActionTextStyle"];
        hint.HorizontalAlignment = HorizontalAlignment.Center;
        hint.VerticalAlignment = VerticalAlignment.Bottom;
        hint.Margin = new Thickness(8, 0, 8, 24);
        var overlay = new Border { IsHitTestVisible = false, Height = 92, VerticalAlignment = VerticalAlignment.Bottom,
            Style = (Style)Application.Current.Resources["SnapshotCaptionStyle"], Child = hint };
        placeholder.Children.Add(overlay);
        ConfigureSnapshotMotion(entry, media, hover, hint);
        placeholder.SizeChanged += (_, args) =>
        {
            double height = args.NewSize.Height;
            if (height <= 0) return;
            hint.Margin = new Thickness(8, 0, 8, Math.Clamp(height * .085, 16, 30));
            overlay.Height = Math.Min(height, Math.Clamp(height * .32, 68, 120));
        };
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(devicePresence);
        var controlIcon = Ui.Icon("display", 16);
        controlIcon.Foreground = Ui.Resource("AccentTextFillColorPrimaryBrush");
        deviceControlTitle = Ui.Text(L.Text("本机正在控制此设备", "This computer is controlling this device"), 13);
        deviceControlTitle.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        deviceControlTitle.VerticalAlignment = VerticalAlignment.Center;
        var controlInfo = Ui.Row(controlIcon, deviceControlTitle);
        deviceFocusTerminal = Ui.Button(L.Text("打开终端", "Open terminal"), "terminal");
        AutomationProperties.SetAutomationId(deviceFocusTerminal, "Device.OpenTerminalPane");
        deviceFocusTerminal.Visibility = Visibility.Collapsed;
        deviceFocusTerminal.Click += (_, _) => { if (metadataDevice is { } target) shell.FocusDeviceTerminal(target); };
        deviceDisconnect = Ui.Button(L.Text("断开连接", "Disconnect"), "link-slash");
        AutomationProperties.SetAutomationId(deviceDisconnect, "Device.Disconnect");
        deviceDisconnect.Click += async (_, _) => { if (metadataDevice is { } target) await ConfirmAndDisconnectDeviceAsync(target); };
        var controlActions = Ui.Row(deviceFocusTerminal, deviceDisconnect);
        var controlGrid = new Grid { ColumnSpacing = 12 };
        controlGrid.ColumnDefinitions.Add(new ColumnDefinition());
        controlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controlGrid.Children.Add(controlInfo);
        Grid.SetColumn(controlActions, 1);
        controlGrid.Children.Add(controlActions);
        deviceControlBanner = new Border
        {
            Child = controlGrid,
            Padding = new Thickness(14, 10, 14, 10),
            CornerRadius = new CornerRadius(8),
            Style = (Style)Application.Current.Resources["ConsoleInsetStyle"],
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetAutomationId(deviceControlBanner, "Device.ControlBanner");
        body.Children.Add(deviceControlBanner);
        deviceOutgoingBlockedBar = new InfoBar { IsClosable = false, IsOpen = false, Severity = InfoBarSeverity.Warning, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(deviceOutgoingBlockedBar, "Device.OutgoingBlocked");
        body.Children.Add(deviceOutgoingBlockedBar);
        body.Children.Add(entry);
        AutomationProperties.SetName(snapshotImage, L.Text("设备桌面快照", "Device screenshot"));
        deviceRepair = Ui.Button(L.Text("重新配对", "Pair again"), "key"); AutomationProperties.SetAutomationId(deviceRepair, "Device.Repair");
        deviceRepair.Click += (_, _) =>
        {
            string number = metadataDevice ?? ""; selectedDevice = null; selectedPage = "connect"; temporaryControl.IsOn = false;
            code.Text = number; pairing.Text = ""; pairingArea.Visibility = Visibility.Visible;
            notice.Information(L.Text("请向对端获取配对码并填入；重新配对仍会核验已保存的设备身份。", "Ask for the remote device’s pairing code and enter it. Airhand will check the saved device identity when pairing again.")); RenderPage(); if (!offscreenConsolePreview) pairing.Focus(FocusState.Programmatic);
        };
        body.Children.Add(deviceRepair);
        return body;
    }
    private static readonly TimeSpan SnapshotMotionDuration = TimeSpan.FromMilliseconds(180);

    private static void SetSnapshotEmphasis(Image hover, TextBlock caption, bool emphasized, bool animate)
    {
        hover.OpacityTransition = animate ? hover.OpacityTransition ?? new ScalarTransition { Duration = SnapshotMotionDuration } : null;
        caption.ScaleTransition = animate ? caption.ScaleTransition ?? new Vector3Transition { Duration = SnapshotMotionDuration } : null;
        caption.TranslationTransition = animate ? caption.TranslationTransition ?? new Vector3Transition { Duration = SnapshotMotionDuration } : null;
        hover.Opacity = emphasized ? 1 : 0;
        bool lift = emphasized && animate;
        caption.Translation = new System.Numerics.Vector3(0, lift ? -2 : 0, 0);
        caption.Scale = lift ? new System.Numerics.Vector3(1.04f, 1.04f, 1) : System.Numerics.Vector3.One;
    }

    private static void ConfigureSnapshotMotion(Button entry, Grid media, Image hover, TextBlock caption)
    {
        var settings = new Windows.UI.ViewManagement.UISettings();
        media.SizeChanged += (_, e) => media.CenterPoint = new System.Numerics.Vector3(
            (float)e.NewSize.Width / 2, (float)e.NewSize.Height / 2, 0);
        caption.SizeChanged += (_, e) => caption.CenterPoint = new System.Numerics.Vector3(
            (float)e.NewSize.Width / 2, (float)e.NewSize.Height / 2, 0);
        bool pointerOver = false;
        void UpdateEmphasis()
        {
            bool active = entry.IsEnabled && (pointerOver || entry.FocusState == FocusState.Keyboard);
            bool animate = settings.AnimationsEnabled;
            media.ScaleTransition = animate ? media.ScaleTransition ?? new Vector3Transition { Duration = SnapshotMotionDuration } : null;
            media.Scale = active && animate ? new System.Numerics.Vector3(1.028f, 1.028f, 1f) : System.Numerics.Vector3.One;
            SetSnapshotEmphasis(hover, caption, active, animate);
        }
        entry.PointerEntered += (_, e) =>
        {
            if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch) return;
            pointerOver = true;
            UpdateEmphasis();
        };
        entry.PointerExited += (_, _) => { pointerOver = false; UpdateEmphasis(); };
        entry.GotFocus += (_, _) => UpdateEmphasis();
        entry.LostFocus += (_, _) => UpdateEmphasis();
        entry.IsEnabledChanged += (_, _) => { if (!entry.IsEnabled) pointerOver = false; UpdateEmphasis(); };
        entry.Unloaded += (_, _) =>
        {
            pointerOver = false;
            media.ScaleTransition = null;
            media.Scale = System.Numerics.Vector3.One;
            SetSnapshotEmphasis(hover, caption, false, false);
        };
    }
    private static void FitSnapshotInside(Grid picture, DeviceSnapshot snapshot, double frameWidth, double frameHeight)
    {
        // Keep all edges visible and don't stretch a small thumbnail across the card.
        const double gutter = 8;
        double scale = Math.Clamp(Math.Min((frameWidth - 2 * gutter) / snapshot.Width,
            (frameHeight - 2 * gutter) / snapshot.Height), 0, 1.5);
        picture.Width = snapshot.Width * scale;
        picture.Height = snapshot.Height * scale;
    }

    private async Task OpenMetadataDeviceAsync(bool terminal)
    {
        if (selectedDevice is not { } code) return;
        if (!terminal && shell.FocusDesktopWindow(code)) return;
        if (shell.OutgoingBlockReason(code) is { } blocked) { if (!disposed) notice.Text = blocked; return; }
        if (shell.DeviceMetadata.Status(code).State != "online") return;
        try { if (terminal) await shell.ConnectTerminalAsync(code, null); else await shell.ConnectAsync(code, null, ConnectionQuality.FromSavedDevice(SelectedDevice()), preserveCodec: true); }
        catch (Exception error) { if (!disposed) notice.Text = DesktopRetryPolicy.Describe(error.Message).Message; }
    }
    private void DeviceMetadataChanged()
    {
        if (disposed) return;
        RefreshDevicePresenceNavigation(); RefreshDeviceMetadataView();
    }
    private sealed record DeviceRowAppearance(string Name, string Platform, string State, OutgoingDeviceControlState Control, bool Pinned, bool Chinese);

    private void RefreshDevicePresenceNavigation()
    {
        var preferences = UserPreferences.Current;
        foreach (var device in deviceList.EnumerateArray())
        {
            string code = String(device, "code");
            if (!deviceNavigationItems.TryGetValue(code, out var item)) continue;
            if (deviceMenuRefreshers.TryGetValue(code, out var refreshMenu)) refreshMenu();
            var controlState = shell.DeviceControlState(code);
            var appearance = new DeviceRowAppearance(DeviceName(device), DevicePlatformIcon(String(device, "os")),
                shell.DeviceMetadata.Status(code).State, controlState,
                preferences.PinnedDevices.Length != 0 && preferences.PinRank(DevicePinKey(device)) != int.MaxValue, L.IsChinese);
            if (item.Content is Grid previous && Equals(previous.Tag, appearance)) continue;

            var row = new Grid { Tag = appearance, ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Center };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            var brush = Ui.Resource(appearance.Control switch
            {
                OutgoingDeviceControlState.Controlling => "AccentFillColorDefaultBrush",
                OutgoingDeviceControlState.Connecting => "SystemFillColorCautionBrush",
                _ => appearance.State switch
                {
                    "online" => "SystemFillColorSuccessBrush",
                    "unpaired" => "SystemFillColorCautionBrush",
                    _ => "TextFillColorSecondaryBrush"
                }
            });
            bool filledLamp = appearance.Control != OutgoingDeviceControlState.None || appearance.State != "unknown";
            var lamp = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 7, Height = 7, VerticalAlignment = VerticalAlignment.Center,
                Stroke = brush, Fill = filledLamp ? brush : null };
            var icon = Ui.Icon(appearance.Platform, 16);
            var name = new TextBlock { Text = appearance.Name, TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(lamp);
            Grid.SetColumn(icon, 1); row.Children.Add(icon);
            Grid.SetColumn(name, 2); row.Children.Add(name);
            int nextCol = 3;
            if (appearance.Control != OutgoingDeviceControlState.None)
            {
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var badgeLabel = new TextBlock
                {
                    Text = DeviceControlPolicy.BadgeText(appearance.Control),
                    FontSize = 11,
                    TextWrapping = TextWrapping.NoWrap,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = Ui.Resource(appearance.Control == OutgoingDeviceControlState.Controlling
                        ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush")
                };
                var badge = new Border
                {
                    Child = badgeLabel,
                    Padding = new Thickness(5, 1, 5, 1),
                    CornerRadius = new CornerRadius(4),
                    VerticalAlignment = VerticalAlignment.Center,
                    Style = (Style)Application.Current.Resources["ConsoleInsetStyle"]
                };
                Grid.SetColumn(badge, nextCol++); row.Children.Add(badge);
            }
            if (appearance.Pinned)
            {
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var pin = Ui.Icon("pin", 12);
                Grid.SetColumn(pin, nextCol); row.Children.Add(pin);
            }
            item.Content = row;
            string description = DeviceControlPolicy.SidebarCaption(appearance.Control, appearance.State) + (appearance.Pinned ? L.Text("，已置顶", ", pinned") : "");
            ToolTipService.SetToolTip(item, appearance.Name + " · " + description);
            AutomationProperties.SetName(item, appearance.Name + L.Text("，", ", ") + description);
        }
    }
    private void RefreshDeviceMetadataView()
    {
        if (disposed || selectedPage != "device" || metadataDevice is not { } code || selectedDevice != code || snapshotImage is null || snapshotHoverImage is null || snapshotPlaceholder is null || snapshotPicture is not { } picture || snapshotEntry?.Content is not Grid frame || devicePresence is null) return;
        var status = shell.DeviceMetadata.Status(code);
        var controlState = shell.DeviceControlState(code);
        detailMenuRefresh?.Invoke();
        bool activeControl = DeviceControlPolicy.CanDisconnect(controlState);
        devicePresence.Text = DeviceMetadata.Caption(status.State) + (status.LastSeenMs is { } time ? L.Text(" · 最近在线 ", " · Last seen ") + DateTimeOffset.FromUnixTimeMilliseconds(time).ToLocalTime().ToString("g") : "");
        if (deviceControlBanner is not null && deviceControlTitle is not null && deviceDisconnect is not null && deviceFocusTerminal is not null)
        {
            deviceControlBanner.Visibility = activeControl ? Visibility.Visible : Visibility.Collapsed;
            deviceControlTitle.Text = DeviceControlPolicy.DetailBannerTitle(controlState);
            deviceDisconnect.IsEnabled = activeControl && !busyDevices.Contains(code) && (shell.IsReady || uiPreview);
            deviceFocusTerminal.Visibility = shell.HasTerminalSession(code) ? Visibility.Visible : Visibility.Collapsed;
        }
        string? blockReason = !activeControl ? shell.OutgoingBlockReason(code) : null;
        if (deviceOutgoingBlockedBar is not null)
        {
            deviceOutgoingBlockedBar.Message = blockReason ?? "";
            if (blockReason is not null) deviceOutgoingBlockedBar.IconSource = Ui.IconSource("triangle-exclamation");
            deviceOutgoingBlockedBar.IsOpen = blockReason is not null;
            deviceOutgoingBlockedBar.Visibility = blockReason is not null ? Visibility.Visible : Visibility.Collapsed;
        }
        if (snapshotEntry is not null && snapshotAction is not null)
        {
            bool hasDesktop = shell.HasDesktopWindow(code);
            bool canOpen = hasDesktop || (blockReason is null && status.State == "online");
            snapshotEntry.IsEnabled = canOpen;
            snapshotAction.Text = hasDesktop ? L.Text("切换到操控窗口 →", "Switch to desktop →")
                : blockReason is not null ? (shell.OutgoingControlBlocked ? L.Text("本机正在被远程控制，暂不可连接", "Unavailable while this computer is being controlled") : L.Text("不能远程控制本机", "You can’t control this computer remotely"))
                : canOpen ? L.Text("进入桌面 →", "Open desktop →") : DeviceMetadata.Caption(status.State) + L.Text("，暂不可连接", ", connection unavailable");
            AutomationProperties.SetName(snapshotEntry, canOpen ? (hasDesktop ? L.Text("切换到操控窗口：", "Switch to desktop: ") : L.Text("进入桌面：", "Open desktop: ")) + DeviceName(SelectedDevice()) : snapshotAction.Text);
        }
        if (deviceTerminal is not null) deviceTerminal.IsEnabled = shell.OutgoingBlockReason(code) is null && status.State == "online";
        if (deviceRepair is not null) deviceRepair.Visibility = status.State == "unpaired" && blockReason is null ? Visibility.Visible : Visibility.Collapsed;
        var snapshot = shell.DeviceMetadata.Snapshot(code);
        if (snapshot is null) shell.RestoreDeviceSnapshot(code);
        ToolTipService.SetToolTip(snapshotImage, snapshot is null ? L.Text("无可用快照", "No screenshot available") : L.Text("快照拍摄于 ", "Screenshot taken ") + DateTimeOffset.FromUnixTimeMilliseconds(snapshot.CapturedMs).ToLocalTime().ToString("g"));
        if (snapshot is not null && !ReferenceEquals(snapshot, displayedSnapshot) && !ReferenceEquals(snapshot, decodingSnapshot))
        {
            decodingSnapshot = snapshot; int revision = ++snapshotRevision;
            var image = snapshotImage; var hover = snapshotHoverImage; var skeleton = snapshotPlaceholder; bool mobile = mobileSnapshot;
            _ = DecodeAsync();
            async Task DecodeAsync()
            {
                try
                {
                    if (!snapshotBitmapCache.TryGetValue(snapshot, out var bitmaps))
                    {
                        bitmaps = await SnapshotPreviewBitmap.DecodeAsync(snapshot);
                        if (snapshotBitmapCache.Count >= 32) snapshotBitmapCache.Clear();
                        snapshotBitmapCache[snapshot] = bitmaps;
                    }
                    if (disposed || revision != snapshotRevision || selectedPage != "device" || selectedDevice != code ||
                        !ReferenceEquals(snapshotImage, image) || !ReferenceEquals(shell.DeviceMetadata.Snapshot(code), snapshot))
                        return;

                    bool fitWholeScreen = mobile || snapshot.Height > snapshot.Width;
                    image.Tag = snapshot;
                    image.Stretch = hover.Stretch = fitWholeScreen ? Stretch.Uniform : Stretch.UniformToFill;
                    picture.HorizontalAlignment = fitWholeScreen ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
                    picture.VerticalAlignment = fitWholeScreen ? VerticalAlignment.Center : VerticalAlignment.Stretch;
                    if (fitWholeScreen && frame.ActualWidth > 0 && frame.ActualHeight > 0)
                        FitSnapshotInside(picture, snapshot, frame.ActualWidth, frame.ActualHeight);
                    else { picture.Width = double.NaN; picture.Height = double.NaN; }
                    image.Source = bitmaps.Normal;
                    hover.Source = bitmaps.Hover;
                    image.Visibility = Visibility.Visible;
                    skeleton.Visibility = Visibility.Collapsed;
                    displayedSnapshot = snapshot; decodingSnapshot = null;
                }
                catch (Exception error)
                {
                    if (disposed || revision != snapshotRevision) return;
                    System.Diagnostics.Trace.WriteLine($"Device snapshot display failed: {error.GetType().Name} ({error.HResult:X8})");
                    if (image.Source is null) skeleton.Visibility = Visibility.Visible;
                }
                finally
                {
                    if (revision == snapshotRevision) decodingSnapshot = null;
                }
            }
        }
        if (snapshot is null)
        {
            ++snapshotRevision; displayedSnapshot = decodingSnapshot = null; snapshotImage.Source = null; snapshotHoverImage.Source = null; snapshotImage.Tag = null;
            snapshotImage.Visibility = Visibility.Collapsed; snapshotPlaceholder.Visibility = Visibility.Visible;
        }
    }
    private void RefreshAuthorizedDevices(JsonElement host)
    {
        if (selectedPage != "settings" || authorizedDevices is not { } list) return;
        var items = PairedController.Read(host);
        bool available = host.ValueKind == JsonValueKind.Object && host.TryGetProperty("pairingsAvailable", out var state) && state.ValueKind == JsonValueKind.True;
        if (list.Tag is ValueTuple<bool, PairedController[]> previous && previous.Item1 == available && previous.Item2.SequenceEqual(items)) return;
        list.Tag = (available, items);
        list.Children.Clear();
        foreach (var pairing in items) list.Children.Add(BuildAuthorizedDevice(pairing));
        if (items.Length == 0) list.Children.Add(Ui.Text(available ? L.Text("暂无已授权设备。", "No authorized devices.") : L.Text("暂时无法读取授权设备。", "Could not read authorized devices."), 13, true));
    }
    private UIElement BuildAuthorizedDevice(PairedController pairing)
    {
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(Ui.Text(pairing.Name + " · " + pairing.ShortKey, 14));
        if (pairing.Since is > 0 and <= 253402300799999) body.Children.Add(Ui.Text(L.Text("配对时间：", "Paired: ") + DateTimeOffset.FromUnixTimeMilliseconds(pairing.Since).ToLocalTime().ToString("g"), 13));
        var revoke = Ui.Button(L.Text("撤销此控制端的配对", "Revoke pairing for this controller"), "trash-bin"); AutomationProperties.SetAutomationId(revoke, "Pairing.Revoke"); bool busy = false;
        revoke.Click += async (_, _) =>
        {
            if (busy || consoleDialogOpen) return;
            consoleDialogOpen = true;
            ContentDialogResult result;
            try
            {
                var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = L.Text("撤销配对？", "Revoke pairing?"), Content = L.Format("撤销“{0}”（{1}）控制本机的配对权限。再次连接需要重新配对。", "Revoke remote access for “{0}” ({1}). This controller will need to pair again to reconnect.", pairing.Name, pairing.ShortKey), PrimaryButtonText = "撤销配对", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
                result = await dialog.ShowAsync();
            }
            finally { consoleDialogOpen = false; }
            if (result != ContentDialogResult.Primary || disposed) return;
            if (!pairing.IsCurrent(shell.HostSnapshot)) { notice.Text = L.Text("所选配对已变化，请重新选择。", "The selected pairing has changed. Select it again."); return; }
            busy = true; revoke.IsEnabled = false;
            try { await shell.RevokePairingAsync(pairing); }
            catch (Exception error) { if (!disposed) notice.Text = L.Text("撤销配对失败：", "Could not revoke pairing: ") + error.Message; }
            finally { busy = false; if (!disposed) revoke.IsEnabled = true; }
        };
        body.Children.Add(revoke); return body;
    }
}
