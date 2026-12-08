using System.Text.Json;

namespace Airhand.WinUI;

// Operations are scheduled by the shell dispatcher; disk work is serialized off that thread.
internal sealed class DeviceSnapshotCache(string profile, Action<string> report)
{
    private readonly string directory = Path.Combine(UserPreferences.DirectoryPath, "device-previews",
        WindowSizePreferences.KeyForDevice(Path.GetFullPath(profile).ToUpperInvariant()));
    private Task pending = Task.CompletedTask;
    internal Task Pending => pending;

    private string CachePath(string code, string identity) => Path.Combine(directory,
        WindowSizePreferences.KeyForDevice(code + ":" + identity) + ".json");

    private async Task<T> RunAfterAsync<T>(Task previous, Func<Task<T>> work, T fallback)
    {
        try { await previous; return await Task.Run(work); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or FormatException)
        {
            report("设备快照缓存读写失败：" + error.Message);
            return fallback;
        }
    }
    internal Task<DeviceSnapshot?> ReadAsync(string code, string identity)
    {
        var task = RunAfterAsync<DeviceSnapshot?>(pending, async () =>
        {
            var path = CachePath(code, identity);
            UserPreferences.EnsureRegularPath(path);
            if (!File.Exists(path)) return null;
            await using var input = File.OpenRead(path);
            if (input.Length is <= 0 or > 360000) return null;
            var snapshot = await JsonSerializer.DeserializeAsync<DeviceSnapshot>(input);
            return snapshot?.IsValid() == true ? snapshot : null;
        }, null);
        pending = task;
        return task;
    }
    internal void Save(string code, string identity, DeviceSnapshot snapshot)
    {
        pending = RunAfterAsync(pending, async () =>
        {
            await UserPreferences.WriteAtomicAsync(CachePath(code, identity), snapshot);
            return true;
        }, false);
    }
    internal void Forget(string code, string identity)
    {
        pending = RunAfterAsync(pending, () =>
        {
            string path = CachePath(code, identity);
            UserPreferences.EnsureRegularPath(path);
            if (File.Exists(path)) File.Delete(path);
            return Task.FromResult(true);
        }, false);
    }
}
