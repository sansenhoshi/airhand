using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Airhand.WinUI;

[StructLayout(LayoutKind.Sequential)]
internal struct PresenterStats
{
    public ulong Frames, Presents, GeometrySubmitted, GeometryApplied, GeometryProcessed, WorkerWakeups, DeviceGeneration, DeviceRecoveries, StreamEpoch, PresentedEpoch;
    public uint Width, Height;
    public int Error;
    public uint RecoveryState;
}

internal sealed class PresenterHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    private PresenterHandle() : base(true) { }
    protected override bool ReleaseHandle() { NativePresenter.avw_close(handle); return true; }
}

internal static class NativePresenter
{
    private const string Library = "airhand_winui_presenter.dll";
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint avw_version();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern PresenterHandle avw_create();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint avw_swap_chain(PresenterHandle handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool avw_resize(PresenterHandle handle, uint width, uint height, float scaleX, float scaleY);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool avw_replay(PresenterHandle handle, string path, uint width, uint height, uint codec);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool avw_push(PresenterHandle handle, byte[] data, nuint length,
        uint codec, uint width, uint height, [MarshalAs(UnmanagedType.I1)] bool key, ulong timestamp, ulong epoch);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool avw_stats(PresenterHandle handle, out PresenterStats stats);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern void avw_device_detached(PresenterHandle handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] internal static extern bool avw_keyframe_requested(PresenterHandle handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] internal static extern bool avw_reset_device(PresenterHandle handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern nuint avw_diagnostic(PresenterHandle handle, byte[] buffer, nuint capacity);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] internal static extern ulong avw_begin_stream(PresenterHandle handle, ulong epoch);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void avw_close(nint handle);
}

// WinUI 3's interface, not Windows.UI.Xaml's different IID.
[ComImport, Guid("63AAD0B8-7C24-40FF-85A8-640D944CC325"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISwapChainPanelNative
{
    void SetSwapChain(nint swapChain);
}
