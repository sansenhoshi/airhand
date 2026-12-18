using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Media;

namespace Airhand.WinUI;

// The final ui.css workspace tokens, rather than the old glass theme.
internal static class Ui
{
    private static readonly List<WeakReference<FrameworkElement>> roots = [];
    internal static ElementTheme Theme { get; private set; } = ElementTheme.Default;
    static Ui() => L.Changed += ApplyLanguage;
    internal static void Register(FrameworkElement root)
    {
        roots.Add(new(root));
        root.RequestedTheme = Theme;
        root.Language = L.LanguageTag;
    }
    private static void ApplyLanguage()
    {
        roots.RemoveAll(reference => !reference.TryGetTarget(out _));
        foreach (var reference in roots) if (reference.TryGetTarget(out var root)) root.Language = L.LanguageTag;
    }
    internal static void SetTheme(ElementTheme theme)
    {
        Theme = theme;
        roots.RemoveAll(reference => !reference.TryGetTarget(out _));
        foreach (var reference in roots) if (reference.TryGetTarget(out var root)) root.RequestedTheme = theme;
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern nint SendMessageW(nint hwnd, uint msg, nint wParam, nint lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool DestroyIcon(nint hIcon);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern nint GetModuleHandleW(string? lpModuleName);
    [System.Runtime.InteropServices.DllImport("comctl32.dll")] private static extern int LoadIconWithScaleDown(nint hinst, nint pszName, int cx, int cy, out nint phico);
    internal static void ApplyWindowIcon(Window window)
    {
        try
        {
            string iconPath = Path.Combine(AppContext.BaseDirectory, "Airhand.ico");
            if (File.Exists(iconPath))
            {
                window.AppWindow.SetIcon(iconPath);
                return;
            }
        }
        catch { }
        try
        {
            nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
            if (hwnd == 0) return;
            uint dpi = Math.Max(96u, GetDpiForWindow(hwnd));
            nint module = GetModuleHandleW(null);
            if (module == 0) return;
            const nint IdiApplication = 32512;
            const uint WmSetIcon = 0x0080;
            const int SmCxIcon = 11, SmCxSmIcon = 49;
            int bigSize = Math.Max(32, GetSystemMetricsForDpi(SmCxIcon, dpi));
            int smallSize = Math.Max(16, GetSystemMetricsForDpi(SmCxSmIcon, dpi));
            nint bigIcon = 0, smallIcon = 0;
            if (LoadIconWithScaleDown(module, IdiApplication, bigSize, bigSize, out bigIcon) == 0 && bigIcon != 0)
                SendMessageW(hwnd, WmSetIcon, 1, bigIcon);
            if (LoadIconWithScaleDown(module, IdiApplication, smallSize, smallSize, out smallIcon) == 0 && smallIcon != 0)
                SendMessageW(hwnd, WmSetIcon, 0, smallIcon);
            if (bigIcon != 0 || smallIcon != 0)
            {
                window.Closed += (_, _) =>
                {
                    if (bigIcon != 0) DestroyIcon(bigIcon);
                    if (smallIcon != 0) DestroyIcon(smallIcon);
                };
            }
        }
        catch { }
    }
    internal static double WindowScale(Window window) => Math.Max(96, GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window))) / 96d;
    internal static void Resize(Window window, int width, int height)
    {
        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window)) / 96.0;
        var outer = window.AppWindow.Size;
        // Extended title bars make Win32 ClientSize differ from the XAML root.
        // Once loaded, correct from the actual root instead of guessing a frame.
        if (window.Content is FrameworkElement { IsLoaded: true, ActualWidth: > 0, ActualHeight: > 0 } root)
            window.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)Math.Round(outer.Width + (width - root.ActualWidth) * scale), (int)Math.Round(outer.Height + (height - root.ActualHeight) * scale)));
        else window.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale)));
    }
    internal static SolidColorBrush Brush(string hex) => new(Windows.UI.Color.FromArgb(255,
        Convert.ToByte(hex[0..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..6], 16)));
    internal static Brush Resource(string key) => (Brush)Application.Current.Resources[key];
    internal static TextBlock Text(string text, double size = 13, bool muted = false) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Opacity = muted ? .68 : 1
    };
    private static Uri IconUri(string name) => new($"ms-appx:///Assets/Icons/{name}.png");
    internal static BitmapIcon Icon(string name, double size = 17) => new()
    {
        UriSource = IconUri(name), ShowAsMonochrome = true, Width = size, Height = size,
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
    };
    internal static BitmapIconSource IconSource(string name) => new() { UriSource = IconUri(name), ShowAsMonochrome = true };
    internal static FontIcon CaptionIcon(string name, double size = 12)
    {
        string glyph = name switch
        {
            "minus" => "\uE921",
            "square" => "\uE922",
            "copy" => "\uE923",
            "xmark" => "\uE8BB",
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Unsupported window caption symbol.")
        };
        return new FontIcon
        {
            Glyph = glyph,
            FontFamily = (FontFamily)Application.Current.Resources["SymbolThemeFontFamily"],
            FontSize = size,
            IsTextScaleFactorEnabled = false,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
    }
    internal static StackPanel Row(params UIElement[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        foreach (var child in children) row.Children.Add(child);
        return row;
    }
    internal static Button Button(string text, string? iconName = null, bool accent = false)
    {
        var button = new Button { FontSize = 13, Padding = new Thickness(12, 7, 12, 7), CornerRadius = new CornerRadius(7), MinHeight = 32 };
        if (accent) button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        SetButtonLabel(button, text, iconName);
        return button;
    }
    internal static void SetButtonLabel(Button button, string text, string? iconName)
    {
        button.Content = iconName is null ? text : Row(Icon(iconName, 15), Text(text));
        AutomationProperties.SetName(button, text);
        ToolTipService.SetToolTip(button, text);
    }
    internal static Button IconButton(string iconName, string name)
    {
        var button = Button(name); button.Content = Icon(iconName, 15); button.Padding = new Thickness(8);
        button.Background = new SolidColorBrush(Colors.Transparent); button.BorderThickness = new Thickness(0);
        return button;
    }
    internal static Image Logo(double size = 24) => new()
    {
        Source = new BitmapImage(IconUri("Airhand")), Width = size, Height = size, Stretch = Stretch.Uniform,
        VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false
    };
    internal static Border Divider() => new() { Height = 1, Background = Resource("DividerStrokeColorDefaultBrush"), Margin = new Thickness(0, 4, 0, 4) };
}

