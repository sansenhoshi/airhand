using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private const uint DwmWindowBorderColor = 34;
    private const uint DwmColorNone = 0xFFFFFFFE;
    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(nint window, uint attribute, in uint value, uint valueSize);

    private InputNonClientPointerSource? sessionCaptionInput;
    private RectInt32[] captionPassthrough = [];
    private bool updatingCaptionRegions;
    private Grid? sessionCaptionButtons;
    private Button? sessionMinimizeButton, sessionMaximizeButton, sessionCloseButton;
    private FontIcon? sessionMaximizeIcon, sessionRestoreIcon;
    private double SessionCaptionWidth => sessionToolbar is null
        ? 0 : sessionToolbar.ColumnSpacing + (isFullScreen ? 0 : 3 * SessionChromeLayout.CaptionButtonWidth);

    private Grid BuildSessionCaptionButtons()
    {
        Button Create(string id, string name, FontIcon icon, Action action)
        {
            var button = new Button
            {
                Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
                Content = icon,
                Height = SessionChromeLayout.TitleHeight,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAutomationId(button, id);
            AutomationProperties.SetName(button, name);
            ToolTipService.SetToolTip(button, name);
            button.PointerEntered += (_, _) => ReleaseInput();
            button.Click += (_, _) => { ReleaseInput(); action(); };
            return button;
        }

        const double iconSize = 12;
        var minimize = sessionMinimizeButton = Create("Session.Minimize", L.Text("最小化", "Minimize"), Ui.CaptionIcon("minus", iconSize), () =>
        {
            if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.Minimize();
        });
        sessionMaximizeIcon = Ui.CaptionIcon("square", iconSize);
        sessionRestoreIcon = Ui.CaptionIcon("copy", iconSize);
        var maximize = sessionMaximizeButton = Create("Session.Maximize", L.Text("最大化", "Maximize"), sessionMaximizeIcon, () =>
        {
            if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
            if (presenter.State == OverlappedPresenterState.Maximized) presenter.Restore();
            else presenter.Maximize();
            RefreshSessionCaptionButtons();
        });
        var close = sessionCloseButton = Create("Session.Close", L.Text("关闭", "Close"), Ui.CaptionIcon("xmark", iconSize), RequestDisconnect);
        close.Style = (Style)Application.Current.Resources["SessionCloseButtonStyle"];
        // Give the last button the remainder after DPI rounding so its fill reaches the right edge.
        var buttons = new Grid
        {
            Width = 3 * SessionChromeLayout.CaptionButtonWidth,
            HorizontalAlignment = HorizontalAlignment.Right,
            UseLayoutRounding = false
        };
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(SessionChromeLayout.CaptionButtonWidth) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(SessionChromeLayout.CaptionButtonWidth) });
        buttons.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(maximize, 1);
        Grid.SetColumn(close, 2);
        buttons.Children.Add(minimize);
        buttons.Children.Add(maximize);
        buttons.Children.Add(close);
        return sessionCaptionButtons = buttons;
    }

    private void ConfigureSessionWindowFrame()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        if (presenter.HasTitleBar) presenter.SetBorderAndTitleBar(true, false);

        // Hide the DWM outline while keeping the system resize frame.
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            DwmSetWindowAttribute(WinRT.Interop.WindowNative.GetWindowHandle(this), DwmWindowBorderColor, DwmColorNone, sizeof(uint));
    }

    private void RefreshSessionCaptionLanguage()
    {
        if (sessionMinimizeButton is not null) SetCaptionLabel(sessionMinimizeButton, L.Text("最小化", "Minimize"));
        if (sessionCloseButton is not null) SetCaptionLabel(sessionCloseButton, L.Text("关闭", "Close"));
        RefreshSessionCaptionButtons();
    }

    private static void SetCaptionLabel(Button button, string label)
    {
        if (AutomationProperties.GetName(button) == label) return;
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
    }

    private void RefreshSessionCaptionButtons()
    {
        if (sessionCaptionButtons is null || sessionMaximizeButton is null) return;
        var presenter = AppWindow.Presenter as OverlappedPresenter;
        sessionCaptionButtons.Visibility = presenter is null ? Visibility.Collapsed : Visibility.Visible;
        bool maximized = presenter?.State == OverlappedPresenterState.Maximized;
        FrameworkElement icon = maximized ? sessionRestoreIcon! : sessionMaximizeIcon!;
        if (!ReferenceEquals(sessionMaximizeButton.Content, icon)) sessionMaximizeButton.Content = icon;
        string name = maximized ? L.Text("还原", "Restore") : L.Text("最大化", "Maximize");
        SetCaptionLabel(sessionMaximizeButton, name);
    }

    private void InitializeSessionCaptionInput()
    {
        sessionCaptionInput = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        sessionCaptionInput.PointerEntered += OnSessionCaptionPointer;
        sessionCaptionInput.PointerPressed += OnSessionCaptionPointer;
    }
    private void OnSessionCaptionPointer(InputNonClientPointerSource sender, NonClientPointerEventArgs args) => ReleaseInput();
    private void DetachSessionCaptionInput()
    {
        if (sessionCaptionInput is not { } input) return;
        sessionCaptionInput = null;
        try { input.PointerEntered -= OnSessionCaptionPointer; input.PointerPressed -= OnSessionCaptionPointer; }
        catch (System.Runtime.InteropServices.COMException) { /* HWND already destroyed. */ }
    }
    private void UpdateSessionCaptionRegions()
    {
        if (closed || updatingCaptionRegions || sessionCaptionInput is null || sessionCaptionBackground is not { IsLoaded: true, ActualWidth: > 0 } caption || Content is not FrameworkElement root || root.XamlRoot is null) return;
        updatingCaptionRegions = true;
        try
        {
            Rect title = caption.TransformToVisual(root).TransformBounds(new Rect(0, 0, caption.ActualWidth, caption.ActualHeight));
            double scale = root.XamlRoot.RasterizationScale;
            var rectangles = new List<RectInt32>();
            void Add(FrameworkElement element, Rect? viewport = null)
            {
                if (!element.IsLoaded || element.ActualWidth <= 0 || element.ActualHeight <= 0) return;
                for (DependencyObject? node = element; node is UIElement ui; node = VisualTreeHelper.GetParent(node)) if (ui.Visibility != Visibility.Visible) return;
                Rect bounds;
                try { bounds = element.TransformToVisual(root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight)); }
                catch (ArgumentException) { return; } // Overflow popups have their own HWND.
                double left = Math.Max(title.Left, bounds.Left), top = Math.Max(title.Top, bounds.Top);
                double right = Math.Min(title.Right, bounds.Right), bottom = Math.Min(title.Bottom, bounds.Bottom);
                if (viewport is Rect clip) { left = Math.Max(left, clip.Left); top = Math.Max(top, clip.Top); right = Math.Min(right, clip.Right); bottom = Math.Min(bottom, clip.Bottom); }
                if (right <= left || bottom <= top) return;
                int x = (int)Math.Floor(left * scale), y = (int)Math.Floor(top * scale);
                rectangles.Add(new RectInt32(x, y, (int)Math.Ceiling(right * scale) - x, (int)Math.Ceiling(bottom * scale) - y));
            }
            if (isFullScreen) Add(caption);
            else
            {
                if (sessionIdentity is not null) Add(sessionIdentity);
                if (sessionMetrics is { Visibility: Visibility.Visible }) Add(sessionMetrics);
                if (controlCenterTrigger is not null) Add(controlCenterTrigger);
                if (sessionCaptionButtons is not null) Add(sessionCaptionButtons);
                void Visit(DependencyObject parent, Rect viewport)
                {
                    for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); ++i)
                    {
                        var child = VisualTreeHelper.GetChild(parent, i);
                        if (child is TabViewItem item) Add(item, viewport);
                        else if (child is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase button) Add(button, viewport);
                        else Visit(child, viewport);
                    }
                }
                if (displayTabs is { IsLoaded: true }) Visit(displayTabs, displayTabs.TransformToVisual(root).TransformBounds(new Rect(0, 0, displayTabs.ActualWidth, displayTabs.ActualHeight)));
            }
            var next = rectangles.ToArray();
            int captionLeft = (int)Math.Floor(title.Left * scale), captionTop = (int)Math.Floor(title.Top * scale);
            var area = new CaptionRegion(captionLeft, captionTop, (int)Math.Ceiling(title.Right * scale) - captionLeft, (int)Math.Ceiling(title.Bottom * scale) - captionTop);
            var drag = isFullScreen ? [] : CaptionRegionLayout.Exclude(area, next.Select(r => new CaptionRegion(r.X, r.Y, r.Width, r.Height)))
                .Select(r => new RectInt32(r.X, r.Y, r.Width, r.Height)).ToArray();
            if (!sessionCaptionInput.GetRegionRects(NonClientRegionKind.Caption).SequenceEqual(drag)) sessionCaptionInput.SetRegionRects(NonClientRegionKind.Caption, drag);
            if (!captionPassthrough.SequenceEqual(next) || !sessionCaptionInput.GetRegionRects(NonClientRegionKind.Passthrough).SequenceEqual(next))
            {
                sessionCaptionInput.SetRegionRects(NonClientRegionKind.Passthrough, next);
                captionPassthrough = next;
            }
        }
        finally { updatingCaptionRegions = false; }
    }
}
