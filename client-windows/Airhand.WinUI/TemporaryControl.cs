using System.Text.Json;

namespace Airhand.WinUI;

// One per temporary desktop or terminal. Never shared by device code or saved to preferences.
internal sealed class TemporaryControl(string code)
{
    internal string Code { get; } = code;
    private string? hostKey;
    private JsonElement? resume;

    internal void Connected(JsonElement info)
    {
        hostKey = info.GetProperty("hostKey").GetString();
        resume = info.GetProperty("resume").Clone();
    }

    internal void Reset(string? knownHostKey = null)
    {
        hostKey = knownHostKey;
        resume = null;
    }

    internal static object Request(ulong window, string code, TemporaryControl? session, string? pairing,
        bool fresh, bool autoRetry = false, object? settings = null, bool privacy = false)
    {
        var resume = fresh ? null : session?.resume;
        var hostKey = session?.hostKey;
        if (resume is not null || string.IsNullOrWhiteSpace(pairing)) pairing = null;
        object options = settings is null
            ? new { terminal = true, pairing, resume, hostKey, audio = false }
            : new { pairing, resume, hostKey, settings, audio = false, privacy };
        return new { op = "connect", window, code, temporary = session is not null, fresh, autoRetry, options };
    }
}
