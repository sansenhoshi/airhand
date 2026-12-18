using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace Airhand.WinUI;

// Attached only to interactive windows. UI previews never read or write sizes.
internal sealed class WindowSizeMemory
{
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public uint Size; public Rect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    private readonly Window window;
    private readonly AppWindow appWindow;
    private readonly DispatcherQueue dispatcher;
    private readonly Action<string> report;
    private readonly DispatcherQueueTimer timer;
    private string? key;
    private WindowSizeSnapshot? last;
    private bool ready, stopped, adjustedBeforeBinding;
    private bool fullscreenTransition;
    private int restoreRevision;
    private Task pending = Task.CompletedTask;

    internal WindowSizeMemory(Window window, string? key, Action<string> report)
    {
        if (AutomationLease.Active) throw new InvalidOperationException("UI validation cannot attach user window-size persistence.");
        this.window = window; appWindow = window.AppWindow; dispatcher = window.DispatcherQueue; this.key = key; this.report = report;
        timer = dispatcher.CreateTimer(); timer.IsRepeating = false; timer.Interval = TimeSpan.FromMilliseconds(750);
        timer.Tick += (_, _) => QueueSave();
        Restore();
        appWindow.Changed += Changed; appWindow.Closing += Closing;
    }
    internal void BindDevice(string hostKey)
    {
        string nextKey = WindowSizePreferences.KeyForDevice(hostKey);
        if (stopped || nextKey == key) return; // Reconnect must not resize again.
        if (key is not null) QueueSave();
        key = nextKey;
        if (!adjustedBeforeBinding && appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored }) Restore();
        else Capture(); // Respect a resize/fullscreen choice made while connecting.
    }
    internal void UnbindDevice()
    {
        timer.Stop();
        key = null;
    }
    internal void RestoreWindowed()
    {
        if (stopped) return;
        if (appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored }) { Capture(); return; }
        var normalSize = last;
        ready = false; timer.Stop();
        if (appWindow.Presenter is not OverlappedPresenter) appWindow.SetPresenter(AppWindowPresenterKind.Default);
        if (appWindow.Presenter is OverlappedPresenter presenter) presenter.Restore(false);
        Restore(normalSize);
    }
    internal void BeginTemporaryFullscreen()
    {
        if (stopped || fullscreenTransition) return;
        last ??= ReadSize(null);
        fullscreenTransition = true;
        ready = false;
        timer.Stop();
        QueueSave();
    }
    internal void EndTemporaryFullscreen()
    {
        if (stopped || !fullscreenTransition) return;
        var normalSize = last;
        if (appWindow.Presenter is not OverlappedPresenter) appWindow.SetPresenter(AppWindowPresenterKind.Default);
        if (appWindow.Presenter is OverlappedPresenter presenter && presenter.State != OverlappedPresenterState.Restored) presenter.Restore(false);
        Restore(normalSize, endFullscreenTransition: true);
    }
    private void Restore(WindowSizeSnapshot? current = null, bool endFullscreenTransition = false)
    {
        ready = false; timer.Stop(); int revision = ++restoreRevision;
        var saved = current ?? (key is null ? null : UserPreferences.Current.WindowSizes.Get(key));
        if (saved is null) Ui.Resize(window, 900, 700);
        last = saved ?? ReadSize(null);
        if (last is { IsValid: true } size && appWindow.Presenter is OverlappedPresenter)
        {
            var monitor = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(MonitorFromWindow(WinRT.Interop.WindowNative.GetWindowHandle(window), 2), ref monitor) && monitor.Work.Right > monitor.Work.Left && monitor.Work.Bottom > monitor.Work.Top)
            {
                var minimum = WindowSizeSnapshot.SessionMinimum;
                var bounded = new WindowSizeSnapshot(Math.Max(size.WidthDip, minimum.WidthDip), Math.Max(size.HeightDip, minimum.HeightDip));
                var work = monitor.Work; var pixels = bounded.Fit(Ui.WindowScale(window), work.Right - work.Left, work.Bottom - work.Top);
                var position = appWindow.Position;
                appWindow.MoveAndResize(new Windows.Graphics.RectInt32(
                    Math.Clamp(position.X, work.Left, work.Right - pixels.Width), Math.Clamp(position.Y, work.Top, work.Bottom - pixels.Height), pixels.Width, pixels.Height));
            }
        }
        // Drain programmatic resize events before accepting subsequent changes.
        dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (stopped || revision != restoreRevision) return;
            last = ReadSize(last); ready = true;
            if (endFullscreenTransition) fullscreenTransition = false;
        });
    }
    private WindowSizeSnapshot? ReadSize(WindowSizeSnapshot? previous)
    {
        var mode = appWindow.Presenter is not OverlappedPresenter presenter ? RememberedWindowMode.FullScreen
            : presenter.State == OverlappedPresenterState.Minimized ? RememberedWindowMode.Minimized
            : presenter.State == OverlappedPresenterState.Maximized ? RememberedWindowMode.Maximized : RememberedWindowMode.Restored;
        var size = appWindow.Size;
        return WindowSizeSnapshot.Observe(previous, size.Width, size.Height, Ui.WindowScale(window), mode);
    }
    private void Capture()
    {
        if (!ready || stopped || fullscreenTransition) return;
        var next = ReadSize(last);
        if (next == last) return;
        last = next;
        if (key is null) adjustedBeforeBinding = true;
        else { timer.Stop(); timer.Start(); }
    }
    private void Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (fullscreenTransition) return;
        if (args.DidSizeChange || args.DidPresenterChange || args.DidPositionChange) Capture();
    }
    private void Closing(AppWindow sender, AppWindowClosingEventArgs args) => Capture();
    private void QueueSave()
    {
        if (key is not { } target || last is not { IsValid: true } size) return;
        pending = SaveAfterAsync(pending, target, size);
    }
    private async Task SaveAfterAsync(Task previous, string target, WindowSizeSnapshot size)
    {
        try
        {
            await previous.ConfigureAwait(false);
            await Task.Run(() => UserPreferences.SaveAsync(current => current with { WindowSizes = current.WindowSizes.With(target, size) })).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.WriteLine("Window-size preference save failed: " + error.Message);
            dispatcher.TryEnqueue(() => report(L.Text("窗口大小未保存：", "Could not save the window size: ") + error.Message));
        }
    }
    internal Task FlushAsync()
    {
        if (!stopped) { Capture(); timer.Stop(); QueueSave(); }
        return pending;
    }
    internal Task StopAndSaveAsync()
    {
        if (stopped) return pending;
        // Closing/Changed captured geometry while the HWND was still valid.
        timer.Stop(); stopped = true;
        try { appWindow.Changed -= Changed; appWindow.Closing -= Closing; }
        catch (Exception error) when (error is COMException or ObjectDisposedException) { System.Diagnostics.Trace.WriteLine("Window-size event detach after HWND close: " + error.Message); }
        QueueSave(); return pending;
    }
}
