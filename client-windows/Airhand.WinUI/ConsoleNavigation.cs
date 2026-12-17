using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Airhand.WinUI;

internal sealed partial class ConsoleWindow
{
    private NavigationView? workspaceNavigation;
    private NavigationViewItem? connectNavigation;
    private readonly NavigationViewItemHeader devicesNavigationHeader = new() { Content = L.Text("我的设备 · 0", "My devices · 0") };
    private readonly NavigationViewItem emptyDeviceNavigation = new() { Content = L.Text("还没有设备", "No devices yet"), IsEnabled = false, SelectsOnInvoked = false };
    private readonly Dictionary<string, NavigationViewItem> deviceNavigationItems = [];
    private readonly Dictionary<string, Action> deviceMenuRefreshers = [];
    private Action? detailMenuRefresh;
    private bool updatingNavigation;
    private sealed record DeviceNavigationTarget(string Code);
    private readonly bool offscreenConsolePreview = Environment.GetCommandLineArgs().Contains("--ui-preview") && Environment.GetCommandLineArgs().Contains("--ui-offscreen");
    private void RefreshNavigationLanguage()
    {
        if (workspaceNavigation is not { } navigation || connectNavigation is null) return;
        AutomationProperties.SetName(navigation, L.Text("设备与设置导航", "Devices and settings navigation"));
        connectNavigation.Content = L.Text("远程连接", "Remote access");
        emptyDeviceNavigation.Content = L.Text("还没有设备", "No devices yet");
        ToolTipService.SetToolTip(emptyDeviceNavigation, L.Text("连接过的设备会显示在这里。", "Devices you connect to appear here."));
        if (navigation.SettingsItem is NavigationViewItem settings) UpdateSettingsNavigationLabel(settings);
        RefreshDeviceNavigation();
    }
    private static void UpdateSettingsNavigationLabel(NavigationViewItem settings)
    {
        string label = L.Text("设置", "Settings");
        settings.Content = label;
        AutomationProperties.SetName(settings, label);
        ToolTipService.SetToolTip(settings, label);
    }
    private NavigationView BuildConsoleNavigation(UIElement body)
    {
        var navigation = workspaceNavigation = new NavigationView
        {
            PaneDisplayMode = NavigationViewPaneDisplayMode.Left, IsPaneOpen = true, OpenPaneLength = 224,
            IsSettingsVisible = true, IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
            IsPaneToggleButtonVisible = false, IsTitleBarAutoPaddingEnabled = false, AlwaysShowHeader = false,
            SelectionFollowsFocus = NavigationViewSelectionFollowsFocus.Disabled, Content = body
        };
        AutomationProperties.SetAutomationId(navigation, "Console.Navigation");
        connectNavigation = new NavigationViewItem { Icon = Ui.Icon("plug-connection"), Tag = "connect" };
        AutomationProperties.SetAutomationId(connectNavigation, "Console.Connect");
        devicesNavigationHeader.Template = (ControlTemplate)Application.Current.Resources["DeviceGroupHeaderTemplate"];
        navigation.MenuItems.Add(connectNavigation); navigation.MenuItems.Add(devicesNavigationHeader);
        navigation.SelectionChanged += (_, args) =>
        {
            if (updatingNavigation) return;
            if (args.IsSettingsSelected) { selectedDevice = null; selectedPage = "settings"; }
            else if (args.SelectedItem is NavigationViewItem { Tag: DeviceNavigationTarget target }) { selectedDevice = target.Code; selectedPage = "device"; }
            else if (ReferenceEquals(args.SelectedItem, connectNavigation)) { selectedDevice = null; selectedPage = "connect"; }
            else return;
            RenderPage();
            if (selectedPage == "connect" && !offscreenConsolePreview) code.Focus(FocusState.Programmatic);
        };
        navigation.Loaded += (_, _) =>
        {
            if (navigation.SettingsItem is NavigationViewItem settings)
            {
                UpdateSettingsNavigationLabel(settings); settings.Icon = Ui.Icon("gear");
                AutomationProperties.SetAutomationId(settings, "Console.Settings");
            }
            SyncConsoleNavigation();
        };
        RefreshNavigationLanguage();
        return navigation;
    }
    private void SyncConsoleNavigation()
    {
        if (workspaceNavigation is null) return;
        updatingNavigation = true;
        try
        {
            workspaceNavigation.SelectedItem = selectedDevice is { } number && deviceNavigationItems.TryGetValue(number, out var device) ? device : selectedPage == "settings" ? workspaceNavigation.SettingsItem : connectNavigation;
        }
        finally { updatingNavigation = false; }
    }
    private string DevicePinKey(System.Text.Json.JsonElement device) =>
        UserPreferences.PinKey(shell.ConfigPath, String(device, "code"), String(device, "hostKey"));

