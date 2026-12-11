using System.Security.Cryptography;
using System.Text;

namespace Airhand.WinUI;

internal enum RememberedWindowMode { Restored, Maximized, Minimized, FullScreen }
internal readonly record struct WindowSizePixels(int Width, int Height);

// Outer-window dimensions in DIPs, independent of the previous monitor's DPI.
internal sealed record WindowSizeSnapshot(double WidthDip, double HeightDip)
{
    internal static readonly WindowSizeSnapshot SessionMinimum = new(600, 350);
    internal bool IsValid => double.IsFinite(WidthDip) && double.IsFinite(HeightDip) && WidthDip is >= 160 and <= 32768 && HeightDip is >= 100 and <= 32768;
    internal WindowSizePixels Fit(double dpi, int workWidth, int workHeight)
    {
        dpi = double.IsFinite(dpi) && dpi > 0 ? dpi : 1;
        return new(Math.Clamp((int)Math.Round(WidthDip * dpi), 1, Math.Max(1, workWidth)),
            Math.Clamp((int)Math.Round(HeightDip * dpi), 1, Math.Max(1, workHeight)));
    }
    internal static WindowSizeSnapshot? Observe(WindowSizeSnapshot? previous, int width, int height, double dpi, RememberedWindowMode mode)
    {
        if (mode != RememberedWindowMode.Restored) return previous;
        if (!double.IsFinite(dpi) || dpi <= 0) return previous;
        var next = new WindowSizeSnapshot(Math.Round(width / dpi, 2), Math.Round(height / dpi, 2));
        return next.IsValid ? next : previous;
    }
}

internal sealed record WindowSizePreferences
{
    internal const string ConsoleKey = "console";
    internal const int DeviceLimit = 128;
    public WindowSizeSnapshot? Console { get; init; }
    public Dictionary<string, WindowSizeSnapshot> Devices { get; init; } = new(StringComparer.Ordinal);
    internal static string KeyForDevice(string hostKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostKey);
        // Do not persist control codes, device names or raw identity keys here.
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hostKey)));
    }
    internal static bool IsDeviceKey(string key) => key.Length == 64 && key.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    internal WindowSizeSnapshot? Get(string key) => key == ConsoleKey ? Console is { IsValid: true } ? Console : null
        : Devices is not null && Devices.TryGetValue(key, out var size) && size is { IsValid: true } ? size : null;
    internal WindowSizePreferences Normalize()
    {
        var devices = new Dictionary<string, WindowSizeSnapshot>(StringComparer.Ordinal);
        if (Devices is not null)
            foreach (var (key, value) in Devices.Where(item => IsDeviceKey(item.Key) && item.Value is { IsValid: true }).TakeLast(DeviceLimit)) devices.Add(key, value);
        return new() { Console = Console is { IsValid: true } ? Console : null, Devices = devices };
    }
    internal WindowSizePreferences With(string key, WindowSizeSnapshot size)
    {
        if (!size.IsValid) throw new ArgumentException("Invalid remembered window size.");
        if (Get(key) == size) return this;
        if (key == ConsoleKey) return this with { Console = size };
        if (!IsDeviceKey(key)) throw new ArgumentException("Window sizes require an authenticated device identity.");
        var devices = new Dictionary<string, WindowSizeSnapshot>(Devices ?? [], StringComparer.Ordinal);
        devices.Remove(key); devices.Add(key, size);
        while (devices.Count > DeviceLimit) devices.Remove(devices.Keys.First());
        return this with { Devices = devices };
    }
}
