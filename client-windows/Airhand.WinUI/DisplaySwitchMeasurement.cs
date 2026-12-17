namespace Airhand.WinUI;

// Monotonic, per-window diagnostics. The optional development sink never writes
// on this thread, and has no access to device identity or encoded/decoded data.
internal sealed class DisplaySwitchMeasurement
{
    private static long MonotonicMilliseconds() => (long)(System.Diagnostics.Stopwatch.GetTimestamp() * 1000d / System.Diagnostics.Stopwatch.Frequency);
    private static long nextId;
    private readonly Func<long> now;
    private readonly long start;
    private readonly Action<DisplaySwitchSample>? record;
    internal long SwitchId { get; } = Interlocked.Increment(ref nextId);
    private long metadata = -1, confirmed = -1, keyframe = -1, presented = -1, qualityKeyframe = -1;
    private long operable = -1;
    private int warmSelection;
    private int droppedFrames, droppedKeys, droppedKeysAfterMetadata, recoveryRequests, ended;
    internal int Display { get; }
    internal DisplaySwitchMeasurement(int display, Func<long>? clock = null, Action<DisplaySwitchSample>? record = null)
    {
        Display = display; now = clock ?? MonotonicMilliseconds; start = now();
        this.record = record ?? (DisplaySwitchLog.Current is { } log ? log.Record : null);
        Emit("requested");
    }
    internal bool Complete => Interlocked.Read(ref presented) >= 0;
    internal long MetadataMs => Interlocked.Read(ref metadata);
    internal long UiConfirmedMs => Interlocked.Read(ref confirmed);
    internal long FirstKeyframeMs => Interlocked.Read(ref keyframe);
    internal long FirstPresentObservedMs => Interlocked.Read(ref presented);
    internal long QualityKeyframeMs => Interlocked.Read(ref qualityKeyframe);
    internal long OperableMs => Interlocked.Read(ref operable);
    internal long ElapsedMs => now() - start;
    internal void Operable() => Mark(ref operable, "switch-to-operable");
    internal void WarmSelection() => Volatile.Write(ref warmSelection, 1);
    internal void QualityFrameQueued(DisplaySwitchContext context) => Mark(ref qualityKeyframe, "quality-keyframe-queued", context);
    internal int DroppedKeys => Volatile.Read(ref droppedKeys);
    internal int DroppedKeysAfterMetadata => Volatile.Read(ref droppedKeysAfterMetadata);
    internal int DroppedFrames => Volatile.Read(ref droppedFrames);
    private void Mark(ref long field, string phase, DisplaySwitchContext? context = null)
    {
        if (Volatile.Read(ref ended) == 0 && Interlocked.CompareExchange(ref field, now() - start, -1) == -1) Emit(phase, context);
    }
    internal void Emit(string phase, DisplaySwitchContext? context = null) => record?.Invoke(new(1, DateTimeOffset.UtcNow, Environment.ProcessId,
        SwitchId, Display, phase, now() - start, MetadataMs, UiConfirmedMs, FirstKeyframeMs, FirstPresentObservedMs,
        DroppedFrames, DroppedKeys, DroppedKeysAfterMetadata, Volatile.Read(ref recoveryRequests), context));
    internal void MetadataReceived() => Mark(ref metadata, "metadata-received");
    internal void UiConfirmed() => Mark(ref confirmed, "ui-confirmed");
    internal void KeyframeAccepted(DisplaySwitchContext? context = null) => Mark(ref keyframe, "first-keyframe-queued", context);
    internal void PresentObserved(DisplaySwitchContext? context = null) => Mark(ref presented, "first-present-observed", context);
    internal void End(string reason, int? hresult = null)
    {
        if (!Complete && Interlocked.Exchange(ref ended, 1) == 0) Emit(reason, hresult is int value ? new(HResult: value) : null);
    }
    internal void RecoveryRequested()
    {
        if (Complete || Volatile.Read(ref ended) != 0) return;
        if (Interlocked.Increment(ref recoveryRequests) <= 4) Emit("recovery-keyframe-requested");
    }
    internal void Drop(bool key)
    {
        if (Complete || Volatile.Read(ref ended) != 0) return;
        int count = Interlocked.Increment(ref droppedFrames);
        if (!key) { if (count == 1) Emit("first-frame-fenced"); return; }
        Interlocked.Increment(ref droppedKeys);
        if (MetadataMs >= 0) Interlocked.Increment(ref droppedKeysAfterMetadata);
        Emit("keyframe-fenced");
    }
    internal string Describe()
    {
        static string Time(long ms) => ms < 0 ? L.Text("待到达", "Pending") : ms + " ms";
        if (Volatile.Read(ref warmSelection) != 0)
            return L.Format("本地选择→画面就绪观察：{0}\n沿用已确认的视频流映射，不等待重新换源。\n后续关键帧入队：{1}\n恢复当前画质的关键帧入队：{2}\n画面切换和画质恢复分别计时；入队不代表物理屏幕显示完成。", "Local selection → video ready observed: {0}\nUsing the confirmed video stream mapping.\nNext keyframe queued: {1}\nKeyframe at the selected quality queued: {2}\nDisplay switching and quality recovery are timed separately. Queuing is measured before physical presentation.", Time(FirstPresentObservedMs), Time(FirstKeyframeMs), Time(QualityKeyframeMs));
        return L.Format("请求→收到切屏通知：{0}\n请求→界面确认：{1}\n请求→首个关键帧：{2}\n请求→观察到首帧显示：{3}\n确认前丢弃关键帧：{4}（收到通知后：{5}）", "Request → switch notification: {0}\nRequest → UI confirmation: {1}\nRequest → first keyframe: {2}\nRequest → first frame observed: {3}\nKeyframes dropped before confirmation: {4} ({5} after notification)", Time(MetadataMs), Time(UiConfirmedMs), Time(FirstKeyframeMs), Time(FirstPresentObservedMs), DroppedKeys, DroppedKeysAfterMetadata);
    }
}
