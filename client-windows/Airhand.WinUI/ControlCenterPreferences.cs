using Microsoft.UI.Dispatching;

namespace Airhand.WinUI;

internal sealed record ControlCenterSettings(bool Audio = true, int Volume = 100, bool Fit = true,
    double Zoom = 1, string Mouse = "auto", bool ClipboardSync = true, bool ShowCursorInFrame = true)
{
    internal bool IsValid => Volume is >= 0 and <= 100 && Zoom is 1 or 1.5 or 2 or 2.5 or 3 or 3.5 or 4 &&
        Mouse is "auto" or "desktop" or "game";
}

// Access on the shell dispatcher. Keep the latest edit readable while its disk write is in flight.
internal sealed class ControlCenterPreferences
{
    internal const int DeviceLimit = 64;
    private readonly Dictionary<string, ControlCenterSettings> pending = [];
    private readonly SemaphoreSlim writing = new(1, 1);
    private readonly DispatcherQueueTimer timer;

    internal ControlCenterPreferences(DispatcherQueue dispatcher, Action<string> report)
    {
        timer = dispatcher.CreateTimer();
        timer.IsRepeating = false;
        timer.Interval = TimeSpan.FromMilliseconds(300);
        timer.Tick += async (_, _) =>
        {
            try { await FlushAsync(); }
            catch (Exception error) { report(L.Text("控制中心设置未保存：", "Could not save Control Center settings: ") + error.Message); }
        };
    }

    internal ControlCenterSettings Read(string key) => pending.GetValueOrDefault(key)
        ?? UserPreferences.Current.DeviceControls.GetValueOrDefault(key) ?? new();

    internal void Remember(string key, ControlCenterSettings value)
    {
        if (!value.IsValid || Read(key) == value) return;
        pending[key] = value;
        timer.Stop(); timer.Start();
    }

    internal async Task FlushAsync()
    {
        timer.Stop();
        await writing.WaitAsync();
        try
        {
            if (pending.Count == 0) return;
            var batch = pending.ToArray();
            await Task.Run(() => UserPreferences.SaveAsync(prefs =>
            {
                var devices = new Dictionary<string, ControlCenterSettings>(prefs.DeviceControls);
                foreach (var (key, value) in batch) { devices.Remove(key); devices.Add(key, value); }
                while (devices.Count > DeviceLimit) devices.Remove(devices.Keys.First());
                return prefs with { DeviceControls = devices };
            }));
            foreach (var (key, value) in batch)
                if (pending.GetValueOrDefault(key) == value) pending.Remove(key);
        }
        finally { writing.Release(); }
    }
}
