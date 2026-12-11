using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private VideoProgressTrace? progressTrace;
    internal void NoteVideoProgressPacket(ulong route, uint stream, uint sequence, bool queued, bool fenced) =>
        Volatile.Read(ref progressTrace)?.Note(route, stream, sequence, queued, fenced);
    internal void NoteVideoProgressBatch(ulong route, uint stream, uint sequence, uint receivedDelta, uint acceptedDelta, uint fencedDelta) =>
        Volatile.Read(ref progressTrace)?.NoteBatch(route, stream, sequence, receivedDelta, acceptedDelta, fencedDelta);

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
        if (observerError is null && !trace.IsDue(now, waitingOverlayVisible)) return;
        try
        {
            var displayed = videoSurfaces.Displayed;
            var target = videoSurfaces.Target;
            uint? displayedStream = warmStreamsEnabled ? null : 0u;
            if (warmStreamsEnabled)
                foreach (var pair in warmSurfaces)
                    if (ReferenceEquals(displayed, pair.Value)) { displayedStream = pair.Key; break; }
            int visiblePanels = videoHost.Children.OfType<SwapChainPanel>().Count(p =>
                p.IsLoaded && p.Visibility == Visibility.Visible && p.Opacity > 0 && p.ActualWidth > 0 && p.ActualHeight > 0);
            log.RecordVideoProgress(new(1, DateTimeOffset.UtcNow, Environment.ProcessId, trace.Route,
                observerError is null ? "video-progress" : "video-observer-stopped", now - trace.StartedMs,
                ActiveVideoStream, displayedStream, displayFrameFence, warmStreamsEnabled, AppWindow.IsVisible,
                visiblePanels, Describe(displayed), ReferenceEquals(displayed, target) ? null : Describe(target),
                trace.Stream0, trace.Stream1, observerError,
                videoReady, MappingReady, waitingOverlayVisible, nativeViewportVisible,
                nativeOutput is null ? null : nativeOutputState, detachingNativeOutput is not null));
        }
        catch (Exception error) when (error is COMException or ObjectDisposedException)
        {
            // Window teardown can invalidate XAML objects; sampling must not change playback.
        }

        VideoSurfaceProgress Describe(VideoContainer surface)
        {
            PresenterStats? stats = null;
            if (surface.Presenter is { IsClosed: false, IsInvalid: false } handle &&
                NativePresenter.avw_stats(handle, out var value)) stats = value;
            var p = surface.Panel;
            return new(surface.DiagnosticId, surface.Epoch, surface.SwapChainAttached, surface.BoundDeviceGeneration,
                stats?.DeviceGeneration, ReferenceEquals(p.Parent, videoHost), p.IsLoaded, p.Visibility == Visibility.Visible,
                p.Opacity, p.ActualWidth, p.ActualHeight, stats?.StreamEpoch, stats?.PresentedEpoch,
                stats?.Frames, stats?.Presents, stats?.RecoveryState, stats?.Error,
                stats?.GeometrySubmitted, stats?.GeometryApplied, stats?.GeometryProcessed, stats?.WorkerWakeups);
        }
    }
}
