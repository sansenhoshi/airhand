using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using static Airhand.WinUI.FloatingControlLayout;

namespace Airhand.WinUI;

internal sealed partial class FullscreenControl : Button
{
    private readonly FloatingControlLayout layout = new();
    private readonly TranslateTransform translation = new();
    private readonly Border ball, tab;
    private readonly FontIcon arrow;
    private readonly DispatcherQueueTimer timer;
    private readonly MenuFlyout menu;
    private readonly Canvas host;
    private readonly Action releaseInput;
    private readonly Func<bool> remoteDrag;
    private uint? pressed;
    private bool over, docked, animating;
    private long started;
    private BallPosition start, target;
    private double startMix;
    private readonly SolidColorBrush normal = Ui.Brush("FFFFFF"), hover = Ui.Brush("E1F2FF"), down = Ui.Brush("B9DFFF");

    internal FullscreenControl(Canvas host, MenuFlyout menu, Action releaseInput, Func<bool> remoteDrag)
    {
        this.host = host;
        this.menu = menu;
        this.releaseInput = releaseInput;
        this.remoteDrag = remoteDrag;
        Style = (Style)Application.Current.Resources["FloatingControlStyle"];
        Width = Height = Diameter;
        RenderTransform = translation;
        var icon = Ui.Icon("wrench", 21);
        icon.Foreground = Ui.Brush("082F63");
        ball = new Border
        {
            Background = normal, BorderBrush = Ui.Brush("1263C4"), BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(Diameter / 2), Child = icon
        };
        arrow = new FontIcon
        {
            FontFamily = (FontFamily)Application.Current.Resources["SymbolThemeFontFamily"],
            FontSize = 14, IsTextScaleFactorEnabled = false, Foreground = Ui.Brush("FFFFFF"),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        tab = new Border
        {
            Background = Ui.Brush("075BC1"), BorderBrush = normal, BorderThickness = new Thickness(2),
            Opacity = 0, Child = arrow
        };
        Content = new Grid { IsHitTestVisible = false, Children = { ball, tab } };
        AutomationProperties.SetAutomationId(this, "Session.FloatingControl");
        RefreshLanguage();
        timer = DispatcherQueue.CreateTimer();
        timer.IsRepeating = false;
        timer.Interval = TimeSpan.FromSeconds(3.5);
        timer.Tick += (_, _) => { if (CanDock) Slide(true); };
        Click += (_, _) => OpenMenu(); // keyboard and automation
        GotFocus += (_, _) => { if (FocusState == FocusState.Keyboard) Reveal(); };
        LostFocus += (_, _) => Schedule();
        menu.Opening += (_, _) => timer.Stop();
        menu.Closed += (_, _) => Schedule();
        host.Children.Add(this);
        host.SizeChanged += (_, _) => Resize();
        Unloaded += (_, _) => Reset();
    }

    internal void RefreshLanguage()
    {
        AutomationProperties.SetName(this, L.Text("控制中心", "Control Center"));
        AutomationProperties.SetHelpText(this, L.Text("点击打开，拖动调整位置", "Click to open, drag to move"));
    }

    internal void ShowControl(bool show)
    {
        Reset();
        host.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) { Resize(); Schedule(); }
    }

    private void Reset()
    {
        timer.Stop();
        StopSlide();
        over = docked = false;
        if (pressed != null) { pressed = null; ReleasePointerCaptures(); }
        ball.Background = normal;
        ball.Opacity = 1;
        tab.Opacity = 0;
    }

    private void Resize()
    {
        if (host.Visibility != Visibility.Visible || host.ActualWidth < Diameter || host.ActualHeight < Diameter) return;
        StopSlide();
        layout.Resize(host.ActualWidth, host.ActualHeight);
        Draw(docked ? layout.AtEdge(true) : layout.Position, docked ? 1 : 0);
    }

    private bool CanDock => host.Visibility == Visibility.Visible && !docked && !over &&
        pressed == null && !menu.IsOpen && FocusState != FocusState.Keyboard;

    private void Schedule()
    {
        timer.Stop();
        if (CanDock) timer.Start();
    }

    private void Reveal()
    {
        timer.Stop();
        if (docked) Slide(false);
    }

