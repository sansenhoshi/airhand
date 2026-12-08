using System.Buffers.Binary;

namespace Airhand.WinUI;

internal sealed record CursorShapeData(int Width, int Height, int HotX, int HotY, byte[] Rgba);
internal sealed class RemoteCursorState
{
    private readonly CursorShapeData?[] slots = new CursorShapeData?[32];
    internal CursorShapeData? Shape { get; private set; }
    internal bool Known { get; private set; }
    internal bool Visible { get; private set; } = true;
    internal bool InFrame { get; private set; }
    internal bool ShowLocalPointer(bool relative, bool localOverlay) => !relative && (!InFrame || localOverlay);
    internal static bool DrawOnHost(string mouseMode) => mouseMode == "game";
    internal void Reset() { Array.Clear(slots); Shape = null; Known = InFrame = false; Visible = true; }
    internal bool Read(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 24 || packet[0] != 2 || packet[3] < 24 || packet[3] > packet.Length) return false;
        int flags = packet[1], slot = packet[2];
        if ((flags & 6) == 6 || (flags & 6) != 0 && slot >= slots.Length) return false;
        if ((flags & 2) != 0)
        {
            int w = BinaryPrimitives.ReadUInt16LittleEndian(packet[8..]), h = BinaryPrimitives.ReadUInt16LittleEndian(packet[10..]);
            int hotX = BinaryPrimitives.ReadUInt16LittleEndian(packet[12..]), hotY = BinaryPrimitives.ReadUInt16LittleEndian(packet[14..]);
            if (w is < 1 or > 512 || h is < 1 or > 512 || hotX >= w || hotY >= h || packet.Length - packet[3] != w * h * 4) return false;
            Shape = slots[slot] = new(w, h, hotX, hotY, packet[packet[3]..].ToArray());
        }
        else if ((flags & 4) != 0) Shape = slots[slot];
        Known = true; Visible = (flags & 1) != 0; InFrame = (flags & 8) != 0; return true;
    }
    internal static (double X, double Y) PixelScale(ViewportTransform view)
    {
        if (view.SourceWidth == 0 || view.SourceHeight == 0 || view.ScaleX <= 0 || view.ScaleY <= 0) return (0, 0);
        double scale = Math.Min(Math.Ceiling(view.Width * view.ScaleX) / view.SourceWidth, Math.Ceiling(view.Height * view.ScaleY) / view.SourceHeight);
        return (Math.Floor(view.SourceWidth * scale) / view.SourceWidth / view.ScaleX, Math.Floor(view.SourceHeight * scale) / view.SourceHeight / view.ScaleY);
    }
    internal static RemoteDisplay? ActiveDisplay(IReadOnlyList<RemoteDisplay> displays, int? selected)
    {
        if (selected is int index)
            for (int i = 0; i < displays.Count; i++)
                if (displays[i].Index == index) return displays[i];
        return displays.Count == 1 ? displays[0] : null;
    }
    internal static double PhysicalScale(ViewportTransform view, RemoteDisplay? display = null)
    {
        if (view.SourceWidth == 0 || view.SourceHeight == 0 || !(view.Width > 0 && view.Height > 0) || !(view.ScaleX > 0 && view.ScaleY > 0)) return 0;
        if (!double.IsFinite(view.Width) || !double.IsFinite(view.Height) || !double.IsFinite(view.ScaleX) || !double.IsFinite(view.ScaleY)) return 0;
        double scale = Math.Min(Math.Ceiling(view.Width * view.ScaleX) / view.SourceWidth, Math.Ceiling(view.Height * view.ScaleY) / view.SourceHeight);
        double width = Math.Floor(view.SourceWidth * scale), height = Math.Floor(view.SourceHeight * scale);
        if (width < 1 || height < 1) return 0;
        double captureWidth = view.SourceWidth, captureHeight = view.SourceHeight;
        if (display is { Width: > 0, Height: > 0 })
        {
            bool displayPortrait = display.Height > display.Width, framePortrait = view.SourceHeight > view.SourceWidth;
            bool square = display.Width == display.Height || view.SourceWidth == view.SourceHeight;
            (captureWidth, captureHeight) = !square && displayPortrait != framePortrait ? (display.Height, display.Width) : (display.Width, display.Height);
        }
        return Math.Min(width / captureWidth, height / captureHeight);
    }
}

// The overlay preference belongs to the UI; this is the capture lane actually sent to one peer.
internal sealed class CursorCapturePolicy
{
    internal bool Draw { get; private set; }
    internal bool HasBaseline { get; set; }
    internal long Revision { get; private set; }
    private bool stayOnPlain;
    internal void Reset() { Draw = HasBaseline = stayOnPlain = false; ++Revision; }
    internal bool Reconcile(bool wantDraw, bool separateVisible, bool explicitChange)
    {
        if (explicitChange) stayOnPlain = false;
        bool next = HasBaseline && wantDraw && !stayOnPlain && (Draw || separateVisible);
        if (next == Draw) return false;
        Draw = next; ++Revision; return true;
    }
    internal bool Revert(long revision)
    {
        if (revision != Revision || !Draw) return false;
        Draw = false; stayOnPlain = true; ++Revision; return true;
    }
}

internal sealed class CursorFrameProbe(ulong route, uint stream)
{
    private int keySeen;
    private long lastVideoMs = -1;
    internal void Note(ulong packetRoute, uint packetStream, bool key, long now)
    {
        if (packetRoute != route || packetStream != stream) return;
        if (key) Volatile.Write(ref keySeen, 1);
        Interlocked.Exchange(ref lastVideoMs, now);
    }
    internal bool Streaming(long now)
    {
        long last = Interlocked.Read(ref lastVideoMs);
        return last >= 0 && now >= last && now - last <= 1000;
    }
    internal bool RepliedOrStreaming(long now) => Volatile.Read(ref keySeen) != 0 || Streaming(now);
}

internal sealed record ContactEvent(byte Id, string Phase, double X, double Y);
internal sealed class RemoteContacts
{
    private readonly Dictionary<uint, ContactEvent> points = [];
    internal int Count => points.Count;
    internal ContactEvent? Down(uint pointer, double x, double y)
    {
        if (points.ContainsKey(pointer) || points.Count >= 10) return null;
        byte id = Enumerable.Range(0, 10).Select(i => (byte)i).First(i => points.Values.All(p => p.Id != i));
        return points[pointer] = new(id, "down", Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1));
    }
    internal ContactEvent? Move(uint pointer, double x, double y) => points.TryGetValue(pointer, out var point) ? points[pointer] = point with { Phase = "move", X = Math.Clamp(x, 0, 1), Y = Math.Clamp(y, 0, 1) } : null;
    internal ContactEvent? End(uint pointer, bool cancel)
    {
        if (!points.Remove(pointer, out var point)) return null;
        return point with { Phase = cancel ? "cancel" : "up" };
    }
    internal ContactEvent[] CancelAll() { var result = points.Values.Select(p => p with { Phase = "cancel" }).ToArray(); points.Clear(); return result; }
    internal static bool CanForward(bool supported, uint stream) => supported && stream == 0;
}
