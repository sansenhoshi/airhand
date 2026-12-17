using System.Text.Json;

namespace Airhand.WinUI;

// Operations are scheduled by the shell dispatcher; disk work is serialized off that thread.
// Files are keyed only by the device's end-to-end identity so renames, reconnects and code changes keep the image.
internal sealed class DeviceSnapshotCache(Action<string> report, string directory)
{
    private Task pending = Task.CompletedTask;
    internal Task Pending => pending;

    internal static string KeyForIdentity(string identity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identity);
        // Do not persist the raw identity key in the file name.
        return WindowSizePreferences.KeyForDevice("device-snapshot\n" + identity.ToLowerInvariant());
    }
    internal static string LegacyKeyFor(string code, string identity) => WindowSizePreferences.KeyForDevice(code + ":" + identity);
    private string PathFor(string identity) => Path.Combine(directory, KeyForIdentity(identity) + ".json");

    private async Task<T> RunAfterAsync<T>(Task previous, Func<Task<T>> work, T fallback)
    {
        try { await previous; return await Task.Run(work); }
        catch (Exception error)
        {
            // A failed cache operation must never poison the serial chain used by later reads/writes.
            report(L.Text("设备快照缓存读写失败：", "Could not read or write the screenshot cache: ") + error.Message);
            return fallback;
        }
    }
    internal Task<DeviceSnapshot?> ReadAsync(string identity)
    {
        var task = RunAfterAsync<DeviceSnapshot?>(pending, async () =>
        {
            var path = PathFor(identity);
            LocalFileStore.EnsureRegularPath(path);
            if (!File.Exists(path)) return null;
            await using var input = File.OpenRead(path);
            if (input.Length is <= 0 or > 360000) return null;
            var snapshot = await JsonSerializer.DeserializeAsync<DeviceSnapshot>(input);
            return snapshot?.IsValid() == true ? snapshot : null;
        }, null);
        pending = task;
        return task;
    }
    internal void Save(string identity, DeviceSnapshot snapshot)
    {
        if (!snapshot.IsValid()) return;
        pending = RunAfterAsync(pending, async () =>
        {
            await LocalFileStore.WriteAtomicAsync(PathFor(identity), snapshot);
            return true;
        }, false);
    }
    internal void Forget(string identity)
    {
        pending = RunAfterAsync(pending, () =>
        {
            string path = PathFor(identity);
            LocalFileStore.EnsureRegularPath(path);
            if (File.Exists(path)) File.Delete(path);
            return Task.FromResult(true);
        }, false);
    }
    // Best-effort rename from the old "code:hostKey" names (flat directory and HEAD's per-profile subdirectories).
    internal void Migrate(IEnumerable<(string Code, string Identity)> devices)
    {
        pending = RunAfterAsync(pending, () =>
        {
            if (!Directory.Exists(directory)) return Task.FromResult(true);
            string[] legacyDirectories = Directory.GetDirectories(directory);
            foreach (var (code, identity) in devices)
            {
                if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(identity)) continue;
                string target = PathFor(identity);
                if (File.Exists(target)) continue;
                foreach (string name in new[] { LegacyKeyFor(code, identity), LegacyKeyFor(code, identity.ToLowerInvariant()) }.Distinct(StringComparer.Ordinal).Select(key => key + ".json"))
                {
                    string? source = new[] { Path.Combine(directory, name) }.Concat(legacyDirectories.Select(path => Path.Combine(path, name))).FirstOrDefault(File.Exists);
                    if (source is null) continue;
                    try
                    {
                        LocalFileStore.EnsureRegularPath(source); LocalFileStore.EnsureRegularPath(target);
                        File.Move(source, target);
                    }
                    catch (Exception) { }
                    break;
                }
            }
            return Task.FromResult(true);
        }, false);
    }
}
