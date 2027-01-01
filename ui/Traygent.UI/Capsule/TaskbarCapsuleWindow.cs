using System.Runtime.InteropServices;
using Traygent.UI.Components;
using Traygent.UI.Interop;
using Traygent.UI.Localization;
using Traygent.UI.State;

namespace Traygent.UI.Capsule;

/// <summary>
/// True per-pixel transparent Win32 Layered Window anchored to the left side of the Windows 11 taskbar.
/// Uses native GDI+ premultiplied-alpha rendering + UpdateLayeredWindow to bypass WinUI 3 transparency limits,
/// supports official Agent icons, Windows-style attention flash, auto-hide edge fallback, and Explorer restart recovery.
/// </summary>
public sealed class TaskbarCapsuleWindow : IDisposable
{
    private const string WindowClassName = "TraygentTaskbarCapsuleClass";
    private const string HostMsgClassName = "TraygentTaskbarHostMsgClass";
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_CHILD = 0x40000000;
    private const uint WS_VISIBLE = 0x10000000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;

    private const uint WM_DESTROY = 0x0002;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_MOUSELEAVE = 0x02A3;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_CAPTURECHANGED = 0x0215;
    private const uint WM_MOUSEACTIVATE = 0x0021;
    private const uint WM_APP_VSYNC_GLIDE = 0x8001;
    private const uint WM_APP_TRAYICON = 0x8002;
    private const uint WM_APP_ZONES_UPDATED = 0x8003;
    private const int MA_ACTIVATE = 1;
    private const int MA_NOACTIVATE = 3;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_NOSENDCHANGING = 0x0400;
    private const nint HWND_TOP = 0;
    private const nint HWND_TOPMOST = -1;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;
    private const uint GW_HWNDPREV = 3;

    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_CAPTURESTART = 0x0008;
    private const uint EVENT_SYSTEM_CAPTUREEND = 0x0009;
    private const uint EVENT_OBJECT_REORDER = 0x8004;
    private const uint EVENT_OBJECT_FOCUS = 0x8005;
    private const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    private const uint ULW_ALPHA = 0x00000002;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;

    private const uint TIMER_ENV_ID = 1;
    private const uint TIMER_ANIM_ID = 2;
    private const uint TIMER_GLIDE_ID = 3;
    private const uint TIMER_ZORDER_ID = 4;

    private const uint MENU_OPEN = 1001;
    private const uint MENU_DND = 1002;
    private const uint MENU_SOUND = 1007;
    private const uint MENU_VOL_25 = 1011;
    private const uint MENU_VOL_50 = 1012;
    private const uint MENU_VOL_75 = 1013;
    private const uint MENU_VOL_100 = 1014;
    private const uint MENU_PRIVACY = 1003;
    private const uint MENU_DEMO = 1004;
    private const uint MENU_AUTOSTART = 1005;
    private const uint MENU_SETTINGS = 1008;
    private const uint MENU_EXIT = 1006;

    private readonly DockStore _store;
    private readonly WndProcDelegate _wndProc;
    private readonly WndProcDelegate _hostMsgWndProc;
    private readonly WinEventDelegate _winEventProc;
    private readonly WinEventDelegate _fgEventProc;
    private readonly WinEventDelegate _trayZOrderEventProc;
    private readonly uint _taskbarCreatedMsg;
    private nint _hwnd;
    private nint _hostMsgHwnd;
    private nint _attachedTrayHwnd;
    private bool _isAttached;
    private int _relX = 12;
    private int _relY = 4;
    private bool _isCompactMode;
    private bool _hiddenNoSpace;
    private bool _preferRightZone;
    private bool _suppressNextLButtonUp;
    private nint _trayIconHandle;
    private bool _trayIconAdded;
    private nint _appIconBmp;
    private volatile TaskbarZoneMetrics? _cachedUiaZones;
    private int _zoneProbeInFlight;
    private long _lastZoneProbeTickMs;
    private volatile int _stableZoneScans;
    private nint _winEventHook;
    private nint _fgEventHook;
    private nint _trayCaptureHook;
    private nint _trayReorderHook;
    private nint _gdipToken;
    private readonly Dictionary<string, (nint LightBmp, nint DarkBmp)> _agentIcons = new(StringComparer.OrdinalIgnoreCase);
    private nint _surfaceDc;
    private nint _surfaceDib;
    private nint _surfaceOldBmp;
    private nint _badgeFontFamily;
    private nint _badgeStringFormat;
    private int _surfaceW;
    private int _surfaceH;

    private readonly AutoResetEvent _vsyncWake = new(false);
    private readonly Thread _vsyncThread;
    private volatile bool _disposed;
    private volatile bool _watchAutoHide;
    private nint _watchTrayHwnd;
    private int _watchMonitorBottom = 1080;
    private int _vsyncMsgPending;
    private int _smoothAnimating;
    private bool _hasInitialPos;
    private bool _wasTrayVisible;
    private double _animStartY;
    private int _animTargetY;
    private long _animStartTickMs;
    private bool _hovered;
    private bool _trackingLeave;
    private bool _visible;
    private bool _isEdgeFallback;
    private bool _cachedLightTheme;
    private bool _renderedFlyoutVisible;
    private bool _bitmapDirty = true;
    private int _x, _y, _widthPx, _heightPx;
    private int _dragSlot = -1;
    private int _dragStartX;
    private bool _isDragging;
    private int _lastTrayTop = int.MinValue;
    private long _glideUntilTickMs;
    private long _zOrderGuardUntilTickMs;
    private long _lastSoundTickMs;
    private bool _alertWakePending;
    private long _alertWakeTickMs;
    private bool _isStartMenuForeground;
    private long _lastStartMenuForegroundTickMs;
    private long _startupSettleUntilTickMs;
    private int _startupRefreshCount;
    private double _scale = 1.0;
    private TaskbarPlacement _cachedEnv = new(false, 0, 0, 0, false, false, false, 0, 0, 0, 0, 96, 1080);

    public event Action<nint>? CapsuleHwndChanged;
    public event Action<int, int, int, int, double>? CapsuleClicked;
    public event Action<string>? AgentQuickLaunchRequested;
    public event Action<int, int, int, int, double>? OpenSettingsRequested;
    public event Action? ToggleDndRequested;
    public event Action? TogglePrivacyRequested;
    public event Action? DemoTriggerRequested;
    public event Action? ExitRequested;

    public nint Hwnd => _hwnd;
    public bool WasOpenedFromStartMenu => _isStartMenuForeground
        || (_lastStartMenuForegroundTickMs > 0 && Environment.TickCount64 - _lastStartMenuForegroundTickMs <= 450);

    public TaskbarCapsuleWindow(DockStore store)
    {
        _store = store;
        _wndProc = WndProc;
        _hostMsgWndProc = HostMsgWndProc;
        _winEventProc = OnWinEventLocationChange;
        _fgEventProc = OnForegroundChanged;
        _trayZOrderEventProc = OnTrayZOrderEvent;
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
        _startupSettleUntilTickMs = Environment.TickCount64 + 15_000;

        InitGdiPlus();
        LoadAppIconAssets();
        LoadComponentIconBitmaps();
        ComponentRegistry.Changed += OnComponentsChanged;
        CreateHostMessageWindow();
        CreateNativeWindow();
        SyncTrayIconVisibility();

        // Watch foreground switches so clicking the taskbar immediately re-asserts capsule Z-Order above Shell_TrayWnd.
        _fgEventHook = SetWinEventHook(
            EVENT_SYSTEM_FOREGROUND,
            EVENT_SYSTEM_FOREGROUND,
            0,
            _fgEventProc,
            0,
            0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);

        _store.StateChanged += OnStoreChanged;
        _store.AttentionTriggered += (agentKey, kind) =>
        {
            var wantVisual = _store.ShouldNotify(agentKey, kind);
            if (wantVisual)
            {
                _bitmapDirty = true;
                if (!_store.DoNotDisturb && !_store.FlyoutVisible && !_cachedEnv.IsFullscreenBusy)
                {
                    // Use native Windows FlashWindowEx on the Agent's taskbar window to slide out the auto-hide taskbar.
                    _ = Win32Shell.FlashAgentTaskbarWindow(agentKey, 4);
                    if (_cachedEnv.AutoHide)
                    {
                        _alertWakePending = true;
                        _alertWakeTickMs = Environment.TickCount64;
                        StartGlideChase(1000);
                    }
                }
                SyncPositionFast(forceShow: true);
            }
            if (_store.SoundEnabled && !_store.DoNotDisturb && _store.ShouldPlaySound(agentKey, kind))
            {
                var now = Environment.TickCount64;
                if (now - _lastSoundTickMs >= 1200)
                {
                    _lastSoundTickMs = now;
                    Win32Shell.PlayNotificationSound(
                        isError: kind == FlashKind.Error,
                        isDone: kind == FlashKind.Done);
                }
            }
        };

        RefreshShellEnvironment();
        SyncPositionFast(forceShow: false);
        // An auto-reset signal allows the worker to sleep again when overlay monitoring stops.
        _vsyncThread = new Thread(VsyncGlideLoop)
        {
            IsBackground = true,
            Name = "Traygent-DwmVsyncGlide",
            Priority = ThreadPriority.AboveNormal
        };
        _vsyncThread.Start();
        // Run slow 600ms env/recovery timer on _hostMsgHwnd so it survives Explorer restarts even if
        // Windows destroys the attached WS_CHILD capsule along with the old Shell_TrayWnd.
        _ = SetTimer(_hostMsgHwnd != 0 ? _hostMsgHwnd : _hwnd, TIMER_ENV_ID, 600, 0);
    }

    private void InitGdiPlus()
    {
        var input = new GdiplusStartupInput { GdiplusVersion = 1 };
        _ = GdiplusStartup(out _gdipToken, ref input, 0);
    }

    private void OnComponentsChanged()
    {
        LoadComponentIconBitmaps();
        _bitmapDirty = true;
        SyncPositionFast(forceShow: false);
    }

    private void DisposeAgentIconBitmaps()
    {
        foreach (var (_, pair) in _agentIcons)
        {
            if (pair.LightBmp != 0) _ = GdipDisposeImage(pair.LightBmp);
            if (pair.DarkBmp != 0 && pair.DarkBmp != pair.LightBmp) _ = GdipDisposeImage(pair.DarkBmp);
        }
        _agentIcons.Clear();
    }

