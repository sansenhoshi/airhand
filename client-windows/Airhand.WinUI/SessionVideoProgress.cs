using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private VideoProgressTrace? progressTrace;
    internal void NoteVideoProgressPacket(ulong route, uint stream, uint sequence, bool queued, bool fenced) =>
        Volatile.Read(ref progressTrace)?.Note(route, stream, sequence, queued, fenced);
    internal void NoteVideoProgressBatch(ulong route, uint stream, uint sequence, uint receivedDelta, uint acceptedDelta, uint acceptedSequence, uint fencedDelta) =>
        Volatile.Read(ref progressTrace)?.NoteBatch(route, stream, sequence, receivedDelta, acceptedDelta, acceptedSequence, fencedDelta);

    internal void StartVideoProgress(ulong route) => Volatile.Write(ref progressTrace,
        DisplaySwitchLog.Current is { Enabled: true } && remote && route != 0 ? new VideoProgressTrace(route, VideoMilliseconds) : null);
    private void StopVideoProgress() => Volatile.Write(ref progressTrace, null);

    private void ObserveVideoProgress(int? observerError = null)
    {
        var trace = Volatile.Read(ref progressTrace);
        if (trace is null || closed || SessionId == 0 || trace.Route != (ulong)Interlocked.Read(ref inputRoute) ||
            DisplaySwitchLog.Current is not { Enabled: true } log) return;
        long now = VideoMilliseconds;
        bool waitingOverlayVisible = streamOverlay.Visibility == Visibility.Visible;
        try
        {
            var displayed = videoSurfaces.Displayed;
            var target = videoSurfaces.Target;
            uint selectedStream = ActiveVideoStream;
            var stream0 = trace.Stream0;
            var stream1 = trace.Stream1;
            bool windowVisible = AppWindow.IsVisible;
            VideoContainer? active = warmStreamsEnabled ? warmSurfaces.GetValueOrDefault(selectedStream) : target;
            PresenterStats? activeStats = active is null ? null : ReadStats(active);
            string? stalled = null;
            if (windowVisible && !displayFrameFence && active is not null && activeStats is { } stats && stats.StreamEpoch == active.Epoch)
            {
                ulong accepted = (ulong)(selectedStream == 0 ? stream0.Accepted : stream1.Accepted);
                stalled = trace.ObservePipeline(now, selectedStream, active.DiagnosticId, active.Epoch, stats.DeviceGeneration,
                    accepted, stats.Frames, stats.Presents);
            }
            else trace.ResetPipeline();

            bool rejected = trace.RejectionsDue(now, stream0.Rejected + stream1.Rejected);
            bool periodic = trace.IsDue(now, waitingOverlayVisible);
            if (observerError is null && !periodic && !rejected && stalled is null) return;
            string phase = observerError is not null ? "video-observer-stopped" : stalled ??
                (rejected ? "video-packet-rejected" : "video-progress");
            uint? displayedStream = warmStreamsEnabled ? null : 0u;
            if (warmStreamsEnabled)
                foreach (var pair in warmSurfaces)
                    if (ReferenceEquals(displayed, pair.Value)) { displayedStream = pair.Key; break; }
            int visiblePanels = videoHost.Children.OfType<SwapChainPanel>().Count(p =>
                p.IsLoaded && p.Visibility == Visibility.Visible && p.Opacity > 0 && p.ActualWidth > 0 && p.ActualHeight > 0);
            log.RecordVideoProgress(new(1, DateTimeOffset.UtcNow, Environment.ProcessId, trace.Route,
                phase, now - trace.StartedMs,
                selectedStream, displayedStream, displayFrameFence, warmStreamsEnabled, windowVisible,
                visiblePanels, Describe(displayed), ReferenceEquals(displayed, target) ? null : Describe(target),
                stream0, stream1, observerError,
                videoReady, MappingReady, waitingOverlayVisible, nativeViewportVisible,
                nativeOutput is null ? null : nativeOutputState, detachingNativeOutput is not null, rejected));

            VideoSurfaceProgress Describe(VideoContainer surface)
            {
                var stats = ReferenceEquals(active, surface) ? activeStats : ReadStats(surface);
                var p = surface.Panel;
                return new(surface.DiagnosticId, surface.Epoch, surface.SwapChainAttached, surface.BoundDeviceGeneration,
                    stats?.DeviceGeneration, ReferenceEquals(p.Parent, videoHost), p.IsLoaded, p.Visibility == Visibility.Visible,
                    p.Opacity, p.ActualWidth, p.ActualHeight, stats?.StreamEpoch, stats?.PresentedEpoch,
                    stats?.Frames, stats?.Presents, stats?.RecoveryState, stats?.Error,
                    stats?.GeometrySubmitted, stats?.GeometryApplied, stats?.GeometryProcessed, stats?.WorkerWakeups);
            }
        }
        catch (Exception error) when (error is COMException or ObjectDisposedException)
        {
            // Window teardown can invalidate XAML objects; sampling must not change playback.
        }

        static PresenterStats? ReadStats(VideoContainer surface) =>
            surface.Presenter is { IsClosed: false, IsInvalid: false } handle &&
            NativePresenter.avw_stats(handle, out var stats) ? stats : null;
    }
}
