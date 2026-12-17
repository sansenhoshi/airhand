using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Airhand.WinUI;

internal sealed partial class ClientShell
{
    private readonly App app;
    private readonly DispatcherQueue ui;
    private readonly ConcurrentDictionary<ulong, Session> routes = new();
    private readonly Dictionary<string, Session> sessions = new();
    private readonly List<TerminalPane> terminals = [];
    private CoreClient? core;
    private ConsoleWindow? console;
    private TrayHandle? tray;
    private readonly CancellationTokenSource stop = new();
    private Task? trayPump;
    private long nextRoute;
    private bool exiting, opening, lifecycleActionPending;
    private bool pairingVisible;
    private string[] decoders = ["h264"];
    private bool supportsTemporaryControl;
    private Task qualitySaves = Task.CompletedTask;
    private readonly ControlCenterPreferences controlPreferences;
    internal bool Isolated { get; private set; }
    internal bool Development => Environment.GetCommandLineArgs().Contains("--development");
    internal uint? HostCode { get; private set; }
    internal string? HostPairing { get; private set; }
    internal uint HostControllers { get; private set; }
    internal uint HostDesktopControllers { get; private set; }
    internal bool HostConnected { get; private set; }
    internal bool OutgoingControlBlocked => !Isolated && HostDesktopControllers > 0;
    internal string? OutgoingBlockReason(string? targetCode = null) =>
        DeviceControlPolicy.OutgoingBlockReason(Isolated, HostDesktopControllers, HostConnected, HostCode, targetCode);
    internal bool ConsoleOpen => console?.AppWindow.IsVisible == true;
    internal bool CanHideConsole => tray is { IsInvalid: false };
    internal bool ExitStopsHost => core is not null && SourceChoice?.Mode != "controllerOnly";
    internal string SharingStatus => SourceChoice?.Mode == "controllerOnly" ? L.Text("本机未启用被控服务", "Remote access is disabled on this computer") :
        HostControllers > 0 ? L.Format("本机正在被控制 · {0} 个控制端已接入", "This computer is being controlled · Connected controllers: {0}", HostControllers) :
        HostConnected ? L.Text("本机可接受连接 · 当前没有控制端", "Ready to share · No controllers connected") : L.Text("本机被控端尚未连上服务器", "The local host is disconnected from the server");
    internal PresenterStats FirstStats => sessions.Values.First().Window.Stats;
    private readonly List<JsonElement> observedInputs = [];
    internal bool IsReady => core is not null;
    internal bool ShutdownCompleted => exiting;
    internal bool ServerConnected { get; private set; }
    internal ServerConnectionStatus ServerStatus { get; private set; } = new("notStarted");
    internal int ActiveDesktops => sessions.Values.Count(s => s.Preparing || s.Connecting || s.RetryScheduled || s.Window.SessionId != 0);
    internal int ActiveTerminals => terminals.Count(t => t.Active);
    internal int SessionCount => ActiveDesktops + ActiveTerminals;
    internal string ConfigPath { get; private set; } = "";
    internal event Action? Changed;
    internal event Action<JsonElement>? HostChanged;
    internal event Action<string>? Error;
    private sealed class Session(string code, string? pairing, VideoWindow window)
    {
        internal string? HostKey;
        internal string? ReportedName;
        internal bool NeedsSnapshot;
        internal readonly string Code = code;
        internal string? Pairing = pairing;
        internal TemporaryControl? Temporary;
        internal readonly VideoWindow Window = window;
        internal readonly CursorCapturePolicy CursorSource = new();
        internal CursorFrameProbe? CursorProbe;
        internal ulong Route, ClosedRoute;
        internal int Attempt, RetryGeneration;
        internal bool Closed, Connecting, RetryScheduled, Preparing = true, Fresh;
        internal ConnectionQuality Quality = ConnectionQuality.Presets[1];
        internal bool Audio = true;
        internal bool Mic;
        internal double Volume = 1;
        internal readonly CancellationTokenSource Stop = new();
    }
    internal ClientShell(App app, DispatcherQueue ui)
    {
        this.app = app; this.ui = ui;
        controlPreferences = new(ui, message => Error?.Invoke(message));
        L.Changed += UpdateTrayStatus;
    }
    internal Task PrepareUiPreviewAsync(string scenario, string theme, int width, int height, string evidence) => console!.PreparePreviewAsync(scenario, theme, width, height, evidence);
    internal void OpenConsole(string? invitation = null)
    {
        if (console is not null)
        {
            if (console.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
                presenter.Restore();
            console.AppWindow.Show();
            console.Activate();
            if (!string.IsNullOrWhiteSpace(invitation)) console.OpenWithInvitation(invitation);
            return;
        }
        console = new ConsoleWindow(this);
        console.Closed += (_, _) => { console = null; if (core is null && !opening || Isolated && ExitOnConsoleCloseForTest) _ = ExitAsync(false); };
        var arguments = Environment.GetCommandLineArgs();
        if (AutomationLease.Active && arguments.Contains("--ui-preview") && arguments.Contains("--ui-offscreen") && arguments.SkipWhile(a => a != "--ui-scenario").Skip(1).FirstOrDefault() == "console-navigation")
        {
            console.AppWindow.IsShownInSwitchers = false; console.AppWindow.Move(new Windows.Graphics.PointInt32(-24000, -24000)); console.AppWindow.Show(false);
        }
        else console.Activate();
        if (!string.IsNullOrWhiteSpace(invitation)) console.OpenWithInvitation(invitation);
        if (core is not null) _ = ReopenControllerAsync();
    }
    private async Task ReopenControllerAsync()
    {
        try { await core!.RequestAsync(new { op = "openConsole" }); Changed?.Invoke(); await RefreshDevicesAsync(); }
        catch (Exception error) { Error?.Invoke(DesktopRetryPolicy.Describe(error.Message).Message); }
    }
    internal async Task LoadAsync(string path, bool isolated = false)
    {
        if (core is not null || opening) return;
        opening = true;
        Isolated = isolated;
        try
        {
            var created = await CoreClient.StartAsync(path, isolated, console is not null, Development, SourceChoice?.Mode);
            created.Event += CoreEvent; created.Frame += Frame; created.DirectFrameMeta += DirectFrameMeta;
            created.OrderedDisplayEvent = ApplyDisplayEventAsync;
            core = created; ConfigPath = Path.GetFullPath(path);
            if (!Isolated && !AutomationLease.Active)
                snapshotCache = new DeviceSnapshotCache(message => Error?.Invoke(message), Path.Combine(UserPreferences.DirectoryPath, "device-previews"));
            ServerStatus = new("connecting");
            created.StartPump();
            if (console is null) await created.RequestAsync(new { op = "closeConsole" });
            tray = await Task.Run(() => NativeTray.awt_create(Path.Combine(AppContext.BaseDirectory, "Airhand.ico")));
            if (tray.IsInvalid) throw new InvalidOperationException(L.Text("无法建立托盘入口", "Could not create the tray icon"));
            UpdateTrayStatus();
            trayPump = Task.Run(PumpTrayAsync);
            var capabilities = await core.RequestAsync(new { op = "capabilities" });
            supportsTemporaryControl = capabilities.TryGetProperty("supportsTemporaryControl", out var temporary) && temporary.ValueKind == JsonValueKind.True;
            decoders = capabilities.GetProperty("decoders").EnumerateArray().Select(c => c.GetString()!).ToArray();
            Changed?.Invoke(); await RefreshDevicesAsync();
            core.Send(new { op = "host", reveal = false });
        }
        catch
        {
            if (core is not null) { await core.DisposeAsync(); core = null; }
            if (tray is not null) { await Task.Run(tray.Dispose); tray = null; }
            ServerConnected = false; Changed?.Invoke();
            throw;
        }
        finally { opening = false; if (console is null && core is null) _ = ExitAsync(false); }
    }
    private void CoreEvent(ulong window, JsonElement value)
    {
        if (window != 0 && !routes.ContainsKey(window)) return;
        ui.TryEnqueue(() => HandleEvent(window, value));
    }
    private Task ApplyDisplayEventAsync(ulong route, JsonElement value)
    {
        if (!routes.TryGetValue(route, out var session) || session.Closed) return Task.CompletedTask;
        session.Window.NoteDisplayMetadata(value.GetProperty("event"));
        // Only a locally requested switch is dropping frames behind this fence.
        // Ordinary/hotplug notifications must not wait on UI or stall media.
        if (!session.Window.RequiresDisplayOrdering) { CoreEvent(route, value); return Task.CompletedTask; }
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!ui.TryEnqueue(() =>
        {
            try { HandleEvent(route, value); applied.TrySetResult(); }
            catch (Exception error) { applied.TrySetException(error); }
        })) applied.TrySetCanceled();
        return applied.Task;
    }
    private void HandleEvent(ulong route, JsonElement value)
    {
        if (exiting) return;
        string? type = value.GetProperty("type").GetString();
        if (type == "isolatedInput" && Isolated) { observedInputs.AddRange(value.GetProperty("events").EnumerateArray().Select(x => x.Clone())); return; }
        if (type == "server")
        {
            ServerStatus = ServerConnectionStatus.Read(value.GetProperty("state"));
            ServerConnected = ServerStatus.State == "connected";
            SetDeviceMetadataConnection(ServerConnected);
            if (ServerConnected) _ = RefreshDevicesAsync();
            if (ServerConnected && !OutgoingControlBlocked) foreach (var terminal in terminals) terminal.ServerConnected();
            Changed?.Invoke(); return;
        }
        if (type == "host")
        {
            var safeStatus = System.Text.Json.Nodes.JsonNode.Parse(value.GetRawText())!; safeStatus["pairing"] = null;
            HostSnapshot = JsonSerializer.SerializeToElement(safeStatus);
            HostCode = value.GetProperty("code").ValueKind == JsonValueKind.Number ? value.GetProperty("code").GetUInt32() : null;
            HostControllers = value.GetProperty("controllers").GetUInt32();
            HostDesktopControllers = DeviceControlPolicy.ReadDesktopControllers(value);
            HostConnected = value.GetProperty("server").GetProperty("state").GetString() == "connected";
            if (pairingVisible && value.GetProperty("pairing").ValueKind == JsonValueKind.String) HostPairing = value.GetProperty("pairing").GetString();
            else if (!pairingVisible) HostPairing = null;
            if (OutgoingControlBlocked) CancelPendingOutgoingByIncomingControl();
            UpdateTrayStatus();
            RestoreStartupHostDiagnostics();
            HostChanged?.Invoke(value); return;
        }
        if (type == "deviceStatus")
        {
            var status = value.GetProperty("status");
            if (DeviceMetadata.ApplyStatus(status))
            {
                string code = status.GetProperty("code").ToString();
                if (DeviceMetadata.Status(code).State == "unpaired")
                {
                    // One unpaired push only marks the device unavailable; disk image is deleted after a repeated confirmation.
                    int confirmations = unpairedConfirmations.GetValueOrDefault(code) + 1;
                    unpairedConfirmations[code] = confirmations;
                    if (confirmations >= 2) ForgetDeviceSnapshot(code);
                }
                else unpairedConfirmations.Remove(code);
                RequestConnectedSnapshots(); DeviceMetadataChanged?.Invoke();
            }
            return;
        }
        if (type == "devicePreview") { ReceiveDevicePreview(value); return; }
        if (type == "fatal") { Error?.Invoke(value.GetProperty("message").GetString() ?? L.Text("核心错误", "Connection service error")); return; }
        if (type == "hostStopped") { _ = ExitAsync(false); return; }
        if (type == "hostOnline")
        {
            if (OutgoingControlBlocked) return;
            string code = value.GetProperty("code").ToString();
            if (sessions.TryGetValue(code, out var waiting) && waiting.RetryScheduled && !waiting.Connecting && waiting.Window.SessionId == 0) _ = ConnectSessionAsync(waiting, autoRetry: true);
            foreach (var target in sessions.Values.Where(s => s.Code == code && !s.Closed)) target.NeedsSnapshot = true;
            RestoreDeviceSnapshot(code); RequestConnectedSnapshots();
            foreach (var terminal in terminals.Where(t => t.Code == code)) terminal.ServerConnected();
            return;
        }
        if (!routes.TryGetValue(route, out var session) || session.Closed || session.Route != route) return;
        if (type == "audioState")
        {
            DisplaySwitchLog.Current?.RecordAudio(route, value);
            session.Window.AudioState(value);
            return;
        }
        if (type == "micCapture") { session.Window.MicrophoneState(value, true); if (value.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String) session.Mic = false; return; }
        if (type == "connected")
        {
            if (session.ClosedRoute == route) return;
            var info = value.GetProperty("info"); session.Attempt = 0; session.Fresh = false; session.HostKey = info.GetProperty("hostKey").GetString();
            if (session.Temporary is { } temporary)
            {
                temporary.Connected(info);
                console?.TemporaryConnectionStarted(temporary);
            }
            else if (!Isolated && !AutomationLease.Active && !string.IsNullOrWhiteSpace(session.HostKey))
            {
                session.Window.RememberDeviceWindowSize(session.HostKey);
                var saved = controlPreferences.Read(WindowSizePreferences.KeyForDevice(session.HostKey));
                session.Window.RestoreControlSettings(saved);
                session.Audio = saved.Audio; session.Volume = saved.Volume / 100d;
            }
            session.ReportedName = info.GetProperty("hostName").GetString();
            session.Window.SetConnected(route, info.GetProperty("sid").GetUInt32(),
                DeviceMetadata.SessionName(session.Code, session.HostKey, session.ReportedName), session.ReportedName);
            if (session.Temporary is null)
            {
                session.NeedsSnapshot = true;
                RequestConnectedSnapshots();
                _ = RefreshDevicesAsync();
            }
            session.Window.SetIdentity(session.Code, info.TryGetProperty("safety", out var safety) ? safety.GetString() : null);
            if (!Isolated) core?.Send(new { op = "command", command = new { cmd = "clipboardSync", sid = session.Window.SessionId, enabled = session.Window.ClipboardEnabled } });
            if (!Isolated) core?.Send(new { op = "audio", window = route, enabled = session.Audio, volume = session.Volume });
            if (!Isolated && session.Mic) core?.Send(new { op = "mic", window = route, enabled = true });
            Changed?.Invoke();
        }
        else if (type == "cursor") session.Window.ReceiveCursorPacket(value.GetProperty("data").GetString() ?? "");
        else if (type == "saveError") Error?.Invoke(L.Text("设备保存失败：", "Could not save device: ") + value.GetProperty("error").GetString());
        else if (type == "session")
        {
            var state = value.GetProperty("event"); session.Window.MediaStatus(state);
            if (state.TryGetProperty("type", out var mediaType) && mediaType.GetString() == "mic") session.Window.MicrophoneState(state, false);
            if (state.TryGetProperty("type", out var kind) && kind.GetString() == "closed")
            {
                if (session.ClosedRoute == route) return;
                session.ClosedRoute = route;
                session.Connecting = false;
                session.Window.NoteConnectionLost();
                session.Window.SessionId = 0;
                ScheduleRetry(session, state.GetProperty("reason").GetRawText(), state.TryGetProperty("retry", out var retry) && retry.GetBoolean());
                Changed?.Invoke();
            }
        }
    }
    private void Frame(ulong route, ReadOnlyMemory<byte> memory)
    {
        if (!routes.TryGetValue(route, out var session) || session.Closed) return;
        var data = memory.Span;
        if (data.Length < 24 || data[0] != 1 || data[3] < 24 || data[3] >= data.Length) return;
        uint stream = data[12], seq = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        bool fenced = !session.Window.AcceptsVideoStream(stream);
        session.Window.NoteCursorTracePacket(route, stream, (data[1] & 1) != 0, fenced);
        if (fenced && stream == 0 && session.Window.DisplayFrameFenced) session.Window.NoteDisplayFrameDropped((data[1] & 1) != 0);
        bool accepted = !fenced && session.Window.ReceiveVideoPacket(stream, data[data[3]..].ToArray(), data[2], BinaryPrimitives.ReadUInt16LittleEndian(data[8..]), BinaryPrimitives.ReadUInt16LittleEndian(data[10..]), (data[1] & 1) != 0, BinaryPrimitives.ReadUInt64LittleEndian(data[16..]), route, data.Length);
        session.Window.NoteVideoProgressPacket(route, stream, seq, accepted, fenced);
        if (accepted) Volatile.Read(ref session.CursorProbe)?.Note(route, stream, (data[1] & 1) != 0, Environment.TickCount64);
        core?.Send(new { op = "ackWindow", window = route, stream, seq });
        if (!accepted && !fenced && session.Window.SessionId != 0 && session.Window.TryRequestVideoKeyframe(stream)) core?.Send(new { op = "command", command = new { cmd = "keyframe", sid = session.Window.SessionId, stream } });
    }
    private void DirectFrameMeta(ulong route, ReadOnlyMemory<byte> memory)
    {
        if (!routes.TryGetValue(route, out var session) || session.Closed) return;
        var data = memory.Span;
        if (data.Length < 40) return;
        uint seq = BinaryPrimitives.ReadUInt32LittleEndian(data);
        uint width = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
        uint height = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]);
        uint stream = data[8], codec = data[9];
        byte flags = data[10];
        bool key = (flags & 1) != 0, accepted = (flags & 2) != 0, fenced = (flags & 4) != 0;
        int lastPacketBytes = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        ulong epoch = BinaryPrimitives.ReadUInt64LittleEndian(data[16..]);
        long batchBytes = (long)BinaryPrimitives.ReadUInt64LittleEndian(data[24..]);
        uint batchPackets = BinaryPrimitives.ReadUInt32LittleEndian(data[32..]);
        uint batchKeys = BinaryPrimitives.ReadUInt32LittleEndian(data[36..]);
        uint acceptedPackets = data.Length >= 52 ? BinaryPrimitives.ReadUInt32LittleEndian(data[40..]) : accepted ? batchPackets : 0;
        uint acceptedKeys = data.Length >= 52 ? BinaryPrimitives.ReadUInt32LittleEndian(data[44..]) : accepted ? batchKeys : 0;
        uint acceptedSequence = data.Length >= 52 ? BinaryPrimitives.ReadUInt32LittleEndian(data[48..]) : seq;
        session.Window.NoteCursorTraceBatch(route, stream, batchPackets, batchKeys, fenced ? batchPackets : 0u);
        session.Window.ReceiveDirectVideoMeta(stream, codec, width, height, key, accepted, epoch, route, lastPacketBytes, batchBytes, batchPackets);
        session.Window.NoteVideoProgressBatch(route, stream, seq, batchPackets, acceptedPackets, acceptedSequence, fenced ? batchPackets : 0u);
        if (acceptedPackets != 0) Volatile.Read(ref session.CursorProbe)?.Note(route, stream, acceptedKeys != 0, Environment.TickCount64);
    }
    private void CheckTemporaryControl(TemporaryControl? temporary)
    {
        if (temporary is not null && !supportsTemporaryControl)
            throw new InvalidOperationException(L.Text("当前连接核心不支持临时控制，请更新客户端后重试。", "Update the client to use temporary control."));
    }
    internal async Task ConnectAsync(string code, string? pairing, ConnectionQuality? quality = null, bool preserveCodec = false, TemporaryControl? temporary = null)
    {
        if (core is null) throw new InvalidOperationException(L.Text("请先加载现有配置", "Load an existing configuration first"));
        CheckTemporaryControl(temporary);
        if (sessions.TryGetValue(code, out var existing))
        {
            existing.Window.Activate();
            if (existing.Window.SessionId == 0 && !existing.Preparing && !existing.Connecting)
            {
                if (OutgoingBlockReason(code) is { } blockedReconnect) throw new InvalidOperationException(blockedReconnect);
                // A retry from the console must never turn a temporary window into a saved one.
                if (temporary is not null)
                {
                    existing.Window.StopRememberingDeviceWindowSize();
                    existing.Temporary = temporary;
                }
                existing.Temporary?.Reset(existing.HostKey);
                existing.Pairing = pairing;
                if (quality is not null) existing.Quality = CodecPolicy.ForConnection(quality, decoders, preserveCodec);
                existing.Fresh = true;
                await ConnectSessionAsync(existing);
            }
            return;
        }
        if (OutgoingBlockReason(code) is { } blocked) throw new InvalidOperationException(blocked);
        var window = new VideoWindow(() => throw new NotSupportedException(), false, remote: true, captureInput: !Isolated, reportPreferenceError: message => Error?.Invoke(message))
        {
            CoreInputId = !Isolated ? core.RawId : 0
        };
        window.SetIdentity(code, null); window.SetLocalCodecs(decoders);
        ConnectionQuality? effectiveQuality = quality;
        bool effectivePreserveCodec = preserveCodec;
        if (effectiveQuality is null)
        {
            var savedQuality = console?.SavedDeviceQuality(code);
            if (savedQuality is not null)
            {
                effectiveQuality = savedQuality;
                effectivePreserveCodec = true;
            }
            else if (!Isolated)
            {
                effectiveQuality = UserPreferences.Current.DefaultQuality;
            }
        }
        var session = new Session(code, pairing, window) { Temporary = temporary, Quality = CodecPolicy.ForConnection(effectiveQuality, decoders, effectivePreserveCodec) }; sessions.Add(code, session);
        window.ControlSettingsChanged += () =>
        {
            if (!session.Closed && session.Temporary is null && !Isolated && !AutomationLease.Active && !string.IsNullOrWhiteSpace(session.HostKey))
                controlPreferences.Remember(WindowSizePreferences.KeyForDevice(session.HostKey), window.ControlSettings);
        };
        window.BindCorePresenter = (route, stream, presenterPtr, epoch) =>
        {
            if (!session.Closed && core is not null) core.BindPresenter(route, stream, presenterPtr, epoch);
        };
        window.RequestCore = (expectedRoute, payload) =>
        {
            if (session.Closed || session.Route != expectedRoute || core is null || window.SessionId == 0) throw new OperationCanceledException("The target session changed.");
            return core.RequestAsync(payload);
        };
        window.RemoteViewRequested += streams =>
        {
            if (!session.Closed && window.SessionId != 0)
                core?.Send(new { op = "command", command = new { cmd = "view", sid = window.SessionId, streams } });
        };
        window.RemoteAction += action =>
        {
            if (session.Closed) return;
            if (window.SessionId != 0 && action is ("cursor-mode-changed" or "cursor-baseline" or "cursor-metadata"))
            {
                if (action == "cursor-baseline") session.CursorSource.HasBaseline = true;
                if (session.CursorSource.Reconcile(window.DrawCursorOnHost, window.SeparateVisibleCursor, action == "cursor-mode-changed"))
                {
                    SendStreamSettings(session);
                    if (session.CursorSource.Draw) _ = ProbeCursorSourceAsync(session);
                }
            }
            if (action == "cursor-capture-failed" && window.SessionId != 0) RevertCursorSource(session, session.CursorSource.Revision, true);
            if (action.StartsWith("quality:", StringComparison.Ordinal) && window.SessionId != 0)
            {
                using var qualityJson = JsonDocument.Parse(action[8..]); var q = qualityJson.RootElement;
                session.Quality = new ConnectionQuality("自定义", q.GetProperty("fps").GetInt32(), q.GetProperty("bitrateKbps").GetInt32(), q.GetProperty("maxShort").GetInt32(), "", q.GetProperty("adaptive").GetBoolean(), q.TryGetProperty("codec", out var requestedCodec) ? requestedCodec.GetString()! : session.Quality.Codec);
                SendStreamSettings(session);
                QueueQualitySave(session);
            }
            if (action == "console") OpenConsole();
            if (action == "reconnect" && !session.Connecting)
            {
                if (window.SessionId != 0) window.NoteConnectionLost();
                _ = ConnectSessionAsync(session);
            }
            if (action == "stopRetry" && session.RetryScheduled)
            {
                session.RetryScheduled = false; ++session.RetryGeneration;
                window.ShowRetryStatus(() => L.Text("已停止自动重试。窗口将保持打开。", "Automatic retries stopped. This window will stay open."), retry: true);
                Changed?.Invoke();
            }
            if (action == "editPairing")
            {
                OpenConsole(); console?.EditConnection(session.Code, session.Temporary is not null);
            }
            if (action == "keyframe" && window.SessionId != 0) core?.Send(new { op = "command", command = new { cmd = "keyframe", sid = window.SessionId, stream = window.ActiveVideoStream } });
            if (action.StartsWith("keyframe:", StringComparison.Ordinal) && uint.TryParse(action[9..], out uint requestedStream) && requestedStream < 8 && window.SessionId != 0)
                core?.Send(new { op = "command", command = new { cmd = "keyframe", sid = window.SessionId, stream = requestedStream } });
            if (action.StartsWith("display:", StringComparison.Ordinal) && byte.TryParse(action[8..], out byte display) && window.SessionId != 0)
            {
                core?.SendReleaseAll(session.Route);
                core?.Send(new { op = "command", command = new { cmd = "display", sid = window.SessionId, index = display } });
            }
            if (action.StartsWith("configureDisplay:", StringComparison.Ordinal) && window.SessionId != 0)
            {
                using var cfgJson = JsonDocument.Parse(action["configureDisplay:".Length..]);
                var cfg = cfgJson.RootElement;
                byte targetIndex = (byte)Math.Clamp(cfg.GetProperty("index").GetInt32(), 0, 255);
                int? width = cfg.TryGetProperty("width", out var wProp) && wProp.ValueKind == JsonValueKind.Number ? wProp.GetInt32() : null;
                int? height = cfg.TryGetProperty("height", out var hProp) && hProp.ValueKind == JsonValueKind.Number ? hProp.GetInt32() : null;
                int? scalePercent = cfg.TryGetProperty("scalePercent", out var sProp) && sProp.ValueKind == JsonValueKind.Number ? sProp.GetInt32() : null;
                core?.SendReleaseAll(session.Route);
                core?.Send(new { op = "command", command = new { cmd = "configureDisplay", sid = window.SessionId, index = targetIndex, width, height, scalePercent } });
            }
            if (action.StartsWith("audio:", StringComparison.Ordinal) || action.StartsWith("volume:", StringComparison.Ordinal))
            {
                if (action.StartsWith("audio:", StringComparison.Ordinal)) session.Audio = action == "audio:on";
                else if (double.TryParse(action[7..], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double volume)) session.Volume = Math.Clamp(volume, 0, 1);
                if (!Isolated && window.SessionId != 0) core?.Send(new { op = "audio", window = session.Route, enabled = session.Audio, volume = session.Volume });
            }
            if (action.StartsWith("mic:", StringComparison.Ordinal))
            {
                session.Mic = action == "mic:on";
                if (!Isolated && window.SessionId != 0) _ = SetMicrophoneAsync(session);
            }
        };
        window.Closed += (_, _) => CloseSession(session);
        window.Activate(); Changed?.Invoke();
        try { await window.Ready; session.Preparing = false; await ConnectSessionAsync(session); }
        catch (Exception error) { if (!session.Closed) { window.SetSessionStatus(DesktopRetryPolicy.Describe(error.Message).Message); } }
        finally { session.Preparing = false; }
    }
    private void QueueQualitySave(Session session)
    {
        if (session.Temporary is not null || Isolated || core is null || session.HostKey is null) return;
        var client = core; string code = session.Code, hostKey = session.HostKey; var q = session.Quality;
        qualitySaves = SaveAfterAsync(qualitySaves);
        _ = qualitySaves.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        async Task SaveAfterAsync(Task previous)
        {
            try { await previous; } catch { /* The previous error was already reported. */ }
            try
            {
                await client.RequestAsync(new { op = "saveQuality", code, hostKey, quality = new { fps = q.Fps, bitrateKbps = q.BitrateKbps, maxShort = q.MaxShort, adaptive = q.Adaptive, codec = q.Codec } });
                await RefreshDevicesAsync();
            }
            catch (Exception error) { Error?.Invoke(L.Text("画质已发送，但保存失败：", "Quality settings sent but could not be saved: ") + error.Message); throw; }
        }
    }
    private async Task FlushQualitySavesAsync()
    {
        foreach (var session in sessions.Values.ToArray()) session.Window.FlushQuality();
        while (true) { var pending = qualitySaves; await pending; if (ReferenceEquals(pending, qualitySaves)) return; }
    }
    private void SendStreamSettings(Session session) => core?.Send(new { op = "command", command = new { cmd = "settings", sid = session.Window.SessionId, settings = session.Quality.StreamSettings(session.CursorSource.Draw) } });
    private void RevertCursorSource(Session session, long revision, bool captureFailed)
    {
        if (!session.CursorSource.Revert(revision)) return;
        SendStreamSettings(session);
        core?.Send(new { op = "command", command = new { cmd = "keyframe", sid = session.Window.SessionId, stream = session.Window.ActiveVideoStream } });
        session.Window.NotifyCursorCaptureReverted(captureFailed);
    }
    private async Task ProbeCursorSourceAsync(Session session)
    {
        ulong route = session.Route; uint sid = session.Window.SessionId; long revision = session.CursorSource.Revision;
        bool Current() => !session.Closed && session.Route == route && session.ClosedRoute != route &&
            session.Window.SessionId == sid && session.CursorSource.Revision == revision;
        CursorFrameProbe? probe = null;
        try
        {
            // Let pre-switch packets drain. Even a static desktop can answer one explicit refresh.
            await Task.Delay(500, session.Stop.Token);
            if (!Current()) return;
            uint stream = session.Window.ActiveVideoStream;
            probe = new CursorFrameProbe(route, stream);
            Volatile.Write(ref session.CursorProbe, probe);
            core?.Send(new { op = "command", command = new { cmd = "keyframe", sid, stream } });
            await Task.Delay(2000, session.Stop.Token);
            if (!Current()) return;
            // An earlier pre-switch keyframe arriving right after the initial drain must not
            // mask a subsequent host cursor-capture stall: if live frames are not actively
            // flowing, verify responsiveness with one post-switch keyframe check.
            if (!probe.Streaming(Environment.TickCount64))
            {
                var confirm = new CursorFrameProbe(route, stream);
                Volatile.Write(ref session.CursorProbe, confirm);
                probe = confirm;
                core?.Send(new { op = "command", command = new { cmd = "keyframe", sid, stream } });
                await Task.Delay(2000, session.Stop.Token);
                if (Current() && !confirm.RepliedOrStreaming(Environment.TickCount64))
                    RevertCursorSource(session, revision, false);
            }
        }
        catch (OperationCanceledException) when (session.Stop.IsCancellationRequested) { }
        finally { if (probe is not null) Interlocked.CompareExchange(ref session.CursorProbe, null, probe); }
    }
    private void CancelPendingOutgoingByIncomingControl()
    {
        bool changed = false;
        foreach (var session in sessions.Values.ToArray())
        {
            if (session.Closed || session.Window.SessionId != 0 || (!session.Connecting && !session.RetryScheduled)) continue;
            session.RetryScheduled = false; ++session.RetryGeneration;
            if (session.Route != 0)
            {
                routes.TryRemove(session.Route, out _);
                core?.Send(new { op = "closeWindow", window = session.Route });
                session.ClosedRoute = session.Route;
            }
            session.Connecting = false;
            session.Window.ShowRetryStatus(() => DeviceControlPolicy.IncomingControlBlockedMessage, retry: false);
            changed = true;
        }
        foreach (var terminal in terminals.ToArray()) terminal.StopPendingByIncomingControl();
        if (changed) Changed?.Invoke();
    }
    private async Task ConnectSessionAsync(Session session, bool autoRetry = false)
    {
        if (session.Closed || session.Preparing || session.Connecting || core is null) return;
        if (OutgoingBlockReason(session.Code) is not null)
        {
            session.RetryScheduled = false; ++session.RetryGeneration;
            session.Window.ShowRetryStatus(OutgoingControlBlocked
                ? () => DeviceControlPolicy.IncomingControlBlockedMessage
                : () => DeviceControlPolicy.SelfControlBlockedMessage, retry: false);
            Changed?.Invoke();
            return;
        }
        session.Connecting = true; session.RetryScheduled = false; ++session.RetryGeneration;
        if (session.Route != 0) { routes.TryRemove(session.Route, out _); core.Send(new { op = "closeWindow", window = session.Route }); }
        session.Window.SessionId = 0; session.Window.ShowRetryStatus(() => L.Text("正在连接…", "Connecting…"));
        ulong route = (ulong)Interlocked.Increment(ref nextRoute); session.Route = route; routes[route] = session;
        session.CursorSource.Reset();
        Volatile.Write(ref session.CursorProbe, null);
        try
        {
            session.Window.SetRequestedQuality(session.Quality);
            await session.Window.PrepareConnectionVideoAsync(route);
            if (session.Closed || session.Route != route || session.ClosedRoute == route) return;
            await core.RequestAsync(TemporaryControl.Request(route, session.Code, session.Temporary, session.Pairing,
                session.Fresh, autoRetry, session.Quality.StreamSettings(session.CursorSource.Draw), !Isolated && session.Window.PrivacyWanted));
        }
        catch (Exception error)
        {
            if (!session.Closed && session.Route == route && session.ClosedRoute != route)
            {
                ScheduleRetry(session, error.Message);
            }
        }
        finally { if (session.Route == route) session.Connecting = false; Changed?.Invoke(); }
    }
    private void ScheduleRetry(Session session, string reason, bool automatic = true)
    {
        if (session.Closed || session.RetryScheduled) return;
        var problem = DesktopRetryPolicy.Describe(reason);
        if (!automatic || !problem.CanRetry || session.Attempt >= 30)
        {
            bool exhausted = session.Attempt >= 30;
            session.Window.ShowRetryStatus(() => problem.Message + (exhausted ? L.Text("\n已达到自动重试次数上限。", "\nThe automatic retry limit has been reached.") : ""),
                retry: !problem.EditConnection, edit: problem.EditConnection);
            return;
        }
        int generation = ++session.RetryGeneration;
        int delay = problem.DelaySeconds(++session.Attempt);
        session.RetryScheduled = true;
        session.Window.ShowRetryStatus(() => problem.Message, retry: true, stop: true);
        _ = CountDownAsync();
        async Task CountDownAsync()
        {
            long deadline = Environment.TickCount64 + delay * 1000;
            try
            {
                while (!session.Closed && session.RetryScheduled && generation == session.RetryGeneration)
                {
                    long remaining = deadline - Environment.TickCount64;
                    if (remaining <= 0) { await ConnectSessionAsync(session, autoRetry: true); return; }
                    session.Window.SetRetryCountdown(() => problem.Message, (int)((remaining + 999) / 1000));
                    await Task.Delay((int)Math.Min(remaining, 1000), session.Stop.Token);
                }
            }
            catch (OperationCanceledException) when (session.Stop.IsCancellationRequested) { }
        }
    }
    private void CloseSession(Session session)
    {
        if (session.Closed) return;
        session.Window.FlushQuality();
        session.Temporary?.Reset();
        session.Closed = true; session.Stop.Cancel(); sessions.Remove(session.Code); routes.TryRemove(session.Route, out _);
        core?.Send(new { op = "closeWindow", window = session.Route }); Changed?.Invoke();
    }
    internal async Task CloseConsoleAsync()
    {
        await DisconnectOutgoingAsync();
        ServerConnected = false;
        SetDeviceMetadataConnection(false);
        if (core is not null) await core.RequestAsync(new { op = "closeConsole" });
    }
    private async Task DisconnectOutgoingAsync()
    {
        await FlushQualitySavesAsync();
        await controlPreferences.FlushAsync();
        foreach (var terminal in terminals.ToArray()) await CloseTerminalAsync(terminal);
        foreach (var session in sessions.Values.ToArray()) { session.Window.CloseWithoutConfirmation(); await session.Window.Released; }
    }
    internal async Task DisconnectDeviceAsync(string code)
    {
        foreach (var terminal in terminals.Where(t => t.Code == code).ToArray())
            await CloseTerminalAsync(terminal);
        if (sessions.TryGetValue(code, out var session) && !session.Closed)
        {
            session.Window.FlushQuality();
            session.Window.CloseWithoutConfirmation();
            await session.Window.Released;
        }
        Changed?.Invoke();
        DeviceMetadataChanged?.Invoke();
    }
    internal async Task<TerminalPane> ConnectTerminalAsync(string code, string? pairing, TemporaryControl? temporary = null)
    {
        if (core is null) throw new InvalidOperationException(L.Text("请先加载现有配置", "Load an existing configuration first"));
        CheckTemporaryControl(temporary);
        if (OutgoingBlockReason(code) is { } blocked) throw new InvalidOperationException(blocked);
        OpenConsole();
        var terminal = new TerminalPane(core, () => (ulong)Interlocked.Increment(ref nextRoute), code, pairing, temporary, () => console is not null && console.IsForeground);
        terminals.Add(terminal); terminal.Connected += TerminalConnected; terminal.Changed += TerminalChanged;
        terminal.CloseRequested += () => _ = CloseTerminalAsync(terminal);
        terminal.FullscreenRequested += () => console?.ToggleTerminalFullscreen();
        console?.ShowTerminal(terminal); Changed?.Invoke();
        try { await terminal.Ready; await terminal.ConnectAsync(); }
        catch (Exception error) { Error?.Invoke(DesktopRetryPolicy.Describe(error.Message).Message); }
        return terminal;
    }
    private void TerminalConnected(TemporaryControl? temporary)
    {
        if (temporary is null) _ = RefreshDevicesAsync();
        else console?.TemporaryConnectionStarted(temporary);
    }
    private void TerminalChanged() => Changed?.Invoke();
    private async Task CloseTerminalAsync(TerminalPane terminal)
    {
        if (!terminals.Remove(terminal)) return;
        terminal.Connected -= TerminalConnected; terminal.Changed -= TerminalChanged; console?.RemoveTerminal(terminal);
        await terminal.DisposeAsync(); Changed?.Invoke();
    }
    internal async Task<TerminalPane> OpenTerminalForTestAsync(string code, string pairing)
    {
        if (!Isolated || core is null) throw new InvalidOperationException("Terminal probe is isolated only");
        await core.RequestAsync(new { op = "remoteTerminal", on = true });
        return await ConnectTerminalAsync(code, pairing);
    }
    internal Task CloseTerminalForTestAsync(TerminalPane terminal)
    {
        if (!Isolated) throw new InvalidOperationException("Terminal probe is isolated only");
        return CloseTerminalAsync(terminal);
    }
    internal async Task<JsonElement> DevicesAsync() => core is null
        ? throw new InvalidOperationException(L.Text("核心尚未就绪，无法读取设备列表", "The connection service is still starting. The device list is unavailable."))
        : await core.RequestAsync(new { op = "devices" });
    internal async Task RefreshDevicesAsync(string? forgottenCode = null) { if (console is not null) await console.RefreshDevicesAsync(forgottenCode); }
    internal async Task VerifyDeviceEditForTestAsync(string code, bool forget = false)
    {
        if (!Isolated) throw new InvalidOperationException("Device edit test is isolated only");
        JsonElement original = (await DevicesAsync()).EnumerateArray().First(d => d.GetProperty("code").GetString() == code);
        string? key = original.TryGetProperty("hostKey", out var hostKey) && hostKey.ValueKind == JsonValueKind.String ? hostKey.GetString() : null;
        if (forget)
        {
            await EditDeviceAsync(code, key, null, true);
            if ((await DevicesAsync()).EnumerateArray().Any(d => d.GetProperty("code").GetString() == code)) throw new InvalidOperationException("Device removal was not persisted");
            return;
        }
        string? previous = original.TryGetProperty("alias", out var alias) && alias.ValueKind == JsonValueKind.String ? alias.GetString() : null;
        await EditDeviceAsync(code, key, "UI 验收", false);
        JsonElement renamed = (await DevicesAsync()).EnumerateArray().First(d => d.GetProperty("code").GetString() == code);
        if (renamed.GetProperty("alias").GetString() != "UI 验收") throw new InvalidOperationException("Alias was not saved");
        var before = System.Text.Json.Nodes.JsonNode.Parse(original.GetRawText())!.AsObject();
        var after = System.Text.Json.Nodes.JsonNode.Parse(renamed.GetRawText())!.AsObject(); before.Remove("alias"); after.Remove("alias");
        if (!System.Text.Json.Nodes.JsonNode.DeepEquals(before, after)) throw new InvalidOperationException("Alias edit changed other device fields");
        await EditDeviceAsync(code, key, previous, false);
    }
    internal async Task EditDeviceAsync(string code, string? hostKey, string? alias, bool forget)
    {
        if (core is null) throw new InvalidOperationException(L.Text("设备服务尚未就绪", "The device service is still starting"));
        await core.RequestAsync(new { op = "editDevice", code, hostKey, alias, forget });
        if (forget) ForgetDeviceSnapshot(code);
        if (forget && !Isolated && !AutomationLease.Active)
        {
            string pinKey = UserPreferences.PinKey(ConfigPath, code, hostKey);
            if (UserPreferences.Current.PinRank(pinKey) != int.MaxValue)
            {
                try { await UserPreferences.SaveAsync(p => p.WithPin(pinKey, false)); }
                catch (Exception error) { Error?.Invoke(L.Text("设备已移除，但置顶记录清理失败：", "Device removed but its pin could not be cleared: ") + error.Message); }
            }
        }
        await RefreshDevicesAsync(forget ? code : null);
    }
    internal async Task<(string Code, string Pairing)> ReadPairingAsync(bool keepVisible)
    {
        if (core is null) throw new InvalidOperationException(L.Text("本机服务尚未就绪", "The local service is still starting"));
        bool wasVisible = pairingVisible;
        if (keepVisible) pairingVisible = true;
        var completion = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Receive(JsonElement value)
        {
            if (value.GetProperty("code").ValueKind == JsonValueKind.Number && value.GetProperty("pairing").ValueKind == JsonValueKind.String)
                completion.TrySetResult((value.GetProperty("code").GetUInt32().ToString("000000"), value.GetProperty("pairing").GetString()!));
        }
        HostChanged += Receive;
        try { await core.RequestAsync(new { op = "host", reveal = true }); return await completion.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch { pairingVisible = wasVisible; throw; }
        finally { HostChanged -= Receive; if (!pairingVisible) RevealPairing(false); }
    }
    internal void RevealPairing(bool reveal) { pairingVisible = reveal; if (!reveal) HostPairing = null; core?.Send(new { op = "host", reveal }); }
    internal async Task CloseConsoleWindowForTestAsync()
    {
        var owned = console; if (owned is null) return;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        owned.Closed += (_, _) => done.TrySetResult(); owned.CloseForTest(); await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
    internal async Task VerifyInputTransportForTestAsync()
    {
        if (!Isolated || core is null) throw new InvalidOperationException("Input recorder is test-only");
        var session = sessions.Values.First(); int start = observedInputs.Count;
        foreach (var (code, down) in new[] { ("ControlLeft", true), ("KeyA", true), ("KeyA", false), ("ControlLeft", false) })
            core.Send(new { op = "input", window = session.Route, @event = new { type = "key", code, down } });
        core.Send(new { op = "input", window = session.Route, @event = new { type = "mouseMove", x = 0.5, y = 0.5, stream = 0 } });
        foreach (string button in new[] { "back", "forward", "left" }) foreach (bool down in new[] { true, false })
            core.Send(new { op = "input", window = session.Route, @event = new { type = "mouseButton", button, down } });
        core.Send(new { op = "input", window = session.Route, @event = new { type = "releaseAll" } });
        var until = DateTime.UtcNow.AddSeconds(8);
        while (observedInputs.Skip(start).Count(x => x.GetProperty("type").GetString() == "key") < 4 || observedInputs.Skip(start).Count(x => x.GetProperty("type").GetString() == "mouseButton") < 6)
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("Encrypted input transport did not reach the test injector");
            await Task.Delay(20);
        }
        string[] keys = observedInputs.Skip(start).Where(x => x.GetProperty("type").GetString() == "key").Select(x => x.GetProperty("code").GetString() + ":" + x.GetProperty("down").GetBoolean()).ToArray();
        if (!keys.SequenceEqual(new[] { "ControlLeft:True", "KeyA:True", "KeyA:False", "ControlLeft:False" })) throw new InvalidOperationException("Input edges were reordered");
    }
    internal async Task VerifyDeviceRecoveryForTestAsync()
    {
        var window = sessions.Values.First().Window;
        var before = window.Stats;
        if (!window.ResetDevice()) throw new InvalidOperationException("Device reset request rejected");
        var until = DateTime.UtcNow.AddSeconds(15);
        while (window.Stats.DeviceGeneration <= before.DeviceGeneration || window.Stats.Frames < before.Frames + 10)
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("Device recovery did not resume real video: " + window.Diagnostic);
            await Task.Delay(30);
        }
    }
    internal async Task<int> VerifyCancellationForTestAsync(string code, string pairing)
    {
        if (!Isolated || core is null) throw new InvalidOperationException("Cancellation probe is test-only");
        foreach (var session in sessions.Values.ToArray()) { session.Window.CloseWithoutConfirmation(); await session.Window.Released; }
        int cancelled = 0;
        for (int i = 0; i < 8; ++i)
        {
            ulong route = (ulong)Interlocked.Increment(ref nextRoute);
            var task = core.RequestAsync(new { op = "connect", window = route, code, options = new { pairing, audio = false } });
            core.Send(new { op = "closeWindow", window = route });
            try { await task; }
            catch (InvalidOperationException error) when (error.Message.Contains("cancel", StringComparison.OrdinalIgnoreCase)) { ++cancelled; }
        }
        if (cancelled == 0) throw new InvalidOperationException("Cancellation path was not exercised");
        return cancelled;
    }
    internal void ReportError(string error) { OpenConsole(); Error?.Invoke(error); }
    internal bool ExitOnConsoleCloseForTest { get; set; }
    internal static string? FindExistingConfiguration()
    {
        try
        {
            if (Environment.GetCommandLineArgs().Contains("--development"))
            {
                string profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Airhand", "WinUI-Dev", "config.toml");
                return File.Exists(profile) ? profile : null;
            }
            string? image = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\Airhand", "ImagePath", null) as string;
            if (string.IsNullOrWhiteSpace(image)) image = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Airhand", "UserInstall", null) as string;
            if (string.IsNullOrWhiteSpace(image)) return null;
            image = Environment.ExpandEnvironmentVariables(image.Trim());
            string executable = image.StartsWith('"') ? image.Split('"')[1] : image.Split(" --", 2)[0].Trim();
            string? directory = Path.GetDirectoryName(executable);
            string path = Path.Combine(directory ?? "", "config.toml");
            return File.Exists(path) ? path : null;
        }
        catch { return null; }
    }
    private async Task PumpTrayAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            uint command = NativeTray.awt_poll(tray!);
            if (command != 0) ui.TryEnqueue(() =>
            {
                if (command == 1) OpenConsole();
                else if (command == 4) _ = RequestLifecycleAsync(exit: true);
                else if (command == 5) _ = ExitAsync(false);
                else if (command == 6) _ = RequestLifecycleAsync(exit: false);
            });
            await Task.Delay(100);
        }
    }
    private void UpdateTrayStatus()
    {
        if (tray is { IsInvalid: false })
            NativeTray.awt_status(tray, SharingStatus, HostControllers);
    }
    internal async Task StopSharingAsync()
    {
        if (core is null || HostControllers == 0) return;
        try { await core.RequestAsync(new { op = "kick" }); }
        catch (Exception error) { ReportError(L.Text("停止共享失败：", "Could not stop sharing: ") + error.Message); }
    }
    internal async Task RequestLifecycleAsync(bool exit)
    {
        if (exiting || lifecycleActionPending) return;
        lifecycleActionPending = true;
        try
        {
            while (true)
            {
                var impact = (Desktop: ActiveDesktops, Terminal: ActiveTerminals, Incoming: HostControllers);
                if (impact == (0, 0, 0u)) break;
                OpenConsole();
                string message = L.Format("将断开你发起的 {0} 个桌面会话、{1} 个终端会话，以及接入本机的 {2} 个控制端。", "This disconnects your outgoing sessions ({0} desktop, {1} terminal) and all controllers connected to this device ({2}).", impact.Desktop, impact.Terminal, impact.Incoming);
                if (ExitStopsHost)
                    message += "\n" + (exit ? L.Text("本机被控服务也将停止。", "The local remote access service will also stop.") : L.Text("本机被控服务将继续运行，可以重新连接。", "The local remote access service will keep running and accept new connections."));
                string action = exit ? L.Text("退出", "Quit") : L.Text("断开连接", "Disconnect");
                if (console is null || !await console.ConfirmLifecycleAsync(action, message)) return;
                if (ActiveDesktops <= impact.Desktop && ActiveTerminals <= impact.Terminal && HostControllers <= impact.Incoming) break;
            }
            if (exit) await ExitAsync(ExitStopsHost);
            else await Task.WhenAll(StopSharingAsync(), DisconnectOutgoingAsync());
        }
        catch (Exception error) { ReportError(L.Text("操作未完成：", "Could not complete the operation: ") + error.Message); }
        finally { lifecycleActionPending = false; }
    }
    private async Task SetMicrophoneAsync(Session session)
    {
        try { if (core is not null) await core.RequestAsync(new { op = "mic", window = session.Route, enabled = session.Mic }); }
        catch (Exception error) { session.Mic = false; Error?.Invoke(error.Message); }
    }
    internal async Task ExitAsync(bool stopHost)
    {
        if (exiting) return;
        exiting = true;
        try
        {
            await FlushQualitySavesAsync();
            await controlPreferences.FlushAsync();
            foreach (var terminal in terminals.ToArray()) await CloseTerminalAsync(terminal);
            if (stopHost && core is not null) await core.RequestAsync(new { op = "exit" });
            exiting = true;
            foreach (var session in sessions.Values.ToArray()) { session.Window.CloseWithoutConfirmation(); await session.Window.Released; }
            stop.Cancel(); if (trayPump is not null) await trayPump;
            if (tray is not null) await Task.Run(tray.Dispose);
            if (core is not null) await core.DisposeAsync();
            if (snapshotCache is not null) await snapshotCache.Pending;
            await TerminalPane.ShutdownAsync();
            await DisplaySwitchLog.StopAsync();
            L.Changed -= UpdateTrayStatus;
            app.ReleaseDevelopmentInstance(); app.Exit();
        }
        catch (Exception error) { exiting = false; OpenConsole(); Error?.Invoke(L.Text("退出未完成：", "Could not exit: ") + error.Message); }
    }
    internal Task RestartAsync() => app.RestartClientAsync();
}