    private void OpenMenu()
    {
        Reveal();
        if (!menu.IsOpen) menu.ShowAt(this);
    }

    protected override void OnPointerEntered(PointerRoutedEventArgs e)
        => Enter();

    private void Enter()
    {
        if (remoteDrag()) return;
        over = true;
        if (pressed != null) return;
        releaseInput();
        ball.Background = hover;
        Reveal();
    }

    protected override void OnPointerExited(PointerRoutedEventArgs e)
        => Leave();

    private void Leave()
    {
        over = false;
        if (pressed == null) { ball.Background = normal; Schedule(); }
    }

    private BallPosition PointInHost(PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(host).Position;
        return new(p.X, p.Y);
    }

    // Own the pointer sequence before ButtonBase can consume the press and synthesize a click.
    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        e.Handled = true;
        if (pressed != null || remoteDrag() || !e.GetCurrentPoint(host).Properties.IsLeftButtonPressed ||
            !CapturePointer(e.Pointer)) return;
        pressed = e.Pointer.PointerId;
        releaseInput();
        Reveal();
        StopSlide();
        Draw(layout.Position, 0);
        Focus(FocusState.Pointer);
        layout.Begin(PointInHost(e));
        ball.Background = down;
    }

    protected override void OnPointerMoved(PointerRoutedEventArgs e)
    {
        if (pressed != e.Pointer.PointerId) return;
        e.Handled = true;
        layout.Move(PointInHost(e));
        Draw(layout.Position, 0);
    }

    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        if (pressed != e.Pointer.PointerId) return;
        e.Handled = true;
        var p = PointInHost(e);
        layout.Move(p);
        Draw(layout.Position, 0);
        pressed = null;
        ReleasePointerCapture(e.Pointer);
        over = e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse &&
            p.X - layout.Position.X is >= 0 and < Diameter && p.Y - layout.Position.Y is >= 0 and < Diameter;
        ball.Background = over ? hover : normal;
        if (layout.Dragging) Schedule();
        else OpenMenu();
    }

    protected override void OnPointerCaptureLost(PointerRoutedEventArgs e)
    {
        if (pressed != e.Pointer.PointerId) return;
        pressed = null;
        over = false;
        ball.Background = normal;
        Schedule();
    }

    private void Slide(bool hide)
    {
        docked = hide;
        if (!hide) layout.Reveal();
        // Only the inward-facing half remains in the client area.
        (arrow.Glyph, tab.CornerRadius, tab.Margin) = layout.Edge switch
        {
            DockEdge.Left => ("\uE76C", new CornerRadius(0, 11, 11, 0), new Thickness(Tab, 0, 0, 0)),
            DockEdge.Right => ("\uE76B", new CornerRadius(11, 0, 0, 11), new Thickness(0, 0, Tab, 0)),
            DockEdge.Top => ("\uE70D", new CornerRadius(0, 0, 11, 11), new Thickness(0, Tab, 0, 0)),
            _ => ("\uE70E", new CornerRadius(11, 11, 0, 0), new Thickness(0, 0, 0, Tab))
        };
        start = new(translation.X, translation.Y);
        startMix = tab.Opacity;
        target = layout.AtEdge(hide);
        started = Stopwatch.GetTimestamp();
        if (!animating) CompositionTarget.Rendering += RenderSlide;
        animating = true;
    }

    private void RenderSlide(object? sender, object args)
    {
        double t = Math.Min(1, Stopwatch.GetElapsedTime(started).TotalMilliseconds / (docked ? 260 : 190));
        double eased = 1 - Math.Pow(1 - t, 3);
        double mix = docked ? Math.Clamp((t - .45) / .55, 0, 1) : eased;
        Draw(BallPosition.Mix(start, target, eased), startMix + ((docked ? 1 : 0) - startMix) * mix);
        if (t >= 1) StopSlide();
    }

    private void Draw(BallPosition position, double mix)
    {
        translation.X = position.X;
        translation.Y = position.Y;
        ball.Opacity = 1 - mix;
        tab.Opacity = mix;
    }

    private void StopSlide()
    {
        if (animating) CompositionTarget.Rendering -= RenderSlide;
        animating = false;
    }
}
