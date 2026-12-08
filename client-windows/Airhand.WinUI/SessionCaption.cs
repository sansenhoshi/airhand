using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private InputNonClientPointerSource? sessionCaptionInput;
    private RectInt32[] captionPassthrough = [];
    private bool updatingCaptionRegions;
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
            var drag = isFullScreen ? Array.Empty<RectInt32>() : CaptionRegionLayout.Exclude(area, next.Select(r => new CaptionRegion(r.X, r.Y, r.Width, r.Height))).Select(r => new RectInt32(r.X, r.Y, r.Width, r.Height)).ToArray();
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
