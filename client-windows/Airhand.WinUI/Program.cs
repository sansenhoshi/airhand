using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Airhand.WinUI;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && SingleInstancePolicy.IsServiceCliFlag(args[0]))
        {
            int exitCode = CoreNative.awc_service_cli();
            if (exitCode != int.MinValue) return exitCode;
        }
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
        return Environment.ExitCode;
    }
}