    private IEnumerable<System.Text.Json.JsonElement> OrderedNavigationDevices(UserPreferences preferences) =>
        deviceList.EnumerateArray().OrderBy(device => preferences.PinRank(DevicePinKey(device))).Take(50);

    private void RefreshDeviceNavigation()
    {
        if (workspaceNavigation is not { } navigation) return;
        var list = OrderedNavigationDevices(UserPreferences.Current).ToArray();
        bool lostSelection = selectedDevice is not null && !list.Any(d => String(d, "code") == selectedDevice);
        updatingNavigation = true;
        try
        {
            foreach (var number in deviceNavigationItems.Keys.Where(number => !list.Any(d => String(d, "code") == number)).ToArray()) { navigation.MenuItems.Remove(deviceNavigationItems[number]); deviceNavigationItems.Remove(number); deviceMenuRefreshers.Remove(number); }
            navigation.MenuItems.Remove(emptyDeviceNavigation);
            string groupTitle = L.Text("我的设备 · ", "My devices · ") + list.Length;
            devicesNavigationHeader.Content = groupTitle;
            AutomationProperties.SetName(devicesNavigationHeader, groupTitle);
            int position = navigation.MenuItems.IndexOf(devicesNavigationHeader) + 1;
            foreach (var device in list)
            {
                string number = String(device, "code");
                if (!deviceNavigationItems.TryGetValue(number, out var item))
                {
                    item = new NavigationViewItem { Tag = new DeviceNavigationTarget(number), HorizontalContentAlignment = HorizontalAlignment.Stretch };
                    item.ContextFlyout = BuildDeviceManagementMenu(number, item, Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Right, sidebarMenu: true);
                    AutomationProperties.SetAutomationId(item, "Console.Device." + number); deviceNavigationItems[number] = item;
                }
                int current = navigation.MenuItems.IndexOf(item);
                if (current != position) { if (current >= 0) navigation.MenuItems.RemoveAt(current); navigation.MenuItems.Insert(position, item); }
                ++position;
            }
            if (list.Length == 0) navigation.MenuItems.Insert(position, emptyDeviceNavigation);
        }
        finally { updatingNavigation = false; }
        if (lostSelection) { selectedDevice = null; selectedPage = "connect"; RenderPage(); }
        else SyncConsoleNavigation();
        RefreshDevicePresenceNavigation();
    }
    private static string DevicePlatformIcon(string os)
    {
        string value = os.Trim().ToLowerInvariant();
        if (value.StartsWith("windows")) return "logo-windows";
        if (value.StartsWith("android")) return "logo-android";
        if (value.StartsWith("ios") || value.StartsWith("ipados") || value.StartsWith("iphone")) return "logo-apple";
        if (value.StartsWith("macos") || value.StartsWith("mac os") || value.StartsWith("darwin")) return "logo-macos";
        if (value.Contains("linux") || value.StartsWith("ubuntu") || value.StartsWith("debian") ||
            value.StartsWith("fedora") || value.StartsWith("opensuse") || value.StartsWith("centos") ||
            value.StartsWith("pop!_os") || value.StartsWith("nixos")) return "logo-linux";
        return "display";
    }
}
