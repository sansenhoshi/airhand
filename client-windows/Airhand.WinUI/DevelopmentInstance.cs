using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;

namespace Airhand.WinUI;

// Current-user-only handoff. This never stops another client or a service.
internal sealed class DevelopmentInstance : IDisposable
{
    private readonly Mutex mutex;
    private readonly CancellationTokenSource stop = new();
    private Task? server;
    private DevelopmentInstance(Mutex mutex) { this.mutex = mutex; }
    internal static string PipeName { get { using var identity = WindowsIdentity.GetCurrent(); return "Airhand.WinUI.Source." + (identity.User?.Value ?? throw new InvalidOperationException(L.Text("无法识别当前用户", "Cannot identify the current account"))).Replace('-', '_'); } }
    internal static async Task<DevelopmentInstance?> CreateAsync(DispatcherQueue ui, Action open)
    {
        var mutex = new Mutex(false, "Local\\" + PipeName, out bool created);
        if (!created) { mutex.Dispose(); return null; }
        var instance = new DevelopmentInstance(mutex);
        try
        {
            string status = await Task.Run(() =>
            {
                string fingerprint = "";
                string manifest = Path.Combine(AppContext.BaseDirectory, "source-build.json");
                if (File.Exists(manifest)) { using var document = JsonDocument.Parse(File.ReadAllText(manifest)); fingerprint = document.RootElement.GetProperty("sourceFingerprint").GetString() ?? ""; }
                string dll = typeof(App).Assembly.Location;
                bool elevated = SingleInstancePolicy.IsProcessElevated();
                return JsonSerializer.Serialize(new { protocol = 1, mode = "source", processId = Environment.ProcessId, executable = Environment.ProcessPath, sourceFingerprint = fingerprint, assemblyHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dll))), elevated });
            });
            instance.server = Task.Run(async () =>
            {
                while (!instance.stop.IsCancellationRequested)
                {
                    try
                    {
                        using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                        await pipe.WaitForConnectionAsync(instance.stop.Token);
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(instance.stop.Token); timeout.CancelAfter(2000);
                        byte[] request = new byte[64]; int count = await pipe.ReadAsync(request, timeout.Token);
                        string command = Encoding.UTF8.GetString(request, 0, count).Trim();
                        string response = command == "diagnostics" ? JsonSerializer.Serialize(DisplaySwitchLog.Status) : command == "status" ? status : command == "open" && ui.TryEnqueue(() => { if (!instance.stop.IsCancellationRequested) open(); }) ? "{\"queued\":true}" : "{\"error\":\"unsupported request\"}";
                        await pipe.WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), timeout.Token); await pipe.FlushAsync(timeout.Token);
                    }
                    catch (OperationCanceledException) { if (instance.stop.IsCancellationRequested) break; }
                    catch (IOException) { }
                }
            });
            return instance;
        }
        catch { instance.Dispose(); throw; }
    }
    internal static async Task<(bool Reused, string? BlockMessage)> TryReuseExistingAsync(bool currentElevated)
    {
        if (currentElevated)
        {
            using var statusPipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var statusTimeout = new CancellationTokenSource(3000);
            await statusPipe.ConnectAsync(statusTimeout.Token);
            await statusPipe.WriteAsync(Encoding.UTF8.GetBytes("status\n"), statusTimeout.Token);
            await statusPipe.FlushAsync(statusTimeout.Token);
            byte[] statusReply = new byte[4096];
            int statusCount = await statusPipe.ReadAsync(statusReply, statusTimeout.Token);
            using var document = JsonDocument.Parse(statusReply.AsMemory(0, statusCount));
            if (!SingleInstancePolicy.CanReuseDevelopmentInstance(true, document.RootElement))
                return (false, SingleInstancePolicy.ElevatedBlockedByNonElevatedSourceMessage);
        }
        return (await OpenExistingAsync(), null);
    }
    internal static async Task<bool> OpenExistingAsync()
    {
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var timeout = new CancellationTokenSource(3000); await pipe.ConnectAsync(timeout.Token);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes("open\n"), timeout.Token); await pipe.FlushAsync(timeout.Token);
        byte[] reply = new byte[256]; int count = await pipe.ReadAsync(reply, timeout.Token);
        return Encoding.UTF8.GetString(reply, 0, count).Contains("\"queued\":true", StringComparison.Ordinal);
    }
    public void Dispose()
    {
        stop.Cancel();
        // Dispose the owned handle; no process other than this owner is affected.
        mutex.Dispose();
    }
}
