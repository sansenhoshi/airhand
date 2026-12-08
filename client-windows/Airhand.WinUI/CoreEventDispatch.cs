using System.Text.Json;

namespace Airhand.WinUI;

internal static class CoreEventDispatch
{
    internal static bool RequiresDisplayBarrier(JsonElement value) => value.TryGetProperty("type", out var type) && type.GetString() == "session" && value.TryGetProperty("event", out var body) && body.TryGetProperty("type", out var kind) && kind.GetString() == "displays";
    internal static async Task ApplyAsync(ulong route, JsonElement value, Action<ulong, JsonElement>? ordinary, Func<ulong, JsonElement, Task>? display, CancellationToken stop)
    {
        if (display is not null && RequiresDisplayBarrier(value)) await display(route, value).WaitAsync(stop).ConfigureAwait(false);
        else ordinary?.Invoke(route, value);
    }
}
