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
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private static extern TrayHandle awt_create_localized(string icon, int chinese);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private static extern void awt_status_localized(TrayHandle handle, string host, int legacyTerminalState, uint controllers, int chinese);
    internal static TrayHandle awt_create(string icon) => awt_create_localized(icon, L.IsChinese ? 1 : 0);
    internal static void awt_status(TrayHandle handle, string host, uint controllers) =>
        awt_status_localized(handle, host, -1, controllers, L.IsChinese ? 1 : 0);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern uint awt_poll(TrayHandle handle);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern void awt_close(nint handle);
}
