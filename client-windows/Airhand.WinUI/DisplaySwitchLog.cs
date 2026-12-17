using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Airhand.WinUI;

// Closed diagnostic schema: never accepts an address, control code, exception
// message, compressed packet, decoded pixels, clipboard or configuration data.
internal sealed record DisplaySwitchContext(uint? Codec = null, uint? Width = null, uint? Height = null,
    int? Bytes = null, ulong? StreamEpoch = null, ulong? Frames = null, ulong? Presents = null,
    uint? RecoveryState = null, int? HResult = null, uint? Stream = null, bool? ReusedFrame = null);
internal abstract record ClientDiagnosticSample;
internal sealed record CursorPolicyVideoSample(int Schema, DateTimeOffset TimestampUtc, int ProcessId,
    ulong Route, long ChangeId, uint Stream, string Phase, long ElapsedMs, bool PreviousOverlay, bool NextOverlay,
    long ReceivedVideoPackets, long ReceivedKeyPackets, long FencedVideoPackets, ulong ContainerEpoch,
    ulong? PresentedEpoch, ulong? FreshFramePresents, ulong? PresentsIncludingRedraw, uint? RecoveryState,
    int? HResult) : ClientDiagnosticSample;
internal sealed record DisplaySwitchSample(int Schema, DateTimeOffset TimestampUtc, int ProcessId,
    long SwitchId, int DisplayIndex, string Phase, long ElapsedMs, long MetadataMs,
    long UiConfirmedMs, long FirstKeyframeMs, long FirstPresentObservedMs, int DroppedFrames,
    int DroppedKeys, int DroppedKeysAfterMetadata, int RecoveryRequests, DisplaySwitchContext? Context = null) : ClientDiagnosticSample;
internal sealed record AudioPlaybackSample(int Schema, DateTimeOffset TimestampUtc, int ProcessId,
    ulong Route, string Phase, bool? Enabled, bool? Ready, bool HasError, ulong? Packets,
    double? BufferedMs, double? TargetMs, ulong? Underruns, ulong? Skips, bool? Buffering,
    ulong? InputDrops, ulong? SequenceGaps, ulong? LateOrDuplicate, ulong? DecodeErrors,
    ulong? DeviceEmptyEvents, ulong? DeviceBufferFrames, ulong? DevicePaddingFrames) : ClientDiagnosticSample;

