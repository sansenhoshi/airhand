using System.Text.Json;

namespace Airhand.WinUI;

internal sealed record UserPreferences
{
    public string Theme { get; init; } = "system";
    public string Language { get; init; } = L.SystemLanguage;
    public string ReleaseKey { get; init; } = "Home";
    internal static readonly string[] ReleaseKeys = ["Home", "Insert", "F12"];
    internal string ReleaseChord => "Ctrl+Alt+" + ReleaseKey;
    internal uint ReleaseVirtualKey => ReleaseKey switch { "Insert" => 0x2D, "F12" => 0x7B, _ => 0x24 };
    public bool SkipDisconnectConfirmation { get; init; }
    public bool TerminalQuickPaste { get; init; }
    public bool DebugModeEnabled { get; init; }
    public DateTimeOffset? DebugModeStartedUtc { get; init; }
    public string[] PinnedDevices { get; init; } = [];

    internal static string PinKey(string profile, string code, string? hostKey) =>
        WindowSizePreferences.KeyForDevice(profile.ToUpperInvariant() + "\n" + code + "\n" + (hostKey ?? ""));

    internal int PinRank(string key)
    {
        int rank = Array.IndexOf(PinnedDevices, key);
        return rank < 0 ? int.MaxValue : rank;
    }

    internal UserPreferences WithPin(string key, bool pinned)
    {
        if (pinned == (PinRank(key) != int.MaxValue)) return this;
        return this with { PinnedDevices = pinned ? [key, .. PinnedDevices] : PinnedDevices.Where(k => k != key).ToArray() };
    }
    public WindowSizePreferences WindowSizes { get; init; } = new();
    public Dictionary<string, ControlCenterSettings> DeviceControls { get; init; } = [];
    public ConnectionQuality DefaultQuality { get; init; } = ConnectionQuality.Presets[1];
    private static readonly SemaphoreSlim saves = new(1);
    internal static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Airhand", Environment.GetCommandLineArgs().Contains("--development") ? "WinUI-Dev" : "WinUI");
    private static string FilePath => Path.Combine(DirectoryPath, "ui-settings.json");
    internal static string? LoadError { get; private set; }
    internal static UserPreferences Current { get; private set; } = Load();
    private static UserPreferences Load()
    {
        if (AutomationLease.Active) return new();
        try
        {
            if (!File.Exists(FilePath)) return new();
            EnsureRegularPath(FilePath);
            if (new FileInfo(FilePath).Length > 65536) throw new IOException(L.Text("偏好文件过大", "The preferences file is too large."));
            var value = JsonSerializer.Deserialize<UserPreferences>(File.ReadAllText(FilePath)) ?? throw new IOException(L.Text("偏好文件为空", "The preferences file is empty."));
            if (value.Theme is not ("system" or "light" or "dark") || value.DefaultQuality is null || !value.DefaultQuality.IsValidDraft) throw new IOException(L.Text("偏好格式或范围无效", "The preferences file contains an invalid format or value."));
            var controls = (value.DeviceControls ?? []).Where(entry =>
                WindowSizePreferences.IsDeviceKey(entry.Key) && entry.Value is { IsValid: true })
                .TakeLast(ControlCenterPreferences.DeviceLimit).ToDictionary(entry => entry.Key, entry => entry.Value);
            var pins = (value.PinnedDevices ?? []).Where(key => key is not null && WindowSizePreferences.IsDeviceKey(key)).Distinct().ToArray();
            return value with { Language = L.Normalize(value.Language), ReleaseKey = ReleaseKeys.Contains(value.ReleaseKey) ? value.ReleaseKey : "Home", WindowSizes = value.WindowSizes?.Normalize() ?? new(), DeviceControls = controls, PinnedDevices = pins };
        }
        catch (Exception e) { LoadError = L.Text("偏好未载入，原文件已保留：", "Could not load preferences. The original file was kept: ") + e.Message; return new(); }
    }
    internal static void EnsureRegularPath(string path) => LocalFileStore.EnsureRegularPath(path);
    internal static async Task WriteAtomicAsync<T>(string path, T value)
    {
        if (AutomationLease.Active) throw new InvalidOperationException(L.Text("只读 UI 验证不保存偏好", "Preferences are read-only during UI validation."));
        await LocalFileStore.WriteAtomicAsync(path, value);
    }
    internal static async Task SaveAsync(Func<UserPreferences, UserPreferences> update)
    {
        await saves.WaitAsync();
        try
        {
            if (LoadError is not null) throw new IOException(L.Text("请先处理保留的无效偏好文件，再保存设置。", "Fix the invalid preferences file before saving settings."));
            var value = update(Current);
            if (!value.DefaultQuality.IsValidDraft) throw new ArgumentException(L.Text("默认画质超出范围", "The default quality settings are out of range."));
            if (value == Current) return;
            await WriteAtomicAsync(FilePath, value); Current = value;
        }
        finally { saves.Release(); }
    }
}

internal sealed record SourceRuntimeChoice(string Mode)
{
    internal static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Airhand", "WinUI-Dev");
    internal static string Snapshot => Path.Combine(Root, "config.toml");
    internal static string ChoicePath => Path.Combine(Root, "runtime.json");
    internal string Config => Path.Combine(Root, Mode == "testHost" ? "test-host" : "controller", "config.toml");
    internal static SourceRuntimeChoice? Read()
    {
        if (!File.Exists(ChoicePath)) return null;
        UserPreferences.EnsureRegularPath(ChoicePath);
        if (new FileInfo(ChoicePath).Length > 4096) throw new IOException(L.Text("测试模式记录无效", "The development mode file is invalid."));
        var value = JsonSerializer.Deserialize<SourceRuntimeChoice>(File.ReadAllText(ChoicePath));
        return value?.Mode is "controllerOnly" or "testHost" ? value : throw new IOException(L.Text("请重新选择源码测试模式", "Select a development mode again."));
    }
}
