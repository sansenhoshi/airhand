using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinRT;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private readonly DisplayWarmPlan warmPlan = new();
    private readonly ConcurrentDictionary<uint, VideoContainer> warmSurfaces = new();
    private readonly Dictionary<uint, JsonElement> warmEncoders = [];
    private readonly object inputSubmission = new();
    private CancellationTokenSource? warmCancel;
    private int warmVersion, warmPeerMaxStreams = 1, activeVideoStream;
    private bool warmDisabledForSession = AutomationLease.Active, warmClickWasCached;
    private volatile bool warmStreamsEnabled, warmMappingPending, warmMapConfirmed;
    private string lastWarmView = "";
    private Task warmPreparation = Task.CompletedTask;
    private JsonElement? warmCoreStats;
    private string warmFallbackReason = "";
    private long soloRecoveryRequest;
    internal event Action<DisplayStreamRequest[]>? RemoteViewRequested;
    internal uint ActiveVideoStream => (uint)Volatile.Read(ref activeVideoStream);
    internal bool RequiresDisplayOrdering => displayFrameFence || warmMappingPending;
    private static long VideoMilliseconds => (long)(System.Diagnostics.Stopwatch.GetTimestamp() * 1000d / System.Diagnostics.Stopwatch.Frequency);

    private void WarmLog(string phase, uint stream, DisplaySwitchContext? context = null)
    {
        DisplaySwitchLog.Current?.Record(new(1, DateTimeOffset.UtcNow, Environment.ProcessId, 0,
            warmPlan.DisplayFor(stream), phase, 0, -1, -1, -1, -1, 0, 0, 0, 0, context ?? new(Stream: stream)));
    }
    private void ReadWarmCapabilities(JsonElement value)
    {
        warmPeerMaxStreams = value.TryGetProperty("maxStreams", out var max) && max.TryGetInt32(out int count) ? Math.Clamp(count, 1, 8) : 1;
    }
    private bool ReceiveWarmMetadata(JsonElement value)
    {
        if (warmDisabledForSession) return false;
        var reported = new SessionDisplayState(); reported.Read(value);
        if (!warmStreamsEnabled && (reported.Current is not int reportedCurrent || !warmPlan.Configure(reported.Displays, reportedCurrent, warmPeerMaxStreams)))
        {
            string reason = warmPeerMaxStreams < 2 ? "warm-peer-single-stream" : reported.Displays.Length != 2 ? "warm-display-count-not-two" : "warm-awaiting-display-metadata";
            if (warmFallbackReason != reason) { warmFallbackReason = reason; WarmLog(reason, 0); }
            return false;
        }
        displays.Read(value);
        if (!warmStreamsEnabled)
        {
            warmSurfaces[0] = videoSurfaces.Target;
            videoSurfaces.Target.TrafficAt = VideoMilliseconds;
            Volatile.Write(ref activeVideoStream, 0); warmStreamsEnabled = true;
            SyncCorePresenters();
            warmCancel = CancellationTokenSource.CreateLinkedTokenSource(inputStop.Token);
            int expected = ++warmVersion;
            warmPreparation = PrepareWarmSurfaceAsync(expected, warmCancel.Token);
            TrackSurfacePreparation(warmPreparation, displayRequest: false);
        }
        else if (warmPeerMaxStreams < 2 || !warmPlan.StillMatches(displays.Displays))
        {
            StopWarmVideo(restoreSingle: true); warmDisabledForSession = true;
            ShowLocalNotice(L.Text("显示器或多路映射已变化，暂时改为按需加载。", "The displays or stream mappings changed. Switching displays on demand.")); return false;
        }
        int[] shown = DisplayWarmPlan.ReadShown(value);
        if (warmPlan.Confirmed && shown.Length != 2)
        {
            WarmLog("warm-map-contracted", 0); StopWarmVideo(restoreSingle: true); warmDisabledForSession = true;
            ShowLocalNotice(L.Text("对端已不再提供双路映射，已回到按需加载。", "The remote device no longer provides dual-stream mapping. Switching displays on demand.")); return false;
        }
        if (shown.Length == 2)
        {
            if (!warmPlan.Confirm(shown))
            {
                StopWarmVideo(restoreSingle: true); warmDisabledForSession = true;
                ShowLocalNotice(L.Text("对端未按请求确认双路画面，已回到按需加载。", "The remote device did not confirm dual streams. Switching displays on demand.")); return false;
            }
            bool first = warmMappingPending; warmMappingPending = false;
            warmMapConfirmed = true;
            SyncCorePresenters();
            if (first) { WarmLog("warm-map-confirmed", 1); RemoteAction?.Invoke("keyframe:1"); }
            if (warmPlan.Pending is int target && Volatile.Read(ref displaySwitchMeasurement) is { } timing && timing.Display == target)
            { timing.MetadataReceived(); timing.UiConfirmed(); }
        }
        displays.SetLocalSelection(warmPlan.ActiveDisplay, warmPlan.Pending);
        UpdateCursorVisual();
        RefreshDisplayChrome(); return true;
    }
    private async Task PrepareWarmSurfaceAsync(int expected, CancellationToken token)
    {
        PresenterHandle? created = null; VideoContainer? candidate = null;
        bool acquired = false;
        try
        {
            await surfaceCreation.WaitAsync(token); acquired = true;
            await surfaceRetirement.WaitAsync(token);
            WarmLog("warm-container-create-started", 1);
            created = await Task.Run(() =>
            {
                if (NativePresenter.avw_version() != 3) throw new InvalidOperationException("Presenter ABI mismatch");
                var handle = NativePresenter.avw_create();
                if (handle.IsInvalid) { handle.Dispose(); throw new InvalidOperationException("Preview container initialization failed"); }
                return handle;
            });
            token.ThrowIfCancellationRequested();
            if (closed || expected != warmVersion || !warmStreamsEnabled) throw new OperationCanceledException(token);
            candidate = new VideoContainer { Presenter = created, Epoch = (ulong)Interlocked.Increment(ref presentationGeneration) };
            if (NativePresenter.avw_begin_stream(created, candidate.Epoch) == 0) throw new InvalidOperationException("Preview epoch rejected");
            nint swap = NativePresenter.avw_swap_chain(created);
            if (swap == 0) throw new InvalidOperationException("Preview swap chain unavailable");
            try { candidate.BindSwapChain(swap); }
            finally { Marshal.Release(swap); }
            if (NativePresenter.avw_stats(created, out var stats)) candidate.BoundDeviceGeneration = stats.DeviceGeneration;
            NativePresenter.avw_set_visible(created, false);
            candidate.Panel.Opacity = 0; candidate.TrafficAt = VideoMilliseconds;
            ObserveSurfaceGeometry(candidate); videoHost.Children.Add(candidate.Panel);
            warmSurfaces[1] = candidate; created = null;
            SyncCorePresenters();
            SubmitGeometry(candidate); statsTimer.Start();
            WarmLog("warm-container-attached", 1, new(StreamEpoch: candidate.Epoch, Stream: 1));
            RequestWarmView();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            WarmLog("warm-preparation-failed", 1, new(Stream: 1, HResult: error.HResult));
            if (!closed && expected == warmVersion) { StopWarmVideo(restoreSingle: true); warmDisabledForSession = true; ShowLocalNotice(L.Text("后台预热未完成，已保留按需切屏。", "The background stream did not finish loading. Display switching remains available on demand.")); }
        }
        finally
        {
            if (created is not null) { if (candidate is not null) DetachSurface(candidate); await Task.Run(created.Dispose); }
            if (acquired) surfaceCreation.Release();
        }
    }
    private void RequestWarmView(DisplaySwitchMeasurement? timing = null)
    {
        if (!warmStreamsEnabled || !warmSurfaces.ContainsKey(1) || SessionId == 0) return;
        var plan = warmPlan.View;
        string key = string.Join(';', plan.Select(p => $"{p.Display}:{p.MaxShort}:{p.MaxFps}"));
        if (lastWarmView == key) return;
        warmMappingPending = !warmPlan.Confirmed;
        SyncCorePresenters();
        int requestedDisplay = warmPlan.Pending ?? warmPlan.ActiveDisplay;
        if (timing is null && warmPlan.Pending.HasValue) timing = Volatile.Read(ref displaySwitchMeasurement);
        RemoteViewRequested?.Invoke(plan);
        lastWarmView = key;
        uint requestedStream = warmPlan.StreamFor(requestedDisplay) ?? ActiveVideoStream;
        WarmLog("warm-view-requested", requestedStream);
        if (timing?.Display == requestedDisplay) timing.Emit("quality-upgrade-requested", new(Stream: requestedStream));
        if (warmMappingPending) _ = CheckWarmConfirmationAsync(warmVersion);
    }
    private async Task CheckWarmConfirmationAsync(int version)
    {
        try
        {
            await Task.Delay(8000, inputStop.Token);
            if (closed || version != warmVersion || !warmStreamsEnabled || !warmMappingPending) return;
            int? target = warmPlan.Pending;
            WarmLog("warm-map-timeout", 1); StopWarmVideo(restoreSingle: target is null); warmDisabledForSession = true;
            if (target is int pending) FailDisplaySwitch(pending, () => L.Text("未收到双路映射确认", "No confirmation of dual-stream mapping"));
            else ShowLocalNotice(L.Text("双路视频尚未获对端确认，已保留按需切屏。", "The remote device has not confirmed dual streams. Display switching remains available on demand."));
        }
        catch (OperationCanceledException) { }
    }
    internal bool AcceptsVideoStream(uint stream) => warmStreamsEnabled
        ? warmSurfaces.ContainsKey(stream) && (stream == 0 || warmMapConfirmed)
        : stream == 0 && !displayFrameFence;
    internal bool TryRequestVideoKeyframe(uint stream)
    {
        long now = VideoMilliseconds;
        if (warmStreamsEnabled)
        {
            if (!warmSurfaces.TryGetValue(stream, out var surface)) return false;
            long last = Interlocked.Read(ref surface.LastRecoveryRequest);
            return now - last >= 150 && Interlocked.CompareExchange(ref surface.LastRecoveryRequest, now, last) == last;
        }
        long previous = Interlocked.Read(ref soloRecoveryRequest);
        return stream == 0 && now - previous >= 150 && Interlocked.CompareExchange(ref soloRecoveryRequest, now, previous) == previous;
    }
    internal bool ReceiveVideoPacket(uint stream, byte[] data, uint codec, uint width, uint height, bool key, ulong timestamp, ulong route, int packetBytes)
    {
        if (!warmStreamsEnabled) return stream != 0 || PushEncoded(data, codec, width, height, key, timestamp, route);
        if (stream != 0 && !warmMapConfirmed) return true;
        if (closed || !warmSurfaces.TryGetValue(stream, out var surface) || surface.Presenter is not { } owned) return false;
        if (route != (ulong)Interlocked.Read(ref encodedRoute)) return false;
        Interlocked.Increment(ref surface.Packets); Interlocked.Add(ref surface.Bytes, packetBytes);
        try
        {
            bool accepted = NativePresenter.avw_push(owned, data, (nuint)data.Length, codec, width, height, key, timestamp, surface.Epoch);
            if (!accepted) return false;
            var previousGeometry = Volatile.Read(ref surface.Geometry);
            var geometry = new SourceGeometry(width, height, surface.Epoch); Volatile.Write(ref surface.Geometry, geometry);
            lock (inputSubmission)
            {
                if (stream == ActiveVideoStream && ReferenceEquals(surface, videoSurfaces.Target)) { Volatile.Write(ref source, geometry); if (previousGeometry.Width != width || previousGeometry.Height != height) QueueViewportRefresh(); }
            }
            if (key && Volatile.Read(ref displaySwitchMeasurement) is { } timing && timing.Display == warmPlan.DisplayFor(stream))
            {
                timing.KeyframeAccepted(new(Codec: codec, Width: width, Height: height, Bytes: data.Length, StreamEpoch: surface.Epoch, Stream: stream));
                int physicalShort = displays.Displays.FirstOrDefault(d => d.Index == timing.Display) is { } display ? Math.Min(display.Width, display.Height) : 0;
                int expectedShort = requestedQuality.MaxShort == 0 ? physicalShort : Math.Min(physicalShort, requestedQuality.MaxShort);
                if (timing.Complete && stream == ActiveVideoStream && Math.Min(width, height) >= expectedShort - 2 && Interlocked.Exchange(ref surface.QualityLoggedFor, timing.SwitchId) != timing.SwitchId)
                    timing.QualityFrameQueued(new(Codec: codec, Width: width, Height: height, Stream: stream));
            }
            return true;
        }
        catch (ObjectDisposedException) { return false; }
    }
    internal void ReceiveDirectVideoMeta(uint stream, uint codec, uint width, uint height, bool key, bool accepted, ulong epoch, ulong route, int lastPacketBytes, long batchBytes, uint batchPackets)
    {
        if (closed || route != (ulong)Interlocked.Read(ref encodedRoute)) return;
        VideoContainer? surface = null;
        if (!warmStreamsEnabled)
        {
            if (stream != 0) return;
            surface = videoSurfaces.Target;
        }
        else if ((stream != 0 && !warmMapConfirmed) || !warmSurfaces.TryGetValue(stream, out surface))
        {
            return;
        }
        if (Volatile.Read(ref surface.Epoch) != epoch || route != (ulong)Interlocked.Read(ref encodedRoute)) return;
        if (batchPackets != 0) Interlocked.Add(ref surface.Packets, batchPackets);
        if (batchBytes != 0) Interlocked.Add(ref surface.Bytes, batchBytes);
        if (!accepted || width == 0 || height == 0) return;
        var previousGeometry = Volatile.Read(ref surface.Geometry);
        var geometry = new SourceGeometry(width, height, epoch);
        Volatile.Write(ref surface.Geometry, geometry);
        if (!warmStreamsEnabled)
        {
            if (ReferenceEquals(surface, videoSurfaces.Target) && epoch == Volatile.Read(ref streamEpoch) &&
                route == (ulong)Interlocked.Read(ref encodedRoute))
            {
                Volatile.Write(ref source, geometry);
                if (previousGeometry.Width != width || previousGeometry.Height != height) QueueViewportRefresh();
                if (key && Volatile.Read(ref displaySwitchMeasurement) is { } soloTiming && soloTiming.UiConfirmedMs >= 0)
                    soloTiming.KeyframeAccepted(new(Codec: codec, Width: width, Height: height, Bytes: lastPacketBytes, StreamEpoch: epoch));
            }
            return;
        }
        lock (inputSubmission)
        {
            if (stream == ActiveVideoStream && ReferenceEquals(surface, videoSurfaces.Target))
            {
                Volatile.Write(ref source, geometry);
                if (previousGeometry.Width != width || previousGeometry.Height != height) QueueViewportRefresh();
            }
        }
        if (key && Volatile.Read(ref displaySwitchMeasurement) is { } timing && timing.Display == warmPlan.DisplayFor(stream))
        {
            timing.KeyframeAccepted(new(Codec: codec, Width: width, Height: height, Bytes: lastPacketBytes, StreamEpoch: epoch, Stream: stream));
            int physicalShort = displays.Displays.FirstOrDefault(d => d.Index == timing.Display) is { } display ? Math.Min(display.Width, display.Height) : 0;
            int expectedShort = requestedQuality.MaxShort == 0 ? physicalShort : Math.Min(physicalShort, requestedQuality.MaxShort);
            if (timing.Complete && stream == ActiveVideoStream && Math.Min(width, height) >= expectedShort - 2 && Interlocked.Exchange(ref surface.QualityLoggedFor, timing.SwitchId) != timing.SwitchId)
                timing.QualityFrameQueued(new(Codec: codec, Width: width, Height: height, Stream: stream));
        }
    }
    private bool WarmReady(uint stream, out PresenterStats stats)
    {
        stats = default;
        if (!warmSurfaces.TryGetValue(stream, out var surface) || surface.Presenter is not { } handle) return false;
        try
        {
            if (!NativePresenter.avw_stats(handle, out stats)) return false;
            surface.DecodedFrames = stats.Frames;
            bool alreadyDisplayed = videoReady && ReferenceEquals(surface, videoSurfaces.Displayed);
            return surface.Panel.IsLoaded && surface.Panel.ActualWidth > 0 && surface.Panel.ActualHeight > 0 &&
                stats.HasReadyFrame(surface.Epoch, surface.RecoveryFrame, alreadyDisplayed);
        }
        catch (ObjectDisposedException) { return false; }
    }
    private bool SelectWarmDisplay(int display)
    {
        if (!warmStreamsEnabled) return false;
        if (!warmPlan.Request(display)) return true;
        Volatile.Read(ref displaySwitchMeasurement)?.End("superseded");
        var timing = new DisplaySwitchMeasurement(display); Volatile.Write(ref displaySwitchMeasurement, timing);
        timing.WarmSelection();
        lock (inputSubmission) { SessionInputGeneration.Invalidate(ref inputEpoch); allowInput = false; videoReady = false; ReleaseInput(); }
        displays.SetLocalSelection(warmPlan.ActiveDisplay, display);
        uint stream = warmPlan.StreamFor(display)!.Value;
        warmClickWasCached = warmPlan.Confirmed && WarmReady(stream, out _);
        timing.Emit("warm-local-selection", new(Stream: stream, ReusedFrame: warmClickWasCached));
        if (warmPlan.Confirmed) { timing.MetadataReceived(); timing.UiConfirmed(); }
        statsTimer.Interval = TimeSpan.FromMilliseconds(16);
        TryActivateWarm(); RefreshDisplayChrome(); RefreshStreamOverlay();
        if (warmPlan.Pending.HasValue)
        {
            RequestWarmView(timing);
            _ = WaitForWarmFrameAsync(display, timing);
        }
        return true;
    }
    private async Task WaitForWarmFrameAsync(int display, DisplaySwitchMeasurement timing)
    {
        try
        {
            await Task.Delay(8000, inputStop.Token);
            if (closed || !warmStreamsEnabled || warmPlan.Pending != display || !ReferenceEquals(displaySwitchMeasurement, timing)) return;
            timing.End("warm-first-frame-timeout");
            StopWarmVideo(restoreSingle: false); warmDisabledForSession = true;
            FailDisplaySwitch(display, () => L.Text("未收到已确认的新画面", "No confirmed video for the new display"));
        }
        catch (OperationCanceledException) { }
    }
    private void TryActivateWarm()
    {
        if (!warmPlan.Confirmed || warmPlan.Pending is not int display || warmPlan.StreamFor(display) is not uint stream || !WarmReady(stream, out var stats)) return;
        var selected = warmSurfaces[stream]; var timing = Volatile.Read(ref displaySwitchMeasurement);
        if (timing is null || timing.Display != display || !warmPlan.Activate(display)) return;
        lock (inputSubmission)
        {
            SessionInputGeneration.Invalidate(ref inputEpoch); ReleaseInput();
            if (!ReferenceEquals(selected, videoSurfaces.Displayed)) videoSurfaces.Prepare(selected);
            Volatile.Write(ref activeVideoStream, (int)stream);
            Volatile.Write(ref streamEpoch, selected.Epoch); Volatile.Write(ref source, Volatile.Read(ref selected.Geometry));
            selected.SwitchId = timing.SwitchId;
        }
        CommitSurfaceIfReady(selected);
        videoReady = true;
        ApplyVideoViewport();
        displays.SetLocalSelection(display, null); displayFrameFence = false;
        allowInput = captureInput && SessionId != 0;
        UpdateCursorVisual();
        timing.PresentObserved(new(StreamEpoch: selected.Epoch, Frames: stats.Frames, Presents: stats.Presents, Stream: stream, ReusedFrame: warmClickWasCached));
        statsTimer.Interval = TimeSpan.FromMilliseconds(250);
        RequestWarmView(timing); RefreshWarmTelemetry(); RefreshDisplayChrome();
    }
    private void TickWarmVideo()
    {
        bool changed = false;
        foreach (var pair in warmSurfaces)
        {
            var surface = pair.Value; var handle = surface.Presenter; if (handle is null) continue;
            var encodedGeometry = Volatile.Read(ref surface.Geometry); uint shortEdge = Math.Min(encodedGeometry.Width, encodedGeometry.Height);
            if (surface.ObservedShortEdge != shortEdge) { surface.ObservedShortEdge = shortEdge; changed = true; }
            if (!NativePresenter.avw_stats(handle, out var stats)) continue;
            surface.DecodedFrames = stats.Frames;
            if (stats.Error != 0)
            {
                if (surface.LastVideoError != stats.Error) { surface.LastVideoError = stats.Error; WarmLog("warm-video-error", pair.Key, new(Stream: pair.Key, HResult: stats.Error)); changed = true; }
                surface.WarmReadyLogged = false;
                if (pair.Key == ActiveVideoStream) { videoReady = false; allowInput = false; ReleaseInput(); }
                ScheduleSurfaceRebuild(surface, pair.Key, stats.Error);
                continue;
            }
            if (stats.RecoveryState != 0)
            {
                surface.WarmReadyLogged = false; surface.RecoveryFrame = stats.Frames;
                if (pair.Key == ActiveVideoStream) { videoReady = false; ReleaseInput(); }
                if (stats.RecoveryState == 1) { surface.BindSwapChain(0); NativePresenter.avw_device_detached(handle); }
                continue;
            }
            if (stats.DeviceGeneration != surface.BoundDeviceGeneration)
            {
                nint swap = NativePresenter.avw_swap_chain(handle); if (swap == 0) continue;
                try { surface.BindSwapChain(swap); } finally { Marshal.Release(swap); }
                surface.BoundDeviceGeneration = stats.DeviceGeneration; SubmitGeometry(surface);
            }
            if (WarmReady(pair.Key, out _))
            {
                surface.RebuildAttempts = 0;
                surface.LastVideoError = 0;
                if (!surface.WarmReadyLogged)
                {
                    surface.WarmReadyLogged = true; changed = true;
                    var geometry = Volatile.Read(ref surface.Geometry);
                    WarmLog("warm-stream-ready", pair.Key, new(Width: geometry.Width, Height: geometry.Height, Stream: pair.Key));
                }
            }
            if (NativePresenter.avw_keyframe_requested(handle) && TryRequestVideoKeyframe(pair.Key)) RemoteAction?.Invoke("keyframe:" + pair.Key);
        }
        if (warmPlan.Pending.HasValue) TryActivateWarm();
        else { videoReady = WarmReady(ActiveVideoStream, out _); allowInput = captureInput && SessionId != 0 && videoReady; }
        if (changed) RefreshDisplayChrome();
    }
    private bool IsDisplayWarming(int display) => warmStreamsEnabled && warmPlan.StreamFor(display) is uint stream && (stream != 0 && !warmPlan.Confirmed || !WarmReady(stream, out _));
    private bool IsDisplayRestoringQuality(int display)
    {
        if (!warmStreamsEnabled || display != warmPlan.ActiveDisplay || !warmSurfaces.TryGetValue(ActiveVideoStream, out var surface)) return false;
        var monitor = displays.Displays.FirstOrDefault(d => d.Index == display);
        if (monitor is null) return false;
        int wanted = requestedQuality.MaxShort == 0 ? Math.Min(monitor.Width, monitor.Height) : Math.Min(Math.Min(monitor.Width, monitor.Height), requestedQuality.MaxShort);
        var geometry = Volatile.Read(ref surface.Geometry);
        return Math.Min(geometry.Width, geometry.Height) < wanted - 2;
    }
    private string WarmDescription(int display) => IsDisplayWarming(display) ? L.Text("首次预热中，就绪后可快速切换", "Loading the background stream for faster switching")
        : IsDisplayRestoringQuality(display) ? L.Text("预热画面已显示，正在恢复当前画质", "Background stream is visible. Restoring the selected quality.")
        : warmStreamsEnabled ? display == warmPlan.ActiveDisplay ? L.Text("当前画质数据已到达", "Selected quality is ready") : L.Text("后台预热画面已就绪", "Background stream is ready") : "";
    private string WarmModeDescription =>
        warmDisabledForSession ? L.Text("预热不可用，已回退按需加载", "Background loading unavailable. Switching displays on demand.")
        : warmStreamsEnabled ? warmPlan.Confirmed ? L.Text("后台低清预热，先显示目标屏，再恢复当前画质", "Preloading the other screen at low quality, then restoring your selected quality after switching") : L.Text("等待对端确认双路视频", "Waiting for remote confirmation of dual streams")
        : warmPeerMaxStreams < 2 ? L.Text("对端仅支持单路视频，使用按需加载", "The remote device supports one video stream. Switching displays on demand.") : L.Text("当前会话不满足双屏预热条件", "Background display loading is unavailable for this session");
    private VideoContainer[] OwnedVideoSurfaces() => videoSurfaces.Owned.Concat(warmSurfaces.Values).Distinct().ToArray();
    private void StopWarmVideo(bool restoreSingle)
    {
        if (warmStreamsEnabled) displayFrameFence = true;
        warmStreamsEnabled = false; warmMappingPending = false; warmMapConfirmed = false; ++warmVersion; warmCancel?.Cancel(); warmCancel?.Dispose(); warmCancel = null;
        SyncCorePresenters();
        AbortSurfaceCandidate();
        if (videoSurfaces.Displayed.Presenter is { IsClosed: false, IsInvalid: false } activeHandle)
        {
            videoSurfaces.Displayed.Panel.Opacity = 1;
            NativePresenter.avw_set_visible(activeHandle, true);
        }
        foreach (var surface in warmSurfaces.Values.Distinct())
            if (!ReferenceEquals(surface, videoSurfaces.Displayed)) { DetachSurface(surface); RetireSurface(surface, null); }
        warmSurfaces.Clear(); warmEncoders.Clear(); warmPlan.Reset(); lastWarmView = ""; warmCoreStats = null;
        lock (inputSubmission) { SessionInputGeneration.Invalidate(ref inputEpoch); ReleaseInput(); Volatile.Write(ref activeVideoStream, 0); videoReady = false; allowInput = false; }
        if (restoreSingle && SessionId != 0)
        {
            displays.Cancel();
            BeginStream((ulong)Interlocked.Read(ref inputRoute));
            displayFrameFence = false;
            SyncCorePresenters();
            if (displays.Current is int current) RemoteViewRequested?.Invoke([new(current, 0)]);
            RemoteAction?.Invoke("keyframe");
            statsTimer.Start();
        }
    }
    private bool ReadWarmEncoder(JsonElement value)
    {
        if (!warmStreamsEnabled) return false;
        uint stream = value.TryGetProperty("stream", out var s) ? s.GetUInt32() : 0;
        if (stream > 1) return true;
        warmEncoders[stream] = value.Clone();
        if (stream == ActiveVideoStream) { telemetry.ReadEncoder(value); encoderTag.Text = telemetry.Encoder; ToolTipService.SetToolTip(encoderTag, telemetry.EncoderName); UpdateStatisticsDescription(); }
        return true;
    }
    private JsonElement WarmStats(JsonElement value, bool update = true)
    {
        if (!warmStreamsEnabled) return value;
        if (update)
        {
            warmCoreStats = value.Clone(); long now = VideoMilliseconds;
            foreach (var surface in warmSurfaces.Values)
            {
                long bytes = Interlocked.Read(ref surface.Bytes);
                double seconds = (now - surface.TrafficAt) / 1000d;
                if (seconds > 0) { surface.Fps = (surface.DecodedFrames >= surface.LastDecodedFrames ? surface.DecodedFrames - surface.LastDecodedFrames : 0) / seconds; surface.Kbps = (bytes - surface.LastBytes) * 8d / 1000 / seconds; }
                surface.LastDecodedFrames = surface.DecodedFrames; surface.LastBytes = bytes; surface.TrafficAt = now;
            }
        }
        if (!warmSurfaces.TryGetValue(ActiveVideoStream, out var selected)) return value;
        var geometry = Volatile.Read(ref selected.Geometry);
        return JsonSerializer.SerializeToElement(new { fps = selected.Fps, kbps = selected.Kbps, width = geometry.Width, height = geometry.Height,
            direct = value.TryGetProperty("direct", out var direct) && direct.ValueKind is JsonValueKind.True or JsonValueKind.False ? (bool?)direct.GetBoolean() : null,
            frames = value.TryGetProperty("frames", out var frames) && frames.ValueKind == JsonValueKind.Number && frames.TryGetUInt64(out var count) ? (ulong?)count : null,
            rttMs = value.TryGetProperty("rttMs", out var rtt) && rtt.ValueKind == JsonValueKind.Number ? (double?)rtt.GetDouble() : null,
            stallPct = value.TryGetProperty("stallPct", out var stall) && stall.ValueKind == JsonValueKind.Number ? (double?)stall.GetDouble() : null });
    }
    private void RefreshWarmTelemetry()
    {
        if (warmEncoders.TryGetValue(ActiveVideoStream, out var encoder)) { telemetry.ReadEncoder(encoder); encoderTag.Text = telemetry.Encoder; ToolTipService.SetToolTip(encoderTag, telemetry.EncoderName); UpdateStatisticsDescription(); }
        if (warmCoreStats is { } stats) { telemetry.ReadStats(WarmStats(stats, update: false)); UpdateStatisticsDescription(); }
    }
}