    private nint LoadBitmapOrIconFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return 0;
        if (path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
        {
            var hIcon = LoadImageW(0, path, 1 /* IMAGE_ICON */, 48, 48, 0x0010 /* LR_LOADFROMFILE */);
            if (hIcon == 0) return 0;
            _ = GdipCreateBitmapFromHICON(hIcon, out var bmp);
            _ = DestroyIcon(hIcon);
            return bmp;
        }
        if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            var large = new nint[1];
            var count = ExtractIconExW(path, 0, large, null, 1);
            if (count > 0 && large[0] != 0)
            {
                _ = GdipCreateBitmapFromHICON(large[0], out var bmp);
                _ = DestroyIcon(large[0]);
                return bmp;
            }
            return 0;
        }
        return LoadBitmapFromFileWithoutLock(path);
    }

    private static nint LoadBitmapFromFileWithoutLock(string path)
    {
        // Never use GdipCreateBitmapFromFile: GDI+ keeps an OS file handle open without
        // FILE_SHARE_DELETE for the entire lifetime of the GpBitmap, which blocks external
        // host updaters (e.g. DeepSeek Harness MoveFileExW) with ERROR_ACCESS_DENIED (5).
        byte[] bytes;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length <= 0 || fs.Length > 16 * 1024 * 1024) return 0;
            bytes = new byte[fs.Length];
            var totalRead = 0;
            while (totalRead < bytes.Length)
            {
                var n = fs.Read(bytes, totalRead, bytes.Length - totalRead);
                if (n <= 0) break;
                totalRead += n;
            }
            if (totalRead <= 0) return 0;
            if (totalRead != bytes.Length) Array.Resize(ref bytes, totalRead);
        }
        catch
        {
            return 0;
        }

        var stream = SHCreateMemStream(bytes, (uint)bytes.Length);
        if (stream == 0) return 0;

        nint decoded = 0;
        nint memBmp = 0;
        nint g = 0;
        try
        {
            if (GdipCreateBitmapFromStream(stream, out decoded) != 0 || decoded == 0)
            {
                return 0;
            }
            if (GdipGetImageWidth(decoded, out var w) != 0 || GdipGetImageHeight(decoded, out var h) != 0 || w == 0 || h == 0)
            {
                return 0;
            }
            const int PixelFormat32bppARGB = 0x0026200A;
            if (GdipCreateBitmapFromScan0((int)w, (int)h, 0, PixelFormat32bppARGB, 0, out memBmp) != 0 || memBmp == 0)
            {
                return 0;
            }
            if (GdipGetImageGraphicsContext(memBmp, out g) != 0 || g == 0)
            {
                _ = GdipDisposeImage(memBmp);
                memBmp = 0;
                return 0;
            }
            _ = GdipGraphicsClear(g, 0x00000000);
            _ = GdipDrawImageRect(g, decoded, 0f, 0f, w, h);
            var result = memBmp;
            memBmp = 0;
            return result;
        }
        finally
        {
            if (g != 0) _ = GdipDeleteGraphics(g);
            if (memBmp != 0) _ = GdipDisposeImage(memBmp);
            if (decoded != 0) _ = GdipDisposeImage(decoded);
            _ = Marshal.Release(stream);
        }
    }

    private nint TryLoadHostAppIconDynamic(InstalledAgentComponent comp)
    {
        // A. Windows Uninstall Registry (InstallLocation + DisplayIcon) — works on any drive/custom folder
        var displayName = comp.DisplayName;
        var procNames = comp.Manifest.WindowMatch?.IdentifyProcessNames ?? comp.Manifest.WindowMatch?.ProcessNames;
        var regIcon = TryFindIconViaUninstallRegistry(displayName, procNames);
        if (regIcon != 0) return regIcon;

        // B. PATH shim reverse lookup (e.g. dsh.cmd -> <install_root>\resources\icon.png)
        if (string.Equals(comp.Id, "deepseek_harness", StringComparison.OrdinalIgnoreCase))
        {
            var dshIcon = TryFindDeepSeekHarnessIconFromPath();
            if (dshIcon != 0) return dshIcon;
        }

        // C. Running host process executable directory / embedded .exe icon
        if (procNames is { Count: > 0 })
        {
            foreach (var rawProc in procNames)
            {
                var name = Path.GetFileNameWithoutExtension(rawProc);
                if (string.IsNullOrWhiteSpace(name) ||
                    string.Equals(name, "WindowsTerminal", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                try
                {
                    var procs = System.Diagnostics.Process.GetProcessesByName(name);
                    try
                    {
                        foreach (var p in procs)
                        {
                            string? exePath = null;
                            try { exePath = p.MainModule?.FileName; } catch { }
                            if (string.IsNullOrWhiteSpace(exePath)) continue;
                            var dir = Path.GetDirectoryName(exePath);
                            if (!string.IsNullOrWhiteSpace(dir))
                            {
                                var png = Path.Combine(dir, "resources", "icon.png");
                                var bmp = LoadBitmapOrIconFile(png);
                                if (bmp != 0) return bmp;
                            }
                            var exeBmp = LoadBitmapOrIconFile(exePath);
                            if (exeBmp != 0) return exeBmp;
                        }
                    }
                    finally
                    {
                        foreach (var p in procs) p.Dispose();
                    }
                }
                catch { }
            }
        }
        return 0;
    }

    private nint TryFindIconViaUninstallRegistry(string displayName, List<string>? procNames)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return 0;
        var roots = new (Microsoft.Win32.RegistryKey Hive, string SubKey)[]
        {
            (Microsoft.Win32.Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Microsoft.Win32.Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Microsoft.Win32.Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
        };

        foreach (var (hive, subKey) in roots)
        {
            try
            {
                using var parent = hive.OpenSubKey(subKey);
                if (parent is null) continue;
                foreach (var keyName in parent.GetSubKeyNames())
                {
                    try
                    {
                        using var appKey = parent.OpenSubKey(keyName);
                        var name = appKey?.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(name) ||
                            !name.Contains(displayName, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var installDir = (appKey?.GetValue("InstallLocation") as string)?.Trim().Trim('"');
                        if (!string.IsNullOrWhiteSpace(installDir) && Directory.Exists(installDir))
                        {
                            foreach (var rel in new[] { @"resources\icon.png", @"resources\app.ico", "icon.png" })
                            {
                                var bmp = LoadBitmapOrIconFile(Path.Combine(installDir, rel));
                                if (bmp != 0) return bmp;
                            }
                            if (procNames is { Count: > 0 })
                            {
                                foreach (var proc in procNames)
                                {
                                    var bmp = LoadBitmapOrIconFile(Path.Combine(installDir, proc));
                                    if (bmp != 0) return bmp;
                                }
                            }
                        }

                        var rawIcon = (appKey?.GetValue("DisplayIcon") as string)?.Trim();
                        if (!string.IsNullOrWhiteSpace(rawIcon))
                        {
                            var iconFile = rawIcon.Split(',')[0].Trim().Trim('"');
                            var bmp = LoadBitmapOrIconFile(iconFile);
                            if (bmp != 0) return bmp;
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }
        return 0;
    }

    private nint TryFindDeepSeekHarnessIconFromPath()
    {
        var envDir = Environment.GetEnvironmentVariable("DEEPSEEK_HARNESS_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            var bmp = LoadBitmapOrIconFile(Path.Combine(envDir, "resources", "icon.png"));
            if (bmp != 0) return bmp;
            bmp = LoadBitmapOrIconFile(Path.Combine(envDir, "DeepSeek Harness.exe"));
            if (bmp != 0) return bmp;
        }
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var rawDir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var cmd = Path.Combine(rawDir.Trim('"'), "dsh.cmd");
                if (!File.Exists(cmd)) continue;
                var dir = new DirectoryInfo(rawDir.Trim('"'));
                // <root>\resources\runtime\cli\bin -> 4 levels up to <root>
                var root = dir.Parent?.Parent?.Parent?.Parent?.FullName;
                if (!string.IsNullOrWhiteSpace(root))
                {
                    var bmp = LoadBitmapOrIconFile(Path.Combine(root, "resources", "icon.png"));
                    if (bmp != 0) return bmp;
                    bmp = LoadBitmapOrIconFile(Path.Combine(root, "DeepSeek Harness.exe"));
                    if (bmp != 0) return bmp;
                }
            }
            catch { }
        }
        return 0;
    }

    private void LoadComponentIconBitmaps()
    {
        DisposeAgentIconBitmaps();
        foreach (var comp in ComponentRegistry.Agents)
        {
            nint lightBmp = 0;
            nint darkBmp = 0;
            var assets = comp.Manifest.Assets;

            // 1. Prefer icon assets packaged directly inside the component directory
            if (!string.IsNullOrWhiteSpace(assets?.Icon))
            {
                lightBmp = LoadBitmapOrIconFile(Path.Combine(comp.RootDir, assets.Icon));
            }
            if (!string.IsNullOrWhiteSpace(assets?.IconDark))
            {
                darkBmp = LoadBitmapOrIconFile(Path.Combine(comp.RootDir, assets.IconDark));
            }

            // 2. Fallback to host-installed icon candidates declared in manifest
            if (lightBmp == 0 && assets?.HostIconCandidates is { Count: > 0 })
            {
                foreach (var rawCandidate in assets.HostIconCandidates)
                {
                    var expanded = ComponentRegistry.ExpandEnvPath(rawCandidate);
                    lightBmp = LoadBitmapOrIconFile(expanded);
                    if (lightBmp != 0) break;
                }
            }

            // 3. Fallback to AppX package taskbar assets (e.g., Codex lightunplated/unplated PNGs)
            if (lightBmp == 0 && darkBmp == 0 && !string.IsNullOrWhiteSpace(comp.Manifest.WindowMatch?.AppxFamilyPrefix))
            {
                var pkgDir = Win32Shell.GetInstalledPackagePath(comp.Manifest.WindowMatch.AppxFamilyPrefix);
                if (!string.IsNullOrEmpty(pkgDir))
                {
                    var darkRel = assets?.AppxIconDarkRelative;
                    var lightRel = assets?.AppxIconLightRelative;
                    var fbRel = assets?.AppxIconFallbackRelative;

                    var darkPath = !string.IsNullOrWhiteSpace(darkRel) ? Path.Combine(pkgDir, darkRel) : string.Empty;
                    if (!File.Exists(darkPath) && !string.IsNullOrWhiteSpace(fbRel)) darkPath = Path.Combine(pkgDir, fbRel);
                    var lightPath = !string.IsNullOrWhiteSpace(lightRel) ? Path.Combine(pkgDir, lightRel) : darkPath;
                    if (!File.Exists(lightPath)) lightPath = darkPath;

                    darkBmp = LoadBitmapOrIconFile(darkPath);
                    lightBmp = string.Equals(lightPath, darkPath, StringComparison.OrdinalIgnoreCase)
                        ? darkBmp
                        : LoadBitmapOrIconFile(lightPath);
                }
            }

            // 4. Universal Windows host discovery (Uninstall registry / PATH / running process)
            if (lightBmp == 0 && darkBmp == 0)
            {
                lightBmp = TryLoadHostAppIconDynamic(comp);
            }

            if (lightBmp == 0) lightBmp = darkBmp;
            if (darkBmp == 0) darkBmp = lightBmp;
            if (lightBmp != 0 || darkBmp != 0)
            {
                _agentIcons[comp.Id] = (lightBmp, darkBmp);
            }
        }
    }

    private void LoadAppIconAssets()
    {
        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Traygent.ico");
            if (File.Exists(iconPath))
            {
                _trayIconHandle = LoadImageW(0, iconPath, 1 /* IMAGE_ICON */, 32, 32, 0x0010 /* LR_LOADFROMFILE */);
                _appIconBmp = LoadBitmapOrIconFile(iconPath);
            }
        }
        catch { }
    }

    private void CreateHostMessageWindow()
    {
        var hInst = GetModuleHandleW(null);
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_hostMsgWndProc),
            hInstance = hInst,
            lpszClassName = HostMsgClassName
        };
        _ = RegisterClassExW(ref wc);
        _hostMsgHwnd = CreateWindowExW(
            WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            HostMsgClassName,
            "Traygent Host",
            WS_POPUP,
            -32000, -32000, 1, 1,
            0, 0, hInst, 0);
    }

    private void RegisterSystemTrayIcon()
    {
        if (_hostMsgHwnd == 0) return;
        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hostMsgHwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_APP_TRAYICON,
            hIcon = _trayIconHandle != 0 ? _trayIconHandle : LoadIconW(0, 32512 /* IDI_APPLICATION */),
            szTip = "Traygent"
        };
        if (_trayIconAdded)
        {
            _ = Shell_NotifyIconW(NIM_DELETE, ref nid);
            _trayIconAdded = false;
        }
        _trayIconAdded = Shell_NotifyIconW(NIM_ADD, ref nid);
    }

    private void SyncTrayIconVisibility()
    {
        var wantVisible = !_store.HideTrayIcon || _hiddenNoSpace;
        if (wantVisible && !_trayIconAdded)
        {
            RegisterSystemTrayIcon();
        }
        else if (!wantVisible && _trayIconAdded)
        {
            RemoveSystemTrayIcon();
        }
    }

    private void RemoveSystemTrayIcon()
    {
        if (!_trayIconAdded || _hostMsgHwnd == 0) return;
        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hostMsgHwnd,
            uID = 1
        };
        _ = Shell_NotifyIconW(NIM_DELETE, ref nid);
        _trayIconAdded = false;
    }

    private void CreateNativeWindow()
    {
        var hInst = GetModuleHandleW(null);
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInst,
            lpszClassName = WindowClassName,
            hCursor = LoadCursorW(0, 32649 /* IDC_HAND */)
        };
        _ = RegisterClassExW(ref wc);

        _hwnd = CreateWindowExW(
            WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST,
            WindowClassName,
            "Traygent Capsule",
            WS_POPUP | WS_CLIPSIBLINGS,
            12, 12, 160, 40,
            0, 0, hInst, 0);
        _isAttached = false;
        _attachedTrayHwnd = 0;
        CapsuleHwndChanged?.Invoke(_hwnd);
    }

    private bool TryAttachToTaskbar(nint trayHwnd)
    {
        if (trayHwnd == 0 || !IsWindow(trayHwnd)) return false;
        if (_hwnd == 0 || !IsWindow(_hwnd))
        {
            CreateNativeWindow();
        }
        if (_hwnd == 0) return false;
        if (_isAttached && _attachedTrayHwnd == trayHwnd && GetParent(_hwnd) == trayHwnd)
        {
            return true;
        }

        // Convert top-level WS_POPUP into WS_CHILD | WS_CLIPSIBLINGS and attach directly to Shell_TrayWnd.
        // Verified on Windows 11 Build 26340: preserves PerMonitorV2 DPI, native 0ms DWM glide, and Win-key hit-testing.
        var curStyle = (uint)GetWindowLongPtrW(_hwnd, GWL_STYLE);
        var childStyle = (curStyle & ~WS_POPUP) | WS_CHILD | WS_CLIPSIBLINGS | WS_VISIBLE;
        _ = SetWindowLongPtrW(_hwnd, GWL_STYLE, (nint)childStyle);

        var curEx = (uint)GetWindowLongPtrW(_hwnd, GWL_EXSTYLE);
        var childEx = (curEx & ~(WS_EX_TOPMOST | WS_EX_NOACTIVATE)) | WS_EX_LAYERED | WS_EX_TOOLWINDOW;
        _ = SetWindowLongPtrW(_hwnd, GWL_EXSTYLE, (nint)childEx);

        _ = SetParent(_hwnd, trayHwnd);
        if (GetParent(_hwnd) == trayHwnd)
        {
            _isAttached = true;
            _attachedTrayHwnd = trayHwnd;
            _ = SetWindowPos(_hwnd, HWND_TOP, _relX, _relY, Math.Max(40, _widthPx), Math.Max(28, _heightPx),
                SWP_FRAMECHANGED | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            _bitmapDirty = true;
            return true;
        }

        // Graceful fallback to Overlay WS_POPUP if SetParent fails on a non-standard shell.
        _ = SetWindowLongPtrW(_hwnd, GWL_STYLE, (nint)((curStyle & ~WS_CHILD) | WS_POPUP));
        _ = SetWindowLongPtrW(_hwnd, GWL_EXSTYLE, (nint)(curEx | WS_EX_TOPMOST));
        _isAttached = false;
        _attachedTrayHwnd = 0;
        return false;
    }

    private (int Left, int Top, int Width, int Height, double Scale) GetLiveScreenBounds()
    {
        if (_hwnd != 0 && Win32Shell.TryGetWindowRectFast(_hwnd, out var rc) && rc.Right > rc.Left)
        {
            return (rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top, _scale);
        }
        return (_x, _y, _widthPx, _heightPx, _scale);
    }

    private void OnStoreChanged()
    {
        SyncTrayIconVisibility();
        _bitmapDirty = true;
        if (_store.HasActiveFlash())
        {
            // Smooth 30fps continuous flash animation while any alert is active (stops automatically when cleared).
            _ = SetTimer(_hwnd, TIMER_ANIM_ID, 33, 0);
        }
        else
        {
            _ = KillTimer(_hwnd, TIMER_ANIM_ID);
        }
        if (_store.FlyoutVisible)
        {
            StartGlideChase(600);
        }
        else if (_renderedFlyoutVisible)
        {
            _hovered = IsCursorInsideCapsule();
            _trackingLeave = false;
        }
        SyncPositionFast(forceShow: _store.HasActiveFlash());
    }

    public (int Left, int Top, int Width, int Height, double Scale) GetAnchorBounds()
        => GetLiveScreenBounds();

    public void UpdatePositionAndRender(bool forceShow)
    {
        _bitmapDirty = true;
        RefreshShellEnvironment();
        SyncPositionFast(forceShow);
    }

    private void RefreshShellEnvironment()
    {
        var prevTray = _cachedEnv.TrayHwnd;
        var prevLight = _cachedLightTheme;
        _cachedEnv = Win32Shell.QueryTaskbarPlacement();
        _cachedLightTheme = Win32Shell.IsSystemLightTaskbar();
        Volatile.Write(ref _watchTrayHwnd, _cachedEnv.TrayHwnd);
        Volatile.Write(ref _watchMonitorBottom, _cachedEnv.MonitorBottom);

        if (_cachedLightTheme != prevLight)
        {
            _bitmapDirty = true;
        }

        // Recover automatically if Explorer restarted or Shell_TrayWnd handle changed.
        if (_cachedEnv.Found && _cachedEnv.TrayHwnd != 0)
        {
            var needsAttach = !_isAttached
                || _attachedTrayHwnd != _cachedEnv.TrayHwnd
                || _hwnd == 0
                || !IsWindow(_hwnd)
                || GetParent(_hwnd) != _cachedEnv.TrayHwnd;

            if (needsAttach)
            {
                _cachedUiaZones = null;
                _stableZoneScans = 0;
                if (!TryAttachToTaskbar(_cachedEnv.TrayHwnd))
                {
                    Win32Shell.SetTaskbarOwner(_hwnd, attach: true);
                }
            }

            if (_cachedEnv.TrayHwnd != prevTray)
            {
                InstallTrayLocationHook(_cachedEnv.TrayPid, _cachedEnv.TrayThreadId);
            }
        }
        else if (_isAttached && (_attachedTrayHwnd == 0 || !IsWindow(_attachedTrayHwnd)))
        {
            _isAttached = false;
            _attachedTrayHwnd = 0;
        }

        // In Attached WS_CHILD mode, DWM moves the capsule synchronously with Shell_TrayWnd at 0% CPU —
        // disable the background glide thread completely unless we fell back to Overlay mode.
        _watchAutoHide = !_isAttached && _cachedEnv.Found && _cachedEnv.AutoHide && !_cachedEnv.IsFullscreenBusy;
        if (_watchAutoHide)
        {
            _vsyncWake.Set();
        }
    }

    private void ScheduleZoneProbe(bool force, bool periodic = false)
    {
        if (_disposed || _hostMsgHwnd == 0) return;
        var env = _cachedEnv;
        if (!env.Found || env.TrayHwnd == 0 || env.Width <= 0) return;
        var now = Environment.TickCount64;
        // Back off only periodic probes. Foreground changes and reappearance retain their fast path.
        var interval = periodic && _stableZoneScans >= 2 ? 4800 : 1500;
        if (!force && now - _lastZoneProbeTickMs < interval) return;
        if (Interlocked.CompareExchange(ref _zoneProbeInFlight, 1, 0) != 0) return;
        _lastZoneProbeTickMs = now;

        var trayHwnd = env.TrayHwnd;
        var trayLeft = env.Left;
        var trayRight = env.Right;
        var scale = env.Scale;
        var msgHwnd = _hostMsgHwnd;

        _ = Task.Run(() =>
        {
            try
            {
                var scanned = Win32Shell.QueryTaskbarZonesViaUia3(trayHwnd, trayLeft, trayRight, scale);
                if (scanned is not null && !_disposed && trayHwnd == Volatile.Read(ref _watchTrayHwnd))
                {
                    var prev = _cachedUiaZones;
                    var changed = prev is null
                        || prev.IsCenterAligned != scanned.IsCenterAligned
                        || prev.WidgetsEnabled != scanned.WidgetsEnabled
                        || Math.Abs(prev.WidgetsRight - scanned.WidgetsRight) > 3
                        || Math.Abs(prev.IconsLeft - scanned.IconsLeft) > 3
                        || Math.Abs(prev.IconsRight - scanned.IconsRight) > 3
                        || Math.Abs(prev.TrayNotifyLeft - scanned.TrayNotifyLeft) > 3;
                    _stableZoneScans = changed ? 0 : Math.Min(_stableZoneScans + 1, 2);
                    _cachedUiaZones = scanned;
                    if (changed && msgHwnd != 0)
                    {
                        _ = PostMessageW(msgHwnd, WM_APP_ZONES_UPDATED, 0, 0);
                    }
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _zoneProbeInFlight, 0);
            }
        });
    }

    private void InstallTrayLocationHook(uint pid, uint tid)
    {
        if (_winEventHook != 0)
        {
            _ = UnhookWinEvent(_winEventHook);
            _winEventHook = 0;
        }
        if (_trayCaptureHook != 0)
        {
            _ = UnhookWinEvent(_trayCaptureHook);
            _trayCaptureHook = 0;
        }
        if (_trayReorderHook != 0)
        {
            _ = UnhookWinEvent(_trayReorderHook);
            _trayReorderHook = 0;
        }
        if (pid == 0 || tid == 0) return;

        _winEventHook = SetWinEventHook(
            EVENT_OBJECT_LOCATIONCHANGE,
            EVENT_OBJECT_LOCATIONCHANGE,
            0,
            _winEventProc,
            pid,
            tid,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);

        // Scoped strictly to Explorer's taskbar thread: zero overhead for other apps,
        // catches mouse-down/up, XAML focus settle, and Z-order reorder within the same DWM frame.
        _trayCaptureHook = SetWinEventHook(
            EVENT_SYSTEM_CAPTURESTART,
            EVENT_SYSTEM_CAPTUREEND,
            0,
            _trayZOrderEventProc,
            pid,
            tid,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);

        _trayReorderHook = SetWinEventHook(
            EVENT_OBJECT_REORDER,
            EVENT_OBJECT_FOCUS,
            0,
            _trayZOrderEventProc,
            pid,
            tid,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    }

    private void OnWinEventLocationChange(
        nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        // Only react to top-level Shell_TrayWnd window moves (idObject == OBJID_WINDOW == 0).
        if (hwnd != _cachedEnv.TrayHwnd || idObject != 0) return;
        StartGlideChase();
        SyncPositionFast(forceShow: false);
    }

    private void OnTrayZOrderEvent(
        nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (_hwnd == 0 || !_visible) return;
        if (_isAttached)
        {
            // Keep our WS_CHILD at HWND_TOP among Shell_TrayWnd direct children (above DesktopWindowContentBridge).
            if (GetWindow(_hwnd, GW_HWNDPREV) != 0)
            {
                _ = SetWindowPos(_hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            return;
        }
        EnsureAboveTaskbar(forceRaise: true);
        StartZOrderGuard(120);
    }

    private void OnForegroundChanged(
        nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        // If the user switches directly back to an Agent's own window without going through Traygent,
        // automatically clear that Agent's active flash and unread notifications.
        var focusedAgent = Win32Shell.IdentifyAgentFromWindow(hwnd);
        if (!string.IsNullOrEmpty(focusedAgent))
        {
            _store.ClearAttentionForAgent(focusedAgent);
        }

        // Track whether Start Menu / Search overlay was active right before a capsule click
        // so Win-key opens let Start Menu + taskbar retract cleanly while hover opens hold taskbar open.
        if (hwnd != 0)
        {
            if (Win32Shell.IsStartOrSearchOverlayWindow(hwnd))
            {
                _isStartMenuForeground = true;
                _lastStartMenuForegroundTickMs = Environment.TickCount64;
            }
            else if (!Win32Shell.IsTaskbarWindow(hwnd))
            {
                _isStartMenuForeground = false;
                _lastStartMenuForegroundTickMs = 0;
            }
        }

        if (_hwnd == 0) return;
        var isShellTrigger = hwnd == 0
            || hwnd == _cachedEnv.TrayHwnd
            || (_cachedEnv.TrayThreadId != 0 && dwEventThread == _cachedEnv.TrayThreadId)
            || Win32Shell.IsShellOverlayWindow(hwnd);

        if (_isAttached)
        {
            if (isShellTrigger)
            {
                if (_cachedEnv.IsFullscreenBusy || !_visible)
                {
                    RefreshShellEnvironment();
                    SyncPositionFast(forceShow: false);
                }
                if (GetWindow(_hwnd, GW_HWNDPREV) != 0)
                {
                    _ = SetWindowPos(_hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
                ScheduleZoneProbe(force: false);
            }
            return;
        }

        if (!_visible) return;
        if (isShellTrigger)
        {
            EnsureAboveTaskbar(forceRaise: false);
            StartZOrderGuard(300);
            StartGlideChase(350);
        }
        else
        {
            EnsureAboveTaskbar(forceRaise: false);
            StartZOrderGuard(60);
        }
    }

    private void StartZOrderGuard(int durationMs)
    {
        var now = Environment.TickCount64;
        var wasGuarding = now < _zOrderGuardUntilTickMs;
        var target = now + durationMs;
        if (target > _zOrderGuardUntilTickMs)
        {
            _zOrderGuardUntilTickMs = target;
        }
        if (!wasGuarding && _hwnd != 0)
        {
            // Short 8ms burst (~120Hz) catches any delayed Win11 XAML taskbar Z-order promotion inside 1 frame.
            _ = SetTimer(_hwnd, TIMER_ZORDER_ID, 8, 0);
        }
    }

    private void EnsureAboveTaskbar(bool forceRaise = false)
    {
        if (!_visible || _hwnd == 0) return;
        if (!forceRaise && !IsTaskbarAboveCapsule()) return;
        _ = SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOSENDCHANGING);
    }

    private bool IsTaskbarAboveCapsule()
    {
        var tray = _cachedEnv.TrayHwnd;
        if (tray == 0 || _hwnd == 0) return false;
        // Walk windows above _hwnd (GW_HWNDPREV); if Shell_TrayWnd appears above us, we were covered.
        var cursor = GetWindow(_hwnd, GW_HWNDPREV);
        var hops = 0;
        while (cursor != 0 && hops < 200)
        {
            if (cursor == tray) return true;
            cursor = GetWindow(cursor, GW_HWNDPREV);
            hops++;
        }
        return false;
    }

    private void StartGlideChase(int durationMs = 550)
    {
        if (_disposed) return;
        var target = Environment.TickCount64 + durationMs;
        if (target > Interlocked.Read(ref _glideUntilTickMs))
        {
            Interlocked.Exchange(ref _glideUntilTickMs, target);
        }
        _vsyncWake.Set();
    }

    private void VsyncGlideLoop()
    {
        var lastObservedTrayTop = int.MinValue;
        var fastPollUntilMs = 0L;
        var highResActive = false;
        try
        {
            while (!_disposed)
            {
                var autoHideWatch = _watchAutoHide;
                var now = Environment.TickCount64;
                var gliding = Volatile.Read(ref _smoothAnimating) != 0
                    || now < Interlocked.Read(ref _glideUntilTickMs);

                if (!autoHideWatch && !gliding)
                {
                    if (highResActive)
                    {
                        _ = TimeEndPeriod(1);
                        highResActive = false;
                    }
                    _vsyncWake.WaitOne();
                    if (_disposed) break;
                    continue;
                }

                // When cursor approaches bottom edge or taskbar is actively moving, switch to 1ms high-res polling
                // so capsule captures Shell_TrayWnd motion within the SAME DWM frame (eliminates 1-2 frame lag).
                var nearBottom = false;
                if (autoHideWatch && GetCursorPos(out var curPt))
                {
                    var monBottom = Volatile.Read(ref _watchMonitorBottom);
                    nearBottom = curPt.Y >= monBottom - 110;
                }
                var wantFast = gliding || nearBottom || now < fastPollUntilMs;
                if (wantFast)
                {
                    if (!highResActive)
                    {
                        _ = TimeBeginPeriod(1);
                        highResActive = true;
                    }
                    Thread.Sleep(1);
                }
                else
                {
                    if (highResActive)
                    {
                        _ = TimeEndPeriod(1);
                        highResActive = false;
                    }
                    if (DwmFlush() != 0)
                    {
                        Thread.Sleep(8);
                    }
                }
                if (_disposed) break;

                var trayMoved = false;
                var trayHwnd = Volatile.Read(ref _watchTrayHwnd);
                if (autoHideWatch && trayHwnd != 0 && Win32Shell.TryGetWindowRectFast(trayHwnd, out var rc))
                {
                    if (lastObservedTrayTop != int.MinValue && rc.Top != lastObservedTrayTop)
                    {
                        trayMoved = true;
                        fastPollUntilMs = Environment.TickCount64 + 650;
                    }
                    lastObservedTrayTop = rc.Top;
                }

                var stillGliding = trayMoved
                    || Volatile.Read(ref _smoothAnimating) != 0
                    || Environment.TickCount64 < Interlocked.Read(ref _glideUntilTickMs);

                if (!stillGliding)
                {
                    continue;
                }

                var hwnd = _hwnd;
                if (!_disposed && hwnd != 0 && Interlocked.Exchange(ref _vsyncMsgPending, 1) == 0)
                {
                    if (!PostMessageW(hwnd, WM_APP_VSYNC_GLIDE, 0, 0))
                    {
                        Interlocked.Exchange(ref _vsyncMsgPending, 0);
                    }
                }
            }
        }
        finally
        {
            if (highResActive)
            {
                _ = TimeEndPeriod(1);
            }
        }
    }

    /// <summary>
    /// Ultra-lightweight per-frame position sync (~2us). Only redraws the GDI+ bitmap when visual content
    /// or dimensions actually change; pure position moves use hardware DWM SetWindowPos(SWP_NOSIZE).
    /// </summary>
    private void SyncPositionFast(bool forceShow)
    {
        if (_hwnd == 0 || !IsWindow(_hwnd)) return;

        var env = _cachedEnv;
        if (_isAttached && env.Found && env.TrayHwnd != 0)
        {
            SyncAttachedPosition(env, forceShow);
            return;
        }

        if (env.IsFullscreenBusy && !_store.FlyoutVisible)
        {
            if (_visible)
            {
                _ = ShowWindow(_hwnd, SW_HIDE);
                _visible = false;
            }
            return;
        }

        // Fast kernel GetWindowRect without cross-process SHAppBarMessage RPC.
        var trayLeft = env.Left;
        var trayTop = env.Top;
        var trayHeight = env.Height;
        var trayVisible = env.IsVisibleOnScreen;

        if (env.Found && Win32Shell.TryGetWindowRectFast(env.TrayHwnd, out var liveRc))
        {
            trayLeft = liveRc.Left;
            trayTop = liveRc.Top;
            trayHeight = liveRc.Bottom - liveRc.Top;
            // Retracted taskbar peeks ~2-3px; treat any rise > 3px as active motion so frame 1 is never clipped.
            var retractThresholdPx = Math.Max(3, (int)Math.Round(2.5 * env.Scale));
            trayVisible = !env.AutoHide || (env.MonitorBottom - liveRc.Top) > retractThresholdPx;

            if (_lastTrayTop != int.MinValue && _lastTrayTop != trayTop)
            {
                StartGlideChase();
            }
            _lastTrayTop = trayTop;
        }

        if (trayVisible)
        {
            _alertWakePending = false;
        }
        else
        {
            // When taskbar retracts, WM_MOUSELEAVE can be skipped by Win32; clear hover immediately to avoid phantom shadow.
            if (_hovered && !_isDragging)
            {
                _hovered = false;
                _trackingLeave = false;
                _bitmapDirty = true;
            }
            if (_alertWakePending && env.AutoHide && !_store.FlyoutVisible && !env.IsFullscreenBusy)
            {
                // If FlashWindowEx didn't pop the auto-hide taskbar within 160ms (e.g., Agent is foreground or demo mode),
                // explicitly wake Shell_TrayWnd so the notification still brings up the taskbar.
                if (Environment.TickCount64 - _alertWakeTickMs >= 160)
                {
                    _alertWakePending = false;
                    _ = Win32Shell.HoldTaskbarOpen();
                    StartGlideChase(800);
                }
            }
        }

        if (_hovered && !_isDragging && !IsCursorInsideCapsule())
        {
            _hovered = false;
            _trackingLeave = false;
            _bitmapDirty = true;
        }

        if (_renderedFlyoutVisible != _store.FlyoutVisible)
        {
            _bitmapDirty = true;
        }

        // Just like Explorer keeps Shell_TrayWnd uncloaked off-screen instead of SW_HIDE/SW_SHOW,
        // keeping the capsule parked 2px below the bottom virtual edge eliminates first-frame DWM uncloak stalls.
        var canParkOffscreen = env.Found && env.AutoHide && Win32Shell.IsBottomOfVirtualScreen(env.MonitorBottom);
        var hasAlert = _store.HasActiveFlash() || forceShow;
        var shouldShow = trayVisible || _store.FlyoutVisible || hasAlert || canParkOffscreen;
        if (!shouldShow)
        {
            if (_visible)
            {
                _ = ShowWindow(_hwnd, SW_HIDE);
                _visible = false;
            }
            return;
        }

        // While the flyout is open, we hold the taskbar expanded unless the user is actively typing
        // in a custom input box (where the flyout owns keyboard/IME focus and must not be interrupted).
        // When waking an auto-hide taskbar for an alert, wait briefly (~450ms) for Shell_TrayWnd to glide out
        // before falling back to floating edge mode so the capsule glides 1:1 with the taskbar instead of jumping.
        var waitingForTaskbarWake = _alertWakePending || (hasAlert && env.AutoHide && Environment.TickCount64 - _alertWakeTickMs < 450);
        var newEdgeFallback = !trayVisible && ((hasAlert && !waitingForTaskbarWake) || (_store.FlyoutVisible && _store.SuppressTaskbarHold));
        if (newEdgeFallback != _isEdgeFallback)
        {
            _isEdgeFallback = newEdgeFallback;
            _bitmapDirty = true;
        }

        var newScale = env.Scale;
        var slotCount = Math.Max(1, _store.AgentOrder.Count);
        var widthDip = slotCount * 38 + 62;
        var newW = Math.Max(88, (int)Math.Round(widthDip * newScale));
        var newH = Math.Max(28, (int)Math.Round(40 * newScale));
        if (newW != _widthPx || newH != _heightPx || Math.Abs(newScale - _scale) > 0.001)
        {
            _scale = newScale;
            _widthPx = newW;
            _heightPx = newH;
            _bitmapDirty = true;
        }

        var leftMarginPx = (int)Math.Round(12 * _scale);
        var targetX = env.Found ? trayLeft + leftMarginPx : leftMarginPx;
        int targetY;
        if (_store.FlyoutVisible && env.Found)
        {
            if (env.AutoHide && !trayVisible && !_store.SuppressTaskbarHold && !Win32Shell.IsForegroundOwnedByTaskbar())
            {
                _ = Win32Shell.HoldTaskbarOpen();
            }
            var expandedTrayTop = env.MonitorBottom - Math.Max(trayHeight, _heightPx);
            var pinnedTrayTop = Math.Min(trayTop, expandedTrayTop);
            targetY = pinnedTrayTop + Math.Max(0, (trayHeight - _heightPx) / 2);
        }
        else if (newEdgeFallback || !env.Found)
        {
            var gapPx = (int)Math.Round(6 * _scale);
            targetY = env.MonitorBottom - _heightPx - gapPx;
        }
        else
        {
            // Continuous 1:1 offset relative to Shell_TrayWnd (no discrete threshold cliff!).
            targetY = trayTop + Math.Max(0, (trayHeight - _heightPx) / 2);
            if (!trayVisible && canParkOffscreen)
            {
                targetY = Math.Max(targetY, env.MonitorBottom + 2);
            }
        }

        // Pure 1:1 tracking whenever Explorer slides step-by-step (zero halfway stutter!).
        // Only apply a short 110ms cubic ease-out if Explorer truly snapped >=80% of taskbar height in 1 frame.
        var nowTick = Environment.TickCount64;
        int renderY;
        if (!_hasInitialPos || !env.AutoHide)
        {
            _hasInitialPos = true;
            _animTargetY = targetY;
            Volatile.Write(ref _smoothAnimating, 0);
            renderY = targetY;
        }
        else
        {
            if (targetY != _animTargetY)
            {
                var jumpPx = Math.Abs(targetY - _y);
                var snapThreshold = Math.Max(30, (int)Math.Round(Math.Max(trayHeight, _heightPx) * 0.80));
                _animTargetY = targetY;
                if (Volatile.Read(ref _smoothAnimating) == 0 && jumpPx >= snapThreshold)
                {
                    _animStartY = _y;
                    _animStartTickMs = nowTick;
                    Volatile.Write(ref _smoothAnimating, 1);
                    StartGlideChase(200);
                }
                else if (Volatile.Read(ref _smoothAnimating) != 0 && jumpPx < snapThreshold / 2)
                {
                    // Explorer is actually providing live intermediate frames -> immediately hand back to 1:1 tracking.
                    Volatile.Write(ref _smoothAnimating, 0);
                }
            }

            if (Volatile.Read(ref _smoothAnimating) != 0)
            {
                const double durationMs = 65.0;
                var t = Math.Clamp((nowTick - _animStartTickMs) / durationMs, 0.0, 1.0);
                var eased = 1.0 - Math.Pow(1.0 - t, 3.0);
                renderY = (int)Math.Round(_animStartY + (_animTargetY - _animStartY) * eased);
                if (t >= 1.0 || _animTargetY == renderY)
                {
                    renderY = _animTargetY;
                    Volatile.Write(ref _smoothAnimating, 0);
                }
            }
            else
            {
                renderY = targetY;
            }
        }

        var justEmerged = trayVisible && !_wasTrayVisible;
        _wasTrayVisible = trayVisible;

        var moved = targetX != _x || renderY != _y;
        _x = targetX;
        _y = renderY;

        if (_bitmapDirty)
        {
            _bitmapDirty = false;
            RenderLayeredBitmap();
            _visible = true;
            _ = SetWindowPos(_hwnd, HWND_TOPMOST, _x, _y, _widthPx, _heightPx,
                SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOSENDCHANGING);
        }
        else if (!_visible)
        {
            _visible = true;
            _ = SetWindowPos(_hwnd, HWND_TOPMOST, _x, _y, 0, 0,
                SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOSENDCHANGING);
        }
        else if (moved)
        {
            // Always pass SWP_NOZORDER on move frames: direct GW_OWNER == Shell_TrayWnd already
            // keeps the capsule synchronously above the taskbar without win32k Z-order lock contention.
            _ = SetWindowPos(_hwnd, 0, _x, _y, 0, 0,
                SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOSENDCHANGING);
        }
        else
        {
            EnsureAboveTaskbar();
        }
    }

    private bool EnsureOffscreenSurface(nint screenDc)
    {
        if (_surfaceDc != 0 && _surfaceDib != 0 && _surfaceW == _widthPx && _surfaceH == _heightPx)
        {
            return true;
        }
        ReleaseOffscreenSurface();

        _surfaceDc = CreateCompatibleDC(screenDc);
        if (_surfaceDc == 0) return false;

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = _widthPx,
                biHeight = -_heightPx, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            }
        };

        _surfaceDib = CreateDIBSection(screenDc, ref bmi, 0, out _, 0, 0);
        if (_surfaceDib == 0)
        {
            _ = DeleteDC(_surfaceDc);
            _surfaceDc = 0;
            return false;
        }

        _surfaceOldBmp = SelectObject(_surfaceDc, _surfaceDib);
        _surfaceW = _widthPx;
        _surfaceH = _heightPx;
        return true;
    }

    private void ReleaseOffscreenSurface()
    {
        if (_surfaceDc != 0 && _surfaceOldBmp != 0)
        {
            _ = SelectObject(_surfaceDc, _surfaceOldBmp);
            _surfaceOldBmp = 0;
        }
        if (_surfaceDib != 0)
        {
            _ = DeleteObject(_surfaceDib);
            _surfaceDib = 0;
        }
        if (_surfaceDc != 0)
        {
            _ = DeleteDC(_surfaceDc);
            _surfaceDc = 0;
        }
        _surfaceW = 0;
        _surfaceH = 0;
    }

    private void RenderLayeredBitmap()
    {
        if (_widthPx <= 0 || _heightPx <= 0) return;

        var screenDc = GetDC(0);
        try
        {
            if (!EnsureOffscreenSurface(screenDc)) return;

            if (GdipCreateFromHDC(_surfaceDc, out var g) == 0 && g != 0)
            {
                try
                {
                    _ = GdipSetSmoothingMode(g, 4 /* AntiAlias */);
                    _ = GdipSetInterpolationMode(g, 7 /* HighQualityBicubic */);
                    _ = GdipSetTextRenderingHint(g, 4 /* AntiAliasGridFit */);
                    _ = GdipGraphicsClear(g, 0x00000000);

                    DrawCapsuleContents(g);
                }
                finally
                {
                    _ = GdipDeleteGraphics(g);
                }
            }

            var ptSrc = new Win32Shell.POINT { X = 0, Y = 0 };
            var size = new Win32Shell.SIZE { Cx = _widthPx, Cy = _heightPx };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA
            };

            bool ulwOk;
            if (_isAttached)
            {
                // Update WS_CHILD layered pixels in-place (NULL pptDst preserves parent-relative SetWindowPos coordinates).
                ulwOk = UpdateLayeredWindowInPlace(_hwnd, screenDc, 0, ref size, _surfaceDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
            }
            else
            {
                var ptDst = new Win32Shell.POINT { X = _x, Y = _y };
                ulwOk = UpdateLayeredWindow(_hwnd, screenDc, ref ptDst, ref size, _surfaceDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
            }

            if (!ulwOk && _hwnd != 0 && IsWindow(_hwnd))
            {
                // At Windows boot, Explorer/DWM may drop or reject the initial WS_EX_LAYERED surface
                // right after SetParent. Reset WS_EX_LAYERED once and retry; keep dirty if still rejected.
                var ex = (uint)GetWindowLongPtrW(_hwnd, GWL_EXSTYLE);
                _ = SetWindowLongPtrW(_hwnd, GWL_EXSTYLE, (nint)(ex & ~WS_EX_LAYERED));
                _ = SetWindowLongPtrW(_hwnd, GWL_EXSTYLE, (nint)(ex | WS_EX_LAYERED));
                if (_isAttached)
                {
                    ulwOk = UpdateLayeredWindowInPlace(_hwnd, screenDc, 0, ref size, _surfaceDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
                }
                else
                {
                    var ptDst = new Win32Shell.POINT { X = _x, Y = _y };
                    ulwOk = UpdateLayeredWindow(_hwnd, screenDc, ref ptDst, ref size, _surfaceDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
                }
                if (!ulwOk)
                {
                    _bitmapDirty = true;
                }
            }
        }
        finally
        {
            _ = ReleaseDC(0, screenDc);
        }
    }

    private void DrawCapsuleContents(nint g)
    {
        _renderedFlyoutVisible = _store.FlyoutVisible;
        var s = (float)_scale;
        var light = _cachedLightTheme;
        var nowMs = Environment.TickCount64;

        // Reconcile hover against live cursor position so missed WM_MOUSELEAVE never leaves a stuck backdrop shadow.
        var effectiveHovered = _hovered && (_isDragging || IsCursorInsideCapsule());
        if (_hovered && !effectiveHovered)
        {
            _hovered = false;
            _trackingLeave = false;
        }

        // 1. Background pill: invisible (alpha 1) when docked & idle so mouse hit-testing works with zero phantom tint/shadow.
        var edgeLight = !_store.ResolveIsDarkFlyout();
        uint bgColor = (_isEdgeFallback, _store.FlyoutVisible, effectiveHovered, light) switch
        {
            (true, _, _, _) => edgeLight ? 0xECF4F6FAu : 0xE620222Au,
            (false, true, _, false) => 0x26FFFFFF,
            (false, true, _, true) => 0x22000000,
            (false, false, true, false) => 0x16FFFFFF,
            (false, false, true, true) => 0x14000000,
            _ => 0x01000000
        };
        FillRoundRect(g, 0.5f * s, 0.5f * s, _widthPx - 1f * s, _heightPx - 1f * s, 8f * s, bgColor);

        if (_isEdgeFallback || _store.FlyoutVisible)
        {
            var border = light ? 0x28000000u : 0x30FFFFFFu;
            StrokeRoundRect(g, 0.5f * s, 0.5f * s, _widthPx - 1f * s, _heightPx - 1f * s, 8f * s, border, 1f * s);
        }

        if (_isCompactMode)
        {
            DrawCompactBadgeContents(g, s, light, nowMs);
            return;
        }

        var summaries = _store.GetCapsuleSummaries();
        var slotW = 36f * s;
        var slotH = 34f * s;
        var startX = 6f * s;
        var slotY = (_heightPx - slotH) / 2f;

        for (var i = 0; i < summaries.Count; i++)
        {
            var item = summaries[i];
            var sx = startX + i * (slotW + 2f * s);

            // Windows 11 native-style highlight tile + flash pulse (or active drag elevation)
            var (tileBg, barColor, barW) = ComputeSlotHighlight(item, nowMs, light);
            if (_isDragging && i == _dragSlot)
            {
                FillRoundRect(g, sx, slotY, slotW, slotH, 5f * s, light ? 0x2A000000u : 0x36FFFFFFu);
                StrokeRoundRect(g, sx + 0.5f * s, slotY + 0.5f * s, slotW - 1f * s, slotH - 1f * s, 5f * s, 0xFF56B4FFu, 1.2f * s);
            }
            else if (tileBg != 0)
            {
                FillRoundRect(g, sx, slotY, slotW, slotH, 5f * s, tileBg);
            }

            // Agent official icon (22x22 DIP centered)
            var icoSize = 22f * s;
            var ix = sx + (slotW - icoSize) / 2f;
            var iy = slotY + (slotH - icoSize) / 2f - 1f * s;
            DrawOfficialAgentIcon(g, item.AgentKey, ix, iy, icoSize);

            // Status dot at bottom-right with 1.5 DIP isolation border
            var dotD = 9f * s;
            var dx = sx + slotW - dotD - 3f * s;
            var dy = slotY + slotH - dotD - 4f * s;
            var iso = light ? 0xFFF0F4FAu : 0xFF23252Cu;
            var dotColor = item.State switch
            {
                AgentVisualState.Pending => 0xFFFF9F43u,
                AgentVisualState.Error => 0xFFFF656Du,
                AgentVisualState.DoneUnread => 0xFF51D594u,
                AgentVisualState.Running => 0xFF56B4FFu,
                _ => 0xFF8C929Eu
            };
            FillEllipse(g, dx - 1.5f * s, dy - 1.5f * s, dotD + 3f * s, dotD + 3f * s, iso);
            FillEllipse(g, dx, dy, dotD, dotD, dotColor);

            // Bottom indicator pill (Win11 style)
            if (barColor != 0 && barW > 0)
            {
                var bw = barW * s;
                var bh = 3f * s;
                FillRoundRect(g, sx + (slotW - bw) / 2f, slotY + slotH - bh - 1f * s, bw, bh, 1.5f * s, barColor);
            }
        }

        // Vertical separator
        var sepX = startX + summaries.Count * (slotW + 2f * s) + 3f * s;
        var sepColor = light ? 0x24000000u : 0x2AFFFFFFu;
        FillRect(g, sepX, (_heightPx - 18f * s) / 2f, 1f * s, 18f * s, sepColor);

        // Pending count badge (right side — bold, clearly glanceable Windows 11 pill)
        var pending = _store.TotalPendingCount;
        var badgeW = 38f * s;
        var badgeH = 26f * s;
        var bx = sepX + 7f * s;
        var by = (_heightPx - badgeH) / 2f;
        var isAlertBadge = !_store.DoNotDisturb && pending > 0;
        var badgeBg = isAlertBadge
            ? 0xFFFFA938u
            : (light ? 0x16000000u : 0x1EFFFFFFu);
        var badgeBorder = isAlertBadge
            ? 0x70FFE8B8u
            : (light ? 0x22000000u : 0x28FFFFFFu);
        var badgeTextColor = isAlertBadge
            ? 0xFF231402u
            : (light ? 0xFF2C313Cu : 0xFFE2E6F0u);

        FillRoundRect(g, bx, by, badgeW, badgeH, 13f * s, badgeBg);
        StrokeRoundRect(g, bx + 0.5f * s, by + 0.5f * s, badgeW - 1f * s, badgeH - 1f * s, 12.5f * s, badgeBorder, 1f * s);
        var label = _store.DoNotDisturb
            ? (pending > 0 ? $"☾{Math.Min(pending, 99)}" : "☾")
            : (pending > 99 ? "99+" : pending.ToString());
        var fontPx = label.Length >= 3 ? 12.5f * s : 14.5f * s;
        DrawCenteredText(g, label, bx, by, badgeW, badgeH, fontPx, badgeTextColor);
    }

    private (uint TileBg, uint BarColor, float BarWidthDip) ComputeSlotHighlight(
        AgentCapsuleSummary item, long nowMs, bool light)
    {
        if (item.ActiveFlash != FlashKind.None)
        {
            var elapsed = Math.Max(0, nowMs - item.FlashStartedTickMs);
            // Continuous smooth breathing flash (1100ms cycle) until viewed in Traygent or user switches to the Agent.
            var pulse = 0.5 + 0.5 * Math.Sin((elapsed / 1100.0) * Math.PI * 2.0 - Math.PI / 2.0);

            var alpha = (uint)(34 + pulse * 176);
            return item.ActiveFlash switch
            {
                FlashKind.Pending => ((alpha << 24) | 0xF06A22u, 0xFFFF8C42u, 16f),
                FlashKind.Done => (((uint)(28 + pulse * 142) << 24) | 0x2EB872u, 0xFF51D594u, 14f),
                FlashKind.Error => ((alpha << 24) | 0xE03A46u, 0xFFFF656Du, 16f),
                _ => (0, 0, 0)
            };
        }

        return item.State switch
        {
            AgentVisualState.Pending => (light ? 0x38DA561Cu : 0x42D65824u, 0xFFFF8C42u, 16f),
            AgentVisualState.Error => (0x3EDC3A45u, 0xFFFF656Du, 16f),
            AgentVisualState.DoneUnread => (0x302EB872u, 0xFF51D594u, 14f),
            AgentVisualState.Running => (0, 0xFF8C929Eu, 6f),
            _ => (0, 0, 0)
        };
    }

    private void DrawOfficialAgentIcon(nint g, string agentKey, float x, float y, float size)
    {
        if (_agentIcons.TryGetValue(agentKey, out var pair))
        {
            var bmp = _cachedLightTheme
                ? (pair.LightBmp != 0 ? pair.LightBmp : pair.DarkBmp)
                : (pair.DarkBmp != 0 ? pair.DarkBmp : pair.LightBmp);
            if (bmp != 0)
            {
                _ = GdipDrawImageRect(g, bmp, x, y, size, size);
                return;
            }
        }

        // Clean generic fallback squircle using the component's accent color & uppercase initial
        var r = size * 0.24f;
        var brand = ComponentRegistry.GetAgentBrandColor(agentKey);
        var bgArgb = (uint)((255 << 24) | (brand.R << 16) | (brand.G << 8) | brand.B);
        var initial = ComponentRegistry.GetAgentDisplayName(agentKey);
        var ch = string.IsNullOrWhiteSpace(initial) ? "A" : initial[..1].ToUpperInvariant();
        FillRoundRect(g, x, y, size, size, r, bgArgb);
        DrawCenteredText(g, ch, x, y, size, size, size * 0.56f, 0xFFFFFFFFu);
    }

    private nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == _taskbarCreatedMsg && _taskbarCreatedMsg != 0)
        {
            UpdatePositionAndRender(forceShow: false);
            return 0;
        }

        switch (msg)
        {
            case WM_MOUSEACTIVATE:
                return MA_NOACTIVATE;

            case WM_LBUTTONDOWN:
                {
                    var localX = (short)(lParam.ToInt64() & 0xFFFF);
                    var ctrlHeld = (wParam.ToInt64() & 0x0008 /* MK_CONTROL */) != 0;
                    if (ctrlHeld && !_isCompactMode)
                    {
                        var quickSlot = HitTestAgentSlot(localX);
                        if (quickSlot >= 0 && quickSlot < _store.AgentOrder.Count)
                        {
                            _dragSlot = -1;
                            _isDragging = false;
                            _suppressNextLButtonUp = true;
                            AgentQuickLaunchRequested?.Invoke(_store.AgentOrder[quickSlot].Key);
                            return 0;
                        }
                    }

                    var fg = Win32Shell.GetCurrentForegroundWindow();
                    if (Win32Shell.IsStartOrSearchOverlayWindow(fg))
                    {
                        _isStartMenuForeground = true;
                        _lastStartMenuForegroundTickMs = Environment.TickCount64;
                    }
                    if (_isCompactMode || fg == 0 || Win32Shell.IsShellOverlayWindow(fg))
                    {
                        _dragSlot = -1;
                        _isDragging = false;
                        _suppressNextLButtonUp = true;
                        var b = GetLiveScreenBounds();
                        CapsuleClicked?.Invoke(b.Left, b.Top, b.Width, b.Height, b.Scale);
                        return 0;
                    }
                    _suppressNextLButtonUp = false;
                    _dragSlot = HitTestAgentSlot(localX);
                    _dragStartX = localX;
                    _isDragging = false;
                    if (_dragSlot >= 0)
                    {
                        _ = SetCapture(hwnd);
                    }
                    return 0;
                }

            case WM_MOUSEMOVE:
                {
                    var localX = (short)(lParam.ToInt64() & 0xFFFF);
                    if (_dragSlot >= 0)
                    {
                        if (!_isDragging && Math.Abs(localX - _dragStartX) >= (int)Math.Round(6 * _scale))
                        {
                            _isDragging = true;
                            RenderLayeredBitmap();
                        }
                        if (_isDragging)
                        {
                            var count = _store.AgentOrder.Count;
                            if (count > 1)
                            {
                                var step = 38f * (float)_scale;
                                var targetSlot = Math.Clamp((int)((localX - 6f * (float)_scale) / step), 0, count - 1);
                                if (targetSlot != _dragSlot)
                                {
                                    _store.ReorderAgent(_dragSlot, targetSlot);
                                    _dragSlot = targetSlot;
                                    RenderLayeredBitmap();
                                }
                            }
                            return 0;
                        }
                    }

                    if (!_hovered)
                    {
                        _hovered = true;
                        RenderLayeredBitmap();
                    }
                    if (!_trackingLeave)
                    {
                        var tme = new TRACKMOUSEEVENT
                        {
                            cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
                            dwFlags = 2 /* TME_LEAVE */,
                            hwndTrack = hwnd
                        };
                        _trackingLeave = TrackMouseEvent(ref tme);
                    }
                    return 0;
                }

            case WM_MOUSELEAVE:
                _hovered = false;
                _trackingLeave = false;
                RenderLayeredBitmap();
                return 0;

            case WM_LBUTTONUP:
                {
                    if (_suppressNextLButtonUp)
                    {
                        _suppressNextLButtonUp = false;
                        return 0;
                    }
                    var wasDragging = _isDragging;
                    var hadCapture = _dragSlot >= 0;
                    _dragSlot = -1;
                    _isDragging = false;
                    if (hadCapture)
                    {
                        _ = ReleaseCapture();
                    }
                    if (wasDragging)
                    {
                        _hovered = IsCursorInsideCapsule();
                        _trackingLeave = false;
                        RenderLayeredBitmap();
                        return 0;
                    }
                    var b = GetLiveScreenBounds();
                    CapsuleClicked?.Invoke(b.Left, b.Top, b.Width, b.Height, b.Scale);
                    return 0;
                }

            case WM_CAPTURECHANGED:
                if (_dragSlot >= 0 || _isDragging)
                {
                    _dragSlot = -1;
                    _isDragging = false;
                    _hovered = IsCursorInsideCapsule();
                    _trackingLeave = false;
                    RenderLayeredBitmap();
                }
                return 0;

            case WM_RBUTTONUP:
                ShowContextMenu();
                return 0;

            case WM_APP_VSYNC_GLIDE:
                Interlocked.Exchange(ref _vsyncMsgPending, 0);
                SyncPositionFast(forceShow: false);
                return 0;

            case WM_TIMER:
                if ((uint)wParam == TIMER_ENV_ID)
                {
                    RefreshShellEnvironment();
                    SyncPositionFast(forceShow: false);
                }
                else if ((uint)wParam == TIMER_GLIDE_ID)
                {
                    SyncPositionFast(forceShow: false);
                    if (Environment.TickCount64 >= _glideUntilTickMs)
                    {
                        _ = KillTimer(hwnd, TIMER_GLIDE_ID);
                    }
                }
                else if ((uint)wParam == TIMER_ZORDER_ID)
                {
                    EnsureAboveTaskbar();
                    if (Environment.TickCount64 >= _zOrderGuardUntilTickMs)
                    {
                        _ = KillTimer(hwnd, TIMER_ZORDER_ID);
                    }
                }
                else if ((uint)wParam == TIMER_ANIM_ID)
                {
                    if (_store.HasActiveFlash())
                    {
                        if (_visible) RenderLayeredBitmap();
                    }
                    else
                    {
                        _ = KillTimer(hwnd, TIMER_ANIM_ID);
                        if (_visible) RenderLayeredBitmap();
                    }
                }
                return 0;

            case WM_DESTROY:
                _ = KillTimer(hwnd, TIMER_ENV_ID);
                _ = KillTimer(hwnd, TIMER_ANIM_ID);
                _ = KillTimer(hwnd, TIMER_GLIDE_ID);
                _ = KillTimer(hwnd, TIMER_ZORDER_ID);
                return 0;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void SyncAttachedPosition(TaskbarPlacement env, bool forceShow)
    {
        var trayLeft = env.Left;
        var trayRight = env.Right;
        var trayTop = env.Top;
        var trayHeight = env.Height;
        var trayVisible = env.IsVisibleOnScreen;

        if (Win32Shell.TryGetWindowRectFast(env.TrayHwnd, out var liveRc))
        {
            trayLeft = liveRc.Left;
            trayRight = liveRc.Right;
            trayTop = liveRc.Top;
            trayHeight = liveRc.Bottom - liveRc.Top;
            var retractThresholdPx = Math.Max(3, (int)Math.Round(2.5 * env.Scale));
            trayVisible = !env.AutoHide || (env.MonitorBottom - liveRc.Top) > retractThresholdPx;
        }

        if (trayVisible)
        {
            _alertWakePending = false;
        }
        else
        {
            if (_hovered && !_isDragging)
            {
                _hovered = false;
                _trackingLeave = false;
                _bitmapDirty = true;
            }
            if (_alertWakePending && env.AutoHide && !_store.FlyoutVisible && !env.IsFullscreenBusy)
            {
                if (Environment.TickCount64 - _alertWakeTickMs >= 160)
                {
                    _alertWakePending = false;
                    _ = Win32Shell.HoldTaskbarOpen();
                }
            }
        }

        if (_hovered && !_isDragging && !IsCursorInsideCapsule())
        {
            _hovered = false;
            _trackingLeave = false;
            _bitmapDirty = true;
        }

        if (_renderedFlyoutVisible != _store.FlyoutVisible)
        {
            _bitmapDirty = true;
        }

        var justEmerged = trayVisible && !_wasTrayVisible;
        _wasTrayVisible = trayVisible;
        if (justEmerged)
        {
            _bitmapDirty = true;
            ScheduleZoneProbe(force: true);
        }

        var newScale = env.Scale;
        var slotCount = Math.Max(1, _store.AgentOrder.Count);
        var fullW = Math.Max(88, (int)Math.Round((slotCount * 38 + 62) * newScale));
        var compactW = Math.Max(38, (int)Math.Round(46 * newScale));
        var newH = Math.Max(28, (int)Math.Round(40 * newScale));

        var zones = _cachedUiaZones ?? Win32Shell.QueryTaskbarZonesFallback(env.TrayHwnd, trayLeft, trayRight, newScale);
        var (targetRelX, wantCompact, noSpace) = ComputeAttachedHorizontalSlot(zones, trayLeft, trayRight, fullW, compactW, newScale);

        if (noSpace)
        {
            var wasHidden = _hiddenNoSpace;
            _hiddenNoSpace = true;
            if (!wasHidden) SyncTrayIconVisibility();
            if (_visible)
            {
                _ = ShowWindow(_hwnd, SW_HIDE);
                _visible = false;
            }
            return;
        }
        if (_hiddenNoSpace)
        {
            _hiddenNoSpace = false;
            SyncTrayIconVisibility();
        }

        var targetW = wantCompact ? compactW : fullW;
        var targetRelY = Math.Max(0, (Math.Max(trayHeight, newH) - newH) / 2);

        var sizeChanged = _isCompactMode != wantCompact || _isEdgeFallback || targetW != _widthPx || newH != _heightPx || Math.Abs(newScale - _scale) > 0.001;
        if (sizeChanged)
        {
            _isCompactMode = wantCompact;
            _isEdgeFallback = false;
            _scale = newScale;
            _widthPx = targetW;
            _heightPx = newH;
            _bitmapDirty = true;
        }

        // Apply 4px horizontal deadband so minor icon-spacing fluctuations never cause jitter.
        var posChanged = Math.Abs(targetRelX - _relX) >= 4 || targetRelY != _relY || !_hasInitialPos;
        if (posChanged)
        {
            _relX = targetRelX;
            _relY = targetRelY;
            _hasInitialPos = true;
        }
        _x = trayLeft + _relX;
        _y = trayTop + _relY;

        if (!_visible)
        {
            _bitmapDirty = false;
            _visible = true;
            _ = SetWindowPos(_hwnd, HWND_TOP, _relX, _relY, _widthPx, _heightPx, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            RenderLayeredBitmap();
        }
        else if (posChanged || sizeChanged)
        {
            _bitmapDirty = false;
            _ = SetWindowPos(_hwnd, HWND_TOP, _relX, _relY, _widthPx, _heightPx, SWP_NOACTIVATE);
            RenderLayeredBitmap();
        }
        else
        {
            if (trayVisible && GetWindow(_hwnd, GW_HWNDPREV) != 0)
            {
                _ = SetWindowPos(_hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            if (_bitmapDirty)
            {
                _bitmapDirty = false;
                RenderLayeredBitmap();
            }
        }
    }

    private (int RelX, bool Compact, bool HideNoSpace) ComputeAttachedHorizontalSlot(
        TaskbarZoneMetrics zones, int trayLeft, int trayRight, int fullW, int compactW, double scale)
    {
        var edgeMargin = (int)Math.Round(12 * scale);
        var pad = (int)Math.Round(10 * scale);
        var hysteresis = (int)Math.Round(16 * scale);

        var leftZoneStart = zones.IsCenterAligned && zones.WidgetsRight > trayLeft
            ? (zones.WidgetsRight - trayLeft) + pad
            : edgeMargin;
        var leftZoneEnd = zones.IsCenterAligned
            ? (zones.IconsLeft - trayLeft) - pad
            : 0;
        var leftAvail = Math.Max(0, leftZoneEnd - leftZoneStart);

        var rightZoneStart = Math.Max(edgeMargin, (zones.IconsRight - trayLeft) + pad);
        var rightZoneEnd = Math.Max(rightZoneStart, (zones.TrayNotifyLeft - trayLeft) - pad);
        var rightAvail = Math.Max(0, rightZoneEnd - rightZoneStart);

        var preferCompact = string.Equals(_store.CapsuleDisplayMode, "compact", StringComparison.OrdinalIgnoreCase) && !_isDragging;

        if (!preferCompact)
        {
            // Apply hysteresis if currently in right zone so boundary widths don't bounce back and forth.
            if (_preferRightZone && rightAvail >= fullW && leftAvail < fullW + hysteresis)
            {
                return (rightZoneEnd - fullW, false, false);
            }

            // Level 1: Full capsule on left side (at left edge if Widgets off, right after Widgets if Widgets on).
            if (leftAvail >= fullW)
            {
                _preferRightZone = false;
                return (leftZoneStart, false, false);
            }

            // Level 2: Full capsule in right gap between main icons and System Tray (also handles Left-aligned taskbar cleanly).
            if (rightAvail >= fullW)
            {
                _preferRightZone = true;
                return (rightZoneEnd - fullW, false, false);
            }
        }

        // Level 3: Compact single-icon status badge when preferred or full capsule cannot fit on either side.
        if (leftAvail >= compactW)
        {
            _preferRightZone = false;
            return (leftZoneStart, true, false);
        }
        if (rightAvail >= compactW)
        {
            _preferRightZone = true;
            return (rightZoneEnd - compactW, true, false);
        }

        // Level 4: Zero unobstructed space -> hide overlay cleanly; System Tray icon remains always accessible.
        return (edgeMargin, true, true);
    }

    private void DrawCompactBadgeContents(nint g, float s, bool light, long nowMs)
    {
        var pending = _store.TotalPendingCount;
        var hasFlash = _store.HasActiveFlash();
        if (hasFlash)
        {
            var phase = 0.5 + 0.5 * Math.Sin((nowMs % 1400) / 1400.0 * Math.PI * 2.0);
            var alpha = (uint)Math.Clamp((int)Math.Round((light ? 26 : 36) + phase * (light ? 30 : 40)), 20, 92);
            var tint = (alpha << 24) | 0x00FF9F43u;
            FillRoundRect(g, 2f * s, 3f * s, _widthPx - 4f * s, _heightPx - 6f * s, 6f * s, tint);
        }

        var icoSize = 22f * s;
        var ix = (_widthPx - icoSize) / 2f;
        var iy = (_heightPx - icoSize) / 2f;
        if (_appIconBmp != 0)
        {
            _ = GdipDrawImageRect(g, _appIconBmp, ix, iy, icoSize, icoSize);
        }
        else
        {
            FillRoundRect(g, ix, iy, icoSize, icoSize, 5f * s, 0xFF38BDF8u);
            DrawCenteredText(g, "T", ix, iy, icoSize, icoSize, 12f * s, 0xFFFFFFFFu);
        }

        if (pending > 0)
        {
            var badge = pending > 99 ? "99+" : pending.ToString();
            var bw = (badge.Length >= 3 ? 24f : badge.Length == 2 ? 19f : 15f) * s;
            var bh = 15f * s;
            var bx = _widthPx - bw - 2f * s;
            var by = 2f * s;
            FillRoundRect(g, bx, by, bw, bh, bh / 2f, 0xFFFF6B35u);
            DrawCenteredText(g, badge, bx, by, bw, bh, (badge.Length >= 3 ? 8.5f : 9.5f) * s, 0xFFFFFFFFu);
        }
        else if (hasFlash)
        {
            var d = 8f * s;
            FillEllipse(g, _widthPx - d - 4f * s, _heightPx - d - 4f * s, d, d, 0xFF51D594u);
        }
        else if (_store.Sessions.Any(x => !DockStore.IsBackgroundSystemSession(x) && (x.State == "running" || _store.IsSessionWaitingMaskedByAutoApprove(x))))
        {
            var d = 8f * s;
            FillEllipse(g, _widthPx - d - 4f * s, _heightPx - d - 4f * s, d, d, 0xFF56B4FFu);
        }
    }

    private nint HostMsgWndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == _taskbarCreatedMsg && _taskbarCreatedMsg != 0)
        {
            _startupSettleUntilTickMs = Environment.TickCount64 + 10_000;
            _startupRefreshCount = 0;
            _bitmapDirty = true;
            SyncTrayIconVisibility();
            UpdatePositionAndRender(forceShow: false);
            return 0;
        }
        switch (msg)
        {
            case WM_TIMER:
                if ((uint)wParam == TIMER_ENV_ID)
                {
                    RefreshShellEnvironment();
                    // During the first ~15s after boot (or Explorer restart), Explorer's XAML taskbar island
                    // and TranslucentTB may finish initializing after our initial SetParent. Force periodic
                    // layered re-commits and Z-order refreshes so the capsule never stays invisible.
                    if (_visible && Environment.TickCount64 < _startupSettleUntilTickMs)
                    {
                        _startupRefreshCount++;
                        if (_isAttached && (_startupRefreshCount == 3 || _startupRefreshCount == 8))
                        {
                            var ex = (uint)GetWindowLongPtrW(_hwnd, GWL_EXSTYLE);
                            _ = SetWindowLongPtrW(_hwnd, GWL_EXSTYLE, (nint)(ex & ~WS_EX_LAYERED));
                            _ = SetWindowLongPtrW(_hwnd, GWL_EXSTYLE, (nint)(ex | WS_EX_LAYERED));
                            _ = SetWindowPos(_hwnd, HWND_TOP, _relX, _relY, _widthPx, _heightPx,
                                SWP_FRAMECHANGED | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                        }
                        _bitmapDirty = true;
                    }
                    SyncPositionFast(forceShow: false);
                    if (_cachedEnv.IsVisibleOnScreen)
                    {
                        ScheduleZoneProbe(force: false, periodic: true);
                    }
                }
                return 0;

            case WM_APP_ZONES_UPDATED:
                SyncPositionFast(forceShow: false);
                return 0;

            case WM_APP_TRAYICON:
                {
                    var mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
                    if (mouseMsg == WM_LBUTTONUP)
                    {
                        if (_visible && !_hiddenNoSpace)
                        {
                            var b = GetLiveScreenBounds();
                            CapsuleClicked?.Invoke(b.Left, b.Top, b.Width, b.Height, b.Scale);
                        }
                        else
                        {
                            _ = GetCursorPos(out var pt);
                            var anchorY = _cachedEnv.Found ? _cachedEnv.MonitorBottom - Math.Max(40, _cachedEnv.Height) : pt.Y;
                            CapsuleClicked?.Invoke(pt.X - (int)Math.Round(204 * _scale), anchorY, 40, 40, _scale);
                        }
                    }
                    else if (mouseMsg == WM_RBUTTONUP)
                    {
                        ShowContextMenu();
                    }
                    return 0;
                }

            case WM_DESTROY:
                _ = KillTimer(hwnd, TIMER_ENV_ID);
                return 0;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private bool IsCursorInsideCapsule()
    {
        if (!_visible || _hwnd == 0 || _widthPx <= 0 || _heightPx <= 0) return false;
        if (!GetCursorPos(out var pt)) return false;
        if (Win32Shell.TryGetWindowRectFast(_hwnd, out var rc))
        {
            return pt.X >= rc.Left && pt.X < rc.Right && pt.Y >= rc.Top && pt.Y < rc.Bottom;
        }
        return pt.X >= _x && pt.X < _x + _widthPx && pt.Y >= _y && pt.Y < _y + _heightPx;
    }

    private int HitTestAgentSlot(int localX)
    {
        var s = (float)_scale;
        var startX = 6f * s;
        var slotW = 36f * s;
        var step = slotW + 2f * s;
        var count = _store.AgentOrder.Count;
        for (var i = 0; i < count; i++)
        {
            var sx = startX + i * step;
            if (localX >= sx && localX <= sx + slotW) return i;
        }
        return -1;
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == 0) return;
        var volMenu = CreatePopupMenu();
        try
        {
            var autoStart = Win32Shell.IsAutoStartEnabled();
            _ = AppendMenuW(menu, 0, MENU_OPEN, Loc.T("menu.open"));
            _ = AppendMenuW(menu, 0, MENU_SETTINGS, Loc.T("menu.settings"));
            _ = AppendMenuW(menu, 0x0800u, 0, null);
            _ = AppendMenuW(menu, _store.DoNotDisturb ? 0x0008u : 0u, MENU_DND, Loc.T("menu.dnd"));
            _ = AppendMenuW(menu, _store.SoundEnabled ? 0x0008u : 0u, MENU_SOUND, Loc.F("menu.sound", _store.SoundVolumePercent));
            if (volMenu != 0)
            {
                _ = AppendMenuW(volMenu, _store.SoundVolumePercent == 25 ? 0x0008u : 0u, MENU_VOL_25, Loc.T("menu.vol_25"));
                _ = AppendMenuW(volMenu, _store.SoundVolumePercent == 50 ? 0x0008u : 0u, MENU_VOL_50, Loc.T("menu.vol_50"));
                _ = AppendMenuW(volMenu, _store.SoundVolumePercent == 75 ? 0x0008u : 0u, MENU_VOL_75, Loc.T("menu.vol_75"));
                _ = AppendMenuW(volMenu, _store.SoundVolumePercent == 100 ? 0x0008u : 0u, MENU_VOL_100, Loc.T("menu.vol_100"));
                _ = AppendMenuW(menu, 0x0010u /* MF_POPUP */, (nuint)volMenu, Loc.T("menu.vol_submenu"));
            }
            _ = AppendMenuW(menu, _store.PrivacyMode ? 0x0008u : 0u, MENU_PRIVACY, Loc.T("menu.privacy"));
            _ = AppendMenuW(menu, autoStart ? 0x0008u : 0u, MENU_AUTOSTART, Loc.T("menu.autostart"));
            _ = AppendMenuW(menu, 0x0800u, 0, null);
            _ = AppendMenuW(menu, 0, MENU_EXIT, Loc.T("menu.exit"));

            _ = GetCursorPos(out var pt);
            var menuOwner = _hostMsgHwnd != 0 ? _hostMsgHwnd : _hwnd; _ = SetForegroundWindow(menuOwner);
            var cmd = TrackPopupMenu(menu, 0x0100 /* TPM_RETURNCMD */, pt.X, pt.Y, 0, menuOwner, 0);
            switch (cmd)
            {
                case MENU_OPEN:
                    {
                        var b = GetLiveScreenBounds();
                        CapsuleClicked?.Invoke(b.Left, b.Top, b.Width, b.Height, b.Scale);
                        break;
                    }
                case MENU_SETTINGS:
                    {
                        var b = GetLiveScreenBounds();
                        OpenSettingsRequested?.Invoke(b.Left, b.Top, b.Width, b.Height, b.Scale);
                        break;
                    }
                case MENU_DND: ToggleDndRequested?.Invoke(); break;
                case MENU_SOUND: _store.SetSoundEnabled(!_store.SoundEnabled); break;
                case MENU_VOL_25: _store.SetSoundVolume(25); Win32Shell.PlayNotificationSound(); break;
                case MENU_VOL_50: _store.SetSoundVolume(50); Win32Shell.PlayNotificationSound(); break;
                case MENU_VOL_75: _store.SetSoundVolume(75); Win32Shell.PlayNotificationSound(); break;
                case MENU_VOL_100: _store.SetSoundVolume(100); Win32Shell.PlayNotificationSound(); break;
                case MENU_PRIVACY: TogglePrivacyRequested?.Invoke(); break;
                case MENU_AUTOSTART: Win32Shell.SetAutoStart(!autoStart); break;
                case MENU_DEMO: DemoTriggerRequested?.Invoke(); break;
                case MENU_EXIT: ExitRequested?.Invoke(); break;
            }
        }
        finally
        {
            _ = DestroyMenu(menu);
            _hovered = IsCursorInsideCapsule();
            _trackingLeave = false;
            RenderLayeredBitmap();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _vsyncWake.Set();
        // A stalled DWM must not hang shutdown. Leave the handle to the GC if still in use.
        var stopped = _vsyncThread.Join(250);
        Win32Shell.StopFlashingAgentWindows();
        _store.StateChanged -= OnStoreChanged;
        if (_winEventHook != 0)
        {
            _ = UnhookWinEvent(_winEventHook);
            _winEventHook = 0;
        }
        if (_trayCaptureHook != 0)
        {
            _ = UnhookWinEvent(_trayCaptureHook);
            _trayCaptureHook = 0;
        }
        if (_trayReorderHook != 0)
        {
            _ = UnhookWinEvent(_trayReorderHook);
            _trayReorderHook = 0;
        }
        if (_fgEventHook != 0)
        {
            _ = UnhookWinEvent(_fgEventHook);
            _fgEventHook = 0;
        }
        RemoveSystemTrayIcon();
        if (_hwnd != 0)
        {
            if (!_isAttached) Win32Shell.SetTaskbarOwner(_hwnd, attach: false);
            _ = DestroyWindow(_hwnd);
            _hwnd = 0;
        }
        if (_hostMsgHwnd != 0)
        {
            _ = DestroyWindow(_hostMsgHwnd);
            _hostMsgHwnd = 0;
        }
        if (_trayIconHandle != 0)
        {
            _ = DestroyIcon(_trayIconHandle);
            _trayIconHandle = 0;
        }
        if (_appIconBmp != 0)
        {
            _ = GdipDisposeImage(_appIconBmp);
            _appIconBmp = 0;
        }
        ComponentRegistry.Changed -= OnComponentsChanged;
        ReleaseOffscreenSurface();
        if (_badgeStringFormat != 0) { _ = GdipDeleteStringFormat(_badgeStringFormat); _badgeStringFormat = 0; }
        if (_badgeFontFamily != 0) { _ = GdipDeleteFontFamily(_badgeFontFamily); _badgeFontFamily = 0; }
        DisposeAgentIconBitmaps();
        if (_gdipToken != 0) { GdiplusShutdown(_gdipToken); _gdipToken = 0; }
        if (stopped) _vsyncWake.Dispose();
    }

    #region GDI+ Drawing Helpers

    private static void FillRect(nint g, float x, float y, float w, float h, uint argb)
    {
        if (GdipCreateSolidFill(argb, out var brush) == 0 && brush != 0)
        {
            _ = GdipFillRectangle(g, brush, x, y, w, h);
            _ = GdipDeleteBrush(brush);
        }
    }

    private static void FillEllipse(nint g, float x, float y, float w, float h, uint argb)
    {
        if (GdipCreateSolidFill(argb, out var brush) == 0 && brush != 0)
        {
            _ = GdipFillEllipse(g, brush, x, y, w, h);
            _ = GdipDeleteBrush(brush);
        }
    }

    private static void StrokeEllipse(nint g, float x, float y, float w, float h, uint argb, float width)
    {
        if (GdipCreatePen1(argb, width, 2 /* UnitPixel */, out var pen) == 0 && pen != 0)
        {
            _ = GdipDrawEllipse(g, pen, x, y, w, h);
            _ = GdipDeletePen(pen);
        }
    }

    private static nint CreateRoundRectPath(float x, float y, float w, float h, float r)
    {
        var d = Math.Min(r * 2f, Math.Min(w, h));
        if (GdipCreatePath(0, out var path) != 0 || path == 0) return 0;
        _ = GdipAddPathArc(path, x, y, d, d, 180f, 90f);
        _ = GdipAddPathArc(path, x + w - d, y, d, d, 270f, 90f);
        _ = GdipAddPathArc(path, x + w - d, y + h - d, d, d, 0f, 90f);
        _ = GdipAddPathArc(path, x, y + h - d, d, d, 90f, 90f);
        _ = GdipClosePathFigure(path);
        return path;
    }

    private static void FillRoundRect(nint g, float x, float y, float w, float h, float r, uint argb)
    {
        var path = CreateRoundRectPath(x, y, w, h, r);
        if (path == 0) return;
        if (GdipCreateSolidFill(argb, out var brush) == 0 && brush != 0)
        {
            _ = GdipFillPath(g, brush, path);
            _ = GdipDeleteBrush(brush);
        }
        _ = GdipDeletePath(path);
    }

    private static void StrokeRoundRect(nint g, float x, float y, float w, float h, float r, uint argb, float width)
    {
        var path = CreateRoundRectPath(x, y, w, h, r);
        if (path == 0) return;
        if (GdipCreatePen1(argb, width, 2, out var pen) == 0 && pen != 0)
        {
            _ = GdipDrawPath(g, pen, path);
            _ = GdipDeletePen(pen);
        }
        _ = GdipDeletePath(path);
    }

    private void DrawCenteredText(nint g, string text, float x, float y, float w, float h, float pxSize, uint argb)
    {
        if (_badgeFontFamily == 0)
        {
            if (GdipCreateFontFamilyFromName("Segoe UI Variable Display", 0, out _badgeFontFamily) != 0 || _badgeFontFamily == 0)
            {
                _ = GdipCreateFontFamilyFromName("Segoe UI", 0, out _badgeFontFamily);
            }
        }
        if (_badgeFontFamily == 0) return;

        if (_badgeStringFormat == 0)
        {
            if (GdipStringFormatGetGenericTypographic(out var typographic) == 0 && typographic != 0)
            {
                _ = GdipCloneStringFormat(typographic, out _badgeStringFormat);
            }
            else
            {
                _ = GdipCreateStringFormat(0, 0, out _badgeStringFormat);
            }
            if (_badgeStringFormat != 0)
            {
                _ = GdipSetStringFormatAlign(_badgeStringFormat, 1 /* Center */);
                _ = GdipSetStringFormatLineAlign(_badgeStringFormat, 1 /* Center */);
            }
        }
        if (_badgeStringFormat == 0) return;

        if (GdipCreateFont(_badgeFontFamily, pxSize, 1 /* Bold */, 2 /* UnitPixel */, out var font) == 0 && font != 0)
        {
            if (GdipCreateSolidFill(argb, out var brush) == 0 && brush != 0)
            {
                // Typographic format eliminates GDI+'s asymmetric horizontal/vertical cell padding so digits sit dead-center.
                var rect = new RectF { X = x, Y = y + 0.5f * (float)_scale, Width = w, Height = h };
                _ = GdipDrawString(g, text, text.Length, font, ref rect, _badgeStringFormat, brush);
                _ = GdipDeleteBrush(brush);
            }
            _ = GdipDeleteFont(font);
        }
    }

    #endregion

    #region P/Invoke

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wParam, nint lParam);

    private delegate void WinEventDelegate(
        nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(
        uint eventMin, uint eventMax, nint hmodWinEventProc, WinEventDelegate lpfnWinEventProc,
        uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(nint hWinEventHook);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hWnd, uint uCmd);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT
    {
        public uint cbSize;
        public uint dwFlags;
        public nint hwndTrack;
        public uint dwHoverTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GdiplusStartupInput
    {
        public uint GdiplusVersion;
        public nint DebugEventCallback;
        public int SuppressBackgroundThread;
        public int SuppressExternalCodecs;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectF
    {
        public float X;
        public float Y;
        public float Width;
        public float Height;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hWnd, uint uMsg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern nuint SetTimer(nint hWnd, nuint nIDEvent, uint uElapse, nint lpTimerFunc);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(nint hWnd, nuint uIDEvent);

    [DllImport("user32.dll")]
    private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);

    [DllImport("user32.dll")]
    private static extern nint SetCapture(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern nint LoadCursorW(nint hInstance, nint lpCursorName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, nint[]? phiconLarge, nint[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll")]
    private static extern nint LoadIconW(nint hInstance, nint lpIconName);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint SetParent(nint hWndChild, nint hWndNewParent);

    [DllImport("user32.dll")]
    private static extern nint GetParent(nint hWnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(
        nint hwnd, nint hdcDst, ref Win32Shell.POINT pptDst, ref Win32Shell.SIZE psize,
        nint hdcSrc, ref Win32Shell.POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

    [DllImport("user32.dll", EntryPoint = "UpdateLayeredWindow")]
    private static extern bool UpdateLayeredWindowInPlace(
        nint hwnd, nint hdcDst, nint pptDst, ref Win32Shell.SIZE psize,
        nint hdcSrc, ref Win32Shell.POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(nint hMenu, uint uFlags, int x, int y, int nReserved, nint hWnd, nint prcRect);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Win32Shell.POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint uPeriod);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint h);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint ho);

    [DllImport("gdiplus.dll")]
    private static extern int GdiplusStartup(out nint token, ref GdiplusStartupInput input, nint output);

    [DllImport("gdiplus.dll")]
    private static extern void GdiplusShutdown(nint token);

    [DllImport("gdiplus.dll")]
    private static extern int GdipCreateFromHDC(nint hdc, out nint graphics);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDeleteGraphics(nint graphics);

    [DllImport("gdiplus.dll")]
    private static extern int GdipSetSmoothingMode(nint graphics, int smoothingMode);

    [DllImport("gdiplus.dll")]
    private static extern int GdipSetInterpolationMode(nint graphics, int interpolationMode);

    [DllImport("gdiplus.dll")]
    private static extern int GdipSetTextRenderingHint(nint graphics, int mode);

    [DllImport("gdiplus.dll")]
    private static extern int GdipStringFormatGetGenericTypographic(out nint format);

    [DllImport("gdiplus.dll")]
    private static extern int GdipCloneStringFormat(nint format, out nint newFormat);

    [DllImport("gdiplus.dll")]
    private static extern int GdipGraphicsClear(nint graphics, uint color);

    [DllImport("gdiplus.dll")]
    private static extern int GdipCreateSolidFill(uint color, out nint brush);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDeleteBrush(nint brush);

    [DllImport("gdiplus.dll")]
    private static extern int GdipCreatePen1(uint color, float width, int unit, out nint pen);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDeletePen(nint pen);

    [DllImport("gdiplus.dll")]
    private static extern int GdipFillRectangle(nint graphics, nint brush, float x, float y, float w, float h);

    [DllImport("gdiplus.dll")]
    private static extern int GdipFillEllipse(nint graphics, nint brush, float x, float y, float w, float h);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDrawEllipse(nint graphics, nint pen, float x, float y, float w, float h);

    [DllImport("gdiplus.dll")]
    private static extern int GdipCreatePath(int fillMode, out nint path);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDeletePath(nint path);

    [DllImport("gdiplus.dll")]
    private static extern int GdipAddPathArc(nint path, float x, float y, float w, float h, float startAngle, float sweepAngle);

    [DllImport("gdiplus.dll")]
    private static extern int GdipClosePathFigure(nint path);

    [DllImport("gdiplus.dll")]
    private static extern int GdipFillPath(nint graphics, nint brush, nint path);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDrawPath(nint graphics, nint pen, nint path);

    [DllImport("shlwapi.dll")]
    private static extern nint SHCreateMemStream(byte[] pInit, uint cbInit);

    [DllImport("gdiplus.dll")]
    private static extern int GdipCreateBitmapFromStream(nint stream, out nint bitmap);

    [DllImport("gdiplus.dll")]
    private static extern int GdipGetImageWidth(nint image, out uint width);

    [DllImport("gdiplus.dll")]
    private static extern int GdipGetImageHeight(nint image, out uint height);

    [DllImport("gdiplus.dll")]
    private static extern int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, nint scan0, out nint bitmap);

    [DllImport("gdiplus.dll")]
    private static extern int GdipGetImageGraphicsContext(nint image, out nint graphics);

    [DllImport("gdiplus.dll")]
    private static extern int GdipCreateBitmapFromHICON(nint hicon, out nint bitmap);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDisposeImage(nint image);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDrawImageRect(nint graphics, nint image, float x, float y, float w, float h);

    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)]
    private static extern int GdipCreateFontFamilyFromName(string name, nint fontCollection, out nint fontFamily);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDeleteFontFamily(nint fontFamily);

    [DllImport("gdiplus.dll")]
    private static extern int GdipCreateFont(nint fontFamily, float emSize, int style, int unit, out nint font);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDeleteFont(nint font);

    [DllImport("gdiplus.dll")]
    private static extern int GdipCreateStringFormat(int formatAttributes, int language, out nint format);

    [DllImport("gdiplus.dll")]
    private static extern int GdipDeleteStringFormat(nint format);

    [DllImport("gdiplus.dll")]
    private static extern int GdipSetStringFormatAlign(nint format, int align);

    [DllImport("gdiplus.dll")]
    private static extern int GdipSetStringFormatLineAlign(nint format, int align);

    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)]
    private static extern int GdipDrawString(nint graphics, string text, int length, nint font, ref RectF layoutRect, nint format, nint brush);

    #endregion
}
