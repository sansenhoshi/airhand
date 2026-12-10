using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace Airhand.WinUI;
internal sealed class InputHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    private InputHandle() : base(true) { }
    protected override bool ReleaseHandle() { NativeInput.awi_close(handle); return true; }
}
internal static class NativeInput
{
    private const string Dll = "airhand_winui_presenter.dll";
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void LocalEventCallback(nint context, uint eventCode);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void ViewportCallback(nint context, uint eventCode, int x, int y, int buttons, int data);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern uint awi_version();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern nint awi_cursor_create(byte[] rgba, nuint bytes, uint width, uint height, uint hotX, uint hotY, double scale);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern void awi_release_key(InputHandle handle, uint virtualKey);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern void awi_relative(InputHandle handle, [MarshalAs(UnmanagedType.I1)] bool enabled, int x, int y, int width, int height);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern InputHandle awi_create(nint root);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern void awi_owner(InputHandle handle, [MarshalAs(UnmanagedType.I1)] bool active, [MarshalAs(UnmanagedType.I1)] bool hover, [MarshalAs(UnmanagedType.I1)] bool reset);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] internal static extern bool awi_active(InputHandle handle);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] internal static extern bool awi_pointer_over(InputHandle handle);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] internal static extern bool awi_send(InputHandle handle, byte[] value, nuint length);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern nuint awi_poll(InputHandle handle, byte[] buffer, nuint capacity);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern void awi_wait(InputHandle handle, uint milliseconds);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern void awi_close(nint handle);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern void awi_bind_core(InputHandle handle, ulong coreId, ulong window, nint inputFn, nint localFn, nint localCtx);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern void awi_window_state(InputHandle handle, [MarshalAs(UnmanagedType.I1)] bool foreground, [MarshalAs(UnmanagedType.I1)] bool pointerOver);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] internal static extern bool awi_input(InputHandle handle, byte kind, int a, int b, float fx, float fy, nint code, nuint codeLen);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern nint awi_viewport(InputHandle handle, ViewportCallback? callback, nint context);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern void awi_viewport_bounds(InputHandle handle, [MarshalAs(UnmanagedType.I1)] bool visible, int x, int y, int width, int height);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern void awi_viewport_cursor(InputHandle handle, nint cursor);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern void awi_viewport_release(InputHandle handle);
}
