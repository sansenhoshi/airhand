using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.InteropServices;
using WinRT;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private sealed class VideoContainer
    {
        private static long nextId;
        internal readonly long DiagnosticId = Interlocked.Increment(ref nextId);
        internal readonly SwapChainPanel Panel = new() { IsHitTestVisible = false };
        internal bool? SwapChainAttached { get; private set; } = false;
        internal void BindSwapChain(nint chain)
        {
            // What SetSwapChain actually accepted; not a claim about DWM scanout.
            SwapChainAttached = null;
            Panel.As<ISwapChainPanelNative>().SetSwapChain(chain);
            SwapChainAttached = chain != 0;
        }
        internal PresenterHandle? Presenter;
        internal ulong BoundDeviceGeneration, RecoveryFrame, Epoch = 1;
        internal long SwitchId;
        internal long Packets, Bytes, LastBytes, TrafficAt, QualityLoggedFor, LastRecoveryRequest;
        internal ulong DecodedFrames, LastDecodedFrames;
        internal int LastVideoError, RebuildAttempts;
        internal long NextRebuildAt;
        internal Task RebuildTask = Task.CompletedTask;
        internal uint ObservedShortEdge;
        internal double Fps, Kbps;
        internal bool WarmReadyLogged;
        internal SourceGeometry Geometry = new(0, 0, 1);
    }
    private readonly Grid videoHost = new();
    private readonly VideoHandoffState<VideoContainer> videoSurfaces = new(new());
    private readonly SemaphoreSlim surfaceCreation = new(1, 1);
    private readonly HashSet<Task> surfacePreparations = [];
    private Task surfaceRetirement = Task.CompletedTask;
    private Task displayPreparationTask = Task.CompletedTask;
    private CancellationTokenSource? displayPreparationCancel;
    private readonly DisplayRequestFence displayCommands = new();
    private bool initialSurfaceCreating = true;
    private SwapChainPanel panel => videoSurfaces.Target.Panel;
    private PresenterHandle? presenter { get => videoSurfaces.Target.Presenter; set => videoSurfaces.Target.Presenter = value; }
    private ulong boundDeviceGeneration { get => videoSurfaces.Target.BoundDeviceGeneration; set => videoSurfaces.Target.BoundDeviceGeneration = value; }
    private ulong recoveryFrame { get => videoSurfaces.Target.RecoveryFrame; set => videoSurfaces.Target.RecoveryFrame = value; }

    private void ObserveSurfaceGeometry(VideoContainer surface)
    {
        surface.Panel.SizeChanged += (_, _) => SubmitGeometry(surface);
        surface.Panel.CompositionScaleChanged += (_, _) =>
        {
            SubmitGeometry(surface);
            if (!remote) return;
            if (ReferenceEquals(surface, videoSurfaces.Target) || ReferenceEquals(surface, videoSurfaces.Displayed))
            {
                ApplyVideoViewport();
                UpdateCursorVisual();
                LayoutSessionChrome();
            }
        };
    }
    private void SubmitGeometry(VideoContainer surface)
    {
        if (closed || surface.Presenter is not { IsClosed: false, IsInvalid: false } owned) return;
        var viewport = surface.Panel.ActualWidth > 0 && surface.Panel.ActualHeight > 0 ? surface.Panel : videoSurfaces.Displayed.Panel;
        if (viewport.ActualWidth <= 0 || viewport.ActualHeight <= 0) return;
        // Magnification is a composition transform, not a request for a 4x GPU
        // backbuffer. Keep rendering at base device DPI while XAML zooms it.
        double scale = Ui.WindowScale(this);
        NativePresenter.avw_resize(owned,
            (uint)Math.Clamp(Math.Ceiling(viewport.ActualWidth * scale), 1, 16384),
            (uint)Math.Clamp(Math.Ceiling(viewport.ActualHeight * scale), 1, 16384), (float)scale, (float)scale);
    }
    private void DetachSurface(VideoContainer surface)
    {
        try { surface.BindSwapChain(0); }
        catch (COMException error) { Volatile.Read(ref displaySwitchMeasurement)?.Emit("container-detach-failed", new(HResult: error.HResult)); }
        finally { videoHost.Children.Remove(surface.Panel); }
    }
    private void RetireSurface(VideoContainer surface, DisplaySwitchMeasurement? timing)
    {
        var owned = surface.Presenter; surface.Presenter = null;
        SyncCorePresenters();
        if (owned is null) return;
        var previous = surfaceRetirement;
        surfaceRetirement = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            try { owned.Dispose(); timing?.Emit("old-container-released"); }
            catch (Exception error) { timing?.Emit("old-container-release-failed", new(HResult: error.HResult)); }
        });
    }
    private void AbortSurfaceCandidate()
    {
        if (videoSurfaces.Abort() is not { } candidate) return;
        DetachSurface(candidate); RetireSurface(candidate, Volatile.Read(ref displaySwitchMeasurement));
        Volatile.Write(ref streamEpoch, videoSurfaces.Target.Epoch);
        Volatile.Write(ref source, videoSurfaces.Target.Geometry);
        videoReady = false;
        SyncCorePresenters();
    }
    private void CommitSurfaceIfReady(VideoContainer candidate)
    {
        if (videoSurfaces.Commit(candidate) is not { } old) return;
        HideNativeViewport();
        if (candidate.Presenter is { IsClosed: false, IsInvalid: false } promotedHandle)
            NativePresenter.avw_set_visible(promotedHandle, true);
        candidate.Panel.Opacity = 1;
        if (warmStreamsEnabled)
        {
            old.Panel.Opacity = 0;
            if (old.Presenter is { IsClosed: false, IsInvalid: false } demotedHandle)
                NativePresenter.avw_set_visible(demotedHandle, false);
            Volatile.Read(ref displaySwitchMeasurement)?.Emit("warm-container-promoted", new(Stream: ActiveVideoStream));
            return;
        }
        DetachSurface(old);
        var timing = Volatile.Read(ref displaySwitchMeasurement);
        timing?.Emit("container-promoted"); RetireSurface(old, timing);
        RefreshDisplayChrome();
    }
    private async Task PrepareSurfaceAsync(int request, DisplaySwitchMeasurement timing, CancellationToken token)
    {
        await surfaceCreation.WaitAsync(token);
        PresenterHandle? created = null;
        try
        {
            // No third live surface during rapid switching or slow old teardown.
            await surfaceRetirement.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            timing.Emit("container-create-started");
            created = await Task.Run(() =>
            {
                if (NativePresenter.avw_version() != 3) throw new InvalidOperationException("Presenter ABI mismatch");
                var handle = NativePresenter.avw_create();
                if (handle.IsInvalid) { handle.Dispose(); throw new InvalidOperationException("MF/D3D11 container initialization failed"); }
                return handle;
            });
            timing.Emit("container-created");
            token.ThrowIfCancellationRequested();
            if (closed || request != displayRequestVersion) throw new OperationCanceledException(token);
            var candidate = new VideoContainer { Presenter = created, SwitchId = timing.SwitchId };
            candidate.Epoch = (ulong)Interlocked.Increment(ref presentationGeneration);
            if (NativePresenter.avw_begin_stream(created, candidate.Epoch) == 0) throw new InvalidOperationException("New container refused its presentation generation");
            nint swap = NativePresenter.avw_swap_chain(created);
            if (swap == 0) throw new InvalidOperationException("New container has no composition swap chain");
            try { candidate.BindSwapChain(swap); }
            finally { Marshal.Release(swap); }
            if (NativePresenter.avw_stats(created, out var stats)) candidate.BoundDeviceGeneration = stats.DeviceGeneration;
            candidate.Panel.Opacity = 0;
            ObserveSurfaceGeometry(candidate);
            videoHost.Children.Add(candidate.Panel);
            videoSurfaces.Prepare(candidate);
            created = null;
            Volatile.Write(ref streamEpoch, candidate.Epoch);
            Volatile.Write(ref source, new SourceGeometry(0, 0, candidate.Epoch));
            videoReady = false;
            SubmitGeometry(candidate);
            statsTimer.Start();
            timing.Emit("container-attached", new(StreamEpoch: candidate.Epoch));
        }
        finally
        {
            if (created is not null) await Task.Run(created.Dispose);
            surfaceCreation.Release();
        }
    }
    private void TrackSurfacePreparation(Task operation, bool displayRequest = true)
    {
        if (displayRequest) displayPreparationTask = operation;
        surfacePreparations.Add(operation);
        _ = RemoveWhenDoneAsync();
        async Task RemoveWhenDoneAsync() { try { await operation; } finally { surfacePreparations.Remove(operation); } }
    }

    private void ActivatePreparedDisplay(DisplaySwitchMeasurement timing)
    {
        BeginStream((ulong)Interlocked.Read(ref inputRoute));
        timing.Emit("decoder-reset-submitted", new(StreamEpoch: Volatile.Read(ref streamEpoch)));
        RemoteAction?.Invoke("keyframe"); timing.Emit("initial-keyframe-requested");
        displayFrameFence = false;
        SyncCorePresenters();
        allowInput = captureInput && SessionId != 0 && displays.Current.HasValue;
        RefreshDisplayChrome();
    }

    private void ScheduleSurfaceRebuild(VideoContainer surface, uint stream, int hResult)
    {
        if (closed || !remote || SessionId == 0 || !surface.RebuildTask.IsCompleted || VideoMilliseconds < surface.NextRebuildAt) return;
        if (surface.RebuildAttempts >= 6)
        {
            surface.NextRebuildAt = VideoMilliseconds + 10_000;
            if ((!warmStreamsEnabled || stream == ActiveVideoStream) && SessionId != 0)
            {
                ShowLocalNotice(L.Text("视频解码持续异常，正在自动重新连接…", "Video decoding keeps failing. Reconnecting…"));
                RemoteAction?.Invoke("reconnect");
            }
            return;
        }
        ++surface.RebuildAttempts;
        if (!warmStreamsEnabled || stream == ActiveVideoStream)
        {
            videoReady = false;
            ReleaseInput();
            RefreshStreamOverlay();
            ShowLocalNotice(L.Text("视频解码已重置，正在自动恢复画面…", "The video decoder was reset. Restoring video…"));
        }
        StartSurfaceRebuild(surface, stream, hResult);
    }

    private Task StartSurfaceRebuild(VideoContainer surface, uint stream, int hResult)
    {
        var rebuild = RebuildSurfacePresenterAsync(surface, stream, hResult);
        surface.RebuildTask = rebuild;
        TrackSurfacePreparation(rebuild, displayRequest: false);
        return rebuild;
    }

    private async Task RebuildSurfacePresenterAsync(VideoContainer surface, uint stream, int triggerHResult)
    {
        bool acquired = false;
        PresenterHandle? created = null;
        bool IsCurrent() => !closed && (warmStreamsEnabled
            ? warmSurfaces.TryGetValue(stream, out var active) && ReferenceEquals(active, surface)
            : ReferenceEquals(surface, videoSurfaces.Target));
        try
        {
            await surfaceCreation.WaitAsync(inputStop.Token);
            acquired = true;
            await surfaceRetirement.WaitAsync(inputStop.Token);
            if (!IsCurrent()) return;
            created = await Task.Run(() =>
            {
                if (NativePresenter.avw_version() != 3) throw new InvalidOperationException("Presenter ABI mismatch");
                var handle = NativePresenter.avw_create();
                if (handle.IsInvalid) { handle.Dispose(); throw new InvalidOperationException("MF/D3D11 presenter recovery failed"); }
                return handle;
            });
            if (!IsCurrent()) return;
            ulong epoch = (ulong)Interlocked.Increment(ref presentationGeneration);
            if (NativePresenter.avw_begin_stream(created, epoch) == 0)
                throw new InvalidOperationException("Recovered presenter rejected stream epoch");
            nint swap = NativePresenter.avw_swap_chain(created);
            if (swap == 0) throw new InvalidOperationException("Recovered presenter has no swap chain");
            try { surface.BindSwapChain(swap); }
            finally { Marshal.Release(swap); }
            if (warmStreamsEnabled && !ReferenceEquals(surface, videoSurfaces.Displayed))
                NativePresenter.avw_set_visible(created, false);
            var retiredPresenter = surface.Presenter;
            surface.Presenter = created;
            created = null;
            surface.Epoch = epoch;
            surface.RecoveryFrame = 0;
            surface.LastVideoError = 0;
            surface.BoundDeviceGeneration = NativePresenter.avw_stats(surface.Presenter, out var initial) ? initial.DeviceGeneration : 1;
            var geometry = new SourceGeometry(0, 0, epoch);
            Volatile.Write(ref surface.Geometry, geometry);
            if (!warmStreamsEnabled || (stream == ActiveVideoStream && ReferenceEquals(surface, videoSurfaces.Target)))
            {
                Volatile.Write(ref streamEpoch, epoch);
                Volatile.Write(ref source, geometry);
            }
            SyncCorePresenters();
            if (retiredPresenter is not null)
            {
                var previous = surfaceRetirement;
                surfaceRetirement = Task.Run(async () =>
                {
                    await previous.ConfigureAwait(false);
                    try { retiredPresenter.Dispose(); } catch { }
                });
            }
            SubmitGeometry(surface);
            WarmLog("presenter-rebuilt", stream, new(StreamEpoch: epoch, HResult: triggerHResult, Stream: stream));
            if (SessionId != 0) RemoteAction?.Invoke(warmStreamsEnabled ? "keyframe:" + stream : "keyframe");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { ObserveVideoProgress(error.HResult); }
        finally
        {
            if (created is not null) await Task.Run(created.Dispose);
            if (acquired) surfaceCreation.Release();
            surface.NextRebuildAt = VideoMilliseconds + 1000;
        }
    }
}
