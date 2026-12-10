using Microsoft.UI.Dispatching;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private CursorPolicyTrace? cursorTrace;
    private Action? stopCursorTraceTimer;

    internal void NoteCursorTracePacket(ulong route, uint stream, bool key, bool fenced) =>
        Volatile.Read(ref cursorTrace)?.NotePacket(route, stream, key, fenced);
    internal void NoteCursorTraceBatch(ulong route, uint stream, uint batchPackets, uint batchKeys, uint batchFenced) =>
        Volatile.Read(ref cursorTrace)?.NoteBatch(route, stream, batchPackets, batchKeys, batchFenced);

    private void StopCursorPolicyTrace()
    {
        Volatile.Write(ref cursorTrace, null);
        stopCursorTraceTimer?.Invoke();
        stopCursorTraceTimer = null;
    }

    internal void TraceCursorPolicyChange(bool previousOverlay, bool nextOverlay)
    {
        StopCursorPolicyTrace();
        ulong route = (ulong)Interlocked.Read(ref inputRoute);
        uint sid = SessionId;
        if (closed || !remote || route == 0 || sid == 0 || previousOverlay == nextOverlay ||
            DisplaySwitchLog.Current is not { Enabled: true } log) return;

        var surface = videoSurfaces.Displayed;
        ulong epoch = surface.Epoch;
        var trace = new CursorPolicyTrace(route, ActiveVideoStream, VideoMilliseconds);
        var timer = DispatcherQueue.CreateTimer();
        timer.IsRepeating = false;
        Volatile.Write(ref cursorTrace, trace);
        timer.Tick += OnTick;
        stopCursorTraceTimer = () => { timer.Stop(); timer.Tick -= OnTick; };
        Observe(true);

        void OnTick(DispatcherQueueTimer sender, object args) => Observe(false);

        void Observe(bool baseline)
        {
            if (!ReferenceEquals(Volatile.Read(ref cursorTrace), trace)) return;
            long elapsed = VideoMilliseconds - trace.StartedMs;
            if (closed || !log.Enabled || sid != SessionId || elapsed > 10000 ||
                !trace.Matches((ulong)Interlocked.Read(ref inputRoute), ActiveVideoStream) ||
                !ReferenceEquals(surface, videoSurfaces.Displayed) || surface.Epoch != epoch)
            {
                StopCursorPolicyTrace();
                return;
            }

            PresenterStats? observed = null;
            if (surface.Presenter is { IsClosed: false, IsInvalid: false } handle)
            {
                try { if (NativePresenter.avw_stats(handle, out var value)) observed = value; }
                catch (ObjectDisposedException) { }
            }
            var counts = trace.Counts();
            log.RecordCursorPolicy(new(1, DateTimeOffset.UtcNow, Environment.ProcessId, route, trace.Id, trace.Stream,
                baseline ? "cursor-policy-change" : "cursor-policy-observation", elapsed, previousOverlay, nextOverlay,
                counts.Packets, counts.Keys, counts.Fenced, epoch, observed?.PresentedEpoch, observed?.Frames,
                observed?.Presents, observed?.RecoveryState, observed?.Error));
            if (trace.NextDelayMs(elapsed) is int delay)
            {
                timer.Interval = TimeSpan.FromMilliseconds(delay);
                timer.Start();
            }
            else StopCursorPolicyTrace();
        }
    }
}
