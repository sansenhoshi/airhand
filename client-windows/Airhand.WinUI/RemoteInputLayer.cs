using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using WinRT;

namespace Airhand.WinUI;

internal sealed class RemoteInputLayer : UserControl
{
    private readonly InputSystemCursor arrow = InputSystemCursor.Create(InputSystemCursorShape.Arrow);
    private readonly Dictionary<CursorShapeData, (int Width, int Height, long Order, DesktopCursor Cursor)> shapes =
        new(ReferenceEqualityComparer.Instance);
    private readonly Queue<(long RetireAfterMs, DesktopCursor Cursor)> retired = [];
    private DesktopCursor? transparent;
    private CursorShapeData? appliedShape;
    private int appliedMode = -1, appliedWidth, appliedHeight;
    private long useOrder;
    private bool disposed;
    internal nint CursorHandle { get; private set; }

    internal void SetPictureCursor(bool hide, CursorShapeData? shape, double scale)
    {
        if (disposed) return;
        DrainRetired(false);
        if (!double.IsFinite(scale) || scale <= 0) scale = 1;
        if (hide)
        {
            if (appliedMode == 1 && ProtectedCursor is not null) return;
            // A null ProtectedCursor is not an explicit transparent cursor.
            transparent ??= DesktopCursor.Create(new byte[4], 1, 1, 0, 0, 1);
            Apply(transparent.Value, transparent.Handle);
            appliedMode = 1; appliedShape = null; appliedWidth = appliedHeight = 0;
            return;
        }
        if (shape is null)
        {
            if (appliedMode == 0 && ReferenceEquals(ProtectedCursor, arrow)) return;
            Apply(arrow);
            appliedMode = 0; appliedShape = null; appliedWidth = appliedHeight = 0;
            return;
        }
        scale = Math.Min(Math.Clamp(scale, .1, 16), 256d / Math.Max(shape.Width, shape.Height));
        int w = Math.Max(1, (int)(shape.Width * scale + .5)), h = Math.Max(1, (int)(shape.Height * scale + .5));
        if (appliedMode == 2 && ReferenceEquals(appliedShape, shape) && appliedWidth == w && appliedHeight == h && ProtectedCursor is not null)
            return;
        long order = ++useOrder;
        if (!shapes.TryGetValue(shape, out var cached) || cached.Width != w || cached.Height != h)
        {
            // The protocol has 32 slots. Evict the oldest unused entry and retire handles
            // after XAML/Composition has switched away from the previous InputCursor.
            if (!shapes.ContainsKey(shape) && shapes.Count >= 32)
            {
                CursorShapeData? oldestKey = null;
                long oldestOrder = long.MaxValue;
                foreach (var entry in shapes)
                    if (entry.Value.Order < oldestOrder) { oldestOrder = entry.Value.Order; oldestKey = entry.Key; }
                if (oldestKey is not null && shapes.Remove(oldestKey, out var evicted)) Retire(evicted.Cursor);
            }
            var cursor = DesktopCursor.Create(shape.Rgba, shape.Width, shape.Height, shape.HotX, shape.HotY, scale);
            Apply(cursor.Value, cursor.Handle);
            Retire(cached.Cursor);
            shapes[shape] = cached = (w, h, order, cursor);
        }
        else
        {
            shapes[shape] = cached = (cached.Width, cached.Height, order, cached.Cursor);
            Apply(cached.Cursor.Value, cached.Cursor.Handle);
        }
        appliedMode = 2; appliedShape = shape; appliedWidth = w; appliedHeight = h;
    }
    private void Apply(InputCursor cursor, nint handle = 0)
    {
        if (!ReferenceEquals(ProtectedCursor, cursor)) ProtectedCursor = cursor;
        CursorHandle = handle;
    }
    private void Retire(DesktopCursor? cursor)
    {
        if (cursor is not null) retired.Enqueue((Environment.TickCount64 + 250, cursor));
    }
    private void DrainRetired(bool all)
    {
        long now = Environment.TickCount64;
        while (retired.Count > 0 && (all || now >= retired.Peek().RetireAfterMs))
            retired.Dequeue().Cursor.Dispose();
    }
    internal void ClearCursorShapes()
    {
        if (disposed) return;
        Apply(arrow);
        appliedMode = 0; appliedShape = null; appliedWidth = appliedHeight = 0;
        foreach (var item in shapes.Values) Retire(item.Cursor);
        shapes.Clear();
        DrainRetired(false);
    }
    internal void DisposeCursors()
    {
        if (disposed) return;
        ClearCursorShapes();
        ProtectedCursor = null;
        disposed = true;
        DrainRetired(true);
        transparent?.Dispose(); arrow.Dispose();
    }
    internal static void VerifyCursorAssignment()
    {
        var layer = new RemoteInputLayer();
        try
        {
            layer.SetPictureCursor(true, null, 1);
            var hidden = layer.ProtectedCursor;
            if (hidden is null || hidden is InputSystemCursor) throw new InvalidOperationException("Missing transparent custom cursor");
            var glyph = new CursorShapeData(1, 1, 0, 0, [255, 0, 0, 255]);
            layer.SetPictureCursor(false, glyph, 1);
            var visible = layer.ProtectedCursor;
            if (visible is null || visible is InputSystemCursor || ReferenceEquals(visible, hidden))
                throw new InvalidOperationException("Missing remote custom cursor");
            layer.SetPictureCursor(false, glyph, 1);
            if (!ReferenceEquals(visible, layer.ProtectedCursor)) throw new InvalidOperationException("Remote cursor cache miss");
            layer.SetPictureCursor(false, glyph, double.NaN);
            if (!ReferenceEquals(visible, layer.ProtectedCursor)) throw new InvalidOperationException("Non-finite cursor scale broke active cursor");
            var highDpiGlyph = new CursorShapeData(2, 2, 0, 0, [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255]);
            layer.SetPictureCursor(false, highDpiGlyph, 2);
            var twoX = layer.ProtectedCursor;
            layer.SetPictureCursor(false, highDpiGlyph, 3);
            if (twoX is null || layer.ProtectedCursor is null || ReferenceEquals(twoX, layer.ProtectedCursor))
                throw new InvalidOperationException("High-DPI cursor scaling remained clamped at 2x");
            for (int i = 0; i < 40; ++i)
            {
                var animated = new CursorShapeData(2, 2, 0, 0, [(byte)i, 128, 255, 255, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
                layer.SetPictureCursor(false, animated, 1 + (i % 3) * 0.25);
                if (layer.ProtectedCursor is null || layer.ProtectedCursor is InputSystemCursor)
                    throw new InvalidOperationException("Animated cursor LRU eviction lost custom cursor");
            }
            layer.SetPictureCursor(false, null, 1);
            if (layer.ProtectedCursor is not InputSystemCursor) throw new InvalidOperationException("Local arrow was not restored");
        }
        finally { layer.DisposeCursors(); }
    }
}

internal sealed class DesktopCursor(InputCursor value, nint source) : IDisposable
{
    internal InputCursor Value { get; } = value;
    private nint handle = source;
    internal nint Handle => handle;
    // IInputCursorStaticsInterop derives from IInspectable; its first method
    // follows the three IUnknown and three IInspectable vtable slots.
    private static readonly Guid FactoryId = new("ac6f5065-90c4-46ce-beb7-05e138e54117");
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateFromHCursor(nint factory, nint cursor, out nint result);
    [DllImport("user32.dll")] private static extern bool DestroyCursor(nint cursor);

    internal static DesktopCursor Create(byte[] rgba, int w, int h, int hotX, int hotY, double scale)
    {
        nint cursor = NativeInput.awi_cursor_create(rgba, (nuint)rgba.Length, (uint)w, (uint)h, (uint)hotX, (uint)hotY, scale);
        if (cursor == 0) throw new InvalidOperationException(L.Text("无法创建会话光标", "Could not create the session cursor"));
        try
        {
            using var factory = ActivationFactory.Get("Microsoft.UI.Input.InputCursor", FactoryId);
            nint vt = Marshal.ReadIntPtr(factory.ThisPtr);
            var fromHandle = Marshal.GetDelegateForFunctionPointer<CreateFromHCursor>(Marshal.ReadIntPtr(vt, 6 * IntPtr.Size));
            Marshal.ThrowExceptionForHR(fromHandle(factory.ThisPtr, cursor, out nint result));
            try { return new DesktopCursor(InputCursor.FromAbi(result), cursor); }
            finally { Marshal.Release(result); }
        }
        catch { DestroyCursor(cursor); throw; }
    }
    public void Dispose()
    {
        if (handle == 0) return;
        try { Value.Dispose(); } finally { DestroyCursor(handle); handle = 0; }
    }
}
