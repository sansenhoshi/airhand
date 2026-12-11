using System.Text.Json;
using System.Text.Json.Serialization;

namespace Airhand.WinUI;

internal sealed record DisplayStreamRequest(
    [property: JsonPropertyName("display")] int Display,
    [property: JsonPropertyName("maxShort")] int MaxShort,
    [property: JsonPropertyName("maxFps"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int MaxFps = 0);

// C23: stable stream identities for exactly two displays. The visible stream
// uses the connection's quality; the other has limits for size and frame rate.
// Changing the selected tab never reorders streams or changes display identity.
internal sealed class DisplayWarmPlan
{
    internal const int PreviewShortEdge = 540;
    internal const int PreviewMaxFps = 2;
    private int[] order = [];
    internal bool Enabled => order.Length == 2;
    internal bool Confirmed { get; private set; }
    internal int ActiveDisplay { get; private set; }
    internal int? Pending { get; private set; }
    internal uint ActiveStream => (uint)Math.Max(0, Array.IndexOf(order, ActiveDisplay));
    internal bool Configure(IReadOnlyList<RemoteDisplay> displays, int current, int peerMaxStreams)
    {
        if (peerMaxStreams < 2 || displays.Count != 2 || displays.All(d => d.Index != current) || displays.Select(d => d.Index).Distinct().Count() != 2) return false;
        order = [current, displays.Single(d => d.Index != current).Index];
        ActiveDisplay = current; Pending = null; Confirmed = false; return true;
    }
    internal bool StillMatches(IReadOnlyList<RemoteDisplay> displays) => Enabled && displays.Count == 2 && order.All(id => displays.Any(d => d.Index == id));
    internal bool Confirm(IReadOnlyList<int> shown)
    {
        Confirmed = Enabled && shown.Count == 2 && shown[0] == order[0] && shown[1] == order[1];
        return Confirmed;
    }
    internal uint? StreamFor(int display) { int index = Array.IndexOf(order, display); return index < 0 ? null : (uint)index; }
    internal int DisplayFor(uint stream) { var snapshot = order; return stream < snapshot.Length ? snapshot[stream] : -1; }
    internal bool Request(int display)
    {
        if (!order.Contains(display) || (Pending ?? ActiveDisplay) == display) return false;
        Pending = display; return true;
    }
    internal bool Activate(int display)
    {
        if (!Confirmed || !order.Contains(display) || Pending != display) return false;
        ActiveDisplay = display; Pending = null; return true;
    }
    internal DisplayStreamRequest[] View
    {
        get
        {
            int requested = Pending ?? ActiveDisplay;
            return order.Select(id => id == requested ? new DisplayStreamRequest(id, 0) :
                new DisplayStreamRequest(id, PreviewShortEdge, PreviewMaxFps)).ToArray();
        }
    }
    internal void Reset() { order = []; Pending = null; Confirmed = false; }
    internal static int[] ReadShown(JsonElement value)
    {
        if (!value.TryGetProperty("shown", out var shown) || shown.ValueKind != JsonValueKind.Array) return [];
        var result = new List<int>();
        foreach (var item in shown.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out int display) || display is < 0 or > 255 || result.Contains(display)) return [];
            result.Add(display);
        }
        return result.ToArray();
    }
}