// Development and candidate launches enable this. Producers only try a
// bounded in-memory queue; file creation, serialization and writes run off UI.
internal sealed class DisplaySwitchLog : IAsyncDisposable
{
    internal static DisplaySwitchLog? Current { get; private set; }
    internal static string TestRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Airhand", "WinUI-Test");
    private readonly Channel<ClientDiagnosticSample> queue = Channel.CreateBounded<ClientDiagnosticSample>(new BoundedChannelOptions(512)
    { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Task writer;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private const int SegmentBytes = 8 * 1024 * 1024;
    private const int FooterBytes = 512;
    private readonly long segmentByteLimit;
    private readonly string firstPath;
    private string filePath;
    private int droppedRecords, enabled = 1;
    private string? failure;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    internal string FilePath => Volatile.Read(ref filePath);
    internal Task Ready => ready.Task;
    internal string? Failure => Volatile.Read(ref failure);
    internal int DroppedRecords => Volatile.Read(ref droppedRecords);
    internal bool Enabled => Volatile.Read(ref enabled) != 0;
    internal static void Start(string root) => Current ??= new DisplaySwitchLog(Path.Combine(root, "diagnostics"));
    internal static object Status => new { enabled = Current?.Enabled ?? false, ready = Current is { } log && log.Ready.IsCompletedSuccessfully && log.Failure is null,
        path = Current?.FilePath, error = Current?.Failure, droppedRecords = Current?.DroppedRecords ?? 0 };

    internal DisplaySwitchLog(string directory, long segmentByteLimit = SegmentBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(segmentByteLimit, 2048);
        this.segmentByteLimit = segmentByteLimit;
        firstPath = Path.Combine(directory, $"display-switch-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-p{Environment.ProcessId}-{Guid.NewGuid():N}.jsonl");
        filePath = firstPath;
        writer = Task.Run(WriteAsync);
    }
    internal void Record(DisplaySwitchSample sample) => Enqueue(sample);
    internal void RecordCursorPolicy(CursorPolicyVideoSample sample) => Enqueue(sample);
    internal void RecordVideoProgress(VideoProgressSample sample) => Enqueue(sample);
    internal void RecordAudio(ulong route, JsonElement state, bool selfTest = false)
    {
        if (!Enabled || state.ValueKind != JsonValueKind.Object) return;
        bool? Flag(string name) => state.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
        ulong? Count(string name) => state.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetUInt64(out ulong n) ? n : null;
        double? Milliseconds(string name) => state.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double n) && double.IsFinite(n) && n >= 0 ? n : null;
        bool hasError = state.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(error.GetString());
        Enqueue(new AudioPlaybackSample(1, DateTimeOffset.UtcNow, Environment.ProcessId, route,
            selfTest ? "audio-playback-self-test" : "audio-playback", Flag("enabled"), Flag("ready"), hasError,
            Count("packets"), Milliseconds("bufferedMs"), Milliseconds("targetMs"), Count("underruns"), Count("skips"),
            Flag("buffering"), Count("inputDrops"), Count("sequenceGaps"), Count("lateOrDuplicate"),
            Count("decodeErrors"), Count("deviceEmptyEvents"), Count("deviceBufferFrames"), Count("devicePaddingFrames")));
    }
    private void Enqueue(ClientDiagnosticSample sample)
    {
        if (Enabled && !queue.Writer.TryWrite(sample)) Interlocked.Increment(ref droppedRecords);
    }
    private string SegmentPath(int segment) => segment == 0 ? firstPath :
        Path.ChangeExtension(firstPath, FormattableString.Invariant($".part{segment}.jsonl"));

    private async Task WriteAsync()
    {
        StreamWriter? output = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(firstPath)!);
            int segment = 0;
            long bytes = 0;
            int headerBytes = 0;
            async Task OpenSegmentAsync()
            {
                string path = SegmentPath(segment);
                var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete,
                    16384, FileOptions.Asynchronous);
                output = new StreamWriter(file, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                string header = JsonSerializer.Serialize(new { schema = 1, timestampUtc = DateTimeOffset.UtcNow,
                    processId = Environment.ProcessId, phase = "logging-started", segment,
                    assemblyVersion = typeof(DisplaySwitchLog).Assembly.GetName().Version?.ToString(),
                    buildId = typeof(DisplaySwitchLog).Module.ModuleVersionId, osVersion = Environment.OSVersion.Version.ToString(),
                    runtimeVersion = Environment.Version.ToString() }, JsonOptions);
                await output.WriteLineAsync(header);
                headerBytes = Encoding.UTF8.GetByteCount(header) + 1;
                bytes = headerBytes;
                Volatile.Write(ref filePath, path);
            }
            await OpenSegmentAsync();
            ready.TrySetResult();
            await foreach (var sample in queue.Reader.ReadAllAsync())
            {
                string json = JsonSerializer.Serialize(sample, sample.GetType(), JsonOptions);
                int lineBytes = Encoding.UTF8.GetByteCount(json) + 1;
                if (headerBytes + lineBytes + FooterBytes > segmentByteLimit)
                {
                    Interlocked.Increment(ref droppedRecords);
                    continue;
                }
                if (bytes + lineBytes + FooterBytes > segmentByteLimit)
                {
                    await output!.DisposeAsync();
                    output = null;
                    segment++;
                    if (segment >= 2) File.Delete(SegmentPath(segment - 2));
                    await OpenSegmentAsync();
                    if (bytes + lineBytes + FooterBytes > segmentByteLimit)
                    {
                        Interlocked.Increment(ref droppedRecords);
                        continue;
                    }
                }
                await output!.WriteLineAsync(json);
                bytes += lineBytes;
            }
            await output!.WriteLineAsync(JsonSerializer.Serialize(new { schema = 1, timestampUtc = DateTimeOffset.UtcNow,
                processId = Environment.ProcessId, phase = "logging-stopped", error = Failure, droppedRecords = DroppedRecords }, JsonOptions));
            await output.DisposeAsync();
            output = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or NotSupportedException)
        {
            // A disk/permission problem must never terminate or delay a session.
            Volatile.Write(ref failure, error.GetType().Name);
            Volatile.Write(ref enabled, 0);
            ready.TrySetResult();
        }
        finally
        {
            Volatile.Write(ref enabled, 0);
            queue.Writer.TryComplete();
            if (output is not null)
            {
                try { await output.DisposeAsync(); }
                catch (IOException) { }
            }
        }
    }
    internal void Complete() => queue.Writer.TryComplete();
    public async ValueTask DisposeAsync() { Complete(); await writer.ConfigureAwait(false); }
    internal static async Task StopAsync()
    {
        if (Current is not { } log) return;
        log.Complete();
        // Diagnostics must not turn an existing exit into an unbounded disk wait.
        await Task.WhenAny(log.writer, Task.Delay(1000)).ConfigureAwait(false);
    }
}
