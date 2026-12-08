using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace Airhand.WinUI;
internal sealed class TrayHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    private TrayHandle() : base(true) { }
    protected override bool ReleaseHandle() { NativeTray.awt_close(handle); return true; }
}
internal static class NativeTray
{
    private const string Dll = "airhand_winui_presenter.dll";
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] internal static extern TrayHandle awt_create(string icon);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] internal static extern void awt_status(TrayHandle handle, string host, int terminal, uint controllers);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern uint awt_poll(TrayHandle handle);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern void awt_close(nint handle);
}
