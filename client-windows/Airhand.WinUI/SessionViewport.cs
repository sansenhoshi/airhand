using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private readonly ScrollViewer viewportScroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        HorizontalScrollMode = ScrollMode.Disabled, VerticalScrollMode = ScrollMode.Disabled, ZoomMode = ZoomMode.Disabled,
        HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        IsTabStop = false
    };
    private readonly Grid viewportExtent = new(), viewportLayer = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private bool viewportFit = true, applyingViewport;
    private double viewportZoom = 1;
    private VideoViewLayout viewportLayout;
    private int viewportQueued, viewportRevision;
    private UIElement BuildVideoViewport()
    {
        viewportLayer.Children.Add(videoHost);
        if (remote) viewportLayer.Children.Add(inputLayer);
        viewportExtent.Children.Add(viewportLayer); viewportScroll.Content = viewportExtent;
        viewportScroll.SizeChanged += (_, _) => { ApplyVideoViewport(); UpdateNativeRelative(); UpdateNativeViewport(); };
        viewportScroll.ViewChanged += (_, _) =>
        {
            if (viewportFit) ApplyVideoViewport();
            else if (!applyingViewport) ReleaseInput();
            UpdateNativeRelative();
        };
        viewportScroll.Loaded += (_, _) => ApplyVideoViewport();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(viewportScroll, "Session.VideoViewport");
        RefreshViewportLanguage();
        return viewportScroll;
    }
    private void RefreshViewportLanguage() =>
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(viewportScroll, L.Text("远程画面滚动区域", "Remote video scrolling area"));

    private void QueueViewportRefresh()
    {
        if (Interlocked.Exchange(ref viewportQueued, 1) != 0) return;
        if (!DispatcherQueue.TryEnqueue(() => { Interlocked.Exchange(ref viewportQueued, 0); if (!closed) ApplyVideoViewport(); })) Interlocked.Exchange(ref viewportQueued, 0);
    }
    private void SetVideoView(bool fit, double zoom = 1)
    {
        if (closed) return;
        ReleaseInput(); viewportFit = fit; viewportZoom = fit ? 1 : Math.Clamp(zoom, 1, 4);
        ApplyVideoViewport(preserveCenter: true);
        UpdateNativeViewport();
        ControlSettingsChanged?.Invoke();
    }
    private void ApplyVideoViewport(bool preserveCenter = false)
    {
        if (closed || applyingViewport || viewportScroll.ViewportWidth <= 0 || viewportScroll.ViewportHeight <= 0) return;
        var geometry = Volatile.Read(ref source);
        var next = VideoViewLayout.Calculate(viewportScroll.ViewportWidth, viewportScroll.ViewportHeight, geometry.Width, geometry.Height, Ui.WindowScale(this), viewportFit, viewportZoom);
        if (next == viewportLayout) return;
        double x = VideoViewLayout.KeepCenter(viewportScroll.HorizontalOffset, viewportLayout.ExtentWidth, viewportScroll.ViewportWidth, next.ExtentWidth, viewportScroll.ViewportWidth);
        double y = VideoViewLayout.KeepCenter(viewportScroll.VerticalOffset, viewportLayout.ExtentHeight, viewportScroll.ViewportHeight, next.ExtentHeight, viewportScroll.ViewportHeight);
        applyingViewport = true;
        try
        {
            viewportLayout = next;
            viewportLayer.Width = next.BaseWidth; viewportLayer.Height = next.BaseHeight;
            viewportLayer.RenderTransform = next.Zoom == 1 ? null : new ScaleTransform { ScaleX = next.Zoom, ScaleY = next.Zoom };
            viewportExtent.Width = next.ExtentWidth; viewportExtent.Height = next.ExtentHeight;
            viewportScroll.HorizontalScrollMode = viewportScroll.VerticalScrollMode = viewportFit ? ScrollMode.Disabled : ScrollMode.Enabled;
            viewportScroll.HorizontalScrollBarVisibility = viewportScroll.VerticalScrollBarVisibility = viewportFit ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            int revision = ++viewportRevision;
            if (viewportFit || preserveCenter) DispatcherQueue.TryEnqueue(() => { if (!closed && revision == viewportRevision) viewportScroll.ChangeView(viewportFit ? 0 : x, viewportFit ? 0 : y, null, true); });
        }
        finally { applyingViewport = false; }
        UpdateCursorVisual();
    }
    private void BuildViewportMenu(MenuFlyoutSubItem window)
    {
        void Item(string text, bool fit, double zoom)
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = menuScope + "viewport", IsChecked = viewportFit == fit && (fit || Math.Abs(viewportZoom - zoom) < .001) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, "Menu.View." + (fit ? "Fit" : ((int)(zoom * 100)).ToString()));
            item.Click += (_, _) => SetVideoView(fit, zoom); PrepareMenuRow(item); window.Items.Add(item);
        }
        Item(L.Text("适应窗口", "Fit to window"), true, 1); Item(L.Text("实际大小 1:1", "Actual size 1:1"), false, 1);
        var zooms = new MenuFlyoutSubItem { Text = L.Text("本地放大", "Local zoom") }; PrepareMenuRow(zooms);
        foreach (double zoom in new[] { 1.5, 2, 2.5, 3, 3.5, 4 })
        {
            var item = new RadioMenuFlyoutItem { Text = (zoom * 100).ToString("0") + "%", GroupName = menuScope + "viewport", IsChecked = !viewportFit && viewportZoom == zoom };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, "Menu.View." + ((int)(zoom * 100)).ToString());
            item.Click += (_, _) => SetVideoView(false, zoom); PrepareMenuRow(item); zooms.Items.Add(item);
        }
        window.Items.Add(zooms);
    }
}
