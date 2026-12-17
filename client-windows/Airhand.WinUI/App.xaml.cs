using System.Text.Json;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using Microsoft.UI.Xaml;

namespace Airhand.WinUI;

public partial class App : Application
{
    private readonly HashSet<VideoWindow> windows = [];
    private bool smokeRunning;
    private bool authenticatedProbe;
    // Explicit experimental keepalive: last visible close must finish native
    // teardown before Exit. Production tray/service lifetime is not wired here.
    private Window? lifetimeAnchor;
    private ClientShell? shell;
    private AutomationLease? automation;
    private DevelopmentInstance? developmentInstance;
    private InstalledInstance? installedInstance;

    public App() { InitializeComponent(); }

    internal VideoWindow OpenWindow()
    {
        var window = new VideoWindow(OpenWindow, authenticatedProbe);
        windows.Add(window);
        window.Closed += async (_, _) =>
        {
            windows.Remove(window);
            await window.Released;
            if (windows.Count == 0 && !smokeRunning) Exit();
        };
        window.Activate();
        return window;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var arguments = Environment.GetCommandLineArgs();
        if (arguments is [var executable, "--airhand-restart-wait", var processId, .. var launchArguments])
        {
            _ = ResumeAfterRestartAsync(processId, [executable, .. launchArguments]);
            return;
        }
        ContinueLaunch(arguments);
    }
    private async Task ResumeAfterRestartAsync(string parentProcessId, string[] arguments)
    {
        try
        {
            if (!int.TryParse(parentProcessId, out int processId) || processId <= 0)
                throw new ArgumentException("The restart process identifier is invalid.");
            try
            {
                using var previous = Process.GetProcessById(processId);
                await previous.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (ArgumentException) { }
            ContinueLaunch(arguments);
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.WriteLine(error.GetType().Name);
            Environment.ExitCode = 2;
            Exit();
        }
    }
    private void ContinueLaunch(string[] arguments)
    {
        if (arguments is [_, "--verify-console-startup"])
        {
            try
            {
                var client = new ClientShell(this, Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
                var window = new ConsoleWindow(client, startupProbe: true);
                window.VerifyConsoleLanguages();
                window.Close();
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                Environment.ExitCode = 2;
            }
            finally { Exit(); }
            return;
        }
        if (arguments is [_, "--verify-diagnostics", var root])
        {
            _ = VerifyDiagnosticsAsync(root);
            return;
        }
        if (AutomationLease.IsScenario(arguments))
        {
            try { automation = AutomationLease.Start(arguments, Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread(), reason => { Environment.ExitCode = 3; if (shell is not null) _ = shell.ExitAsync(false); else Exit(); }); }
            catch (Exception error) { System.Diagnostics.Trace.WriteLine(error.Message); Environment.ExitCode = 3; Exit(); return; }
        }
        // Existing visual fixtures assert Chinese labels independently of the test machine's language.
        L.Apply(arguments.Contains("--ui-preview") ? L.Chinese : UserPreferences.Current.Language);
        if (arguments.Contains("--development")) { _ = StartDevelopmentAsync(arguments); return; }
        if (!AutomationLease.Active && (UserPreferences.Current.DebugModeEnabled || arguments.Contains("--diagnostics") ||
            File.Exists(Path.Combine(AppContext.BaseDirectory, "airhand-test-build.txt"))))
            DisplaySwitchLog.Start(DisplaySwitchLog.TestRoot);
        if (!AutomationLease.Active) ApplySavedTheme();
        LaunchClient(arguments);
    }
    internal async Task RestartClientAsync()
    {
        if (shell is null) throw new InvalidOperationException(L.Text("应用尚未完成启动", "The application has not finished starting."));
        Process? replacement = null;
        try
        {
            string executable = Environment.ProcessPath ?? throw new InvalidOperationException(L.Text("找不到应用程序路径", "The application path is unavailable."));
            var start = new ProcessStartInfo(executable) { UseShellExecute = false };
            start.ArgumentList.Add("--airhand-restart-wait");
            start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (shell.Development) start.ArgumentList.Add("--development");
            else
            {
                if (!string.IsNullOrEmpty(shell.ConfigPath))
                {
                    start.ArgumentList.Add("--config");
                    start.ArgumentList.Add(shell.ConfigPath);
                }
                start.ArgumentList.Add("--console");
            }
            replacement = Process.Start(start) ?? throw new IOException(L.Text("无法启动新的应用进程", "Could not start the replacement application process."));
            await shell.ExitAsync(false);
            if (!shell.ShutdownCompleted)
                throw new IOException(L.Text("应用未能完成关闭，因此没有重启", "The application could not shut down, so it was not restarted."));
        }
        catch
        {
            try { if (replacement is { HasExited: false }) replacement.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            replacement?.Dispose();
            throw;
        }
        replacement?.Dispose();
    }
    // Exercise the shipped executable and real log writer without opening a
    // window, reading user configuration, or attaching to a host service.
    private async Task VerifyDiagnosticsAsync(string root)
    {
        try
        {
            await using var log = new DisplaySwitchLog(Path.Combine(Path.GetFullPath(root), "diagnostics"));
            if (!CoreNative.StartNetworkLog(Path.GetDirectoryName(log.FilePath)!)) throw new IOException("network log self-test failed");
            await log.Ready.WaitAsync(TimeSpan.FromSeconds(10));
            if (log.Failure is not null) throw new IOException(log.Failure);
            RemoteInputLayer.VerifyCursorAssignment();
            log.Record(new(1, DateTimeOffset.UtcNow, Environment.ProcessId, 0, -1,
                "winui-cursor-assignment-self-test", 0, -1, -1, -1, -1, 0, 0, 0, 0));
            log.Record(new(1, DateTimeOffset.UtcNow, Environment.ProcessId, 0, -1,
                "diagnostics-self-test", 0, -1, -1, -1, -1, 0, 0, 0, 0));
            log.RecordCursorPolicy(new(1, DateTimeOffset.UtcNow, Environment.ProcessId, 0, 1, 0,
                "cursor-policy-self-test", 250, true, false, 8, 1, 0, 1, 1, 4, 4, 0, 0));
            log.RecordAudio(0, JsonSerializer.SerializeToElement(new { enabled = true, ready = true,
                packets = 12, bufferedMs = 42.5, targetMs = 60, underruns = 1, skips = 0,
                buffering = false, inputDrops = 2, sequenceGaps = 3, lateOrDuplicate = 4, decodeErrors = 0,
                deviceEmptyEvents = 1, deviceBufferFrames = 2400, devicePaddingFrames = 960,
                error = "self-test-private-text-must-not-be-logged" }), selfTest: true);
        }
        catch (Exception error) { System.Diagnostics.Trace.WriteLine(error.GetType().Name); Environment.ExitCode = 2; }
        finally { Exit(); }
    }
    private async Task StartDevelopmentAsync(string[] arguments)
    {
        try
        {
            if (AutomationLease.Active) throw new InvalidOperationException("Automation cannot attach to the interactive source instance");
            developmentInstance = await DevelopmentInstance.CreateAsync(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread(), () => shell?.OpenConsole());
            if (developmentInstance is null)
            {
                var (reused, blockMessage) = await DevelopmentInstance.TryReuseExistingAsync(SingleInstancePolicy.IsProcessElevated());
                if (!reused && blockMessage is not null)
                {
                    ApplySavedTheme();
                    lifetimeAnchor = new Window();
                    shell = new ClientShell(this, Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
                    shell.ReportError(blockMessage);
                    return;
                }
                Exit();
                return;
            }
            DisplaySwitchLog.Start(SourceRuntimeChoice.Root);
            ApplySavedTheme();
            LaunchClient(arguments);
        }
        catch (Exception error) { System.Diagnostics.Trace.WriteLine(error); ReleaseDevelopmentInstance(); Environment.ExitCode = 2; Exit(); }
    }
    internal void ReleaseDevelopmentInstance() { developmentInstance?.Dispose(); developmentInstance = null; installedInstance?.Dispose(); installedInstance = null; automation?.Dispose(); }
    private static void ApplySavedTheme() => Ui.SetTheme(UserPreferences.Current.Theme == "light" ? ElementTheme.Light : UserPreferences.Current.Theme == "dark" ? ElementTheme.Dark : ElementTheme.Default);
    private void LaunchClient(string[] arguments)
    {
        lifetimeAnchor = new Window();
        if (arguments.Contains("--authenticated-pipe"))
        {
            authenticatedProbe = true;
            smokeRunning = true;
            _ = RunAuthenticatedProbeAsync(arguments);
        }
        else if (arguments.Contains("--smoke"))
        {
            smokeRunning = true;
            _ = RunSmokeAsync(arguments);
        }
        else
        {
            int preview = Array.IndexOf(arguments, "--preview-fixture");
            if (preview >= 0 && preview + 1 < arguments.Length) _ = PreviewAsync(OpenWindow(), arguments[preview + 1]);
            else
            {
                shell = new ClientShell(this, Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
                if (arguments.Contains("--ui-preview"))
                {
                    string Arg(string name, string fallback) { int i = Array.IndexOf(arguments, name); return i >= 0 && i + 1 < arguments.Length ? arguments[i + 1] : fallback; }
                    string scenario = Arg("--ui-scenario", "connect"), theme = Arg("--ui-theme", "light"), evidence = Arg("--evidence", Path.Combine(Path.GetTempPath(), "airhand-ui-preview.json"));
                    int width = int.Parse(Arg("--ui-width", "900")), height = int.Parse(Arg("--ui-height", "700"));
                    if (scenario is "session" or "control-center" or "session-header" or "surface-handoff") _ = PreviewSessionUiAsync(scenario, theme, width, height, evidence);
                    else
                    {
                        shell.OpenConsole(); _ = RunPreviewAsync();
                        async Task RunPreviewAsync() { await shell.PrepareUiPreviewAsync(scenario, theme, width, height, evidence); if (arguments.Contains("--exit-after-ui-preview")) { automation?.Dispose(); await shell.ExitAsync(false); } }
                    }
                }
                else if (arguments.Contains("--candidate-smoke")) { _ = RunCandidateSmokeAsync(arguments); }
                else if (arguments.Contains("--development")) { _ = shell.InitializeSourceAsync(); }
                else
                {
                    int isolated = Array.IndexOf(arguments, "--isolated-config");
                    shell.ExitOnConsoleCloseForTest = isolated >= 0 && arguments.Contains("--exit-on-console-close");
                    int config = Array.IndexOf(arguments, "--config");
                    if (isolated >= 0 && isolated + 1 < arguments.Length) { shell.OpenConsole(); _ = LoadClientAsync(arguments[isolated + 1], true); }
                    else
                    {
                        string? invitation = SingleInstancePolicy.ExtractInvitationArgument(arguments);
                        string? path = config >= 0 && config + 1 < arguments.Length ? arguments[config + 1] : ClientShell.FindExistingConfiguration();
                        _ = LaunchStandardAsync(path, arguments.Contains("--console"), invitation);
                    }
                }
            }
        }
    }
    private async Task PreviewSessionUiAsync(string scenario, string theme, int width, int height, string evidence)
    {
        Ui.SetTheme(theme == "dark" ? ElementTheme.Dark : ElementTheme.Light);
        var window = new VideoWindow(() => throw new NotSupportedException(), false, remote: true, captureInput: false);
        window.Closed += async (_, _) => { await window.Released; Exit(); };
        bool offscreen = Environment.GetCommandLineArgs().Contains("--ui-offscreen");
        if (offscreen)
        {
            if (!AutomationLease.Active || scenario is not ("session-header" or "surface-handoff")) throw new InvalidOperationException("Offscreen mode is restricted to core-free session fixtures");
            window.AppWindow.IsShownInSwitchers = false; window.AppWindow.Move(new Windows.Graphics.PointInt32(-24000, -24000)); window.AppWindow.Show(false);
        }
        else window.Activate();
        Ui.Resize(window, width, height);
        try
        {
            await window.Ready;
            var surface = (FrameworkElement)window.Content;
            if (!surface.IsLoaded)
            {
                var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                RoutedEventHandler handler = (_, _) => loaded.TrySetResult(); surface.Loaded += handler;
                try { await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5)); } finally { surface.Loaded -= handler; }
            }
            Ui.Resize(window, width, height); window.SetConnected(1, 1, "设计工作站 · UI 验证夹具"); window.SetIdentity("123456", "UI-FIXTURE");
            window.MediaStatus(JsonSerializer.SerializeToElement(new { type = "hello", codecs = new[] { "h264", "h265" }, current = 0, maxStreams = 2, displays = new[] { new { index = 0, name = "DELL U2723QE", width = 3840, height = 2160, primary = true }, new { index = 1, name = "HD220V", width = 1920, height = 1080, primary = false } } }));
            window.MediaStatus(JsonSerializer.SerializeToElement(new { type = "stats", fps = 60, kbps = 8000, rttMs = 12, width = 1920, height = 1080, direct = true }));
            window.MediaStatus(JsonSerializer.SerializeToElement(new { type = "encoder", stream = 0, codec = "h264", name = "UI fixture", hardware = true }));
            await Task.Delay(300); if (scenario == "control-center") window.PreviewControlCenter(); await Task.Delay(300);
            var assertions = new List<string> { "no core or network session created", "OS input disabled", "native presenter ready" };
            if (scenario == "control-center") assertions.AddRange(await window.VerifyControlCenterForPreviewAsync(evidence));
            if (scenario == "session-header") assertions.AddRange(await window.VerifySessionHeaderForPreviewAsync(evidence));
            if (scenario == "surface-handoff")
            {
                var arguments = Environment.GetCommandLineArgs(); int fixture = Array.IndexOf(arguments, "--fixture");
                if (fixture < 0 || fixture + 1 >= arguments.Length) throw new InvalidOperationException("Explicit compressed fixture required");
                assertions.AddRange(await window.VerifyVideoHandoffForPreviewAsync(arguments[fixture + 1], evidence));
            }
            await File.WriteAllTextAsync(evidence, JsonSerializer.Serialize(new { exitCode = 0, visualFixture = true, hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window).ToInt64(), scenario, assertions, width = ((FrameworkElement)window.Content).ActualWidth, height = ((FrameworkElement)window.Content).ActualHeight }));
        }
        catch (Exception error) { await File.WriteAllTextAsync(evidence, JsonSerializer.Serialize(new { exitCode = 1, visualFixture = true, error = error.ToString() })); }
        finally { if (Environment.GetCommandLineArgs().Contains("--exit-after-ui-preview")) { automation?.Dispose(); window.CloseWithoutConfirmation(); } }
    }
    private async Task LaunchStandardAsync(string? path, bool requestConsole, string? invitation)
    {
        bool wantConsole = path is null || requestConsole || invitation is not null;
        if (!AutomationLease.Active)
        {
            var (reused, blockMessage) = await InstalledInstance.TryForwardExistingAsync(
                SingleInstancePolicy.IsProcessElevated(), wantConsole, invitation);
            if (reused) { Exit(); return; }
            if (blockMessage is not null) { shell!.ReportError(blockMessage); return; }
        }
        if (wantConsole) shell!.OpenConsole(invitation);
        if (path is not null) await LoadClientAsync(path, false, invitation);
    }
    private async Task LoadClientAsync(string config, bool isolated, string? invitation = null)
    {
        var uiQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        try
        {
            await shell!.LoadAsync(config, isolated);
            if (!isolated && !AutomationLease.Active && !Environment.GetCommandLineArgs().Contains("--development"))
                installedInstance ??= InstalledInstance.TryCreate(uiQueue, invite => shell.OpenConsole(invite));
        }
        catch (Exception error)
        {
            bool elevated = SingleInstancePolicy.IsProcessElevated();
            if (!isolated && !AutomationLease.Active && SingleInstancePolicy.IsAlreadyRunningError(error.Message))
            {
                var (reused, blockMessage) = await InstalledInstance.TryForwardExistingAsync(
                    elevated, shell!.ConsoleOpen || invitation is not null, invitation);
                if (reused) { Exit(); return; }
                if (blockMessage is not null) { shell.ReportError(blockMessage); return; }
            }
            if (SingleInstancePolicy.ShouldExitSilentlyOnDuplicate(shell!.ConsoleOpen, elevated, error.Message)) Exit();
            else shell.ReportError(SingleInstancePolicy.FormatStartupError(elevated, error.Message));
        }
    }

    private static async Task PreviewAsync(VideoWindow window, string path)
    {
        await window.Ready;
        window.Replay(path, 2560, 1440, path.EndsWith(".hevc", StringComparison.OrdinalIgnoreCase) ? 1u : 0u);
    }

    private async Task RunSmokeAsync(string[] arguments)
    {
        string Option(string name) => arguments.SkipWhile(x => x != name).Skip(1).FirstOrDefault()
            ?? throw new ArgumentException($"Missing {name}");
        var evidence = new List<object>();
        string output = Option("--evidence");
        int exitCode = 1;
        try
        {
            var first = OpenWindow();
            var second = OpenWindow();
            await Task.WhenAll(first.Ready, second.Ready);
            string fixture = Option("--fixture");
            uint codec = fixture.EndsWith(".hevc", StringComparison.OrdinalIgnoreCase) ? 1u : 0u;
            first.Replay(fixture, 2560, 1440, codec);
            second.Replay(fixture, 2560, 1440, codec);
            await WaitForAsync(() => first.Stats.Frames >= 30 && second.Stats.Frames >= 30);
            evidence.Add(new { check = "two-mf-composition-hosts", first = first.Stats, second = second.Stats });
            await Task.Delay(3000); // Let the finite 120-frame fixture finish, retaining the last GPU texture.
            var before = second.Stats;
            await Task.Delay(350);
            var idle = second.Stats;
            if (idle.WorkerWakeups != before.WorkerWakeups) throw new InvalidOperationException("Idle renderer kept polling");
            evidence.Add(new { check = "finite-fixture-idle-no-renderer-wakeups", before, after = idle });
            second.Resize(1100, 760);
            await Task.Delay(500);
            var after = second.Stats;
            if (after.GeometryApplied <= before.GeometryApplied || after.Presents <= before.Presents)
                throw new InvalidOperationException("Static-frame resize did not present");
            evidence.Add(new { check = "retained-texture-resize", before, after });
            first.Close();
            await first.Released;
            if (windows.Count != 1 || second.Stats.Error != 0) throw new InvalidOperationException("Window isolation failed");
            evidence.Add(new { check = "close-one-keeps-other-host", remaining = windows.Count });
            // Tests visibility without substituting for the unimplemented production tray/lifetime.
            second.AppWindow.Hide(); await Task.Delay(100);
            second.AppWindow.Show(); await Task.Delay(100);
            evidence.Add(new { check = "hide-show-existing-host", second = second.Stats });
            var cancelled = OpenWindow();
            cancelled.Close();
            await cancelled.Released.WaitAsync(TimeSpan.FromSeconds(10));
            evidence.Add(new { check = "close-during-native-create", remaining = windows.Count });
            second.Close(); await second.Released;
            exitCode = 0;
        }
        catch (Exception error) { evidence.Add(new { error = error.ToString() }); }
        finally
        {
            foreach (var window in windows.ToArray()) { window.Close(); await window.Released; }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new
            {
                exitCode, evidence,
                scope = "Local encoded fixture only; no authenticated remote session, input forwarding, tray, service, or production LIFE01 verification"
            }, new JsonSerializerOptions { WriteIndented = true, IncludeFields = true }));
            Environment.ExitCode = exitCode;
            smokeRunning = false;
            Exit();
        }
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("No decoded frames within 20 seconds");
            await Task.Delay(50);
        }
    }

    private async Task RunCandidateSmokeAsync(string[] arguments)
    {
        string Option(string name) => arguments.SkipWhile(x => x != name).Skip(1).First();
        string output = Path.GetFullPath(Option("--evidence"));
        var evidence = new List<object>(); int exitCode = 1;
        void Progress(string phase) => File.WriteAllText(output + ".progress.json", JsonSerializer.Serialize(new { phase }));
        try
        {
            Progress("start-core");
            await shell!.LoadAsync(Option("--isolated-config"), true);
            await WaitForAsync(() => shell.HostConnected && shell.HostCode.HasValue);
            if (shell.ConsoleOpen || shell.ServerConnected) throw new InvalidOperationException("Background startup created a console/controller unexpectedly");
            evidence.Add(new { check = "background-start-no-console", hostConnected = shell.HostConnected, consoleOpen = shell.ConsoleOpen });
            shell.OpenConsole(); await WaitForAsync(() => shell.ServerConnected);
            shell.RevealPairing(true); await WaitForAsync(() => !string.IsNullOrWhiteSpace(shell.HostPairing));
            string code = shell.HostCode!.Value.ToString(), pairing = shell.HostPairing!;
            Progress("connect-desktop");
            await shell.ConnectAsync(code, pairing);
            await WaitForAsync(() => shell.FirstStats.Frames >= 30 && shell.HostControllers == 1);
            evidence.Add(new { check = "candidate-own-core-authenticated-video", stats = shell.FirstStats, hostSessions = shell.HostControllers });
            Progress("verify-device-edit");
            await shell.VerifyDeviceEditForTestAsync(code);
            evidence.Add(new { check = "alias-edit-preserves-identity-resume-and-other-fields" });
            Progress("verify-input");
            await shell.VerifyInputTransportForTestAsync();
            evidence.Add(new { check = "encrypted-input-order-and-side-buttons", osInjection = false });
            Progress("verify-device-recovery");
            await shell.VerifyDeviceRecoveryForTestAsync();
            evidence.Add(new { check = "device-rebuild-rebind-keyframe-resumes", stats = shell.FirstStats });
            await shell.CloseConsoleAsync(); await shell.CloseConsoleWindowForTestAsync();
            await WaitForAsync(() => shell.HostControllers == 0);
            if (!shell.HostConnected || shell.ConsoleOpen || shell.SessionCount != 0) throw new InvalidOperationException("Background lifetime was not preserved");
            evidence.Add(new { check = "no-console-host-stays-online", hostSessions = shell.HostControllers, consoleOpen = shell.ConsoleOpen });
            shell.OpenConsole(); await WaitForAsync(() => shell.ServerConnected);
            await shell.ConnectAsync(code, null); await WaitForAsync(() => shell.FirstStats.Frames >= 30 && shell.HostControllers == 1);
            evidence.Add(new { check = "reopen-reuses-saved-identity-and-resume", stats = shell.FirstStats, hostSessions = shell.HostControllers });
            int cancelled = await shell.VerifyCancellationForTestAsync(code, pairing);
            await Task.Delay(500); await WaitForAsync(() => shell.HostControllers == 0);
            evidence.Add(new { check = "cancel-before-core-start-does-not-revive", cancelled, hostSessions = shell.HostControllers });
            Progress("open-terminal");
            var terminal = await shell.OpenTerminalForTestAsync(code, pairing);
            await WaitForAsync(() => terminal.IsOpen);
            terminal.SendForTest("prompt AIRHAND_TEST$G\rset /a 6*7\r");
            string screen = "";
            var until = DateTime.UtcNow.AddSeconds(15);
            do { await Task.Delay(100); screen = await terminal.SnapshotForTestAsync(); if (DateTime.UtcNow > until) throw new TimeoutException("PTY command result did not reach xterm"); } while (!screen.Contains("42", StringComparison.Ordinal));
            terminal.SendForTest("echo 中文🙂\r");
            do { await Task.Delay(100); screen = await terminal.SnapshotForTestAsync(); if (DateTime.UtcNow > until) throw new TimeoutException("Unicode did not reach xterm"); } while (screen.Split("中文🙂", StringSplitOptions.None).Length < 3);
            terminal.SendForTest("for /L %i in (1,1,25000) do @echo TERMINAL_%i\r");
            until = DateTime.UtcNow.AddSeconds(25);
            do { await Task.Delay(200); screen = await terminal.SnapshotForTestAsync(); if (DateTime.UtcNow > until) throw new TimeoutException("Terminal output/ACK flow stalled"); } while (!screen.Contains("TERMINAL_25000", StringComparison.Ordinal));
            await WaitForAsync(() => terminal.AckedBytes >= terminal.ReceivedBytes);
            evidence.Add(new { check = "real-pty-xterm-unicode-flow-control", terminal.ReceivedBytes, terminal.ConsumedBytes, terminal.AckedBytes, commandResult = true, unicode = true, outputLines = 25000 });
            var secondTerminal = await shell.OpenTerminalForTestAsync(code, pairing);
            await WaitForAsync(() => secondTerminal.IsOpen && shell.HostControllers == 2);
            await shell.ConnectAsync(code, null); await WaitForAsync(() => shell.FirstStats.Frames >= 15 && shell.HostControllers == 3);
            await shell.CloseTerminalForTestAsync(secondTerminal); await WaitForAsync(() => shell.HostControllers == 2);
            if (!terminal.IsOpen) throw new InvalidOperationException("Closing a terminal closed its sibling");
            evidence.Add(new { check = "two-terminals-and-desktop-independent-close", hostSessionsBeforeClose = 3, hostSessionsAfterClose = shell.HostControllers, firstTerminalStillOpen = terminal.IsOpen });
            await terminal.CaptureForTestAsync(Path.Combine(Path.GetDirectoryName(output)!, "terminal-real.png"));
            await shell.VerifyDeviceEditForTestAsync(code, true);
            evidence.Add(new { check = "remove-device-persists-in-isolated-config" });
            exitCode = 0;
        }
        catch (Exception error) { evidence.Add(new { error = error.ToString() }); }
        finally
        {
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { exitCode, evidence,
                scope = "Isolated core/config/relay; hooks initialized without capture; encrypted inputs observed before OS injection; clipboard disabled; installed service untouched" },
                new JsonSerializerOptions { WriteIndented = true, IncludeFields = true }));
            Environment.ExitCode = exitCode;
            if (shell is not null) await shell.ExitAsync(true); else Exit();
        }
    }

    // Test-only local transport. The existing Rust e2e host/controller performs
    // authentication and decryption; no endpoint, credentials, or production
    // process topology are configured by this prototype.
    private async Task RunAuthenticatedProbeAsync(string[] arguments)
    {
        string Option(string name) => arguments.SkipWhile(x => x != name).Skip(1).First();
        var evidence = new List<object>();
        int exitCode = 1;
        try
        {
            var main = OpenWindow();
            var view = OpenWindow();
            await Task.WhenAll(main.Ready, view.Ready);
            bool viewClosed = false;
            var ui = main.DispatcherQueue;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var token = timeout.Token;
            using var pipe = new NamedPipeClientStream(".", Option("--authenticated-pipe"), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(token);
            await Task.Run(async () =>
            {
                byte[] lengthBytes = new byte[4];
                int packets = 0;
                while (true)
                {
                    await pipe.ReadExactlyAsync(lengthBytes, token);
                    uint length = BinaryPrimitives.ReadUInt32LittleEndian(lengthBytes);
                    if (length < 24 || length > 32 * 1024 * 1024) throw new InvalidDataException("Invalid media packet length");
                    byte[] packet = new byte[length];
                    await pipe.ReadExactlyAsync(packet, token);
                    int header = packet[3];
                    if (packet[0] != 1 || header < 24 || header >= length || packet[12] != 0)
                        throw new InvalidDataException("Expected stream-zero media packet");
                    uint width = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(8));
                    uint height = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(10));
                    ulong timestamp = BinaryPrimitives.ReadUInt64LittleEndian(packet.AsSpan(16));
                    var data = packet.AsSpan(header).ToArray();
                    bool key = (packet[1] & 1) != 0;
                    bool accepted = main.PushEncoded(data, packet[2], width, height, key, timestamp);
                    if (!viewClosed) accepted &= view.PushEncoded(data, packet[2], width, height, key, timestamp);
                    byte reply = accepted ? (byte)1 : (byte)2;
                    ++packets;
                    if (!viewClosed && main.Stats.Frames >= 30 && view.Stats.Frames >= 30)
                    {
                        var before = view.Stats;
                        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        if (!ui.TryEnqueue(async () =>
                        {
                            try { view.Close(); await view.Released; done.TrySetResult(); }
                            catch (Exception error) { done.TrySetException(error); }
                        })) throw new InvalidOperationException("UI dispatcher closed");
                        await done.Task.WaitAsync(token);
                        viewClosed = true;
                        evidence.Add(new { check = "close-secondary-view-keeps-source", before });
                        reply = 3;
                    }
                    if (viewClosed && main.Stats.Frames >= 60)
                    {
                        evidence.Add(new { check = "authenticated-source-mf-composition", packets, main = main.Stats });
                        reply = 4;
                    }
                    await pipe.WriteAsync(new[] { reply }, token);
                    if (reply == 4) break;
                }
            }, token);
            exitCode = 0;
        }
        catch (Exception error) { evidence.Add(new { error = error.ToString() }); }
        finally
        {
            foreach (var window in windows.ToArray()) { window.Close(); await window.Released; }
            string output = Path.GetFullPath(Option("--evidence"));
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new
            {
                exitCode, evidence,
                scope = "Authenticated local e2e test source; input/audio/clipboard disabled; secondary is a view of one session; no production bridge/tray/service integration"
            }, new JsonSerializerOptions { WriteIndented = true, IncludeFields = true }));
            Environment.ExitCode = exitCode; smokeRunning = false; Exit();
        }
    }
}
