namespace Airhand.WinUI;

internal sealed record VideoPacketProgress(long Received, long Accepted, long Fenced,
    uint? LastReceivedSequence, uint? LastAcceptedSequence)
{
    public long Rejected => Received - Accepted - Fenced;
}

internal sealed record VideoSurfaceProgress(long SurfaceId, ulong Epoch, bool? SwapChainAttached,
    ulong LastBoundDeviceGeneration, ulong? DeviceGeneration, bool InVideoHost, bool Loaded, bool MarkedVisible,
    double Opacity, double WidthDip, double HeightDip, ulong? PresenterEpoch, ulong? PresentedEpoch,
    ulong? FreshFramePresents, ulong? PresentsIncludingRedraw, uint? RecoveryState, int? HResult,
    ulong? GeometrySubmitted, ulong? GeometryApplied, ulong? GeometryProcessed, ulong? WorkerWakeups)
{
    // Retain the original field for existing log readers. Native Frames counts decoder output.
    public ulong? DecodedFrames => FreshFramePresents;
}

internal sealed record VideoProgressSample(int Schema, DateTimeOffset TimestampUtc, int ProcessId, ulong Route,
    string Phase, long ElapsedMs, uint SelectedStream, uint? DisplayedStream, bool FrameFenced, bool Warm,
    bool WindowVisible, int VisiblePanelCount, VideoSurfaceProgress Displayed, VideoSurfaceProgress? Target,
    VideoPacketProgress Stream0, VideoPacketProgress Stream1, int? ObserverHResult,
    bool VideoReady, bool MappingReady, bool WaitingOverlayVisible, bool NativeViewportVisible,
    uint? NativeOutputState, bool NativeOutputDetaching, bool RejectionsObserved = false) : ClientDiagnosticSample;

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
        internal void NoteBatch(uint sequence, uint receivedDelta, uint acceptedDelta, uint acceptedSequence, uint blockedDelta)
        {
            if (receivedDelta == 0) return;
            lock (gate)
            {
                received += receivedDelta; lastSequence = sequence;
                if (blockedDelta != 0) fenced += blockedDelta;
                if (acceptedDelta != 0) { accepted += acceptedDelta; lastAccepted = acceptedSequence; }
            }
        }
        internal VideoPacketProgress Read()
        {
            lock (gate) return new(received, accepted, fenced, lastSequence, lastAccepted);
        }
    }

    private readonly Counter stream0 = new(), stream1 = new();
    private long nextSample = startedMs;
    private bool waitingOverlayVisible;
    private long nextRejectionSample = startedMs;
    private long reportedRejections;
    private (uint Stream, long Surface, ulong Epoch, ulong DeviceGeneration)? pipeline;
    private readonly ProgressStage decode = new(), present = new();
    internal ulong Route { get; } = route;
    internal long StartedMs { get; } = startedMs;
    internal void Note(ulong packetRoute, uint stream, uint sequence, bool queued, bool blocked)
    {
        if (packetRoute != Route || stream > 1) return;
        (stream == 0 ? stream0 : stream1).Note(sequence, queued, blocked);
    }
    internal void NoteBatch(ulong packetRoute, uint stream, uint sequence, uint receivedDelta, uint acceptedDelta, uint acceptedSequence, uint blockedDelta)
    {
        if (packetRoute != Route || stream > 1) return;
        (stream == 0 ? stream0 : stream1).NoteBatch(sequence, receivedDelta, acceptedDelta, acceptedSequence, blockedDelta);
    }
    internal VideoPacketProgress Stream0 => stream0.Read();
    internal VideoPacketProgress Stream1 => stream1.Read();
    // Called on the UI thread. A delayed tick produces one sample, not a backlog.
    internal bool IsDue(long now, bool overlayVisible = false)
    {
        if (now < nextSample && overlayVisible == waitingOverlayVisible) return false;
        waitingOverlayVisible = overlayVisible;
        nextSample = now + 10_000;
        return true;
    }

    internal bool RejectionsDue(long now, long rejections)
    {
        if (rejections == reportedRejections || now < nextRejectionSample) return false;
        reportedRejections = rejections;
        nextRejectionSample = now + 2_000;
        return true;
    }

    internal string? ObservePipeline(long now, uint stream, long surface, ulong epoch, ulong device, ulong accepted, ulong decoded, ulong presents)
    {
        var key = (stream, surface, epoch, device);
        if (pipeline != key)
        {
            pipeline = key;
            decode.Reset(accepted, decoded);
            present.Reset(decoded, presents);
            return null;
        }
        bool presentationStalled = present.Stalled(now, decoded, presents);
        bool decodingStalled = decode.Stalled(now, accepted, decoded, requireNewInput: true);
        if (presentationStalled) return "video-present-stalled";
        return decodingStalled ? "video-decode-stalled" : null;
    }

    internal void ResetPipeline() => pipeline = null;

    private sealed class ProgressStage
    {
        private ulong inputAtProgress, lastInput, output;
        private long? pendingSince;
        private bool reported;

        internal void Reset(ulong input, ulong currentOutput)
        {
            inputAtProgress = input;
            lastInput = input;
            output = currentOutput;
            pendingSince = null;
            reported = false;
        }

        internal bool Stalled(long now, ulong input, ulong currentOutput, bool requireNewInput = false)
        {
            if (currentOutput != output || input < lastInput) Reset(input, currentOutput);
            bool newInput = input > lastInput;
            lastInput = input;
            if (input == inputAtProgress || reported) return false;
            pendingSince ??= now;
            // Direct metadata is batched and can arrive after its native decode output.
            // Check for continued ingress before calling a quiet tail a decoder stall.
            if (now - pendingSince.Value < 1_500 || (requireNewInput && !newInput)) return false;
            return reported = true;
        }
    }
}
