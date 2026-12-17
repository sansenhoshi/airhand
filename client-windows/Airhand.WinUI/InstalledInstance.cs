using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;

namespace Airhand.WinUI;

// Current-user-only wakeup & airhand:// invitation handoff for installed tray instances.
internal sealed class InstalledInstance : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly Task server;

    private InstalledInstance(DispatcherQueue ui, Action<string?> open)
    {
        string status = JsonSerializer.Serialize(new
        {
            protocol = 1,
            mode = "installed",
            processId = Environment.ProcessId,
            elevated = SingleInstancePolicy.IsProcessElevated()
        });
        server = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(stop.Token);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    timeout.CancelAfter(2000);
                    byte[] buffer = new byte[16384];
                    int count = await pipe.ReadAsync(buffer, timeout.Token);
                    string command = Encoding.UTF8.GetString(buffer, 0, count).Trim();
                    string response;
                    if (command == "status") response = status;
                    else if (command == "open")
                    {
                        bool queued = ui.TryEnqueue(() => { if (!stop.IsCancellationRequested) open(null); });
                        response = queued ? "{\"queued\":true}" : "{\"error\":\"unavailable\"}";
                    }
                    else if (command.StartsWith("invite:", StringComparison.Ordinal))
                    {
                        string invite = command["invite:".Length..].Trim();
                        bool queued = invite.Length is > 0 and <= 8192 &&
                            ui.TryEnqueue(() => { if (!stop.IsCancellationRequested) open(invite); });
                        response = queued ? "{\"queued\":true}" : "{\"error\":\"invalid invitation\"}";
                    }
                    else response = "{\"error\":\"unsupported request\"}";
                    await pipe.WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), timeout.Token);
                    await pipe.FlushAsync(timeout.Token);
                }
                catch (OperationCanceledException) { if (stop.IsCancellationRequested) break; }
                catch (IOException) { }
            }
        });
    }

    internal static string PipeName
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            string sid = (identity.User?.Value ?? throw new InvalidOperationException(L.Text("无法识别当前用户", "Cannot identify the current account"))).Replace('-', '_');
            return "Airhand.WinUI.Instance." + sid;
        }
    }

    internal static InstalledInstance? TryCreate(DispatcherQueue ui, Action<string?> open)
    {
        try { return new InstalledInstance(ui, open); }
        catch { return null; }
    }

    private static async Task<string?> RequestAsync(string payload, int connectMs = 350)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var connectTimeout = new CancellationTokenSource(connectMs);
            await pipe.ConnectAsync(connectTimeout.Token);
            using var ioTimeout = new CancellationTokenSource(2000);
            byte[] outbound = Encoding.UTF8.GetBytes(payload + "\n");
            await pipe.WriteAsync(outbound, ioTimeout.Token);
            await pipe.FlushAsync(ioTimeout.Token);
            byte[] reply = new byte[4096];
            int count = await pipe.ReadAsync(reply, ioTimeout.Token);
            return count > 0 ? Encoding.UTF8.GetString(reply, 0, count) : null;
        }
        catch { return null; }
    }

    internal static async Task<(bool Reused, string? BlockMessage)> TryForwardExistingAsync(
        bool currentElevated, bool openConsole, string? invitation)
    {
        string? statusText = await RequestAsync("status");
        if (string.IsNullOrWhiteSpace(statusText)) return (false, null);
        try
        {
            using var document = JsonDocument.Parse(statusText);
            if (!SingleInstancePolicy.CanReuseDevelopmentInstance(currentElevated, document.RootElement))
                return (false, SingleInstancePolicy.ElevatedBlockedByRunningTrayMessage);
        }
        catch { return (false, null); }

        if (!openConsole && string.IsNullOrWhiteSpace(invitation))
            return (true, null);

        string command = !string.IsNullOrWhiteSpace(invitation) ? "invite:" + invitation.Trim() : "open";
        string? reply = await RequestAsync(command, 800);
        bool queued = reply?.Contains("\"queued\":true", StringComparison.Ordinal) == true;
        return (queued, null);
    }

    public void Dispose()
    {
        stop.Cancel();
        _ = server.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
    }
}
