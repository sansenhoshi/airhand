using System.Buffers.Binary;
using System.Text.Json;

namespace Airhand.WinUI;

internal sealed record DeviceStatusInfo(string State, long? LastSeenMs, bool Preview);
internal sealed record DeviceSnapshot(byte[] Png, int Width, int Height, long CapturedMs)
{
    internal bool IsValid() => Png is { Length: >= 33 and <= 262144 } && Width is >= 1 and <= 1920 &&
        Height is >= 1 and <= 1080 && CapturedMs is >= 1 and <= 253402300799999 &&
        Png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
        Png.AsSpan(12, 4).SequenceEqual("IHDR"u8) && BinaryPrimitives.ReadUInt32BigEndian(Png.AsSpan(16)) == Width &&
        BinaryPrimitives.ReadUInt32BigEndian(Png.AsSpan(20)) == Height;
}
internal sealed class DeviceMetadata
{
    private Dictionary<string, string> identities = [];
    private readonly Dictionary<string, string> aliases = [];
    private readonly Dictionary<string, DeviceStatusInfo> statuses = [];
    private readonly Dictionary<string, DeviceSnapshot> snapshots = [];
    private readonly HashSet<string> requested = [], unavailable = [], stale = [];
    internal bool Connected { get; private set; }
    // The devices operation returns an array. Missing rows and lost pairing identities can
    // occur on a degraded read. Only a confirmed local forget removes a cached row.
    internal static JsonElement MergeDevices(JsonElement previous, JsonElement loaded, string? forgottenCode = null)
    {
        var retained = new Dictionary<string, JsonElement>();
        if (previous.ValueKind == JsonValueKind.Array)
            foreach (var device in previous.EnumerateArray())
                retained[device.GetProperty("code").ToString()] = device;
        if (forgottenCode is not null) retained.Remove(forgottenCode);
        var result = new List<JsonElement>();
        foreach (var device in loaded.EnumerateArray())
        {
            string code = device.GetProperty("code").ToString();
            bool existed = retained.Remove(code, out var old);
            result.Add(existed && HasIdentity(old) && !HasIdentity(device) ? old : device);
        }
        result.AddRange(retained.Values);
        return JsonSerializer.SerializeToElement(result);
    }
    private static bool HasIdentity(JsonElement device) =>
        device.TryGetProperty("hostKey", out var key) && key.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(key.GetString());
    internal bool HasIdentity(string key) => identities.Values.Contains(key, StringComparer.OrdinalIgnoreCase);
    internal void ReplaceDevices(JsonElement devices)
    {
        // A degraded list (missing device, null/empty hostKey) is "no information": keep the last
        // identity and image and wait for the next authoritative list instead of clearing state.
        var next = new Dictionary<string, string>(identities);
        var seen = new HashSet<string>();
        stale.Clear();
        foreach (var device in devices.EnumerateArray())
        {
            string code = device.GetProperty("code").ToString(); seen.Add(code);
            string? key = device.TryGetProperty("hostKey", out var raw) && raw.ValueKind == JsonValueKind.String ? raw.GetString() : null;
            if (string.IsNullOrWhiteSpace(key))
            {
                if (identities.ContainsKey(code)) stale.Add(code); else next[code] = "";
            }
            else
            {
                if (identities.TryGetValue(code, out var old) && old != key) Clear(code);
                next[code] = key;
            }
            if (stale.Contains(code)) continue;
            aliases.Remove(code);
            if (device.TryGetProperty("alias", out var alias) && alias.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(alias.GetString()))
                aliases[code] = alias.GetString()!;
        }
        foreach (string code in identities.Keys) if (!seen.Contains(code)) stale.Add(code);
        identities = next;
    }
    internal bool IsStale(string code) => stale.Contains(code);
    internal string SessionName(string code, string? hostKey, string? reportedName)
    {
        if (!string.IsNullOrEmpty(hostKey) && identities.GetValueOrDefault(code) == hostKey &&
            aliases.TryGetValue(code, out var alias)) return alias;
        return string.IsNullOrWhiteSpace(reportedName) ? code : reportedName;
    }
    private void Clear(string code) { statuses.Remove(code); snapshots.Remove(code); requested.Remove(code); unavailable.Remove(code); stale.Remove(code); }
    internal void ForgetDevice(string code) { Clear(code); identities.Remove(code); aliases.Remove(code); }
    internal void SetConnected(bool connected)
    {
        Connected = connected;
        if (!connected) { statuses.Clear(); requested.Clear(); unavailable.Clear(); }
    }
    internal DeviceStatusInfo Status(string code)
    {
        if (!Connected) return new("unknown", null, false);
        if (!identities.TryGetValue(code, out var identity) || identity.Length == 0) return new("unpaired", null, false);
        return statuses.GetValueOrDefault(code) ?? new("unknown", null, false);
    }
    internal static string Caption(string state) => state switch { "online" => L.Text("在线", "Online"), "offline" => L.Text("离线", "Offline"), "unpaired" => L.Text("需要重新配对", "Pairing required"), _ => L.Text("状态未知", "Status unknown") };
    internal bool ApplyStatus(JsonElement value)
    {
        string code = value.GetProperty("code").ToString(); if (!Connected || !identities.ContainsKey(code)) return false;
        string? state = value.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        if (state is not ("online" or "offline" or "unpaired" or "unknown")) return false;
        long? lastSeen = value.TryGetProperty("lastSeenMs", out var seen) && seen.ValueKind == JsonValueKind.Number && seen.TryGetInt64(out long time) && time is > 0 and <= 253402300799999 ? time : null;
        bool preview = state == "online" && value.TryGetProperty("preview", out var p) && p.ValueKind == JsonValueKind.True;
        statuses[code] = new(state, lastSeen, preview); stale.Remove(code);
        // Keep the last image for offline/unpaired; only an explicit removal or a changed identity deletes it.
        if (!preview) { requested.Remove(code); unavailable.Remove(code); }
        return true;
    }
    internal bool BeginPreview(string code) => Status(code) is { State: "online", Preview: true } && !unavailable.Contains(code) && requested.Add(code);
    internal bool PreviewPending(string code) => requested.Contains(code);
    internal void ResetPreviewRequests() { requested.Clear(); unavailable.Clear(); }
    internal void RetryPreview(string code) { requested.Remove(code); unavailable.Remove(code); }
    internal void PreviewFailed(string code) { requested.Remove(code); unavailable.Add(code); }
    internal DeviceSnapshot? Snapshot(string code) => snapshots.GetValueOrDefault(code);
    internal string? SnapshotIdentity(string code) => identities.GetValueOrDefault(code);
    internal bool RestoreSnapshot(string code, string identity, DeviceSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(identity) || SnapshotIdentity(code) != identity || Status(code).State == "unpaired" ||
            snapshots.ContainsKey(code) || !snapshot.IsValid()) return false;
        snapshots[code] = snapshot;
        return true;
    }
    internal string PreviewCaption(string code) => Status(code) is not { State: "online" } state ? L.Text("设备快照不可用", "Device screenshot unavailable")
        : !state.Preview || unavailable.Contains(code) ? L.Text("对端暂不能提供快照", "The remote device cannot provide a screenshot") : requested.Contains(code) ? L.Text("正在获取设备快照…", "Getting device screenshot…") : L.Text("尚无设备快照", "No device screenshot yet");
    internal bool ApplyPreview(string code, JsonElement value)
    {
        requested.Remove(code);
        if (Status(code) is not { State: "online", Preview: true }) return false;
        try
        {
            if (value.ValueKind != JsonValueKind.Object) { PreviewFailed(code); return true; }
            string png = value.GetProperty("png").GetString() ?? "";
            if (png.Length > 350000) throw new InvalidDataException();
            byte[] bytes = Convert.FromBase64String(png);
            int width = value.GetProperty("width").GetInt32(), height = value.GetProperty("height").GetInt32();
            long captured = value.GetProperty("capturedMs").GetInt64();
            var snapshot = new DeviceSnapshot(bytes, width, height, captured);
            if (!snapshot.IsValid()) throw new InvalidDataException();
            snapshots[code] = snapshot; unavailable.Remove(code); return true;
        }
        catch (Exception error) when (error is FormatException or InvalidDataException or InvalidOperationException or KeyNotFoundException or OverflowException) { PreviewFailed(code); return true; }
    }
}

internal sealed record PairedController(string Key, long Since, string Name)
{
    internal string ShortKey => Key[..Math.Min(12, Key.Length)];
    internal string Selection => Key + ":" + Since;
    internal static PairedController[] Read(JsonElement host)
    {
        if (host.ValueKind != JsonValueKind.Object || !host.TryGetProperty("pairingsAvailable", out var available) || available.ValueKind != JsonValueKind.True || !host.TryGetProperty("pairedControllers", out var list) || list.ValueKind != JsonValueKind.Array) return [];
        return list.EnumerateArray().Select(value =>
        {
            string? key = value.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            if (key is not { Length: 64 } || !key.All(Uri.IsHexDigit) || !value.TryGetProperty("since", out var s) || s.ValueKind != JsonValueKind.Number || !s.TryGetInt64(out long since)) return null;
            string name = value.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString()) ? n.GetString()! : L.Text("未命名控制端", "Unnamed controller");
            return new PairedController(key.ToLowerInvariant(), since, name);
        }).Where(value => value is not null).Cast<PairedController>().Reverse().ToArray();
    }
    internal bool IsCurrent(JsonElement host) => Read(host).Any(p => p.Key == Key && p.Since == Since);
}
