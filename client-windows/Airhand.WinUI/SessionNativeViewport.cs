using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace Airhand.WinUI;

internal sealed partial class VideoWindow
{
    private enum ViewportEvent : uint { Move = 1, Leave, Press, Release, Wheel, HorizontalWheel, CaptureLost }
    private readonly record struct ViewportMouse(ViewportEvent Kind, int X, int Y, int Buttons, int Data);
    private static readonly NativeInput.ViewportCallback NativeViewportCallback = OnNativeViewportEvent;
    private readonly List<ViewportMouse> viewportMouse = [];
    private readonly object viewportMouseSync = new();
    private PresenterHandle? nativeOutput;
    private PresenterHandle? detachingNativeOutput;
    private const uint NativeOutputReady = 1, NativeOutputUnavailable = 2, NativeOutputDetached = 3;
    private uint nativeOutputState;
    private bool nativeViewportVisible, viewportMouseQueued;
    private static readonly Lazy<bool> HasPenOrTouch = new(() => (GetSystemMetrics(94) & 0x4f) != 0); // SM_DIGITIZER
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private void UpdateNativeViewport()
    {
        if (!remote || closed || inputHandle is not { IsInvalid: false, IsClosed: false } keys) return;
        // A native child HWND covers XAML and consumes the handle's clicks. Keep the
        // composited surface while the fullscreen pointer is free to use the control.
        bool useNative = RelativeLocked || (!isFullScreen && mouseMode == "game");
        if (!useNative || !viewportFit || !IsWindowForeground || HasPenOrTouch.Value ||
            LocalInputBlocked || localNotice?.Visibility == Visibility.Visible || streamOverlay.Visibility == Visibility.Visible ||
            !StreamOperable || Content is not FrameworkElement root ||
            videoSurfaces.Displayed.Presenter is not { IsInvalid: false, IsClosed: false } output)
        {
            HideNativeViewport();
            return;
        }
        // Finish WinUI-captured drags before allowing the child to take over hit testing.
        if (!nativeViewportVisible && (mouseButtons != 0 || inputPolicy.SwallowingClick)) return;

        if (!ReferenceEquals(nativeOutput, output))
        {
            HideNativeViewport();
            if (detachingNativeOutput is { } previous && !HasDetachedNativeOutput(previous)) return;
            detachingNativeOutput = null;
            nativeOutput = output;
        }
        var window = NativeInput.awi_viewport(keys, NativeViewportCallback, GCHandle.ToIntPtr(inputGcHandle));
        if (window == 0) return;
        var offset = inputLayer.TransformToVisual(root).TransformPoint(default);
        double scale = Ui.WindowScale(this);
        int x = (int)Math.Round(offset.X * scale), y = (int)Math.Round(offset.Y * scale);
        int width = (int)Math.Ceiling(inputLayer.ActualWidth * scale);
        int height = (int)Math.Ceiling(inputLayer.ActualHeight * scale);
        if (width <= 0 || height <= 0) { HideNativeViewport(); return; }
        uint state = NativePresenter.avw_hwnd(output, window);
        bool visible = state == NativeOutputReady;
        NativeInput.awi_viewport_bounds(keys, visible, x, y, width, height);
        if (visible != nativeViewportVisible)
        {
            SetNativeViewportVisible(visible);
            if (visible) SubmitGeometry(videoSurfaces.Displayed);
        }
        if (state != nativeOutputState)
        {
            nativeOutputState = state;
            RecordReadiness(visible ? "hwnd-tearing-ready" : state == NativeOutputUnavailable ? "hwnd-tearing-unavailable" : "hwnd-tearing-pending", 0);
        }
    }

    private void HideNativeViewport()
    {
        if (nativeOutput is not { } output) return;
        nativeOutput = null;
        nativeOutputState = 0;
        SetNativeViewportVisible(false);
        if (inputHandle is { IsInvalid: false, IsClosed: false } keys)
        {
            NativeInput.awi_viewport_bounds(keys, false, 0, 0, 0, 0);
            NativeInput.awi_viewport_cursor(keys, 0);
        }
        if (!HasDetachedNativeOutput(output)) detachingNativeOutput = output;
    }

    private static bool HasDetachedNativeOutput(PresenterHandle presenter)
    {
        if (presenter.IsClosed || presenter.IsInvalid) return true;
        try { return NativePresenter.avw_hwnd(presenter, 0) is NativeOutputDetached or NativeOutputUnavailable; }
        catch (ObjectDisposedException) { return true; }
    }

    private void SetNativeViewportVisible(bool visible)
    {
        lock (viewportMouseSync)
        {
            nativeViewportVisible = visible;
            if (!visible) viewportMouse.Clear();
        }
    }

    private static void OnNativeViewportEvent(nint context, uint kind, int x, int y, int buttons, int data)
    {
        if (GCHandle.FromIntPtr(context).Target is not VideoWindow window || window.closed) return;
        lock (window.viewportMouseSync)
        {
            if (!window.nativeViewportVisible) return;
            var next = new ViewportMouse((ViewportEvent)kind, x, y, buttons, data);
            if (next.Kind == ViewportEvent.Move && window.viewportMouse.Count != 0 &&
                window.viewportMouse[^1].Kind == ViewportEvent.Move)
                window.viewportMouse[^1] = next;
            else window.viewportMouse.Add(next);
            if (!window.viewportMouseQueued)
                window.viewportMouseQueued = window.DispatcherQueue.TryEnqueue(window.DispatchNativeViewportEvents);
        }
    }

    private void DispatchNativeViewportEvents()
    {
        ViewportMouse[] events;
        lock (viewportMouseSync)
        {
            viewportMouseQueued = false;
            if (viewportMouse.Count == 0) return;
            events = viewportMouse.ToArray();
            viewportMouse.Clear();
        }
        double scale = Ui.WindowScale(this);
        foreach (var mouse in events)
        {
            if (closed || !nativeViewportVisible || LocalInputBlocked || !StreamOperable) return;
            double x = mouse.X / scale, y = mouse.Y / scale;
            switch (mouse.Kind)
            {
                case ViewportEvent.Move: MovePicturePointer(x, y); break;
                case ViewportEvent.Leave: LeavePicture(); break;
                case ViewportEvent.Press:
                case ViewportEvent.Release: UpdatePictureButtons(x, y, (uint)mouse.Buttons, mouse.Kind == ViewportEvent.Press); break;
                case ViewportEvent.Wheel:
                case ViewportEvent.HorizontalWheel: ScrollPicture(x, y, mouse.Kind == ViewportEvent.HorizontalWheel, mouse.Data); break;
                case ViewportEvent.CaptureLost: ReleaseInput(); break;
            }
        }
    }
}
