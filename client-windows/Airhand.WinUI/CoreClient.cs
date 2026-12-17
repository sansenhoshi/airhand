using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace Airhand.WinUI;

internal sealed class CoreHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    internal CoreHandle(ulong id) : base(true) => SetHandle((nint)id);
    protected override bool ReleaseHandle() { CoreNative.awc_close((ulong)handle); return true; }
}
internal static class CoreNative
{
    private const string Dll = "airhand_winui_core.dll";
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern uint awc_version();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern int awc_service_cli();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int awc_start_network_log(byte[] path, nuint length);
    internal static bool StartNetworkLog(string directory)
    {
        var path = Encoding.UTF8.GetBytes(directory);
        return awc_start_network_log(path, (nuint)path.Length) == 0;
    }
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern int awc_prepare_profile(byte[] options, nuint length, byte[] error, nuint capacity);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern ulong awc_start(byte[] options, nuint length, byte[] error, nuint capacity);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern int awc_submit(CoreHandle handle, byte[] json, nuint length);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern int awc_poll(CoreHandle handle, byte[] buffer, nuint capacity, out ulong window, out uint kind, out nuint length);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern void awc_wait(CoreHandle handle, uint milliseconds);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern void awc_close(ulong handle);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern int awc_bind_presenter(CoreHandle handle, ulong window, byte stream, nuint presenter, nuint pushFn, ulong epoch);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] internal static extern int awc_input(CoreHandle handle, ulong window, byte kind, int a, int b, float fx, float fy, nint code, nuint codeLen);

    private static nint inputFunction;
    internal static nint InputFunctionPointer
    {
        get
        {
            nint cached = Volatile.Read(ref inputFunction);
            if (cached != 0) return cached;
            nint handle = NativeLibrary.Load(Dll, typeof(CoreNative).Assembly, null);
            nint exported = NativeLibrary.GetExport(handle, "awc_input");
            Volatile.Write(ref inputFunction, exported);
            return exported;
        }
    }
}
internal sealed class CoreClient : IAsyncDisposable
{
    private readonly CoreHandle handle;
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> pending = new();
    private long next;
    private Task? pump;
    internal event Action<ulong, JsonElement>? Event;
    internal Func<ulong, JsonElement, Task>? OrderedDisplayEvent { get; set; }
    internal event Action<ulong, ReadOnlyMemory<byte>>? Frame;
    internal event Action<ulong, ReadOnlyMemory<byte>>? DirectFrameMeta;
    internal ulong RawId => handle is { IsClosed: false, IsInvalid: false } ? (ulong)handle.DangerousGetHandle() : 0;
    private CoreClient(CoreHandle handle) => this.handle = handle;
    internal void BindPresenter(ulong window, uint stream, nint presenter, ulong epoch)
    {
        if (stop.IsCancellationRequested || handle.IsClosed || handle.IsInvalid || stream > 7) return;
        nuint fn = presenter != 0 ? (nuint)NativePresenter.PushFunctionPointer : 0;
        CoreNative.awc_bind_presenter(handle, window, (byte)stream, (nuint)presenter, fn, epoch);
    }
    internal void SendReleaseAll(ulong window)
    {
        if (AutomationLease.Active) throw new InvalidOperationException(L.Text("自动验证期间已禁用远程操作。", "Remote actions are disabled in automated validation."));
        if (stop.IsCancellationRequested || handle.IsClosed || handle.IsInvalid || window == 0) return;
        CoreNative.awc_input(handle, window, 6, 0, 0, 0f, 0f, 0, 0);
    }
    internal static async Task<CoreClient> StartAsync(string config, bool isolated = false, bool openConsole = true, bool development = false, string? hostMode = null)
    {
        var owned = await Task.Run(() =>
        {
            if (CoreNative.awc_version() != 3) throw new InvalidOperationException(L.Text("核心组件版本不匹配", "Core ABI version mismatch"));
            if (DisplaySwitchLog.Current is { } log && !CoreNative.StartNetworkLog(Path.GetDirectoryName(log.FilePath)!))
                log.Record(new(1, DateTimeOffset.UtcNow, Environment.ProcessId, 0, -1, "network-log-unavailable", 0, -1, -1, -1, -1, 0, 0, 0, 0));
            byte[] options = JsonSerializer.SerializeToUtf8Bytes(new { config = Path.GetFullPath(config), isolated, openConsole, development, hostMode });
            byte[] error = new byte[8192];
            ulong id = CoreNative.awc_start(options, (nuint)options.Length, error, (nuint)error.Length);
            if (id == 0) throw new InvalidOperationException(Encoding.UTF8.GetString(error.AsSpan(0, Array.IndexOf(error, (byte)0) is int n && n >= 0 ? n : error.Length)));
            return new CoreHandle(id);
        });
        return new CoreClient(owned);
    }
    internal static Task PrepareSourceProfileAsync(string mode) => Task.Run(() =>
    {
        if (AutomationLease.Active) throw new InvalidOperationException(L.Text("只读验证不能准备运行配置", "Read-only validation cannot prepare a runtime configuration."));
        if (CoreNative.awc_version() != 3) throw new InvalidOperationException(L.Text("核心组件版本不匹配", "Core ABI version mismatch"));
        byte[] options = JsonSerializer.SerializeToUtf8Bytes(new { source = SourceRuntimeChoice.Snapshot, mode }); byte[] error = new byte[8192];
        if (CoreNative.awc_prepare_profile(options, (nuint)options.Length, error, (nuint)error.Length) != 0)
            throw new IOException(Encoding.UTF8.GetString(error.AsSpan(0, Array.IndexOf(error, (byte)0) is int n && n >= 0 ? n : error.Length)));
    });
    internal void StartPump() => pump ??= Task.Run(Pump);
    internal async Task<JsonElement> RequestAsync(object payload, TimeSpan? timeout = null)
    {
        long id = Interlocked.Increment(ref next);
        var done = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = done;
        try
        {
            var node = JsonSerializer.SerializeToNode(payload)!.AsObject(); node["id"] = id;
            Send(node);
            return await done.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(30), stop.Token);
        }
        finally { pending.TryRemove(id, out _); }
    }
    internal void Send(object payload)
    {
        if (AutomationLease.Active)
        {
            var request = JsonSerializer.SerializeToElement(payload);
            string op = request.GetProperty("op").GetString() ?? "";
            if (op is "input" or "mic" or "offerFiles" or "watchDevices" or "devicePreview" or "revokePairing" or "editDevice" or "saveDevices" or "saveQuality" or "remoteTerminal" or "setHostSetting" or "setDiagnostics" or "setAutostart" or "setForceRelay" or "setServer" or "hostAction" || (op == "command" && request.GetProperty("command").GetProperty("cmd").GetString() != "keyframe"))
                throw new InvalidOperationException(L.Text("自动验证期间已禁用远程操作。", "Remote actions are disabled in automated validation."));
        }
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (CoreNative.awc_submit(handle, json, (nuint)json.Length) != 0) throw new InvalidOperationException(L.Text("核心组件拒绝了命令", "Core command rejected"));
    }
    private async Task Pump()
    {
        byte[] buffer = new byte[512 * 1024];
        try
        {
            while (!stop.IsCancellationRequested)
            {
                int result = CoreNative.awc_poll(handle, buffer, (nuint)buffer.Length, out ulong window, out uint kind, out nuint size);
                if (result == 0) { CoreNative.awc_wait(handle, 100); continue; }
                if (result == 2)
                {
                    if (size > 64 * 1024 * 1024) throw new InvalidDataException(L.Text("核心组件消息超出大小限制", "Core message exceeds limit"));
                    buffer = new byte[(int)size]; continue;
                }
                if (result < 0) throw new InvalidOperationException(L.Text("核心组件句柄已关闭", "Core handle closed"));
                if (kind == 2) { Frame?.Invoke(window, buffer.AsMemory(0, (int)size)); continue; }
                if (kind == 3) { DirectFrameMeta?.Invoke(window, buffer.AsMemory(0, (int)size)); continue; }
                using var document = JsonDocument.Parse(buffer.AsMemory(0, (int)size));
                var value = document.RootElement.Clone();
                if (value.GetProperty("type").GetString() == "reply")
                {
                    if (pending.TryRemove(value.GetProperty("id").GetInt64(), out var done))
                    {
                        if (value.GetProperty("ok").GetBoolean()) done.TrySetResult(value.GetProperty("value").Clone());
                        else done.TrySetException(new InvalidOperationException(value.GetProperty("error").GetString()));
                    }
                }
                else await CoreEventDispatch.ApplyAsync(window, value, Event, OrderedDisplayEvent, stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            foreach (var entry in pending.Values) entry.TrySetException(error);
            if (!stop.IsCancellationRequested) Event?.Invoke(0, JsonSerializer.SerializeToElement(new { type = "fatal", message = error.Message }));
        }
    }
    public async ValueTask DisposeAsync()
    {
        stop.Cancel(); if (pump is not null) await pump;
        foreach (var entry in pending.Values) entry.TrySetCanceled();
        await Task.Run(handle.Dispose); stop.Dispose();
    }
}
