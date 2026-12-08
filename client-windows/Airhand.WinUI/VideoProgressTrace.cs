namespace Airhand.WinUI;

internal sealed record VideoPacketProgress(long Received, long Accepted, long Fenced,
    uint? LastReceivedSequence, uint? LastAcceptedSequence);

internal sealed record VideoSurfaceProgress(long SurfaceId, ulong Epoch, bool? SwapChainAttached,
    ulong LastBoundDeviceGeneration, ulong? DeviceGeneration, bool InVideoHost, bool Loaded, bool MarkedVisible,
    double Opacity, double WidthDip, double HeightDip, ulong? PresenterEpoch, ulong? PresentedEpoch,
    ulong? FreshFramePresents, ulong? PresentsIncludingRedraw, uint? RecoveryState, int? HResult);

internal sealed record VideoProgressSample(int Schema, DateTimeOffset TimestampUtc, int ProcessId, ulong Route,
    string Phase, long ElapsedMs, uint SelectedStream, uint? DisplayedStream, bool FrameFenced, bool Warm,
    bool WindowVisible, int VisiblePanelCount, VideoSurfaceProgress Displayed, VideoSurfaceProgress? Target,
    VideoPacketProgress Stream0, VideoPacketProgress Stream1, int? ObserverHResult) : ClientDiagnosticSample;

internal sealed class VideoProgressTrace(ulong route, long startedMs)
{
    private sealed class Counter
    {
        private readonly object gate = new();
        private long received, accepted, fenced;
        private uint? lastSequence, lastAccepted;
        internal void Note(uint sequence, bool queued, bool blocked)
        {
            lock (gate)
            {
                ++received; lastSequence = sequence;
                if (blocked) ++fenced;
                if (queued) { ++accepted; lastAccepted = sequence; }
            }
        }
        internal VideoPacketProgress Read()
        {
            lock (gate) return new(received, accepted, fenced, lastSequence, lastAccepted);
        }
    }

    private readonly Counter stream0 = new(), stream1 = new();
    private long nextSample = startedMs;
    internal ulong Route { get; } = route;
    internal long StartedMs { get; } = startedMs;
    internal void Note(ulong packetRoute, uint stream, uint sequence, bool queued, bool blocked)
    {
        if (packetRoute != Route || stream > 1) return;
        (stream == 0 ? stream0 : stream1).Note(sequence, queued, blocked);
    }
    internal VideoPacketProgress Stream0 => stream0.Read();
    internal VideoPacketProgress Stream1 => stream1.Read();
    // Called on the UI thread. A delayed tick produces one sample, not a backlog.
    internal bool IsDue(long now)
    {
        if (now < nextSample) return false;
        nextSample = now + 10_000;
        return true;
    }
}
