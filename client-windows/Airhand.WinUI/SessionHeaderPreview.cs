using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    internal async Task<string[]> VerifySessionHeaderForPreviewAsync(string evidence)
    {
        if (!AutomationLease.Active || captureInput || !Environment.GetCommandLineArgs().Contains("--ui-preview")) throw new InvalidOperationException("Read-only fixture required");
        var checks = new List<string>(); var actions = new List<string>();
        void Check(bool valid, string name) { if (!valid) throw new InvalidOperationException(name); checks.Add(name); }
        RemoteAction += actions.Add;
        try
        {
            var quality = BuildQualityMenu((_, label, _, enabled) => new MenuFlyoutSubItem { Text = label, IsEnabled = enabled });
            CheckQualityMenuGroups(quality, Check);
            var displayed = videoSurfaces.Displayed;
            ShowRetryStatus("正在重连…", stop: true);
            ((FrameworkElement)Content).UpdateLayout();
            var shade = (Border)sessionOverlay.Children[0];
            Check(sessionOverlay.Visibility == Visibility.Visible &&
                shade.Background is Microsoft.UI.Xaml.Media.SolidColorBrush { Color: { A: 128, R: 0, G: 0, B: 0 } } &&
                Math.Abs(shade.ActualWidth - viewportScroll.ActualWidth) < 1 &&
                Math.Abs(shade.ActualHeight - viewportScroll.ActualHeight) < 1 && viewportScroll.ActualHeight > 0,
                "reconnect shade dims the full video viewport");
            Check(sessionOverlay.Children[1] is Border { Opacity: 1 } && stopRetryButton.Visibility == Visibility.Visible &&
                ReferenceEquals(videoSurfaces.Displayed, displayed) && displayed.Panel.Opacity == 1 && !StreamOperable,
                "the reconnect card stays fully visible above the retained video surface and remote input stays paused");
            SetConnected(1, 1, remoteName.Text);
            Check(sessionOverlay.Visibility == Visibility.Collapsed, "a successful reconnect clears the shade with the session card");
            await File.WriteAllTextAsync(Path.ChangeExtension(evidence, ".session-ui.json"), JsonSerializer.Serialize(checks));
            var toolbar = sessionToolbar ?? throw new InvalidOperationException("Session toolbar missing");
            var metrics = sessionMetrics ?? throw new InvalidOperationException("Session metrics missing");
            int minimumChecksStart = checks.Count;
            await VerifyMinimumWindowForPreviewAsync(evidence, Check);
            await File.WriteAllTextAsync(Path.ChangeExtension(evidence, ".minimum.json"), JsonSerializer.Serialize(checks.Skip(minimumChecksStart)));
            Check(AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { HasTitleBar: false, HasBorder: true } &&
                Math.Abs(toolbar.ActualHeight - SessionChromeLayout.TitleHeight) < 1,
                "the 40 DIP titlebar uses app buttons with the system window border");
            Check(toolbar.Children.OfType<Button>().Count() == 2 && sessionMetrics is Border,
                "redundant details button is removed in favor of a passive hoverable metrics strip");
            Check(displays.Displays.Length == 2 && displays.Current == 0 && displayTabs!.IsEnabled, "two actual metadata displays enable native top tabs");
            Check(displayTabs!.TabItems.Count == 2 && !displayTabs.IsAddTabButtonVisible && !displayTabs.CanDragTabs && !displayTabs.CanReorderTabs && displayTabs.TabWidthMode == TabViewWidthMode.Equal, "native TabView is configured in the official static-tab mode");
            Check(displayTabs.TabItems.OfType<TabViewItem>().All(t => !t.IsClosable && t.Content is null), "physical display tabs cannot close screens or own the video-container lifetime");
            Check(remoteCode.Parent is null && linkText.Parent is null && remoteCode.Visibility == Visibility.Collapsed && linkText.Visibility == Visibility.Collapsed, "connection code and transport route are absent from the titlebar visual tree");
            Check(double.IsNaN(remoteName.Width) && remoteName.TextTrimming == TextTrimming.CharacterEllipsis &&
                sessionIdentity is Button { IsTabStop: true } && ToolTipService.GetToolTip(sessionIdentity)?.ToString() == remoteName.Text,
                "full device identity is available via keyboard and hover");
            Check(metricFields.Children.OfType<TextBlock>().All(field => Microsoft.UI.Xaml.Documents.Typography.GetNumeralAlignment(field) == FontNumeralAlignment.Tabular), "all three performance fields use tabular digits");
            string initialName = remoteName.Text;
            SetDeviceDisplayName(initialName, "DESIGN-WS01");
            MediaStatus(JsonSerializer.SerializeToElement(new { type = "stats", fps = 60, kbps = 8000, videoRxKbps = 7800, audioKbps = 200, statsWindowMs = 1000, rttMs = 12, stallPct = 1.5, width = 1920, height = 1080, direct = true }));
            Check(ToolTipService.GetToolTip(sessionMetrics) is ToolTip &&
                tipDeviceValue.Text == $"{initialName}（DESIGN-WS01）" &&
                tipCodeValue.Text == "123 456" &&
                tipLinkValue.Text == "直连" &&
                tipPerfValue.Text == "60 FPS · 8Mbps · 12ms" &&
                tipEncoderValue.Text == "H.264 · 硬件编码" &&
                tipLossValue.Text == "1.5%",
                "hovering the right-side metrics exposes device/alias, code, link route, performance, encoder and packet-loss impact");
            var aliasedDetails = BuildConnectionDetailsContent().Children.OfType<TextBlock>().Select(t => t.Text).ToArray();
            Check(aliasedDetails.Contains("原设备名：DESIGN-WS01") && aliasedDetails.Contains("丢包影响：1.5%"),
                "connection details also expose reported hostname and packet-loss impact");
            Check(aliasedDetails.Any(t => t.StartsWith("性能：", StringComparison.Ordinal) &&
                t.Contains("视频", StringComparison.Ordinal) && t.Contains("音频", StringComparison.Ordinal) && t.Contains("1000 ms 窗口", StringComparison.Ordinal)),
                "connection details retain the video and audio rates and the measurement window");
            SetDeviceDisplayName(initialName, initialName);
            bool originalOverlay = showCursorInFrame;
            int beforeOverlayActions = actions.Count, overlayChanges = 0;
            string originalStreamSettings = JsonSerializer.Serialize(requestedQuality.StreamSettings(DrawCursorOnHost));
            void CountOverlayChange() => ++overlayChanges;
            ControlSettingsChanged += CountOverlayChange;
            try
            {
                SetLocalCursorOverlay(!originalOverlay);
                SetLocalCursorOverlay(!originalOverlay);
                Check(showCursorInFrame != originalOverlay && overlayChanges == 1 && actions.Count == beforeOverlayActions &&
                    JsonSerializer.Serialize(requestedQuality.StreamSettings(DrawCursorOnHost)) == originalStreamSettings,
                    "desktop overlay changes locally once without stream settings, keyframes or reconnect");
            }
            finally
            {
                SetLocalCursorOverlay(originalOverlay);
                ControlSettingsChanged -= CountOverlayChange;
            }
            Check(overlayChanges == 2 && actions.Count == beforeOverlayActions, "turning the local overlay back also sends no remote command");
            var details = BuildConnectionDetailsContent().Children.OfType<TextBlock>().Select(t => t.Text).ToArray();
            Check(details.Contains(remoteName.Text) && details.Contains("控制码：" + remoteCode.Text) && details.Contains("连接方式：" + telemetry.Link), "connection details preserve full device name, code and route");
            var host = (Grid)Content;
            var detailsFrame = BuildConnectionDetailsPanel();
            var detailsScroll = (ScrollViewer)detailsFrame.Child;
            var detailsBody = (StackPanel)detailsScroll.Content;
            var longRow = Ui.Text(string.Concat(Enumerable.Repeat("正在等待远端显示器确认。连接耗时和编解码信息应在面板内完整换行。", 4)), 14);
            detailsBody.Children.Add(longRow);
            detailsFrame.HorizontalAlignment = HorizontalAlignment.Left;
            detailsFrame.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetRowSpan(detailsFrame, host.RowDefinitions.Count);
            FitConnectionDetailsPanel(detailsFrame, 320, 260);
            host.Children.Add(detailsFrame);
            try
            {
                host.UpdateLayout();
                double narrowTextHeight = longRow.ActualHeight;
                Check(detailsFrame.ActualWidth > 0 && detailsFrame.ActualWidth <= 297 && detailsFrame.ActualHeight <= 189 &&
                    detailsFrame.BorderThickness.Left > 0, "narrow framed details fit inside the session viewport");
                Check(detailsScroll.ViewportWidth > 0 && detailsScroll.ScrollableWidth <= 1 && detailsScroll.ScrollableHeight > 0 &&
                    detailsBody.Children.OfType<TextBlock>().All(t => t.TextWrapping == TextWrapping.Wrap && t.ActualWidth <= detailsScroll.ViewportWidth + 1),
                    "long diagnostics wrap inside the real vertical scroller without horizontal overflow");
                FitConnectionDetailsPanel(detailsFrame, 1000, 700);
                host.UpdateLayout();
                Check(detailsFrame.ActualWidth > 550 && detailsFrame.ActualWidth <= 561 && longRow.ActualHeight > 0 &&
                    longRow.ActualHeight < narrowTextHeight && detailsScroll.ScrollableWidth <= 1,
                    "the same open panel grows and reflows its text into fewer lines at a wider size");
            }
            finally { host.Children.Remove(detailsFrame); }
            var firstTab = displayTabItems[0].Item; var secondTab = displayTabItems[1].Item;
            ulong beforeDisplayEpoch = Stats.StreamEpoch;
            Check(ReferenceEquals(displayTabs.SelectedItem, firstTab), "the actual current display initializes native selection");
            displayTabs.SelectedItem = secondTab;
            await displayPreparationTask;
            Check(videoSurfaces.HasCandidate && videoHost.Children.Count == 2 && panel.Opacity == 0 && !ReferenceEquals(panel, videoSurfaces.Displayed.Panel), "new display has an independent hidden candidate while the old panel remains visible");
            Check(displays.Current == 0 && displays.Pending == 1 && displayFrameFence, "native tab selection waits for remote confirmation and fences frames/input");
            Check(displayTabItems[1].Progress.IsActive && !displayTabItems[0].Progress.IsActive, "only the requested tab shows switching progress");
            Check(actions.Count(a => a == "display:1") == 1, "screen selection emits one existing protocol command");
            MediaStatus(JsonSerializer.SerializeToElement(new { type = "displays", current = 1, displays = new[] { new { index = 0, name = "DELL U2723QE", width = 3840, height = 2160, primary = true }, new { index = 1, name = "HD220V", width = 1920, height = 1080, primary = false } } }));
            Check(displays.Current == 1 && displays.Pending is null && !displayFrameFence, "confirmed second display replaces the pending state");
            Check(Stats.StreamEpoch > beforeDisplayEpoch && SessionId == 1, "switching display advances presentation generation without replacing the session");
            Check(ReferenceEquals(displayTabs.SelectedItem, secondTab) && displayTabItems[1].Progress.IsActive, "peer confirmation keeps progress until the new container presents its first frame");
            Check(ReferenceEquals(displayTabItems[0].Item, firstTab) && ReferenceEquals(displayTabItems[1].Item, secondTab), "metadata refresh retains native tab instances and focus identity");
            checks.AddRange(await VerifyCaptionForPreviewAsync(evidence));
            checks.AddRange(VerifyCodecForPreview());
            foreach (var (width, direct) in new[] { (1120, true), (900, false), (720, true), (600, false) })
            {
                Ui.Resize(this, width, 700); await Task.Delay(180); LayoutSessionChrome(); await Task.Delay(100);
                MediaStatus(JsonSerializer.SerializeToElement(new { type = "stats", fps = 60, kbps = 8000, rttMs = 15, width = 1920, height = 1080, direct }));
                var chrome = sessionToolbar!;
                Check(Math.Abs(((FrameworkElement)Content).ActualWidth - width) < 1, $"{width} DIP fixture width is measured correctly");
                Check(linkText.Text == (direct ? "直连" : "中转") && linkText.Parent is null && linkText.Visibility == Visibility.Collapsed, $"{width} DIP transport route remains available to details without a redundant badge");
                Check(displayText.Text.Contains("2/2") && displayTabs.Visibility == Visibility.Visible && displayTabs.TabItems.Count == 2, $"{width} DIP multiple display tabs remain available without a dropdown replacement");
                double right = chrome.ActualWidth - chrome.Padding.Right - SessionCaptionWidth;
                double previous = -1;
                var headerControls = new List<FrameworkElement> { sessionIdentity!, displayTabs, sessionMetrics!, controlCenterTrigger! };
                double centerY = chrome.ActualHeight / 2;
                foreach (var control in headerControls)
                {
                    var p = control.TransformToVisual(chrome).TransformPoint(new Windows.Foundation.Point(0, 0));
                    Check(p.X >= previous - 1 && p.X + control.ActualWidth <= right + 1, $"{width} DIP controls do not overlap each other or caption buttons");
                    if (control != displayTabs)
                        Check(Math.Abs(p.Y + control.ActualHeight / 2 - centerY) < 1, $"{width} DIP title controls are centered in the 40 DIP titlebar");
                    previous = p.X + control.ActualWidth;
                }
                Check(Grid.GetColumn(displayTabs) == 1 && Math.Abs(chrome.ActualHeight - SessionChromeLayout.TitleHeight) < 1 &&
                    Math.Abs(displayTabs.ActualHeight - SessionChromeLayout.TabViewHeight) < 1,
                    $"{width} DIP session keeps the 40 DIP titlebar and 35 DIP TabView");
                var tabPoint = displayTabs.TransformToVisual(chrome).TransformPoint(new Windows.Foundation.Point(0, 0));
                double topGap = SessionChromeLayout.TitleHeight - SessionChromeLayout.TabViewHeight;
                Check(Math.Abs(tabPoint.Y - topGap) < 1 && Math.Abs(tabPoint.Y + displayTabs.ActualHeight - chrome.ActualHeight) < 1,
                    $"{width} DIP TabView sits flush with the bottom and leaves {topGap} DIP above it");
                double Baseline(TextBlock text) =>
                    text.TransformToVisual(chrome).TransformPoint(new Windows.Foundation.Point(0, text.BaselineOffset)).Y;
                double titleBaseline = Baseline(remoteName);
                double pixel = 1 / chrome.XamlRoot.RasterizationScale;
                var visibleLabels = metricFields.Children.OfType<TextBlock>().Append(controlCenterLabel).Where(label => label.Visibility == Visibility.Visible);
                foreach (var label in visibleLabels)
                    Check(Math.Abs(Baseline(label) - titleBaseline) <= pixel + .01,
                        $"{width} DIP title text baseline matches the device label ({label.Text}: {Baseline(label):F2}, device: {titleBaseline:F2})");
                foreach (var tab in displayTabItems.Values)
                {
                    var origin = tab.Item.TransformToVisual(chrome).TransformPoint(new Windows.Foundation.Point());
                    var headerOrigin = tab.Header.TransformToVisual(chrome).TransformPoint(new Windows.Foundation.Point());
                    Check(tab.Header.ActualHeight >= 14 && Math.Abs(headerOrigin.Y + tab.Header.ActualHeight / 2 - centerY) <= 2,
                        $"{width} DIP native tab text and icons share the titlebar centerline");
                    if (tab.Label.Visibility == Visibility.Visible)
                        Check(Math.Abs(Baseline(tab.Label) - titleBaseline) <= pixel + .01,
                            $"{width} DIP tab text baseline matches the device label ({tab.Label.Text}: {Baseline(tab.Label):F2}, device: {titleBaseline:F2})");
                    Check(Math.Abs(origin.Y - tabPoint.Y) < 1 && Math.Abs(tab.Item.ActualHeight - displayTabs.ActualHeight) < 1,
                        $"{width} DIP native tab fills the 35 DIP TabView without vertical clipping");
                }
                Check(tabPoint.X >= -1 && tabPoint.X + displayTabs.ActualWidth <= right + 1, $"{width} DIP native tab overflow stays inside the available width");
                Check(fpsField.FontSize >= 13 && remoteCode.FontSize >= 13, $"{width} DIP typography uses readable sizes");
                var expectedLayout = SessionChromeLayout.Measure(chrome.ActualWidth, chrome.Padding.Left + chrome.Padding.Right + SessionCaptionWidth,
                    chrome.ColumnSpacing, displays.Displays.Length);
                Check((width == 1120 && expectedLayout.MetricTier == SessionMetricTier.Full ||
                       width is 900 or 720 && expectedLayout.MetricTier == SessionMetricTier.RateAndRtt ||
                       width == 600 && expectedLayout.MetricTier == SessionMetricTier.RttOnly) &&
                      (fpsField.Visibility == Visibility.Visible) == (expectedLayout.MetricTier == SessionMetricTier.Full) &&
                      (rateField.Visibility == Visibility.Visible) == (expectedLayout.MetricTier >= SessionMetricTier.RateAndRtt) &&
                      rttField.Visibility == Visibility.Visible &&
                      Math.Abs(metrics.ActualWidth - expectedLayout.MetricsWidth) <= pixel,
                    $"{width} DIP metrics progressively disclose FPS/bandwidth/latency and always retain latency");
                Check(sessionIdentity!.ActualWidth <= expectedLayout.IdentityWidth + pixel &&
                    right > sessionIdentity.ActualWidth + SessionChromeLayout.DragWidth,
                    $"{width} DIP device name stays within its width cap");
                var beforeStats = metrics.TransformToVisual(chrome).TransformBounds(new Windows.Foundation.Rect(0, 0, metrics.ActualWidth, metrics.ActualHeight));
                double beforeTabWidth = displayTabs.ActualWidth, beforeTabX = tabPoint.X;
                foreach (var sample in new[] { (fps: 1, kbps: 9d, rtt: 1), (fps: 99, kbps: 999d, rtt: 99), (fps: 144, kbps: 10000d, rtt: 1000), (fps: 12345, kbps: 99999999d, rtt: 999999) })
                {
                    MediaStatus(JsonSerializer.SerializeToElement(new { type = "stats", fps = sample.fps, kbps = sample.kbps, rttMs = sample.rtt, stallPct = 0.4, width = 1920, height = 1080, direct }));
                    chrome.UpdateLayout();
                    var afterStats = metrics.TransformToVisual(chrome).TransformBounds(new Windows.Foundation.Rect(0, 0, metrics.ActualWidth, metrics.ActualHeight));
                    var afterTab = displayTabs.TransformToVisual(chrome).TransformPoint(new Windows.Foundation.Point());
                    Check(Math.Abs(afterStats.X - beforeStats.X) < .1 && Math.Abs(afterStats.Width - beforeStats.Width) < .1 && Math.Abs(afterTab.X - beforeTabX) < .1 && Math.Abs(displayTabs.ActualWidth - beforeTabWidth) < .1, $"{width} DIP digit growth does not move or resize metrics/tabs ({sample.fps}fps)");
                    if (Grid.GetRow(displayTabs) == 0) Check(afterTab.X + displayTabs.ActualWidth <= afterStats.X - chrome.ColumnSpacing + 1, $"{width} DIP growing statistics cannot overlap the native tab viewport");
                    double slotLeft = afterStats.Left + metrics.Padding.Left;
                    foreach (var field in metricFields.Children.OfType<TextBlock>().Where(f => f.Visibility == Visibility.Visible))
                    {
                        var origin = field.TransformToVisual(chrome).TransformPoint(new Windows.Foundation.Point());
                        // TextBlock.ActualWidth can report the text width inside its fixed layout slot.
                        Check(Math.Abs(origin.X - slotLeft) <= pixel + .01 && field.ActualWidth <= field.Width + pixel + .01 &&
                            origin.X + field.Width <= afterStats.Right + pixel + .01,
                            $"{width} DIP metric {field.Text} stays inside its fixed slot (x={origin.X:F2}, slot={slotLeft:F2})");
                        slotLeft += field.Width + SessionChromeLayout.MetricGap;
                    }
                }
                Check(BuildConnectionDetailsContent().Children.OfType<TextBlock>().Any(t => t.Text == "性能：" + telemetry.Statistics), $"{width} DIP details preserve the complete statistics when header text is ellipsized");
                await CaptureTreeAsync(sessionCaptionBackground!, Path.ChangeExtension(evidence, $".{width}.png"));
            }
            var many = Enumerable.Range(0, 8).Select(i => new { index = i, name = "Long physical display " + i, width = 1920, height = 1080, primary = i == 0 }).ToArray();
            MediaStatus(JsonSerializer.SerializeToElement(new { type = "displays", current = 1, displays = many }));
            await Task.Delay(300);
            ((FrameworkElement)Content).UpdateLayout();
            displayTabs.InvalidateMeasure(); displayTabs.UpdateLayout();
            await CaptureTreeAsync(sessionCaptionBackground!, Path.ChangeExtension(evidence, ".many.png"));
            await Task.Delay(120); ((FrameworkElement)Content).UpdateLayout();
            Check(displayTabs.TabItems.Count == 8 && displayTabs.ActualWidth < 480, "many displays remain in the native tab collection under constrained width");
            Check(displayTabItems.Values.All(tab => tab.Label.Visibility == Visibility.Collapsed &&
                (tab.Icon.Visibility == Visibility.Visible || tab.Progress.IsActive) &&
                !string.IsNullOrEmpty(Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(tab.Item))),
                "icon-only tabs retain a visible symbol and an accessible display identity");
            var scrollButtons = HeaderElements(displayTabs).OfType<Microsoft.UI.Xaml.Controls.Primitives.RepeatButton>().Where(b => b.Name is "ScrollIncreaseButton" or "ScrollDecreaseButton").ToArray();
            var overflow = scrollButtons.FirstOrDefault(b => b.IsEnabled && b.ActualWidth > 0) ?? scrollButtons.FirstOrDefault();
            await File.WriteAllTextAsync(Path.ChangeExtension(evidence, ".tab-scroll.json"), JsonSerializer.Serialize(HeaderElements(displayTabs).OfType<ScrollViewer>().Select(s => new { s.Name, s.ActualWidth, s.ExtentWidth, s.ViewportWidth, s.HorizontalOffset, mode = s.HorizontalScrollBarVisibility.ToString(), computed = s.ComputedHorizontalScrollBarVisibility.ToString() })));
            var visualBounds = new List<object>();
            foreach (var element in new FrameworkElement?[] { displayTabs, overflow })
                if (element is not null) { var point = element.TransformToVisual(sessionToolbar!).TransformPoint(new Windows.Foundation.Point(0, 0)); visualBounds.Add(new { element.Name, x = point.X, y = point.Y, width = element.ActualWidth, height = element.ActualHeight, requestedWidth = element.Width, desiredWidth = element.DesiredSize.Width, visibility = element.Visibility.ToString() }); }
            await File.WriteAllTextAsync(Path.ChangeExtension(evidence, ".tabs-layout.json"), JsonSerializer.Serialize(visualBounds));
            Check(overflow is { Visibility: Visibility.Visible, IsEnabled: true, ActualWidth: > 0 }, "native TabView scroll button exposes screens that do not fit");
            var overflowPoint = overflow!.TransformToVisual(displayTabs).TransformPoint(new Windows.Foundation.Point(0, 0));
            Check(overflowPoint.X >= -1 && overflowPoint.X + overflow.ActualWidth <= displayTabs.ActualWidth + 1, "native overflow button fits inside the tab strip");
            await CaptureTreeAsync(sessionCaptionBackground!, Path.ChangeExtension(evidence, ".many.png"));
            MediaStatus(JsonSerializer.SerializeToElement(new { type = "displays", current = 1, displays = new[] { many[1] } }));
            await Task.Delay(140);
            var root = (FrameworkElement)Content;
            root.UpdateLayout(); UpdateSessionCaptionRegions();
            Check(displayTabs.TabItems.Count == 1 && displayTabs.Visibility == Visibility.Visible &&
                ReferenceEquals(displayTabs.SelectedItem, displayTabItems[1].Item), "unplugged displays are removed and the remaining tab stays selected");
            var singleTab = displayTabItems[1].Item;
            double singleTabTop = singleTab.TransformToVisual(sessionToolbar).TransformPoint(new Windows.Foundation.Point()).Y;
            Check(Math.Abs(singleTabTop - (SessionChromeLayout.TitleHeight - SessionChromeLayout.TabViewHeight)) < 1 &&
                Math.Abs(singleTab.ActualHeight - SessionChromeLayout.TabViewHeight) < 1,
                "the single-screen tab retains the 5 DIP gap and 35 DIP height");
            double tabRight = displayTabs.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point()).X + displayTabs.ActualWidth;
            double metricsLeft = metrics.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point()).X;
            Check(metricsLeft - tabRight >= SessionChromeLayout.DragWidth - 1 &&
                ProbeOwnCaption(new Windows.Foundation.Point((tabRight + metricsLeft) / 2, 16)) == 2,
                "the single-screen tab leaves usable drag space at 600 DIP");
            await CaptureTreeAsync(sessionCaptionBackground!, Path.ChangeExtension(evidence, ".single.png"));
            Check(actions.Count(a => a.StartsWith("display:", StringComparison.Ordinal)) == 1, "responsive relayout and peer notifications never emit extra screen commands");
            await VerifyCloseEdgeForPreviewAsync(evidence, Check);
            return checks.ToArray();
        }
        finally { RemoteAction -= actions.Add; }
    }
    private static FrameworkElement? FindHeaderElement(DependencyObject parent, string name)
    {
        if (parent is FrameworkElement element && element.Name == name) return element;
        for (int i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); ++i)
            if (FindHeaderElement(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i), name) is { } child) return child;
        return null;
    }
    private static IEnumerable<FrameworkElement> HeaderElements(DependencyObject parent)
    {
        for (int i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); ++i)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement element) yield return element;
            foreach (var descendant in HeaderElements(child)) yield return descendant;
        }
    }
}
