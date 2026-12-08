using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace Airhand.WinUI;

internal sealed class AutomationLease : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Tick; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput value);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    private readonly CancellationTokenSource stop = new();
    internal static bool Active { get; private set; }
    internal static bool IsScenario(string[] args) => args.Any(a => a is "--ui-preview" or "--candidate-smoke" or "--smoke" or "--authenticated-pipe" or "--preview-fixture");
    internal static AutomationLease Start(string[] args, DispatcherQueue ui, Action<string> abort)
    {
        string? token = Environment.GetEnvironmentVariable("AIRHAND_TEST_SESSION");
        int index = Array.IndexOf(args, "--test-session");
        if (!Guid.TryParseExact(token, "N", out _) || index < 0 || index + 1 >= args.Length || args[index + 1] != token || Environment.GetEnvironmentVariable("AIRHAND_TEST_INPUT_POLICY") != "disabled")
            throw new InvalidOperationException("Automated scenarios require the guarded test runner with input disabled.");
        if (!uint.TryParse(Environment.GetEnvironmentVariable("AIRHAND_TEST_INPUT_TICK"), out uint original) || !DateTimeOffset.TryParse(Environment.GetEnvironmentVariable("AIRHAND_TEST_DEADLINE"), out var deadline))
            throw new InvalidOperationException("Invalid automation lease.");
        var lease = new AutomationLease(); Active = true;
        bool offscreen = args.Contains("--ui-offscreen"); nint initialForeground = GetForegroundWindow();
        _ = Task.Run(async () =>
        {
            bool seenOwnWindow = false;
            try
            {
                while (!lease.stop.IsCancellationRequested)
                {
                    var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
                    string? reason = !GetLastInputInfo(ref input) || input.Tick != original ? "User activity interrupted validation." : DateTimeOffset.UtcNow > deadline ? "Validation lease expired." : null;
                    nint window = GetForegroundWindow(); GetWindowThreadProcessId(window, out uint owner);
                    if (offscreen && window != initialForeground) reason ??= "Offscreen validation changed foreground ownership.";
                    if (owner == Environment.ProcessId) seenOwnWindow = true;
                    else if (seenOwnWindow && window != 0) reason ??= "Foreground ownership changed.";
                    if (reason is not null) { ui.TryEnqueue(() => abort(reason)); return; }
                    await Task.Delay(100, lease.stop.Token);
                }
            }
            catch (OperationCanceledException) { }
        });
        return lease;
    }
    public void Dispose() { stop.Cancel(); /* Input remains disabled until this test process exits. */ }
}
