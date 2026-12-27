using System.Diagnostics;
using Traygent.UI.Capsule;
using Traygent.UI.Components;
using Traygent.UI.Flyout;
using Traygent.UI.Ipc;
using Traygent.UI.State;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Traygent.UI;

public partial class App : Application
{
    private readonly Task _registryReady;
    private DockStore? _store;
    private HubPipeClient? _pipeClient;
    private TaskbarCapsuleWindow? _capsule;
    private QuickFlyoutWindow? _flyout;
    private Process? _managedHubProcess;
    private Mutex? _singleInstanceMutex;

    private readonly string? _previewLanguage;
    private static bool Preview => Environment.GetCommandLineArgs().Contains("--ui-preview");
    public App()
    {
        if (Preview)
        {
            var root = Path.Combine(Path.GetTempPath(), "Traygent.UIPreview", Guid.NewGuid().ToString("N"));
            Environment.SetEnvironmentVariable("TRAYGENT_DATA_DIR", root);
            var argv = Environment.GetCommandLineArgs();
            var index = Array.IndexOf(argv, "--ui-preview") + 1;
            if (index < argv.Length && System.Text.RegularExpressions.Regex.IsMatch(argv[index], @"^[a-z]{2}-[A-Z]{2}$"))
            {
                _previewLanguage = argv[index];
                var packs = Environment.GetEnvironmentVariable("TRAYGENT_PREVIEW_LOCALES");
                if (!string.IsNullOrWhiteSpace(packs) && _previewLanguage is not ("zh-CN" or "en-US"))
                {
                    var path = Path.Combine(packs, _previewLanguage, "strings.json");
                    Directory.CreateDirectory(Path.Combine(root, "locales"));
                    File.Copy(path, Path.Combine(root, "locales", _previewLanguage + ".json"));
                }
            }
        }
        // Only file I/O and manifest deserialization run on the worker.
        _registryReady = Task.Run(ComponentRegistry.LoadInitial);
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            LogError("UnhandledException", e.Exception);
        };
    }

    private static void LogError(string tag, Exception ex)
    {
        try
        {
            var dir = Traygent.UI.Components.ComponentRegistry.ResolveDataRoot();
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "ui-error.log"), $"[{DateTime.Now:O}] {tag}: {ex}\n");
        }
        catch { }
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var cmdArgs = Environment.GetCommandLineArgs();
        var demoMode = cmdArgs.Any(a => a.Equals("--demo", StringComparison.OrdinalIgnoreCase));
        var noSpawnHub = cmdArgs.Any(a => a.Equals("--no-hub-spawn", StringComparison.OrdinalIgnoreCase));
        string? scope = null;
        for (var i = 1; i + 1 < cmdArgs.Length; i++)
        {
            if (cmdArgs[i].Equals("--scope", StringComparison.OrdinalIgnoreCase))
            {
                scope = cmdArgs[i + 1];
            }
        }

        // Prevent accidental duplicate instances for the same scope/mode.
        var mutexName = Preview ? $"Local\\Traygent.Preview.{Environment.ProcessId}" : demoMode
            ? "Local\\Traygent.UI.Demo"
            : $"Local\\Traygent.UI.{(string.IsNullOrWhiteSpace(scope) ? "Default" : scope)}";
        _singleInstanceMutex = new Mutex(true, mutexName, out var createdNew);
        if (!createdNew)
        {
            Exit();
            return;
        }

        // Yield the dispatcher if loading is still in progress. Keep all UI subscriptions on STA.
        try { await _registryReady; }
        catch (Exception ex) { LogError("Component startup", ex); }
        _store = new DockStore();
        if (Preview)
        {
            if (_previewLanguage != null) _store.SetLanguageMode(_previewLanguage);
            _pipeClient = new HubPipeClient($"preview-{Environment.ProcessId}");
            _flyout = new QuickFlyoutWindow(_store, _pipeClient, new HubActions(_store, _pipeClient), preview: true);
            _flyout.Closed += (_, _) => ShutdownApp();
            _flyout.ShowPreview();
            return;
        }
        _pipeClient = new HubPipeClient(scope);
        var dispatcher = DispatcherQueue.GetForCurrentThread();

        if (!demoMode && !noSpawnHub)
        {
            TryEnsureHubRunning(scope);
        }

        var actions = new HubActions(_store, _pipeClient);
        _capsule = new TaskbarCapsuleWindow(_store);
        _capsule.CapsuleHwndChanged += newHwnd => _flyout?.SetCapsuleHwnd(newHwnd);

        QuickFlyoutWindow? GetFlyout()
        {
            if (_flyout is not null) return _flyout;
            try
            {
                var window = new QuickFlyoutWindow(_store, _pipeClient, actions);
                window.SetCapsuleHwnd(_capsule.Hwnd);
                window.Closed += (_, _) => ShutdownApp();
                _flyout = window;
                return window;
            }
            catch (Exception ex)
            {
                LogError("Flyout initialization", ex);
                return null;
            }
        }

        _capsule.CapsuleClicked += (x, y, w, h, scale) =>
        {
            GetFlyout()?.ToggleNearAnchor(x, y, w, h, scale, retractTaskbar: _capsule.WasOpenedFromStartMenu);
        };
        _capsule.AgentQuickLaunchRequested += agentKey =>
        {
            GetFlyout()?.QuickLaunchAgentFromExternal(agentKey);
        };
        _capsule.OpenSettingsRequested += (x, y, w, h, scale) =>
        {
            GetFlyout()?.ShowSettingsNearAnchor(x, y, w, h, scale);
        };
        _capsule.ToggleDndRequested += () =>
        {
            _store.DoNotDisturb = !_store.DoNotDisturb;
            if (_store.DoNotDisturb) _store.ClearFlashesOnView();
            _flyout?.RefreshUi();
            _capsule.UpdatePositionAndRender(forceShow: false);
        };
        _capsule.TogglePrivacyRequested += () =>
        {
            _store.PrivacyMode = !_store.PrivacyMode;
            _flyout?.RefreshUi();
        };
        _capsule.DemoTriggerRequested += () =>
        {
            _store.LoadDemoData();
        };
        _capsule.ExitRequested += ShutdownApp;

        // Marshal all Named Pipe events back to the single STA UI thread.
        _pipeClient.ConnectionChanged += connected =>
            dispatcher.TryEnqueue(() => _store.SetConnected(connected));
        _pipeClient.SnapshotReceived += snap =>
            dispatcher.TryEnqueue(() => _store.ApplySnapshot(snap));
        _pipeClient.ApprovalCreated += evt =>
            dispatcher.TryEnqueue(() => _store.ApplyApprovalCreated(evt));
        _pipeClient.ApprovalUpdated += evt =>
            dispatcher.TryEnqueue(() => _store.ApplyApprovalUpdated(evt));
        _pipeClient.ApprovalResolved += evt =>
            dispatcher.TryEnqueue(() => _store.ApplyApprovalResolved(evt));
        _pipeClient.SessionUpdated += evt =>
            dispatcher.TryEnqueue(() => _store.ApplySessionUpdated(evt));

        if (demoMode)
        {
            _store.LoadDemoData();
            var anchor = _capsule.GetAnchorBounds();
            GetFlyout()?.ShowNearAnchor(anchor.Left, anchor.Top, anchor.Width, anchor.Height, anchor.Scale);
        }
        else
        {
            _pipeClient.Start();
            // Pre-warm the hidden flyout on low-priority STA idle right after the capsule & pipe are up
            // so the very first capsule click opens the flyout instantaneously without cold XAML init lag.
            dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () => _ = GetFlyout());
        }
    }

    private void TryEnsureHubRunning(string? scope)
    {
        try
        {
            var baseDir = AppContext.BaseDirectory;
            var candidates = new[]
            {
                Path.Combine(baseDir, "dock-hub.exe"),
                Path.GetFullPath(Path.Combine(baseDir, @"..\..\..\..\..\..\core\target\release\dock-hub.exe")),
                Path.GetFullPath(Path.Combine(baseDir, @"..\..\..\..\..\..\core\target\debug\dock-hub.exe"))
            };
            var hubExe = candidates.FirstOrDefault(File.Exists);
            if (hubExe is null) return;

            var historyDir = Path.Combine(Traygent.UI.Components.ComponentRegistry.ResolveDataRoot(), "history");
            var psi = new ProcessStartInfo
            {
                FileName = hubExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            psi.ArgumentList.Add("--history-dir");
            psi.ArgumentList.Add(historyDir);
            if (!string.IsNullOrWhiteSpace(scope))
            {
                psi.ArgumentList.Add("--scope");
                psi.ArgumentList.Add(scope);
            }
            _managedHubProcess = Process.Start(psi);
        }
        catch
        {
            // If hub is already running (PipeNameTaken) or unavailable, HubPipeClient connects to the existing instance.
        }
    }

    private void ShutdownApp()
    {
        try { _capsule?.Dispose(); } catch { }
        try { _ = _pipeClient?.DisposeAsync(); } catch { }
        try
        {
            if (_managedHubProcess is { HasExited: false })
            {
                _managedHubProcess.Kill();
            }
        }
        catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        Exit();
    }
}
