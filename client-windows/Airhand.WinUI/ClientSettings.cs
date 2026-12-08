using System.Text.Json;

namespace Airhand.WinUI;

internal sealed partial class ClientShell
{
    internal SourceRuntimeChoice? SourceChoice { get; private set; }
    internal SourceRuntimeChoice? NextSourceChoice { get; private set; }
    internal bool SourceStarted { get; private set; }
    internal IReadOnlyList<string> Decoders => decoders;
    internal string PreferredCodec => CodecPolicy.Best(decoders);
    internal JsonElement HostSnapshot { get; private set; }
    internal async Task InitializeSourceAsync()
    {
        OpenConsole();
        try
        {
            SourceChoice = NextSourceChoice = SourceRuntimeChoice.Read();
            if (SourceChoice is null) { console!.ShowSettings(); return; }
            SourceStarted = true; await LoadAsync(SourceChoice.Config);
        }
        catch (Exception error) { console!.ShowSettings(); ReportError("源码测试配置未启动：" + error.Message); }
    }
    internal async Task<bool> ChooseSourceAsync(string mode)
    {
        if (!Development || mode is not ("testHost" or "controllerOnly")) throw new InvalidOperationException("仅源码测试模式可选择此项");
        await CoreClient.PrepareSourceProfileAsync(mode);
        var next = new SourceRuntimeChoice(mode);
        await UserPreferences.WriteAtomicAsync(SourceRuntimeChoice.ChoicePath, next);
        NextSourceChoice = next;
        if (SourceStarted) return false;
        SourceChoice = next; SourceStarted = true;
        await LoadAsync(next.Config); return true;
    }
    internal Task<JsonElement> ReadSettingsAsync() => core?.RequestAsync(new { op = "settings" }) ?? throw new InvalidOperationException("请先选择运行模式并启动");
    internal async Task<double?> ReadRelayRttAsync()
    {
        if (!ServerConnected || core is not { } client) return null;
        var value = await client.RequestAsync(new { op = "relayRttMs" });
        return core == client && ServerConnected && value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out double ms) && double.IsFinite(ms) && ms >= 0 ? ms : null;
    }
    internal Task<JsonElement> SetAutostartAsync(bool on) => core!.RequestAsync(new { op = "setAutostart", on });
    internal Task<JsonElement> SetLockOnEndAsync(bool on) => core!.RequestAsync(new { op = "setHostSetting", on });
    internal Task<JsonElement> SetRemoteTerminalAsync(bool on) => core!.RequestAsync(new { op = "remoteTerminal", on });
    internal Task<JsonElement> SetForceRelayAsync(bool on) => core!.RequestAsync(new { op = "setForceRelay", on });
    internal Task<JsonElement> SetServerAsync(string server, string fingerprint) => core!.RequestAsync(new { op = "setServer", server, fingerprint });
    internal Task<JsonElement> ValidateServerAsync(string server, string fingerprint) => core!.RequestAsync(new { op = "validateServer", server, fingerprint });
    internal Task<JsonElement> HostActionAsync(string action) => core!.RequestAsync(new { op = "hostAction", action }, TimeSpan.FromSeconds(20));
}
