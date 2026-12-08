using System.Text.Json;

namespace Airhand.WinUI;

internal sealed partial class ClientShell
{
    internal DeviceMetadata DeviceMetadata { get; } = new();
    internal event Action? DeviceMetadataChanged;
    private int watchRevision;
    private string watchSignature = "";
    private bool watchPending;
    private DeviceSnapshotCache? snapshotCache;
    private readonly Dictionary<string, string> snapshotOwners = [];
    private readonly Dictionary<string, string> previewRequests = [];

    private void SyncSnapshotCache(JsonElement devices)
    {
        if (snapshotCache is not { } cache) return;
        var paired = devices.EnumerateArray()
            .Where(d => d.TryGetProperty("hostKey", out var key) && key.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(key.GetString()))
            .ToDictionary(d => d.GetProperty("code").ToString(), d => d.GetProperty("hostKey").GetString()!);
        foreach (var (code, key) in snapshotOwners.ToArray())
            if (!paired.TryGetValue(code, out var current) || current != key || DeviceMetadata.Status(code).State == "unpaired")
                ForgetDeviceSnapshot(code);
        foreach (var (code, key) in paired)
            if (DeviceMetadata.Status(code).State != "unpaired" && snapshotOwners.TryAdd(code, key))
                _ = RestoreAsync(code, key);

        async Task RestoreAsync(string code, string key)
        {
            var snapshot = await cache.ReadAsync(code, key);
            if (snapshot is not null && snapshotOwners.GetValueOrDefault(code) == key &&
                DeviceMetadata.RestoreSnapshot(code, key, snapshot)) DeviceMetadataChanged?.Invoke();
        }
    }
    private void ForgetDeviceSnapshot(string code)
    {
        previewRequests.Remove(code);
        if (snapshotOwners.Remove(code, out var key)) snapshotCache?.Forget(code, key);
    }
    internal bool DeviceWatchPending => watchPending;
    private readonly Dictionary<string, OutgoingDeviceControlState> previewControlStates = [];
    internal bool HasDesktopWindow(string code) => sessions.TryGetValue(code, out var session) && !session.Closed;
    internal bool HasTerminalSession(string code) => terminals.Any(t => t.Code == code && t.Active);
    internal OutgoingDeviceControlState DeviceControlState(string code)
    {
        if (previewControlStates.TryGetValue(code, out var previewState)) return previewState;
        if (sessions.TryGetValue(code, out var session) && !session.Closed)
        {
            if (session.Window.SessionId != 0) return OutgoingDeviceControlState.Controlling;
            if (session.Preparing || session.Connecting || session.RetryScheduled) return OutgoingDeviceControlState.Connecting;
        }
        if (terminals.Any(t => t.Code == code && (t.IsOpen || t.Live))) return OutgoingDeviceControlState.Controlling;
        if (terminals.Any(t => t.Code == code && t.Active)) return OutgoingDeviceControlState.Connecting;
        return OutgoingDeviceControlState.None;
    }
    internal bool FocusDesktopWindow(string code)
    {
        if (!sessions.TryGetValue(code, out var session) || session.Closed) return false;
        session.Window.Activate(); return true;
    }
    internal bool FocusDeviceTerminal(string code)
    {
        if (terminals.LastOrDefault(t => t.Code == code && t.Active) is not { } pane) return false;
        OpenConsole(); console?.ShowTerminal(pane); return true;
    }
    private void SetDeviceMetadataConnection(bool connected)
    {
        DeviceMetadata.SetConnected(connected);
        if (!connected) { ++watchRevision; watchSignature = ""; watchPending = false; previewRequests.Clear(); }
        DeviceMetadataChanged?.Invoke();
    }
    internal void SetHostMetadataForPreview(JsonElement host)
    {
        if (!AutomationLease.Active || core is not null) throw new InvalidOperationException("Core-free guarded preview required.");
        HostSnapshot = host.Clone();
        HostCode = host.ValueKind == JsonValueKind.Object && host.TryGetProperty("code", out var codeProp) && codeProp.ValueKind == JsonValueKind.Number && codeProp.TryGetUInt32(out uint hostCode) ? hostCode : null;
        HostControllers = host.ValueKind == JsonValueKind.Object && host.TryGetProperty("controllers", out var ctlProp) && ctlProp.ValueKind == JsonValueKind.Number && ctlProp.TryGetUInt32(out uint ctlCount) ? ctlCount : 0;
        HostDesktopControllers = DeviceControlPolicy.ReadDesktopControllers(host);
        HostConnected = host.ValueKind == JsonValueKind.Object && host.TryGetProperty("server", out var srvProp) && srvProp.ValueKind == JsonValueKind.Object && srvProp.TryGetProperty("state", out var stProp) && stProp.ValueKind == JsonValueKind.String && stProp.GetString() == "connected";
    }
    internal void SetDeviceControlStateForPreview(string code, OutgoingDeviceControlState state)
    {
        if (!AutomationLease.Active || core is not null) throw new InvalidOperationException("Core-free guarded preview required.");
        if (state == OutgoingDeviceControlState.None) previewControlStates.Remove(code);
        else previewControlStates[code] = state;
        Changed?.Invoke();
        DeviceMetadataChanged?.Invoke();
    }
    internal void UpdateDeviceWatch(JsonElement devices)
    {
        DeviceMetadata.ReplaceDevices(devices);
        SyncSnapshotCache(devices);
        bool renamed = false;
        foreach (var session in sessions.Values)
            if (!session.Closed && session.HostKey is not null)
                renamed |= session.Window.SetDeviceDisplayName(DeviceMetadata.SessionName(session.Code, session.HostKey, session.ReportedName), session.ReportedName);
        if (renamed) Changed?.Invoke();
        DeviceMetadataChanged?.Invoke();
        var client = core;
        if (client is null || Isolated || AutomationLease.Active || !ServerConnected) return;
        var watch = devices.EnumerateArray().Take(50).Where(d => d.TryGetProperty("hostKey", out var k) && k.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(k.GetString()))
            .Select(d => new { code = int.Parse(d.GetProperty("code").ToString(), System.Globalization.CultureInfo.InvariantCulture), hostKey = d.GetProperty("hostKey").GetString(), resume = d.TryGetProperty("resume", out var r) ? r.Clone() : JsonSerializer.SerializeToElement<object?>(null) }).OrderBy(d => d.code).ToArray();
        string signature = JsonSerializer.Serialize(watch); if (watchSignature == signature) return;
        watchSignature = signature; watchPending = true; int revision = ++watchRevision; DeviceMetadata.ResetPreviewRequests();
        foreach (var (code, identity) in previewRequests)
            if (sessions.TryGetValue(code, out var session) && session.HostKey == identity) session.NeedsSnapshot = true;
        previewRequests.Clear();
        _ = SubscribeAsync();
        async Task SubscribeAsync()
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    await Task.Delay(attempt == 0 ? 400 : 1500, stop.Token);
                    if (revision != watchRevision || core != client || !ServerConnected || console is null) return;
                    await client.RequestAsync(new { op = "watchDevices", devices = watch });
                    if (revision == watchRevision) { watchPending = false; DeviceMetadata.ResetPreviewRequests(); RequestConnectedSnapshots(); DeviceMetadataChanged?.Invoke(); } return;
                }
                catch (OperationCanceledException) { return; }
                catch (Exception error) { if (attempt == 2 && revision == watchRevision) { watchPending = false; watchSignature = ""; DeviceMetadata.ResetPreviewRequests(); DeviceMetadataChanged?.Invoke(); Error?.Invoke("设备状态订阅失败：" + error.Message); } }
            }
        }
    }
    private void RequestConnectedSnapshots()
    {
        if (AutomationLease.Active || Isolated || !ServerConnected || watchPending || core is not { } client) return;
        foreach (var session in sessions.Values)
        {
            if (previewRequests.Count >= 4) break;
            string code = session.Code;
            if (!session.NeedsSnapshot || session.Closed || session.HostKey is not { Length: > 0 } identity ||
                DeviceMetadata.SnapshotIdentity(code) != identity || DeviceMetadata.Status(code) is not { State: "online", Preview: true } ||
                previewRequests.ContainsKey(code)) continue;
            DeviceMetadata.RetryPreview(code);
            if (!DeviceMetadata.BeginPreview(code)) continue;
            session.NeedsSnapshot = false;
            snapshotOwners[code] = identity;
            previewRequests.Add(code, identity);
            _ = RequestAsync(code, watchRevision);
        }
        async Task RequestAsync(string code, int revision)
        {
            try { await client.RequestAsync(new { op = "devicePreview", code = int.Parse(code, System.Globalization.CultureInfo.InvariantCulture) }); }
            catch (Exception) when (revision != watchRevision) { }
            catch (Exception) { previewRequests.Remove(code); DeviceMetadata.PreviewFailed(code); DeviceMetadataChanged?.Invoke(); }
        }
    }
    private void ReceiveDevicePreview(JsonElement value)
    {
        string code = value.GetProperty("code").ToString();
        if (watchPending || !previewRequests.Remove(code, out var key) || DeviceMetadata.SnapshotIdentity(code) != key) return;
        var previous = DeviceMetadata.Snapshot(code);
        if (DeviceMetadata.ApplyPreview(code, value.GetProperty("preview")))
        {
            if (DeviceMetadata.Snapshot(code) is { } snapshot && !ReferenceEquals(previous, snapshot)) snapshotCache?.Save(code, key, snapshot);
            DeviceMetadataChanged?.Invoke();
        }
        RequestConnectedSnapshots();
    }
    internal Task RevokePairingAsync(PairedController pairing)
    {
        if (!pairing.IsCurrent(HostSnapshot)) throw new InvalidOperationException("所选配对已变化，请重新选择。");
        return core?.RequestAsync(new { op = "revokePairing", key = pairing.Key, since = pairing.Since }) ?? throw new InvalidOperationException("本机被控端不可用。");
    }
}
