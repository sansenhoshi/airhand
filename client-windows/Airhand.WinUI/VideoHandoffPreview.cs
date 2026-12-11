using Microsoft.UI.Xaml;
using System.Text.Json;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    internal async Task<string[]> VerifyVideoHandoffForPreviewAsync(string fixture, string evidence)
    {
        if (!AutomationLease.Active || captureInput || !Environment.GetCommandLineArgs().Contains("--ui-offscreen"))
            throw new InvalidOperationException("Guarded, input-disabled, offscreen fixture required");
        var checks = new List<string>(); var commands = new List<string>();
        void Check(bool valid, string message) { if (!valid) throw new InvalidOperationException(message); checks.Add(message); }
        async Task WaitAsync(Func<bool> ready)
        {
            for (int i = 0; i < 250; ++i) { if (ready()) return; inputStop.Token.ThrowIfCancellationRequested(); await Task.Delay(20); }
            throw new TimeoutException("Video container fixture did not reach its next milestone");
        }
        byte[] bytes = await File.ReadAllBytesAsync(fixture);
        Check(bytes.Length is > 0 and <= 64 * 1024 * 1024, "fixture size is bounded");
        uint codec = fixture.EndsWith(".hevc", StringComparison.OrdinalIgnoreCase) ? 1u : 0u;
        var starts = new List<int>();
        for (int i = 0; i + 5 < bytes.Length; ++i)
        {
            int prefix = bytes[i] == 0 && bytes[i + 1] == 0 && bytes[i + 2] == 0 && bytes[i + 3] == 1 ? 4 : bytes[i] == 0 && bytes[i + 1] == 0 && bytes[i + 2] == 1 ? 3 : 0;
            if (prefix == 0) continue;
            int nal = codec == 0 ? bytes[i + prefix] & 31 : (bytes[i + prefix] >> 1) & 63;
            if (nal == (codec == 0 ? 9 : 35)) starts.Add(i);
            i += prefix;
        }
        Check(starts.Count >= 10, "fixture contains explicit compressed access units"); starts[0] = 0;
        async Task FeedAsync(int count)
        {
            ulong before = Stats.Frames;
            for (int i = 0; i < count; ++i)
            {
                Check(PushEncoded(bytes[starts[i]..starts[i + 1]], codec, 2560, 1440, i == 0, (ulong)i * 16667), "native compressed access unit accepted");
                ulong expected = before + (ulong)i + 1;
                await WaitAsync(() => Stats.Frames >= expected);
            }
        }
        object[] monitors = [new { index = 0, name = "Fixture A", width = 2560, height = 1440, primary = true }, new { index = 1, name = "Fixture B", width = 2560, height = 1440, primary = false }];
        async Task VerifyReconnectAsync()
        {
            var reconnectSurface = videoSurfaces.Displayed;
            var oldPresenter = reconnectSurface.Presenter!;
            var oldEpoch = streamEpoch;
            var binds = new List<(ulong Route, uint Stream, nint Handle, ulong Epoch)>();
            var priorBind = BindCorePresenter;
            BindCorePresenter = (route, stream, handle, epoch) => binds.Add((route, stream, handle, epoch));
            try
            {
                SyncCorePresenters();
                reconnectSurface.RebuildAttempts = 6;
                reconnectSurface.NextRebuildAt = VideoMilliseconds + 10_000;
                reconnectSurface.BindSwapChain(0);
                oldPresenter.Dispose();
                SubmitGeometry(reconnectSurface);
                NoteConnectionLost();
                SessionId = 0;
                await surfaceCreation.WaitAsync();
                Task reconnect;
                try
                {
                    reconnect = PrepareConnectionVideoAsync(2);
                    Check(!reconnect.IsCompleted && !PushEncoded(bytes[starts[0]..starts[1]], codec, 2560, 1440, true, 0, 1),
                        "the old route is fenced while the replacement presenter is still being created");
                    ReceiveDirectVideoMeta(0, codec, 1, 1, true, true, oldEpoch, 1, 0, 0, 0);
                    Check(Volatile.Read(ref source).Width != 1, "metadata arriving from the old route during recovery cannot change the viewport");
                }
                finally { surfaceCreation.Release(); }
                await reconnect;
                Check(ReferenceEquals(videoSurfaces.Displayed, reconnectSurface) &&
                    reconnectSurface.Presenter is { IsClosed: false } && !ReferenceEquals(reconnectSurface.Presenter, oldPresenter) &&
                    reconnectSurface.RebuildAttempts == 0 && reconnectSurface.NextRebuildAt == 0,
                    "reconnect replaces an unavailable decoder on the existing surface and resets its exhausted recovery budget");
                Check(streamEpoch > oldEpoch && binds.Exists(b => b is (1, 0, 0, 0)) &&
                    binds.Exists(b => b.Route == 2 && b.Stream == 0 && b.Handle != 0 && b.Epoch == streamEpoch),
                    "reconnect detaches the old route and binds the new route to the replacement presenter before connecting");
                var firstFrame = bytes[starts[0]..starts[1]];
                Check(!PushEncoded(firstFrame, codec, 2560, 1440, true, 0, 1),
                    "an encoded frame from the previous route cannot enter the new session");
                ReceiveDirectVideoMeta(0, codec, 2560, 1440, true, true, oldEpoch, 2, 0, 0, 0);
                Check(Volatile.Read(ref source).Width == 0 && !StreamOperable, "old presenter metadata cannot publish geometry for the new route");
                SetConnected(2, 2, "重连验证");
                MediaStatus(JsonSerializer.SerializeToElement(new { type = "displays", current = 1, displays = monitors }));
                await FeedAsync(2);
                await WaitAsync(() => StreamOperable && Stats.PresentedEpoch == streamEpoch);
                Check(Stats.Presents > 0 && SessionId == 2, "the new route presents decoded video on the reconnected window");
            }
            finally { BindCorePresenter = priorBind; }
        }
        RemoteAction += commands.Add;
        async Task VerifyRetainedResizeAsync()
        {
            var initial = AppWindow.Size;
            var initialStats = Stats;
            var surface = videoSurfaces.Displayed;
            bool showedWaiting = false;
            var observer = streamOverlay.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
                showedWaiting |= streamOverlay.Visibility == Visibility.Visible);
            try
            {
                for (int i = 1; i <= 4; i++)
                {
                    AppWindow.Resize(new Windows.Graphics.SizeInt32(initial.Width + i * 8, initial.Height + i * 6));
                    await Task.Delay(30);
                    RefreshStreamOverlay();
                    Check(StreamOperable, "resizing a visible video disabled its mapped stream");
                }
                AppWindow.Resize(initial);
                await WaitAsync(() => Stats.GeometryApplied > initialStats.GeometryApplied &&
                    Stats.GeometryApplied == Stats.GeometrySubmitted && Stats.Presents > initialStats.Presents);
                Check(!showedWaiting && ReferenceEquals(videoSurfaces.Displayed, surface) && Stats.Frames == initialStats.Frames,
                    "resizing a retained frame showed the waiting overlay or replaced the displayed stream");
            }
            finally { streamOverlay.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, observer); }
        }
        try
        {
            Check(streamOverlay.Visibility == Visibility.Visible && streamMessage.Text.Contains("等待画面") && !StreamOperable, "connected transport without a presented frame shows a persistent waiting state and cannot accept input");
            BeginStream(1);
            await FeedAsync(8); await WaitAsync(() => StreamOperable && firstVisibleMs.HasValue);
            Check(streamOverlay.Visibility == Visibility.Collapsed && firstVisibleMs >= 0, "the first visible frame and valid input mapping clear the waiting state");
            if (Environment.GetCommandLineArgs().Contains("--reconnect-only"))
            {
                await VerifyReconnectAsync();
                return checks.ToArray();
            }
            await VerifyRetainedResizeAsync();
            var old = videoSurfaces.Displayed; var oldHandle = old.Presenter!;
            Check(videoHost.Children.Count == 1 && old.Panel.Opacity == 1, "old video container starts visible");
            SelectDisplay(1); await displayPreparationTask;
            Check(videoSurfaces.HasCandidate && videoHost.Children.Count == 2 && ReferenceEquals(videoSurfaces.Displayed, old), "preparing the new screen retains exactly the old displayed container");
            Check(!ReferenceEquals(panel, old.Panel) && !ReferenceEquals(presenter, oldHandle) && panel.Opacity == 0, "new screen has its own SwapChainPanel and native MF/D3D11 handle");
            Check(commands.Count(c => c == "display:1") == 1, "one screen command uses the existing session");
            MediaStatus(JsonSerializer.SerializeToElement(new { type = "displays", current = 1, displays = monitors }));
            Check(!displayFrameFence && !videoReady && videoSurfaces.HasCandidate && old.Panel.Opacity == 1, "remote confirmation alone does not replace the old picture or enable input readiness");
            Check(NativePresenter.avw_stats(oldHandle, out var frozen) && frozen.Frames == 8, "old container still owns its retained frame while the new container is empty");
            await CaptureTreeAsync(sessionToolbar!, Path.ChangeExtension(evidence, ".waiting.png"));
            await FeedAsync(8); await WaitAsync(() => !videoSurfaces.HasCandidate);
            Check(panel.Opacity == 1 && videoHost.Children.Count == 1 && old.Presenter is null, "new first frame promotes the new panel and detaches the old one");
            await surfaceRetirement;
            Check(Stats.Frames >= 8 && presenter is { IsClosed: false, IsInvalid: false } && SessionId == 1, "retiring the old native handle preserves new video and session ownership");
            await CaptureTreeAsync(sessionToolbar!, Path.ChangeExtension(evidence, ".presented.png"));
            await surfaceCreation.WaitAsync();
            try { SelectDisplay(0); SelectDisplay(1); }
            finally { surfaceCreation.Release(); }
            await displayPreparationTask;
            Check(commands.Count(c => c.StartsWith("display:", StringComparison.Ordinal)) == 1, "rapid superseded selections do not send an obsolete display command");
            Check(videoSurfaces.HasCandidate && videoHost.Children.Count == 2 && !displayFrameFence, "returning to the confirmed remote display requests a new local keyframe without waiting for a duplicate display ACK");
            await FeedAsync(8); await WaitAsync(() => !videoSurfaces.HasCandidate); await surfaceRetirement;
            Check(videoHost.Children.Count == 1 && presenter is { IsClosed: false } && SessionId == 1, "rapid return completes with one live displayed container and no duplicate session");
            var views = new List<DisplayStreamRequest[]>();
            void ViewChanged(DisplayStreamRequest[] view) => views.Add(view);
            RemoteViewRequested += ViewChanged;
            try
            {
                warmPeerMaxStreams = 2; warmDisabledForSession = false;
                MediaStatus(JsonSerializer.SerializeToElement(new { type = "hello", codecs = new[] { "h264", "h265" }, maxStreams = 2, current = 1, shown = new[] { 1 }, displays = monitors }));
                await warmPreparation;
                Check(warmStreamsEnabled && warmSurfaces.Count == 2 && videoHost.Children.Count == 2, "low-preview mode creates exactly two session-owned video containers");
                DisplayStreamRequest[] primaryView = [new(1, 0), new(0, DisplayWarmPlan.PreviewShortEdge, DisplayWarmPlan.PreviewMaxFps)];
                DisplayStreamRequest[] backgroundView = [new(1, DisplayWarmPlan.PreviewShortEdge, DisplayWarmPlan.PreviewMaxFps), new(0, 0)];
                Check(views.Count == 1 && views[0].SequenceEqual(primaryView), "initial view preserves the current display as stream zero and bounds the other stream");
                MediaStatus(JsonSerializer.SerializeToElement(new { type = "displays", current = 1, shown = new[] { 1, 0 }, displays = monitors }));
                Check(AcceptsVideoStream(1) && warmPlan.Confirmed, "peer-confirmed background stream is accepted instead of discarded");
                var primary = warmSurfaces[0]; var background = warmSurfaces[1];
                var primaryHandle = primary.Presenter!; var backgroundHandle = background.Presenter!;
                SelectDisplay(0);
                Check(views[^1].SequenceEqual(backgroundView) && ActiveVideoStream == 0 && !StreamOperable &&
                    ReferenceEquals(videoSurfaces.Displayed, primary), "a cold warm target gets foreground settings while its first frame and input mapping are pending");
                SelectDisplay(1);
                Check(views[^1].SequenceEqual(primaryView) && ActiveVideoStream == 0 && StreamOperable &&
                    ReferenceEquals(videoSurfaces.Displayed, primary), "rapid return during an empty warm target restores the visible stream without waiting for that target");
                for (int i = 0; i < 8; ++i)
                {
                    Check(ReceiveVideoPacket(1, bytes[starts[i]..starts[i + 1]], codec, 2560, 1440, i == 0, (ulong)i * 16667, 1, starts[i + 1] - starts[i] + 24), "background compressed frame routes to its own native container");
                    ulong expected = (ulong)i + 1;
                    await WaitAsync(() => NativePresenter.avw_stats(backgroundHandle, out var value) && value.Frames >= expected);
                }
                await WaitAsync(() => WarmReady(1, out var value) && value.Frames >= 8);
                int oldDisplayCommands = commands.Count(c => c.StartsWith("display:", StringComparison.Ordinal));
                SelectDisplay(0);
                Check(ActiveVideoStream == 1 && displays.Current == 0 && ReferenceEquals(videoSurfaces.Displayed, background), "cached display selection changes both visible container and absolute input stream");
                Check(ReferenceEquals(background.Presenter, backgroundHandle) && ReferenceEquals(primary.Presenter, primaryHandle) && videoHost.Children.Count == 2, "cached switch does not create or destroy either native container");
                Check(displaySwitchMeasurement is { Complete: true, FirstPresentObservedMs: >= 0 and <= 100 }, "ready-cache local promotion completes within the fixture's 100ms submission budget");
                await VerifyRetainedResizeAsync();
                Check(views[^1].SequenceEqual(backgroundView), "quality promotion swaps the size and frame rate limits while retaining display identities");
                MediaStatus(JsonSerializer.SerializeToElement(new { type = "displays", current = 1, shown = new[] { 1, 0 }, displays = monitors }));
                Check(displays.Current == 0 && ActiveVideoStream == 1, "peer stream-zero metadata does not overwrite the locally selected second stream");
                Check(ReceiveVideoPacket(0, bytes[starts[8]..starts[9]], codec, 2560, 1440, false, 8 * 16667, 1, starts[9] - starts[8] + 24), "inactive stream continues decoding after tab selection");
                await WaitAsync(() => NativePresenter.avw_stats(primaryHandle!, out var value) && value.Frames >= 9);
                Check(Volatile.Read(ref source).Epoch == background.Epoch, "background frames did not overwrite active input geometry");
                SelectDisplay(1);
                Check(ActiveVideoStream == 0 && ReferenceEquals(videoSurfaces.Displayed, primary) && displaySwitchMeasurement is { Complete: true, FirstPresentObservedMs: <= 100 }, "return to the other cached screen is a local promotion with matching input routing");
                Check(commands.Count(c => c.StartsWith("display:", StringComparison.Ordinal)) == oldDisplayCommands && SessionId == 1, "cached switches do not send select-display commands or create additional sessions");
                await CaptureTreeAsync(sessionToolbar!, Path.ChangeExtension(evidence, ".prewarm.png"));
                MediaStatus(JsonSerializer.SerializeToElement(new { type = "displays", current = 1, shown = new[] { 1 }, displays = monitors }));
                await surfaceRetirement;
                Check(!warmStreamsEnabled && warmSurfaces.IsEmpty && videoHost.Children.Count == 1 && !AcceptsVideoStream(1), "contracted peer mapping releases the background decoder and returns to a single stream");
                Check(ActiveVideoStream == 0 && views[^1].SequenceEqual(new[] { new DisplayStreamRequest(1, 0) }), "single-stream fallback resets input ordinal and requests only the confirmed peer primary");
                await FeedAsync(8); await WaitAsync(() => Stats.PresentedEpoch == streamEpoch);
                Check(SessionId == 1 && presenter is { IsClosed: false }, "fallback continues decoding in the existing session after background retirement");
                SetVideoView(false, 1);
                await WaitAsync(() => viewportScroll.ScrollableWidth > 0 && Stats.GeometryApplied == Stats.GeometrySubmitted);
                Check(Math.Abs(viewportLayer.ActualWidth * Ui.WindowScale(this) - 2560) < 2, "original-size viewport maps one source pixel to one local device pixel");
                ulong beforeZoomFrames = Stats.Frames;
                SetVideoView(false, 2); await Task.Delay(100);
                await WaitAsync(() => Stats.GeometryApplied == Stats.GeometrySubmitted);
                Check(viewportLayout.Zoom == 2 && viewportScroll.ExtentWidth >= viewportLayout.BaseWidth * 2 - 2 && Stats.Width <= 2562, "local zoom grows the native scroll extent without allocating a doubled GPU backbuffer");
                viewportScroll.ChangeView(200, 150, null, true); await Task.Delay(100);
                var shifted = inputLayer.TransformToVisual(viewportScroll).TransformPoint(new Windows.Foundation.Point());
                Check(viewportScroll.HorizontalOffset > 190 && viewportScroll.VerticalOffset > 140 && shifted.X < -100 && shifted.Y < -100, "native scroll bars move image and pointer coordinate space together");
                SetVideoView(true); await Task.Delay(100);
                Check(viewportFit && Math.Abs(viewportLayer.ActualWidth - viewportScroll.ViewportWidth) < 2 && Stats.Frames == beforeZoomFrames, "fit restoration reuses retained decoded video without another remote frame");
                var requests = new List<JsonElement>(); var previousRequest = RequestCore;
                RequestCore = (_, payload) => { requests.Add(JsonSerializer.SerializeToElement(payload)); return Task.FromResult(JsonSerializer.SerializeToElement(new { accepted = true })); };
                try
                {
                    await SendComboAsync(["ControlLeft", "ShiftLeft", "Escape"]);
                    Check(requests.Single().GetProperty("command").GetProperty("events").GetArrayLength() == 8, "tool shortcut uses the existing command protocol with balanced key releases");
                    await SetClipboardSyncAsync(false); Check(!ClipboardEnabled && requests.Last().GetProperty("command").GetProperty("cmd").GetString() == "clipboardSync", "clipboard menu submits the per-session backend toggle");
                    await SetClipboardSyncAsync(true);
                    Check(ClipboardEnabled && !inputLayer.AllowDrop, "read-only validation never enables physical drop while testing menu state");
                    MediaStatus(JsonSerializer.SerializeToElement(new { type = "privacy", state = "off" }));
                    await SetPrivacyAsync(true);
                    Check(PrivacyWanted && privacyStatus is { Active: false } && requests.Last().GetProperty("command").GetProperty("cmd").GetString() == "privacy", "privacy submission preserves confirmed peer state and sets reconnect intent only");
                    MediaStatus(JsonSerializer.SerializeToElement(new { type = "privacy", state = "on" }));
                    Check(privacyStatus is { Active: true } && peerFeedbackItems.ContainsKey("privacy"), "confirmed privacy is visible in the persistent peer feedback");
                    await SetPrivacyAsync(false);
                    Check(!PrivacyWanted && privacyStatus is { Active: true }, "a queued privacy-off request was falsely shown as already restored");
                    MediaStatus(JsonSerializer.SerializeToElement(new { type = "privacy", state = "off" }));
                    Check(!peerFeedbackItems.ContainsKey("privacy"), "confirmed privacy restoration did not clear its own feedback");
                    MediaStatus(JsonSerializer.SerializeToElement(new { type = "privacy", state = "unavailable" }));
                    int beforeUnsupported = requests.Count; await SetPrivacyAsync(true);
                    Check(requests.Count == beforeUnsupported && privacyStatus is { Usable: false }, "unsupported privacy submitted a remote command");
                    MediaStatus(JsonSerializer.SerializeToElement(new { type = "privacy", state = "on" }));
                    ResetPrivacyMetadata();
                    Check(PrivacyWanted && privacyStatus is null, "reconnect lost privacy intent or reused old peer capability");
                    var deferred = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                    RequestCore = (_, _) => deferred.Task;
                    Task pending = SetClipboardSyncAsync(false); SessionId = 2;
                    deferred.SetResult(JsonSerializer.SerializeToElement(new { accepted = true })); await pending;
                    Check(ClipboardEnabled, "late acknowledgment from an old session changed the new clipboard state");
                    SessionId = 1; privacyWanted = false;
                }
                finally { RequestCore = previousRequest; }
            }
            finally { RemoteViewRequested -= ViewChanged; }
            await WaitAsync(() => StreamOperable && lastVisibleDisplay == 1);
            SelectDisplay(0); await displayPreparationTask;
            // No confirmation is provided: exercise the production timeout and old-frame retention.
            await Task.Delay(8300, inputStop.Token);
            Check(failedDisplay == 0 && streamOverlay.Visibility == Visibility.Visible && !StreamOperable &&
                retryDisplay?.Visibility == Visibility.Visible && returnDisplay?.Visibility == Visibility.Visible, "missing switch ACK leaves actionable status and input paused after the timeout");
            MediaStatus(JsonSerializer.SerializeToElement(new { type = "displays", current = 0, displays = monitors }));
            Check(failedDisplay == 0 && lastVisibleDisplay == 1 && !AcceptsVideoStream(0) && !StreamOperable,
                "a late ACK cannot enable input on the retained old display");
            SelectDisplay(lastVisibleDisplay!.Value); await displayPreparationTask;
            Check(!StreamOperable && commands.Last(c => c.StartsWith("display:")) == "display:1", "return to the retained screen explicitly reconfirms which source is active");
            MediaStatus(JsonSerializer.SerializeToElement(new { type = "displays", current = 1, displays = monitors }));
            Check(!StreamOperable, "a new ACK alone cannot release the stale-coordinate fence");
            await FeedAsync(8); await WaitAsync(() => StreamOperable && displaySwitchMeasurement is { OperableMs: >= 0 });
            Check(failedDisplay is null && streamOverlay.Visibility == Visibility.Collapsed, "the returned screen becomes operable only after a fresh visible frame and mapping");
            await VerifyReconnectAsync();

            return checks.ToArray();
        }
        finally { RemoteAction -= commands.Add; }
    }
}
