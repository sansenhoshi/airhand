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
    private readonly HashSet<string> restoreInFlight = [], restoreNetworkPending = [];
    private readonly Dictionary<string, long> restoreCooldown = [];
    private readonly Dictionary<string, int> previewBackoffs = [], unpairedConfirmations = [];
    private string snapshotMigrationSignature = "";

    private void SyncSnapshotCache(JsonElement devices)
    {
        if (snapshotCache is not { } cache) return;
        var paired = devices.EnumerateArray()
            .Where(d => d.TryGetProperty("hostKey", out var key) && key.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(key.GetString()))
            .ToDictionary(d => d.GetProperty("code").ToString(), d => d.GetProperty("hostKey").GetString()!);
        foreach (var (code, key) in snapshotOwners.ToArray())
        {
            if (!paired.TryGetValue(code, out var current) || current == key) continue;
            // A genuine identity change removes the old image; an absent/degraded device never does.
            snapshotOwners.Remove(code); previewRequests.Remove(code);
            if (!DeviceMetadata.HasIdentity(key)) cache.Forget(key);
        }
        if (paired.Count != 0)
        {
            string signature = string.Join("|", paired.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + ":" + pair.Value));
            if (signature != snapshotMigrationSignature)
            {
                snapshotMigrationSignature = signature;
                cache.Migrate(paired.Select(pair => (pair.Key, pair.Value)));
            }
        }
        foreach (var (code, _) in paired)
            if (DeviceMetadata.Status(code).State != "unpaired") RestoreDeviceSnapshot(code);
    }
    // Disk first, network only when the disk has no image and the device is online and willing to preview.
    internal void RestoreDeviceSnapshot(string code)
    {
        if (snapshotCache is not { } cache || AutomationLease.Active || Isolated) return;
        if (DeviceMetadata.Snapshot(code) is not null || DeviceMetadata.Status(code).State == "unpaired") return;
        if (DeviceMetadata.SnapshotIdentity(code) is not { Length: > 0 } identity) return;
        if (restoreCooldown.GetValueOrDefault(code) > Environment.TickCount64 || !restoreInFlight.Add(code)) return;
        _ = RestoreAsync();
        async Task RestoreAsync()
        {
            try
            {
                var snapshot = await cache.ReadAsync(identity);
                if (snapshot is not null)
                {
                    if (DeviceMetadata.SnapshotIdentity(code) == identity && DeviceMetadata.RestoreSnapshot(code, identity, snapshot))
                    {
                        snapshotOwners[code] = identity; restoreNetworkPending.Remove(code); previewBackoffs.Remove(code);
                        DeviceMetadataChanged?.Invoke();
                    }
                    return;
                }
                restoreCooldown[code] = Environment.TickCount64 + 2000;
                if (exiting || DeviceMetadata.Snapshot(code) is not null) return;
                restoreNetworkPending.Add(code);
                RequestDeviceSnapshotIfNeeded(code);
            }
            finally { restoreInFlight.Remove(code); }
        }
    }
    private void ForgetDeviceSnapshot(string code)
    {
        previewRequests.Remove(code); restoreNetworkPending.Remove(code); previewBackoffs.Remove(code); unpairedConfirmations.Remove(code);
        string? key = snapshotOwners.Remove(code, out var owned) ? owned : DeviceMetadata.SnapshotIdentity(code);
        DeviceMetadata.ForgetDevice(code);
        if (!string.IsNullOrWhiteSpace(key) && !DeviceMetadata.HasIdentity(key)) snapshotCache?.Forget(key);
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
        session.Window.Activate();
        return session.Window.SessionId != 0 || session.Preparing || session.Connecting || session.RetryScheduled;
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
    internal void UpdateDeviceWatch(JsonElement devices, JsonElement loaded)
    {
        DeviceMetadata.ReplaceDevices(loaded);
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
        string signature = JsonSerializer.Serialize(watch.Select(d => new { d.code, d.hostKey })); if (watchSignature == signature) return;
        watchSignature = signature; watchPending = true; int revision = ++watchRevision; DeviceMetadata.ResetPreviewRequests();
        var dropped = previewRequests.Keys.ToArray();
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
                    if (revision == watchRevision)
                    {
                        watchPending = false; DeviceMetadata.ResetPreviewRequests(); RequestConnectedSnapshots();
                        // Resubscribing dropped in-flight requests; unlike the native side, ask again after the new watch is accepted.
                        foreach (string code in dropped) RequestDeviceSnapshotIfNeeded(code);
                        foreach (string code in restoreNetworkPending.ToArray()) RequestDeviceSnapshotIfNeeded(code);
                        DeviceMetadataChanged?.Invoke();
                    }
                    return;
                }
                catch (OperationCanceledException) { return; }
                catch (Exception error) { if (attempt == 2 && revision == watchRevision) { watchPending = false; watchSignature = ""; DeviceMetadata.ResetPreviewRequests(); DeviceMetadataChanged?.Invoke(); Error?.Invoke(L.Format("设备状态订阅失败：{0}", "Could not subscribe to device status: {0}", error.Message)); } }
            }
        }
    }
    internal void RequestDeviceSnapshotIfNeeded(string code)
    {
        if (AutomationLease.Active || Isolated || !ServerConnected || watchPending || core is not { } client) return;
        if (DeviceMetadata.Snapshot(code) is not null || previewRequests.ContainsKey(code)) return;
        if (DeviceMetadata.SnapshotIdentity(code) is not { Length: > 0 } identity) return;
        if (DeviceMetadata.Status(code) is not { State: "online", Preview: true }) return;
        DeviceMetadata.RetryPreview(code);
        if (!DeviceMetadata.BeginPreview(code)) return;
        snapshotOwners[code] = identity;
        previewRequests.Add(code, identity);
        _ = SendPreviewRequestAsync(client, code, watchRevision);
    }
    private async Task SendPreviewRequestAsync(CoreClient client, string code, int revision)
    {
        try { await client.RequestAsync(new { op = "devicePreview", code = int.Parse(code, System.Globalization.CultureInfo.InvariantCulture) }); }
        catch (Exception) when (revision != watchRevision) { }
        catch (Exception) { previewRequests.Remove(code); DeviceMetadata.PreviewFailed(code); DeviceMetadataChanged?.Invoke(); }
    }
    private void RequestConnectedSnapshots()
    {
        if (AutomationLease.Active || Isolated || !ServerConnected || watchPending || core is not { } client) return;
        foreach (var session in sessions.Values)
        {
            if (previewRequests.Count >= 4) break;
            string code = session.Code;
            if (session.Temporary is not null || !session.NeedsSnapshot || session.Closed || session.HostKey is not { Length: > 0 } identity ||
                DeviceMetadata.SnapshotIdentity(code) != identity || DeviceMetadata.Status(code) is not { State: "online", Preview: true } ||
                previewRequests.ContainsKey(code)) continue;
            DeviceMetadata.RetryPreview(code);
            if (!DeviceMetadata.BeginPreview(code)) continue;
            session.NeedsSnapshot = false;
            snapshotOwners[code] = identity;
            previewRequests.Add(code, identity);
            _ = SendPreviewRequestAsync(client, code, watchRevision);
        }
    }
    private void ReceiveDevicePreview(JsonElement value)
    {
        string code = value.GetProperty("code").ToString();
        if (watchPending || !previewRequests.Remove(code, out var key) || DeviceMetadata.SnapshotIdentity(code) != key) return;
        var previous = DeviceMetadata.Snapshot(code);
        var previewProp = value.GetProperty("preview");
        if (previewProp.ValueKind != JsonValueKind.Object)
        {
            // 服务端 5s 冷却限流返回空时，保留已有缓存并按指数退避重试（5s→10s→20s→40s→60s 上限）
            if (previous is null && DeviceMetadata.Status(code) is { State: "online", Preview: true })
            {
                int streak = Math.Min(previewBackoffs.GetValueOrDefault(code) + 1, 5);
                previewBackoffs[code] = streak;
                int seconds = Math.Min(5 * (1 << (streak - 1)), 60), rev = watchRevision;
                _ = RetryLaterAsync();
                async Task RetryLaterAsync()
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(seconds), stop.Token); } catch (OperationCanceledException) { return; }
                    if (!exiting && rev == watchRevision && DeviceMetadata.Snapshot(code) is null)
                        RequestDeviceSnapshotIfNeeded(code);
                }
            }
            return;
        }
        if (DeviceMetadata.ApplyPreview(code, previewProp))
        {
            previewBackoffs.Remove(code); restoreNetworkPending.Remove(code);
            if (DeviceMetadata.Snapshot(code) is { } snapshot && !ReferenceEquals(previous, snapshot)) snapshotCache?.Save(key, snapshot);
            DeviceMetadataChanged?.Invoke();
        }
        RequestConnectedSnapshots();
    }
    internal Task RevokePairingAsync(PairedController pairing)
    {
        if (!pairing.IsCurrent(HostSnapshot)) throw new InvalidOperationException(L.Text("所选配对已变化，请重新选择。", "The selected pairing has changed. Select it again."));
        return core?.RequestAsync(new { op = "revokePairing", key = pairing.Key, since = pairing.Since }) ?? throw new InvalidOperationException(L.Text("本机被控端不可用。", "The local remote access service is unavailable."));
    }
}
