using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Traygent.UI.Components;
using Traygent.UI.Localization;
using Microsoft.Win32;

namespace Traygent.UI.Interop;

public sealed record TaskbarPlacement(
    bool Found,
    nint TrayHwnd,
    uint TrayPid,
    uint TrayThreadId,
    bool AutoHide,
    bool IsVisibleOnScreen,
    bool IsFullscreenBusy,
    int Left,
    int Top,
    int Right,
    int Bottom,
    uint Dpi,
    int MonitorBottom,
    int MonitorLeft = 0,
    int MonitorRight = 1920)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public double Scale => Dpi > 0 ? Dpi / 96.0 : 1.0;
}

public sealed record TaskbarZoneMetrics(
    bool IsCenterAligned,
    bool WidgetsEnabled,
    int WidgetsRight,
    int IconsLeft,
    int IconsRight,
    int TrayNotifyLeft,
    bool FromUia);

public static class Win32Shell
{
    private const uint ABM_GETSTATE = 0x00000004;
    private const uint ABS_AUTOHIDE = 0x00000001;
    private const int SW_RESTORE = 9;
    private const uint FLASHW_STOP = 0x00000000;
    private const uint FLASHW_TRAY = 0x00000002;
    private const uint FLASHW_ALL = 0x00000003;
    private const uint FLASHW_TIMERNOFG = 0x0000000C;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int GWLP_HWNDPARENT = -8;
    private const int GWL_STYLE = -16;
    private const nint WS_CHILD = 0x40000000;
    private const uint GW_OWNER = 4;
    private const int WH_CBT = 5;
    private const int HCBT_ACTIVATE = 5;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly nint HWND_TOPMOST = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SIZE
    {
        public int Cx;
        public int Cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public int cbSize;
        public nint hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public nint lParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public nint hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);
    private delegate nint CbtHookProc(int nCode, nint wParam, nint lParam);
    private delegate void WinEventProc(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint hWndParent, nint hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public uint cbSize;
        public uint flags;
        public nint hwndActive;
        public nint hwndFocus;
        public nint hwndCapture;
        public nint hwndMenuOwner;
        public nint hwndMoveSize;
        public nint hwndCaret;
        public RECT rcCaret;
    }

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO lpmi);

    [DllImport("shell32.dll")]
    private static extern nuint SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OPENFILENAMEW
    {
        public int lStructSize;
        public nint hwndOwner;
        public nint hInstance;
        public string? lpstrFilter;
        public nint lpstrCustomFilter;
        public int nMaxCustFilter;
        public int nFilterIndex;
        public nint lpstrFile;
        public int nMaxFile;
        public nint lpstrFileTitle;
        public int nMaxFileTitle;
        public string? lpstrInitialDir;
        public string? lpstrTitle;
        public int Flags;
        public short nFileOffset;
        public short nFileExtension;
        public string? lpstrDefExt;
        public nint lCustData;
        public nint lpfnHook;
        public string? lpTemplateName;
        public nint pvReserved;
        public int dwReserved;
        public int FlagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetOpenFileNameW(ref OPENFILENAMEW lpofn);

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetSaveFileNameW(ref OPENFILENAMEW lpofn);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern bool PlaySoundW(string? pszSound, nint hmod, uint fdwSound);

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW")]
    private static extern bool PlaySoundMemory(nint pszSound, nint hmod, uint fdwSound);

    [DllImport("user32.dll")]
    private static extern bool MessageBeep(uint uType);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("kernel32.dll")]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern bool EnableWindow(nint hWnd, bool bEnable);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern nint SetWindowsHookExW(int idHook, CbtHookProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(
        uint eventMin, uint eventMax, nint hmodWinEventProc, WinEventProc lpfnWinEventProc,
        uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(nint hWinEventHook);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int FindPackagesByPackageFamily(
        string packageFamilyName,
        uint packageFilters,
        ref uint count,
        nint packageFullNames,
        ref uint bufferLength,
        nint buffer,
        nint packageProperties);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackagePathByFullName(
        string packageFullName,
        ref uint pathLength,
        StringBuilder? path);

    private const string RunRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunRegValueName = "Traygent";

    public static string? GetInstalledPackagePath(string packageFamilyName)
    {
        nint namesPtr = 0;
        nint bufPtr = 0;
        try
        {
            uint count = 0;
            uint bufferLength = 0;
            // PACKAGE_FILTER_HEAD = 0x00000010
            var res = FindPackagesByPackageFamily(packageFamilyName, 0x10, ref count, 0, ref bufferLength, 0, 0);
            if (res != 122 /* ERROR_INSUFFICIENT_BUFFER */ || count == 0 || bufferLength == 0)
                return null;

            namesPtr = Marshal.AllocHGlobal((int)count * IntPtr.Size);
            bufPtr = Marshal.AllocHGlobal((int)bufferLength * sizeof(char));
            res = FindPackagesByPackageFamily(packageFamilyName, 0x10, ref count, namesPtr, ref bufferLength, bufPtr, 0);
            if (res != 0 || count == 0)
                return null;

            var firstNamePtr = Marshal.ReadIntPtr(namesPtr, 0);
            if (firstNamePtr == 0) return null;

            var fullName = Marshal.PtrToStringUni(firstNamePtr);
            if (string.IsNullOrEmpty(fullName)) return null;

            uint pathLen = 0;
            res = GetPackagePathByFullName(fullName, ref pathLen, null);
            if (res != 122 || pathLen == 0) return null;

            var sb = new StringBuilder((int)pathLen);
            res = GetPackagePathByFullName(fullName, ref pathLen, sb);
            return res == 0 ? sb.ToString() : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (namesPtr != 0) Marshal.FreeHGlobal(namesPtr);
            if (bufPtr != 0) Marshal.FreeHGlobal(bufPtr);
        }
    }

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegKey);
            return key?.GetValue(RunRegValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch
        {
            return false;
        }
    }

    public static void SetAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegKey, writable: true);
            if (key is null) return;
            if (enable)
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exe))
                {
                    key.SetValue(RunRegValueName, $"\"{exe}\"");
                }
            }
            else
            {
                key.DeleteValue(RunRegValueName, throwOnMissingValue: false);
            }
        }
        catch { }
    }

    public static bool IsSystemLightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("SystemUsesLightTheme") is int val)
            {
                return val != 0;
            }
        }
        catch { }
        return false;
    }

    public static bool IsSystemLightApps()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int val)
            {
                return val != 0;
            }
        }
        catch { }
        return true;
    }

    public static void SetWindowImmersiveDarkMode(nint hwnd, bool dark)
    {
        if (hwnd == 0) return;
        var val = dark ? 1 : 0;
        // DWMWA_USE_IMMERSIVE_DARK_MODE = 20 (Windows 10 20H1+ & Windows 11)
        _ = DwmSetWindowAttribute(hwnd, 20, ref val, sizeof(int));
    }

    public static void OpenFolderInExplorer(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{path}\"", UseShellExecute = true });
        }
        catch { }
    }

    /// <summary>
    /// Attaches or detaches a top-level window's direct GW_OWNER relationship to Shell_TrayWnd.
    /// Windows 11 Explorer checks direct GW_OWNER == Shell_TrayWnd to keep an auto-hide taskbar
    /// expanded while a taskbar-associated flyout or dialog owns foreground focus.
    /// </summary>
    public static bool SetTaskbarOwner(nint hwnd, bool attach)
    {
        if (hwnd == 0) return false;
        var owner = attach ? FindWindowW("Shell_TrayWnd", null) : 0;
        _ = SetWindowLongPtrW(hwnd, GWLP_HWNDPARENT, owner);
        var actualOw = GetWindow(hwnd, GW_OWNER);
        return attach ? (owner != 0 && actualOw == owner) : actualOw == 0;
    }

    public static void DismissStartMenu()
    {
        var shell = GetShellWindow();
        if (shell != 0)
        {
            _ = SetForegroundWindow(shell);
        }
    }

    public static bool IsOwnedByTaskbar(nint hwnd)
    {
        if (hwnd == 0) return false;
        var tray = FindWindowW("Shell_TrayWnd", null);
        return tray != 0 && GetWindow(hwnd, GW_OWNER) == tray;
    }

    public static bool IsForegroundOwnedByTaskbar()
    {
        var fg = GetForegroundWindow();
        if (fg == 0) return false;
        var tray = FindWindowW("Shell_TrayWnd", null);
        if (tray == 0) return false;
        return fg == tray || GetWindow(fg, GW_OWNER) == tray;
    }

    /// <summary>
    /// Returns true if hwnd belongs to a Windows 11 Start Menu / Search / Shell Experience overlay
    /// (excluding Shell_TrayWnd itself).
    /// </summary>
    public static bool IsStartOrSearchOverlayWindow(nint hwnd)
    {
        if (hwnd == 0) return false;
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0) return false;
        var fullPath = GetProcessExeFullPath(pid);
        if (string.IsNullOrEmpty(fullPath)) return false;
        var exe = Path.GetFileName(fullPath);
        return exe.Equals("StartMenuExperienceHost.exe", StringComparison.OrdinalIgnoreCase)
            || exe.Equals("SearchHost.exe", StringComparison.OrdinalIgnoreCase)
            || exe.Equals("ShellExperienceHost.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true if hwnd belongs to a Windows 11 Shell overlay that raises Shell_TrayWnd
    /// (Start Menu, Search, Quick Settings / Notification Center).
    /// </summary>
    public static bool IsShellOverlayWindow(nint hwnd)
    {
        if (hwnd == 0) return false;
        if (IsTaskbarWindow(hwnd)) return true;
        return IsStartOrSearchOverlayWindow(hwnd);
    }

    private static T RunWithTaskbarOwnedDialog<T>(nint ownerHwnd, Func<T> showDialog)
    {
        var trayHwnd = FindWindowW("Shell_TrayWnd", null);
        if (trayHwnd == 0) return showDialog();

        nint cbtHook = 0;
        nint fgHook = 0;

        void AttachDialogOwnerIfMatch(nint dlgHwnd)
        {
            if (dlgHwnd == 0 || dlgHwnd == ownerHwnd || dlgHwnd == trayHwnd) return;
            if ((GetWindowLongPtrW(dlgHwnd, GWL_STYLE) & WS_CHILD) != 0) return;

            var curOwner = GetWindow(dlgHwnd, GW_OWNER);
            if (curOwner == trayHwnd) return;

            var isOwnedByFlyout = curOwner == ownerHwnd;
            var isStdDialog = false;
            if (!isOwnedByFlyout)
            {
                var sb = new StringBuilder(32);
                if (GetClassNameW(dlgHwnd, sb, sb.Capacity) > 0)
                {
                    isStdDialog = sb.ToString() == "#32770";
                }
            }
            if (!isOwnedByFlyout && !isStdDialog) return;

            // Reparent the dialog's direct owner (GW_OWNER) to Shell_TrayWnd after comdlg32 has
            // disabled ownerHwnd (never disabling Shell_TrayWnd). Direct 1-level ownership keeps
            // Windows 11's auto-hide taskbar expanded for the full lifetime of the Explorer dialog.
            _ = SetWindowLongPtrW(dlgHwnd, GWLP_HWNDPARENT, trayHwnd);
            _ = SetWindowPos(dlgHwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        CbtHookProc cbtProc = (nCode, wParam, lParam) =>
        {
            if (nCode == HCBT_ACTIVATE)
            {
                AttachDialogOwnerIfMatch(wParam);
            }
            return CallNextHookEx(cbtHook, nCode, wParam, lParam);
        };

        WinEventProc fgProc = (_, _, hwnd, _, _, _, _) => AttachDialogOwnerIfMatch(hwnd);

        cbtHook = SetWindowsHookExW(WH_CBT, cbtProc, 0, GetCurrentThreadId());
        fgHook = SetWinEventHook(
            EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, fgProc,
            (uint)Environment.ProcessId, 0, WINEVENT_OUTOFCONTEXT);
        try
        {
            return showDialog();
        }
        finally
        {
            if (cbtHook != 0) _ = UnhookWindowsHookEx(cbtHook);
            if (fgHook != 0) _ = UnhookWinEvent(fgHook);
            GC.KeepAlive(cbtProc);
            GC.KeepAlive(fgProc);
            if (ownerHwnd != 0) _ = EnableWindow(ownerHwnd, true);
        }
    }

    /// <summary>
    /// Opens a native Win32 font file picker (.ttf / .otf) without requiring UWP FileOpenPicker activation hacks.
    /// </summary>
    public static string? PickFontFile(nint ownerHwnd)
    {
        const int maxChars = 1024;
        var buf = Marshal.AllocHGlobal(maxChars * sizeof(char));
        try
        {
            Marshal.WriteInt16(buf, 0);
            var ofn = new OPENFILENAMEW
            {
                lStructSize = Marshal.SizeOf<OPENFILENAMEW>(),
                hwndOwner = ownerHwnd,
                lpstrFilter = Loc.Win32Filter("dialog.font_filter"),
                nFilterIndex = 1,
                lpstrFile = buf,
                nMaxFile = maxChars,
                lpstrTitle = Loc.T("dialog.font_title"),
                Flags = 0x00080000 /* OFN_EXPLORER */ | 0x00001000 /* OFN_FILEMUSTEXIST */ | 0x00000800 /* OFN_PATHMUSTEXIST */ | 0x00000008 /* OFN_NOCHANGEDIR */
            };
            var ok = RunWithTaskbarOwnedDialog(ownerHwnd, () => GetOpenFileNameW(ref ofn));
            if (!ok) return null;
            var path = Marshal.PtrToStringUni(buf);
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    /// <summary>
    /// Opens a native Win32 file picker for importing an Traygent component package (.tgcomp / .zip).
    /// </summary>
    public static string? PickComponentPackageFile(nint ownerHwnd)
    {
        const int maxChars = 1024;
        var buf = Marshal.AllocHGlobal(maxChars * sizeof(char));
        try
        {
            Marshal.WriteInt16(buf, 0);
            var ofn = new OPENFILENAMEW
            {
                lStructSize = Marshal.SizeOf<OPENFILENAMEW>(),
                hwndOwner = ownerHwnd,
                lpstrFilter = Loc.Win32Filter("dialog.comp_filter"),
                nFilterIndex = 1,
                lpstrFile = buf,
                nMaxFile = maxChars,
                lpstrTitle = Loc.T("dialog.comp_title"),
                Flags = 0x00080000 /* OFN_EXPLORER */ | 0x00001000 /* OFN_FILEMUSTEXIST */ | 0x00000800 /* OFN_PATHMUSTEXIST */ | 0x00000008 /* OFN_NOCHANGEDIR */
            };
            var ok = RunWithTaskbarOwnedDialog(ownerHwnd, () => GetOpenFileNameW(ref ofn));
            if (!ok) return null;
            var path = Marshal.PtrToStringUni(buf);
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    /// <summary>
    /// Opens a native Win32 file picker for manually locating an Agent executable (.exe / .lnk / .cmd).
    /// </summary>
    public static string? PickAgentExecutableFile(nint ownerHwnd, string agentDisplayName)
    {
        const int maxChars = 1024;
        var buf = Marshal.AllocHGlobal(maxChars * sizeof(char));
        try
        {
            Marshal.WriteInt16(buf, 0);
            var ofn = new OPENFILENAMEW
            {
                lStructSize = Marshal.SizeOf<OPENFILENAMEW>(),
                hwndOwner = ownerHwnd,
                lpstrFilter = Loc.Win32Filter("dialog.agent_exe_filter"),
                nFilterIndex = 1,
                lpstrFile = buf,
                nMaxFile = maxChars,
                lpstrTitle = Loc.F("dialog.agent_exe_title", agentDisplayName),
                Flags = 0x00080000 /* OFN_EXPLORER */ | 0x00001000 /* OFN_FILEMUSTEXIST */ | 0x00000800 /* OFN_PATHMUSTEXIST */ | 0x00000008 /* OFN_NOCHANGEDIR */
            };
            var ok = RunWithTaskbarOwnedDialog(ownerHwnd, () => GetOpenFileNameW(ref ofn));
            if (!ok) return null;
            var path = Marshal.PtrToStringUni(buf);
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EYEDROPPER_POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out EYEDROPPER_POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDc);

    [DllImport("gdi32.dll")]
    private static extern uint GetPixel(nint hdc, int x, int y);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    /// <summary>
    /// Interactive screen pixel eyedropper: waits for the user to left-click anywhere on screen
    /// (or press Right-Click / Esc to cancel), then samples the exact RGB pixel under the cursor.
    /// Runs off the UI thread so it never deadlocks the message pump.
    /// </summary>
    public static (bool Picked, byte R, byte G, byte B) PickScreenPixelColor()
    {
        // Wait briefly for the button click that triggered eyedropper to release.
        for (var i = 0; i < 40 && (GetAsyncKeyState(0x01 /* VK_LBUTTON */) & 0x8000) != 0; i++)
        {
            Thread.Sleep(15);
        }

        var deadline = Environment.TickCount64 + 30_000;
        while (Environment.TickCount64 < deadline)
        {
            // Esc or Right-Click cancels cleanly.
            if ((GetAsyncKeyState(0x1B /* VK_ESCAPE */) & 0x8000) != 0
                || (GetAsyncKeyState(0x02 /* VK_RBUTTON */) & 0x8000) != 0)
            {
                return (false, 0, 0, 0);
            }

            if ((GetAsyncKeyState(0x01 /* VK_LBUTTON */) & 0x8000) != 0)
            {
                if (GetCursorPos(out var pt))
                {
                    var hdc = GetDC(0);
                    if (hdc != 0)
                    {
                        try
                        {
                            var colorRef = GetPixel(hdc, pt.X, pt.Y);
                            if (colorRef != 0xFFFFFFFF)
                            {
                                var r = (byte)(colorRef & 0xFF);
                                var g = (byte)((colorRef >> 8) & 0xFF);
                                var b = (byte)((colorRef >> 16) & 0xFF);
                                return (true, r, g, b);
                            }
                        }
                        finally
                        {
                            _ = ReleaseDC(0, hdc);
                        }
                    }
                }
                return (false, 0, 0, 0);
            }

            Thread.Sleep(15);
        }
        return (false, 0, 0, 0);
    }

    /// <summary>
    /// Opens a native Win32 file picker for selecting a background image (.png / .jpg / .webp).
    /// </summary>
    public static string? PickBackgroundImageFile(nint ownerHwnd)
    {
        const int maxChars = 1024;
        var buf = Marshal.AllocHGlobal(maxChars * sizeof(char));
        try
        {
            Marshal.WriteInt16(buf, 0);
            var ofn = new OPENFILENAMEW
            {
                lStructSize = Marshal.SizeOf<OPENFILENAMEW>(),
                hwndOwner = ownerHwnd,
                lpstrFilter = Loc.Win32Filter("dialog.bg_image_filter"),
                nFilterIndex = 1,
                lpstrFile = buf,
                nMaxFile = maxChars,
                lpstrTitle = Loc.T("dialog.bg_image_title"),
                Flags = 0x00080000 /* OFN_EXPLORER */ | 0x00001000 /* OFN_FILEMUSTEXIST */ | 0x00000800 /* OFN_PATHMUSTEXIST */ | 0x00000008 /* OFN_NOCHANGEDIR */
            };
            var ok = RunWithTaskbarOwnedDialog(ownerHwnd, () => GetOpenFileNameW(ref ofn));
            if (!ok) return null;
            var path = Marshal.PtrToStringUni(buf);
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        catch { return null; }
        finally { Marshal.FreeHGlobal(buf); }
    }

    /// <summary>
    /// Opens a native Win32 save-file dialog for exporting a theme-pack (.tgcomp).
    /// </summary>
    public static string? PickSaveThemePackFile(nint ownerHwnd, string defaultFileName)
    {
        const int maxChars = 1024;
        var buf = Marshal.AllocHGlobal(maxChars * sizeof(char));
        try
        {
            var initial = (defaultFileName ?? "my-theme-1.0.0.tgcomp").Trim();
            var chars = initial.ToCharArray();
            var len = Math.Min(chars.Length, maxChars - 1);
            Marshal.Copy(chars, 0, buf, len);
            Marshal.WriteInt16(buf, len * sizeof(char), 0);
            var ofn = new OPENFILENAMEW
            {
                lStructSize = Marshal.SizeOf<OPENFILENAMEW>(),
                hwndOwner = ownerHwnd,
                lpstrFilter = Loc.Win32Filter("dialog.theme_export_filter"),
                nFilterIndex = 1,
                lpstrFile = buf,
                nMaxFile = maxChars,
                lpstrTitle = Loc.T("dialog.theme_export_title"),
                lpstrDefExt = "tgcomp",
                Flags = 0x00080000 /* OFN_EXPLORER */ | 0x00000002 /* OFN_OVERWRITEPROMPT */ | 0x00000800 /* OFN_PATHMUSTEXIST */ | 0x00000008 /* OFN_NOCHANGEDIR */
            };
            var ok = RunWithTaskbarOwnedDialog(ownerHwnd, () => GetSaveFileNameW(ref ofn));
            if (!ok) return null;
            var path = Marshal.PtrToStringUni(buf);
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        catch { return null; }
        finally { Marshal.FreeHGlobal(buf); }
    }

    /// <summary>
    /// Opens a native Win32 save-file dialog for exporting history records (JSON / Markdown).
    /// </summary>
    public static (string? Path, int FilterIndex) PickSaveHistoryFile(nint ownerHwnd, string defaultFileName)
    {
        const int maxChars = 1024;
        var buf = Marshal.AllocHGlobal(maxChars * sizeof(char));
        try
        {
            var initial = defaultFileName.ToCharArray();
            var copyLen = Math.Min(initial.Length, maxChars - 1);
            Marshal.Copy(initial, 0, buf, copyLen);
            Marshal.WriteInt16(buf, copyLen * sizeof(char), 0);

            var ofn = new OPENFILENAMEW
            {
                lStructSize = Marshal.SizeOf<OPENFILENAMEW>(),
                hwndOwner = ownerHwnd,
                lpstrFilter = Loc.Win32Filter("dialog.save_history_filter"),
                nFilterIndex = 1,
                lpstrFile = buf,
                nMaxFile = maxChars,
                lpstrDefExt = "json",
                lpstrTitle = Loc.T("dialog.save_history_title"),
                Flags = 0x00080000 /* OFN_EXPLORER */ | 0x00000002 /* OFN_OVERWRITEPROMPT */ | 0x00000800 /* OFN_PATHMUSTEXIST */ | 0x00000008 /* OFN_NOCHANGEDIR */
            };
            var ok = RunWithTaskbarOwnedDialog(ownerHwnd, () => GetSaveFileNameW(ref ofn));
            if (!ok) return (null, 0);
            var path = Marshal.PtrToStringUni(buf);
            return string.IsNullOrWhiteSpace(path) ? (null, 0) : (path, ofn.nFilterIndex);
        }
        catch
        {
            return (null, 0);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    /// <summary>
    /// Reads the Font Family Name (Name ID 16 Preferred Family or Name ID 1 Font Family) directly from a TTF/OTF file.
    /// </summary>
    public static string? ReadFontFamilyNameFromFile(string fontPath)
    {
        try
        {
            using var fs = File.OpenRead(fontPath);
            using var br = new BinaryReader(fs);
            if (fs.Length < 12) return null;

            _ = ReadUInt32BE(br); // sfntVersion
            var numTables = ReadUInt16BE(br);
            fs.Seek(6, SeekOrigin.Current);

            uint nameTableOffset = 0;
            for (var i = 0; i < numTables; i++)
            {
                if (fs.Position + 16 > fs.Length) break;
                var tag = Encoding.ASCII.GetString(br.ReadBytes(4));
                _ = ReadUInt32BE(br); // checksum
                var offset = ReadUInt32BE(br);
                _ = ReadUInt32BE(br); // length
                if (tag == "name")
                {
                    nameTableOffset = offset;
                    break;
                }
            }
            if (nameTableOffset == 0 || nameTableOffset + 6 > fs.Length) return null;

            fs.Seek(nameTableOffset, SeekOrigin.Begin);
            _ = ReadUInt16BE(br); // format
            var count = ReadUInt16BE(br);
            var stringOffset = ReadUInt16BE(br);

            string? preferredName = null;
            string? familyName = null;
            for (var i = 0; i < count; i++)
            {
                var platformId = ReadUInt16BE(br);
                var encodingId = ReadUInt16BE(br);
                var languageId = ReadUInt16BE(br);
                var nameId = ReadUInt16BE(br);
                var length = ReadUInt16BE(br);
                var offset = ReadUInt16BE(br);

                if (nameId is not (1 or 16) || length == 0) continue;
                if (platformId != 3 && platformId != 0) continue; // Windows Unicode / Unicode BMP

                var pos = fs.Position;
                var strPos = nameTableOffset + stringOffset + offset;
                if (strPos + length <= fs.Length)
                {
                    fs.Seek(strPos, SeekOrigin.Begin);
                    var raw = br.ReadBytes(length);
                    var decoded = Encoding.BigEndianUnicode.GetString(raw).Trim('\0', ' ');
                    if (!string.IsNullOrWhiteSpace(decoded))
                    {
                        var isEnglishOrDefault = languageId is 0x0409 or 0;
                        if (nameId == 16 && (preferredName is null || isEnglishOrDefault))
                            preferredName = decoded;
                        else if (nameId == 1 && (familyName is null || isEnglishOrDefault))
                            familyName = decoded;
                    }
                }
                fs.Seek(pos, SeekOrigin.Begin);
            }

            return preferredName ?? familyName ?? Path.GetFileNameWithoutExtension(fontPath);
        }
        catch
        {
            return Path.GetFileNameWithoutExtension(fontPath);
        }
    }

    private static ushort ReadUInt16BE(BinaryReader br)
    {
        var b = br.ReadBytes(2);
        return b.Length < 2 ? (ushort)0 : (ushort)((b[0] << 8) | b[1]);
    }

    private static uint ReadUInt32BE(BinaryReader br)
    {
        var b = br.ReadBytes(4);
        return b.Length < 4 ? 0u : ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    public sealed record AgentBridgeStatus(
        string Key,
        string Name,
        string Version,
        string TrustTier,
        bool Configured,
        bool Running,
        string Detail,
        string? BadgeKey = null);

    internal static List<BridgeProbe.AgentDiagnosticReport> RunDiagnosticsFast(
        IReadOnlyDictionary<string, (DateTimeOffset Utc, string Kind)> lastActivities,
        string? filterAgentId = null)
    {
        var list = new List<BridgeProbe.AgentDiagnosticReport>();
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        foreach (var comp in ComponentRegistry.Agents)
        {
            if (!string.IsNullOrWhiteSpace(filterAgentId)
                && !string.Equals(comp.Id, filterAgentId, StringComparison.OrdinalIgnoreCase))
                continue;
            var running = IsComponentHostRunning(comp);
            DateTimeOffset? lastUtc = null;
            string? lastKind = null;
            if (lastActivities.TryGetValue(comp.Id, out var act))
            {
                lastUtc = act.Utc;
                lastKind = act.Kind;
            }
            list.Add(BridgeProbe.InspectAgent(
                comp.Id,
                comp.DisplayName,
                comp.Version,
                profile,
                codexHome,
                componentInstalled: true,
                componentEnabled: true,
                hostRunning: running,
                lastEventUtc: lastUtc,
                lastEventKind: lastKind,
                fallbackMarkersCheck: () => EvaluateInstalledMarkers(comp)));
        }
        return list;
    }

    public static List<AgentBridgeStatus> ProbeAgentBridgesFast()
    {
        var list = new List<AgentBridgeStatus>();
        foreach (var comp in ComponentRegistry.Agents)
        {
            var running = IsComponentHostRunning(comp);
            var state = BridgeProbe.Check(comp.Id, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetEnvironmentVariable("CODEX_HOME"));
            var configured = state is null ? EvaluateInstalledMarkers(comp) : state == "configured";
            string? badge = state switch
            {
                "review" => "badge.review",
                "disabled" => "badge.disabled",
                "unknown" or "unavailable" => "badge.unverified",
                "configured" when running => "badge.configured",
                _ => null
            };
            var detail = state switch
            {
                "review" => Loc.T("probe.review"),
                "disabled" => Loc.T(comp.Id == "codex" ? "probe.hooks_disabled" : "probe.dsh_disabled"),
                "unavailable" => Loc.T("probe.dsh_unavailable"),
                "unknown" => Loc.T("probe.unverified"),
                "configured" when running => Loc.T("probe.configured"),
                _ => FormatProbeDetail(comp, configured, running)
            };
            list.Add(new AgentBridgeStatus(comp.Id, comp.DisplayName, comp.Version, comp.TrustTier,
                configured, running, detail, badge));
        }
        return list;
    }

    private static bool EvaluateInstalledMarkers(InstalledAgentComponent comp)
    {
        var markers = comp.Manifest.Detect?.InstalledMarkers;
        if (markers is null || markers.Count == 0) return false;
        foreach (var m in markers)
        {
            var path = ComponentRegistry.ExpandEnvPath(m.File);
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
            if (string.IsNullOrWhiteSpace(m.Contains) || SafeContains(path, m.Contains))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsComponentHostRunning(InstalledAgentComponent comp)
    {
        var wm = comp.Manifest.WindowMatch;
        if (wm is null) return false;

        var directNames = wm.IdentifyProcessNames is { Count: > 0 }
            ? wm.IdentifyProcessNames
            : wm.ProcessNames?.Where(p => !p.Equals("WindowsTerminal.exe", StringComparison.OrdinalIgnoreCase)).ToList();

        if (directNames is not null)
        {
            foreach (var procExe in directNames)
            {
                var procName = Path.GetFileNameWithoutExtension(procExe);
                if (!string.IsNullOrWhiteSpace(procName) && IsAnyProcessRunning(procName))
                {
                    return true;
                }
            }
        }

        if (wm.IdentifyPathRules is { Count: > 0 })
        {
            foreach (var rule in wm.IdentifyPathRules)
            {
                var procName = Path.GetFileNameWithoutExtension(rule.ProcessName);
                if (!string.IsNullOrWhiteSpace(procName) && IsProcessWithPathKeywordRunning(procName, rule.PathContains))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static string FormatProbeDetail(InstalledAgentComponent comp, bool configured, bool running)
    {
        var texts = comp.Manifest.Detect?.StatusTexts;
        var map = !configured ? texts?.Missing : (running ? texts?.Running : texts?.Stopped);
        var custom = PickComponentLocalizedText(map);
        if (!string.IsNullOrWhiteSpace(custom))
        {
            return custom;
        }
        return !configured
            ? Loc.F("probe.missing_generic", comp.DisplayName)
            : (running ? Loc.T("probe.running_generic") : Loc.T("probe.stopped_generic"));
    }

    /// <summary>
    /// Resolves a component-provided localized string for the current active UI locale
    /// (exact match or language-prefix match). Returns null when the component does not
    /// provide a translation for the active locale so Traygent falls back to its own
    /// translated generic keys rather than showing English text inside a non-English UI.
    /// </summary>
    private static string? PickComponentLocalizedText(Dictionary<string, string>? map)
    {
        if (map is null || map.Count == 0) return null;
        var active = Loc.ActiveLocale;
        if (map.TryGetValue(active, out var exact) && !string.IsNullOrWhiteSpace(exact))
        {
            return exact;
        }
        var dash = active.IndexOf('-');
        var prefix = dash > 0 ? active[..dash] : active;
        foreach (var kv in map)
        {
            if (string.IsNullOrWhiteSpace(kv.Value)) continue;
            if (kv.Key.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || kv.Key.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase))
            {
                return kv.Value;
            }
        }
        return null;
    }

    private static bool IsAnyProcessRunning(string processName)
    {
        try
        {
            var procs = Process.GetProcessesByName(processName);
            var any = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            return any;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsProcessWithPathKeywordRunning(string processName, string pathKeyword)
    {
        try
        {
            var procs = Process.GetProcessesByName(processName);
            try
            {
                foreach (var p in procs)
                {
                    var path = GetProcessExeFullPath((uint)p.Id);
                    if (!string.IsNullOrEmpty(path) && path.Contains(pathKeyword, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                return false;
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool SafeContains(string path, string marker)
    {
        try { return File.ReadAllText(path).Contains(marker, StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    public static bool IsOwnProcessWindow(nint hwnd)
    {
        if (hwnd == 0) return false;
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        return pid != 0 && pid == (uint)Environment.ProcessId;
    }

    public static TaskbarPlacement QueryTaskbarPlacement()
    {
        var abd = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>() };
        var state = (uint)SHAppBarMessage(ABM_GETSTATE, ref abd);
        var autoHide = (state & ABS_AUTOHIDE) != 0;

        _ = SHQueryUserNotificationState(out var qns);
        // 2=QUNS_BUSY, 3=QUNS_RUNNING_D3D_FULL_SCREEN, 4=QUNS_PRESENTATION_MODE
        // Never treat as fullscreen-busy while the user has explicitly summoned Start/Search/Taskbar.
        var fg = GetForegroundWindow();
        var shellOverlayActive = fg == 0 || IsShellOverlayWindow(fg) || IsOwnProcessWindow(fg);
        var fullscreenBusy = (qns is 2 or 3 or 4) && !shellOverlayActive;

        var tray = FindWindowW("Shell_TrayWnd", null);
        if (tray == 0 || !GetWindowRect(tray, out var rc))
        {
            return new TaskbarPlacement(false, 0, 0, 0, autoHide, false, fullscreenBusy, 0, 0, 0, 0, 96, 1080, 0, 1920);
        }

        var trayTid = GetWindowThreadProcessId(tray, out var trayPid);
        var dpi = GetDpiForWindow(tray);
        if (dpi == 0) dpi = 96;

        var monBottom = rc.Bottom;
        var monLeft = rc.Left;
        var monRight = rc.Right;
        var hMon = MonitorFromWindow(tray, 2 /* MONITOR_DEFAULTTONEAREST */);
        if (hMon != 0)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(hMon, ref mi))
            {
                monBottom = mi.rcMonitor.Bottom;
                monLeft = mi.rcMonitor.Left;
                monRight = mi.rcMonitor.Right;
            }
        }

        // Retracted auto-hide taskbar leaves a ~2-3 DIP strip (3-5px at 150% DPI); treat > 4 DIP as gliding out.
        var visibleOnScreen = !autoHide || (monBottom - rc.Top) > (int)Math.Ceiling(4 * (dpi / 96.0));

        return new TaskbarPlacement(
            true,
            tray,
            trayPid,
            trayTid,
            autoHide,
            visibleOnScreen,
            fullscreenBusy,
            rc.Left,
            rc.Top,
            rc.Right,
            rc.Bottom,
            dpi,
            monBottom,
            monLeft,
            monRight);
    }

    public static bool TryGetWindowRectFast(nint hwnd, out RECT rect)
    {
        if (hwnd == 0)
        {
            rect = default;
            return false;
        }
        return GetWindowRect(hwnd, out rect);
    }

    public static bool TrySetForeground(nint hwnd)
        => hwnd != 0 && SetForegroundWindow(hwnd);

    /// <summary>
    /// Reliably promotes and activates a user-clicked flyout even when Start Menu (Win key) or
    /// an exclusive fullscreen app holds Windows' foreground lock.
    /// </summary>
    public static bool TryForceForeground(nint hwnd)
    {
        if (hwnd == 0) return false;
        const uint SWP_SHOWWINDOW = 0x0040;
        _ = SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
        if (SetForegroundWindow(hwnd) && GetForegroundWindow() == hwnd)
        {
            return true;
        }

        var curTid = GetCurrentThreadId();
        var fg = GetForegroundWindow();
        if (fg == 0)
        {
            var gti = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
            if (GetGUIThreadInfo(0, ref gti))
            {
                fg = gti.hwndActive != 0 ? gti.hwndActive : gti.hwndFocus;
            }
        }
        var fgTid = fg != 0 ? GetWindowThreadProcessId(fg, out _) : 0;
        var tray = FindWindowW("Shell_TrayWnd", null);
        var trayTid = tray != 0 ? GetWindowThreadProcessId(tray, out _) : 0;

        bool TryAttachAndActivate(uint targetTid)
        {
            if (targetTid == 0 || targetTid == curTid) return false;
            var attached = AttachThreadInput(curTid, targetTid, true);
            try
            {
                _ = AllowSetForegroundWindow(0xFFFFFFFFu /* ASFW_ANY */);
                _ = SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                _ = BringWindowToTop(hwnd);
                _ = SetForegroundWindow(hwnd);
                _ = SetFocus(hwnd);
                return GetForegroundWindow() == hwnd;
            }
            finally
            {
                if (attached) _ = AttachThreadInput(curTid, targetTid, false);
            }
        }

        if (TryAttachAndActivate(fgTid)) return true;
        if (trayTid != fgTid && TryAttachAndActivate(trayTid)) return true;
        return SetForegroundWindow(hwnd);
    }

    [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUiaCondition { }

    [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUiaElementArray
    {
        [PreserveSig] int get_Length(out int length);
        [PreserveSig] int GetElement(int index, out IUiaElement element);
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUiaElement
    {
        void _0(); void _1();
        [PreserveSig] int FindFirst(int scope, IUiaCondition cond, out IUiaElement found);
        [PreserveSig] int FindAll(int scope, IUiaCondition cond, out IUiaElementArray found);
        void _4(); void _5(); void _6(); void _7(); void _8(); void _9(); void _10(); void _11(); void _12(); void _13(); void _14(); void _15(); void _16(); void _17(); void _18(); void _19();
        [PreserveSig] int get_CurrentName([MarshalAs(UnmanagedType.BStr)] out string retVal);
        void _21(); void _22(); void _23(); void _24(); void _25();
        [PreserveSig] int get_CurrentAutomationId([MarshalAs(UnmanagedType.BStr)] out string retVal);
        [PreserveSig] int get_CurrentClassName([MarshalAs(UnmanagedType.BStr)] out string retVal);
        void _28(); void _29(); void _30(); void _31(); void _32(); void _33(); void _34(); void _35(); void _36(); void _37(); void _38(); void _39();
        [PreserveSig] int get_CurrentBoundingRectangle(out RECT retVal);
    }

    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationRaw
    {
        void _0(); void _1(); void _2();
        [PreserveSig] int ElementFromHandle(nint hwnd, out IUiaElement element);
        void _4(); void _5(); void _6(); void _7(); void _8(); void _9(); void _10(); void _11(); void _12(); void _13(); void _14(); void _15(); void _16(); void _17();
        [PreserveSig] int CreateTrueCondition(out IUiaCondition cond);
    }

    public static (bool IsCenterAligned, bool WidgetsEnabled) QueryTaskbarRegistryLayout()
    {
        var center = true;
        var widgets = true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            if (key?.GetValue("TaskbarAl") is int al) center = al != 0;
            if (key?.GetValue("TaskbarDa") is int da) widgets = da != 0;
        }
        catch { }
        return (center, widgets);
    }

    /// <summary>
    /// Fast, stable Win32 + registry taskbar zone bounds (WidgetsRight, IconsLeft..IconsRight, TrayNotifyLeft).
    /// </summary>
    public static TaskbarZoneMetrics QueryTaskbarZonesFallback(nint trayHwnd, int trayLeft, int trayRight, double scale)
    {
        var (isCenter, widgetsOn) = QueryTaskbarRegistryLayout();
        var widgetsRight = (isCenter && widgetsOn)
            ? trayLeft + (int)Math.Round(184 * scale)
            : trayLeft;

        var iconsLeft = int.MaxValue;
        var iconsRight = int.MinValue;

        var startHwnd = FindWindowExW(trayHwnd, 0, "Start", null);
        if (startHwnd != 0 && GetWindowRect(startHwnd, out var startRc) && startRc.Right > startRc.Left)
        {
            iconsLeft = Math.Min(iconsLeft, startRc.Left);
            iconsRight = Math.Max(iconsRight, startRc.Right);
        }

        var rebarHwnd = FindWindowExW(trayHwnd, 0, "ReBarWindow32", null);
        if (rebarHwnd != 0 && GetWindowRect(rebarHwnd, out var rebarRc) && rebarRc.Right > rebarRc.Left)
        {
            iconsLeft = Math.Min(iconsLeft, rebarRc.Left);
            iconsRight = Math.Max(iconsRight, rebarRc.Right);
        }

        var notifyLeft = trayRight;
        var notifyHwnd = FindWindowExW(trayHwnd, 0, "TrayNotifyWnd", null);
        if (notifyHwnd != 0 && GetWindowRect(notifyHwnd, out var notifyRc) && notifyRc.Left > trayLeft && notifyRc.Left < trayRight)
        {
            notifyLeft = notifyRc.Left;
        }

        if (iconsLeft == int.MaxValue || iconsRight == int.MinValue)
        {
            iconsLeft = isCenter ? trayLeft + (trayRight - trayLeft) / 3 : trayLeft;
            iconsRight = isCenter ? trayLeft + (trayRight - trayLeft) * 2 / 3 : trayLeft + (int)Math.Round(360 * scale);
        }

        return new TaskbarZoneMetrics(isCenter, widgetsOn, widgetsRight, iconsLeft, iconsRight, notifyLeft, FromUia: false);
    }

    /// <summary>
    /// Strict-allowlist UIA3 scan (runs on a background thread) that measures ONLY real leaf taskbar controls
    /// (WidgetsButton, StartButton, SearchButton, TaskViewButton, Appid:*, OverflowButton) so intermediate
    /// layout containers or animations can never corrupt placement or cause jumping.
    /// Returns null if the XAML Island tree is currently collapsed (retracted auto-hide taskbar).
    /// </summary>
    public static TaskbarZoneMetrics? QueryTaskbarZonesViaUia3(nint trayHwnd, int trayLeft, int trayRight, double scale)
    {
        if (trayHwnd == 0 || trayRight <= trayLeft) return null;
        var (isCenter, widgetsOn) = QueryTaskbarRegistryLayout();
        var notifyLeft = trayRight;
        var notifyHwnd = FindWindowExW(trayHwnd, 0, "TrayNotifyWnd", null);
        if (notifyHwnd != 0 && GetWindowRect(notifyHwnd, out var notifyRc) && notifyRc.Left > trayLeft && notifyRc.Left < trayRight)
        {
            notifyLeft = notifyRc.Left;
        }

        try
        {
            var uiaType = Type.GetTypeFromCLSID(new Guid("ff48dba4-60ef-4201-aa87-54103eef594e"));
            if (uiaType is null) return null;
            var uiaObj = Activator.CreateInstance(uiaType);
            if (uiaObj is not IUIAutomationRaw uia) return null;
            try
            {
                if (uia.ElementFromHandle(trayHwnd, out var root) != 0 || root is null) return null;
                if (uia.CreateTrueCondition(out var cond) != 0 || cond is null) return null;
                if (root.FindAll(4 /* TreeScope_Descendants */, cond, out var arr) != 0 || arr is null) return null;
                if (arr.get_Length(out var len) != 0 || len < 4) return null;

                var widgetsRight = trayLeft;
                var foundWidgetsEl = false;
                var iconsLeft = int.MaxValue;
                var iconsRight = int.MinValue;
                var foundAnyIcon = false;
                var trayMid = trayLeft + (trayRight - trayLeft) / 2;

                for (var i = 0; i < len; i++)
                {
                    if (arr.GetElement(i, out var el) != 0 || el is null) continue;
                    try
                    {
                        if (el.get_CurrentBoundingRectangle(out var r) != 0) continue;
                        var w = r.Right - r.Left;
                        var h = r.Bottom - r.Top;
                        if (w < 12 || h < 12 || r.Right <= trayLeft || r.Left >= trayRight) continue;

                        el.get_CurrentAutomationId(out var aid);
                        el.get_CurrentClassName(out var cls);
                        aid ??= string.Empty;
                        cls ??= string.Empty;

                        var isWidget = aid.Contains("Widgets", StringComparison.OrdinalIgnoreCase)
                            || cls.Contains("Widgets", StringComparison.OrdinalIgnoreCase)
                            || cls.Contains("AugmentedEntryPoint", StringComparison.OrdinalIgnoreCase);

                        if (isWidget)
                        {
                            if (isCenter && r.Left < trayMid)
                            {
                                widgetsRight = Math.Max(widgetsRight, Math.Min(trayRight, r.Right));
                                foundWidgetsEl = true;
                            }
                            else
                            {
                                iconsLeft = Math.Min(iconsLeft, Math.Max(trayLeft, r.Left));
                                iconsRight = Math.Max(iconsRight, Math.Min(trayRight, r.Right));
                                foundAnyIcon = true;
                            }
                            continue;
                        }

                        var isMainTaskbarButton =
                            aid.Equals("StartButton", StringComparison.OrdinalIgnoreCase)
                            || aid.Equals("SearchButton", StringComparison.OrdinalIgnoreCase)
                            || aid.Equals("TaskViewButton", StringComparison.OrdinalIgnoreCase)
                            || aid.Equals("ChatButton", StringComparison.OrdinalIgnoreCase)
                            || aid.Equals("CopilotButton", StringComparison.OrdinalIgnoreCase)
                            || aid.Equals("OverflowButton", StringComparison.OrdinalIgnoreCase)
                            || aid.StartsWith("Appid:", StringComparison.OrdinalIgnoreCase)
                            || cls.Contains("TaskListButton", StringComparison.OrdinalIgnoreCase)
                            || cls.Contains("ExperienceToggleButton", StringComparison.OrdinalIgnoreCase);

                        if (isMainTaskbarButton)
                        {
                            iconsLeft = Math.Min(iconsLeft, Math.Max(trayLeft, r.Left));
                            iconsRight = Math.Max(iconsRight, Math.Min(trayRight, r.Right));
                            foundAnyIcon = true;
                            continue;
                        }

                        if (cls.StartsWith("SystemTray.", StringComparison.OrdinalIgnoreCase) && r.Left > trayMid)
                        {
                            notifyLeft = Math.Min(notifyLeft, r.Left);
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(el);
                    }
                }

                Marshal.ReleaseComObject(arr);
                Marshal.ReleaseComObject(cond);
                Marshal.ReleaseComObject(root);

                if (!foundAnyIcon) return null;

                if (isCenter && widgetsOn && !foundWidgetsEl)
                {
                    widgetsRight = trayLeft + (int)Math.Round(184 * scale);
                }

                return new TaskbarZoneMetrics(isCenter, widgetsOn, widgetsRight, iconsLeft, iconsRight, notifyLeft, FromUia: true);
            }
            finally
            {
                Marshal.ReleaseComObject(uiaObj);
            }
        }
        catch
        {
            return null;
        }
    }

    public static nint GetCurrentForegroundWindow()
        => GetForegroundWindow();

    /// <summary>
    /// Keeps the Windows 11 auto-hide taskbar expanded while Traygent's non-activating flyout is open.
    /// Explorer keeps Shell_TrayWnd open whenever Shell_TrayWnd owns foreground focus, without altering rcWork.
    /// </summary>
    public static bool HoldTaskbarOpen()
    {
        var tray = FindWindowW("Shell_TrayWnd", null);
        return tray != 0 && SetForegroundWindow(tray);
    }

    public static bool IsTaskbarWindow(nint hwnd)
    {
        if (hwnd == 0) return false;
        var tray = FindWindowW("Shell_TrayWnd", null);
        if (tray == 0) return false;
        if (hwnd == tray) return true;
        _ = GetWindowThreadProcessId(tray, out var trayPid);
        _ = GetWindowThreadProcessId(hwnd, out var hwndPid);
        return trayPid != 0 && trayPid == hwndPid;
    }

    public static bool IsBottomOfVirtualScreen(int monitorBottom)
    {
        var vy = GetSystemMetrics(77 /* SM_YVIRTUALSCREEN */);
        var vh = GetSystemMetrics(79 /* SM_CYVIRTUALSCREEN */);
        return vh <= 0 || monitorBottom >= (vy + vh - 4);
    }

    private static nint _pendingChimePtr;
    private static nint _doneChimePtr;
    private static nint _errorChimePtr;
    private static int _soundVolumePercent = 80;
    private static readonly object _soundInitLock = new();

    public static void SetSoundVolume(int percent)
    {
        var clamped = Math.Clamp(percent, 0, 100);
        lock (_soundInitLock)
        {
            if (_soundVolumePercent == clamped) return;
            _soundVolumePercent = clamped;
            // Stop any active async playback before replacing pinned WAV memory buffers.
            _ = PlaySoundW(null, 0, 0);
            if (_pendingChimePtr != 0)
            {
                Marshal.FreeHGlobal(_pendingChimePtr);
                _pendingChimePtr = 0;
            }
            if (_doneChimePtr != 0)
            {
                Marshal.FreeHGlobal(_doneChimePtr);
                _doneChimePtr = 0;
            }
            if (_errorChimePtr != 0)
            {
                Marshal.FreeHGlobal(_errorChimePtr);
                _errorChimePtr = 0;
            }
        }
    }

    /// <summary>
    /// Plays an Antigravity-style soft two-tone chime asynchronously (or custom .wav override if present
    /// under <DataRoot>\sounds\pending.wav / done.wav / error.wav).
    /// </summary>
    public static void PlayNotificationSound(bool isError = false, bool isDone = false)
    {
        if (_soundVolumePercent <= 0) return;

        const uint SND_ASYNC = 0x0001;
        const uint SND_NODEFAULT = 0x0002;
        const uint SND_MEMORY = 0x0004;
        const uint SND_FILENAME = 0x00020000;
        const uint SND_ALIAS = 0x00010000;
        try
        {
            var customFile = isError ? "error.wav" : (isDone ? "done.wav" : "pending.wav");
            var customPath = Path.Combine(ComponentRegistry.ResolveDataRoot(), "sounds", customFile);
            if (File.Exists(customPath) && PlaySoundW(customPath, 0, SND_FILENAME | SND_ASYNC | SND_NODEFAULT))
            {
                return;
            }

            EnsureChimeBuffers();
            var ptr = isError ? _errorChimePtr : (isDone ? _doneChimePtr : _pendingChimePtr);
            if (ptr != 0 && PlaySoundMemory(ptr, 0, SND_MEMORY | SND_ASYNC | SND_NODEFAULT))
            {
                return;
            }

            var alias = isError ? "SystemExclamation" : "SystemNotification";
            if (!PlaySoundW(alias, 0, SND_ALIAS | SND_ASYNC | SND_NODEFAULT))
            {
                _ = MessageBeep(isError ? 0x00000030u : 0x00000040u);
            }
        }
        catch { }
    }

    private static void EnsureChimeBuffers()
    {
        if (_pendingChimePtr != 0 && _doneChimePtr != 0 && _errorChimePtr != 0) return;
        lock (_soundInitLock)
        {
            var gain = 0.88 * (_soundVolumePercent / 100.0);
            if (_pendingChimePtr == 0)
            {
                // Soft rising glassy chime (E5 -> A5) modeled after Antigravity's subtle action prompt tone.
                var wav = SynthesizeTwoToneWav(659.25, 880.0, 0.115, 0.42, gain);
                _pendingChimePtr = PinWavUnmanaged(wav);
            }
            if (_doneChimePtr == 0)
            {
                // Warm calm completion chime (C5 -> G5), slightly softer than action-required chime.
                var wav = SynthesizeTwoToneWav(523.25, 783.99, 0.105, 0.36, gain * 0.82);
                _doneChimePtr = PinWavUnmanaged(wav);
            }
            if (_errorChimePtr == 0)
            {
                // Gentle descending two-tone (G5 -> D5) for error/interrupted alerts.
                var wav = SynthesizeTwoToneWav(783.99, 587.33, 0.125, 0.40, gain);
                _errorChimePtr = PinWavUnmanaged(wav);
            }
        }
    }

    private static nint PinWavUnmanaged(byte[] wav)
    {
        var ptr = Marshal.AllocHGlobal(wav.Length);
        Marshal.Copy(wav, 0, ptr, wav.Length);
        return ptr;
    }

    private static byte[] SynthesizeTwoToneWav(double freq1, double freq2, double note2StartSec, double totalSec, double gain)
    {
        const int sampleRate = 44100;
        var totalSamples = (int)(sampleRate * totalSec);
        var dataBytes = totalSamples * 2;
        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms);

        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // Mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);

        for (var i = 0; i < totalSamples; i++)
        {
            var t = i / (double)sampleRate;
            var sample = 0.0;

            // Note 1: smooth 6ms attack + bell-like decay with subtle 2nd harmonic
            if (t >= 0.0)
            {
                var attack = Math.Min(1.0, t / 0.006);
                var decay = Math.Exp(-t * 11.5);
                var wave = Math.Sin(2.0 * Math.PI * freq1 * t)
                         + 0.16 * Math.Sin(2.0 * Math.PI * (freq1 * 2.0) * t);
                sample += wave * attack * decay;
            }

            // Note 2: gentle overlapping second chime
            var t2 = t - note2StartSec;
            if (t2 >= 0.0)
            {
                var attack2 = Math.Min(1.0, t2 / 0.006);
                var decay2 = Math.Exp(-t2 * 9.5);
                var wave2 = Math.Sin(2.0 * Math.PI * freq2 * t2)
                          + 0.14 * Math.Sin(2.0 * Math.PI * (freq2 * 2.0) * t2);
                sample += wave2 * attack2 * decay2;
            }

            var scaled = Math.Clamp(sample * gain, -0.95, 0.95);
            bw.Write((short)(scaled * short.MaxValue));
        }
        return ms.ToArray();
    }

    private static readonly object _flashLock = new();
    private static readonly Dictionary<string, nint> _flashedByAgent = new(StringComparer.OrdinalIgnoreCase);

    public static void FlashWindowNative(nint hwnd, uint count = 4)
    {
        if (hwnd == 0) return;
        var fw = new FLASHWINFO
        {
            cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
            hwnd = hwnd,
            dwFlags = FLASHW_ALL | FLASHW_TIMERNOFG,
            uCount = count,
            dwTimeout = 0
        };
        _ = FlashWindowEx(ref fw);
    }

    /// <summary>
    /// Uses native Windows FlashWindowEx (FLASHW_TRAY) on the target Agent's taskbar window so Windows 11
    /// Explorer slides out the auto-hide taskbar smoothly without stealing keyboard focus.
    /// </summary>
    public static bool FlashAgentTaskbarWindow(string agentKey, uint count = 4)
    {
        var best = FindBestAgentWindow(agentKey, projectLabel: null);
        if (best is null) return false;

        var fg = GetForegroundWindow();
        var flags = best.Value.Hwnd == fg ? FLASHW_TRAY : (FLASHW_TRAY | FLASHW_TIMERNOFG);
        var fw = new FLASHWINFO
        {
            cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
            hwnd = best.Value.Hwnd,
            dwFlags = flags,
            uCount = count,
            dwTimeout = 0
        };
        _ = FlashWindowEx(ref fw);
        lock (_flashLock)
        {
            _flashedByAgent[agentKey] = best.Value.Hwnd;
        }
        return true;
    }

    /// <summary>
    /// Clears active taskbar flash for a single Agent (e.g., when user switches directly to that Agent window).
    /// </summary>
    public static void StopFlashingAgentWindow(string agentKey)
    {
        nint hwnd;
        lock (_flashLock)
        {
            if (!_flashedByAgent.Remove(agentKey, out hwnd)) return;
        }
        StopFlashHwnd(hwnd);
    }

    /// <summary>
    /// Clears all active taskbar flashes we triggered so Explorer releases auto-hide taskbar hold cleanly.
    /// </summary>
    public static void StopFlashingAgentWindows()
    {
        nint[] snapshot;
        lock (_flashLock)
        {
            if (_flashedByAgent.Count == 0) return;
            snapshot = _flashedByAgent.Values.Distinct().ToArray();
            _flashedByAgent.Clear();
        }
        foreach (var hwnd in snapshot)
        {
            StopFlashHwnd(hwnd);
        }
    }

    private static void StopFlashHwnd(nint hwnd)
    {
        if (hwnd == 0) return;
        var fw = new FLASHWINFO
        {
            cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
            hwnd = hwnd,
            dwFlags = FLASHW_STOP,
            uCount = 0,
            dwTimeout = 0
        };
        _ = FlashWindowEx(ref fw);
    }

    /// <summary>
    /// Identifies which supported Agent owns a given foreground HWND (used to auto-clear notifications
    /// when the user navigates directly back into an Agent window without clicking Traygent).
    /// </summary>
    public static string? IdentifyAgentFromWindow(nint hwnd)
    {
        if (hwnd == 0) return null;
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0) return null;
        var fullPath = GetProcessExeFullPath(pid);
        if (string.IsNullOrEmpty(fullPath)) return null;
        var exe = Path.GetFileName(fullPath);

        foreach (var comp in ComponentRegistry.Agents)
        {
            var wm = comp.Manifest.WindowMatch;
            if (wm is null) continue;

            if (wm.IdentifyPathRules is { Count: > 0 })
            {
                foreach (var rule in wm.IdentifyPathRules)
                {
                    if (exe.Equals(rule.ProcessName, StringComparison.OrdinalIgnoreCase) &&
                        fullPath.Contains(rule.PathContains, StringComparison.OrdinalIgnoreCase))
                    {
                        return comp.Id;
                    }
                }
            }

            var directNames = wm.IdentifyProcessNames is { Count: > 0 }
                ? wm.IdentifyProcessNames
                : wm.ProcessNames?.Where(p => !p.Equals("WindowsTerminal.exe", StringComparison.OrdinalIgnoreCase)).ToList();

            if (directNames is not null &&
                directNames.Any(p => exe.Equals(p, StringComparison.OrdinalIgnoreCase)))
            {
                return comp.Id;
            }
        }
        return null;
    }

    private static (nint Hwnd, string Title, int Score)? FindBestAgentWindow(string agentKey, string? projectLabel)
    {
        var comp = ComponentRegistry.GetAgent(agentKey);
        var wm = comp?.Manifest.WindowMatch;
        var targetProcesses = wm?.ProcessNames is { Count: > 0 }
            ? wm.ProcessNames.Select(p => p.ToLowerInvariant()).ToArray()
            : Array.Empty<string>();
        if (targetProcesses.Length == 0) return null;

        var bonusKeywords = wm?.PathBonusKeywords ?? [];
        var candidates = new List<(nint Hwnd, string Title, int Score)>();
        EnumWindows((hwnd, lParam) =>
        {
            if (!IsWindowVisible(hwnd)) return true;

            _ = GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0) return true;

            var fullPath = GetProcessExeFullPath(pid);
            if (string.IsNullOrEmpty(fullPath)) return true;

            var lowerExe = Path.GetFileName(fullPath).ToLowerInvariant();
            var matchedProcIdx = Array.IndexOf(targetProcesses, lowerExe);
            if (matchedProcIdx < 0) return true;

            var sb = new StringBuilder(512);
            _ = GetWindowTextW(hwnd, sb, sb.Capacity);
            var title = sb.ToString().Trim();
            if (string.IsNullOrEmpty(title)) return true;

            var score = matchedProcIdx == 0 ? 100 : (matchedProcIdx == 1 ? 80 : 40);
            if (bonusKeywords.Any(kw => !string.IsNullOrWhiteSpace(kw) && fullPath.Contains(kw, StringComparison.OrdinalIgnoreCase)))
            {
                score += 40;
            }
            if (!string.IsNullOrWhiteSpace(projectLabel) &&
                title.Contains(projectLabel, StringComparison.OrdinalIgnoreCase))
            {
                score += 50;
            }
            candidates.Add((hwnd, title, score));
            return true;
        }, 0);

        return candidates.Count == 0 ? null : candidates.OrderByDescending(c => c.Score).First();
    }

    /// <summary>
    /// Focus the target Agent session/window using declarative component WindowMatch rules
    /// (deep-link template, wake URI fallback, and process/title HWND matching).
    /// </summary>
    public static (bool Focused, string Message) FocusAgentWindow(
        string agentKey, string? projectLabel, string? sessionId = null)
    {
        var comp = ComponentRegistry.GetAgent(agentKey);
        var displayName = comp?.DisplayName ?? ComponentRegistry.GetAgentDisplayName(agentKey);
        var wm = comp?.Manifest.WindowMatch;

        if (!string.IsNullOrWhiteSpace(wm?.DeepLinkTemplate) && IsRealSessionId(sessionId))
        {
            var uri = wm.DeepLinkTemplate.Replace("{session_id}", Uri.EscapeDataString(sessionId!));
            if (TryLaunchDeepLink(uri, wm.AppxFamilyPrefix, wm.AppxRelativeExe))
            {
                return (true, Loc.F("focus.deeplink_generic", displayName, ShortId(sessionId!)));
            }
        }

        var found = FindBestAgentWindow(agentKey, projectLabel);
        if (found is null)
        {
            // For MSIX/AppX packaged hosts (e.g., Codex), prefer declared wake_uri directly.
            if (!string.IsNullOrWhiteSpace(wm?.AppxFamilyPrefix) && !string.IsNullOrWhiteSpace(wm?.WakeUri) && TryLaunchUri(wm.WakeUri))
            {
                return (true, IsRealSessionId(sessionId)
                    ? Loc.F("focus.woke_sid_generic", displayName, ShortId(sessionId!))
                    : Loc.F("focus.woke_generic", displayName));
            }

            // If the host is closed to background/system tray (process still running with no visible HWND),
            // relaunching its running executable triggers single-instance restore without exposing hidden helper windows.
            if (TryWakeRunningAgentProcess(wm?.ProcessNames))
            {
                return (true, IsRealSessionId(sessionId)
                    ? Loc.F("focus.woke_sid_generic", displayName, ShortId(sessionId!))
                    : Loc.F("focus.woke_generic", displayName));
            }

            if (!string.IsNullOrWhiteSpace(wm?.WakeUri) && TryLaunchUri(wm.WakeUri))
            {
                return (true, IsRealSessionId(sessionId)
                    ? Loc.F("focus.woke_sid_generic", displayName, ShortId(sessionId!))
                    : Loc.F("focus.woke_generic", displayName));
            }
            return (false, Loc.F("focus.not_found", displayName));
        }

        var best = found.Value;
        if (IsIconic(best.Hwnd))
        {
            _ = ShowWindow(best.Hwnd, SW_RESTORE);
        }

        _ = SetForegroundWindow(best.Hwnd);
        if (GetForegroundWindow() == best.Hwnd)
        {
            if (IsRealSessionId(sessionId) && wm is { SupportsThreadDeepLink: false })
            {
                return (true, Loc.F("focus.activated_sid_generic", displayName, ShortId(sessionId!)));
            }
            return (true, Loc.F("focus.activated", best.Title));
        }

        // Foreground lock blocked direct focus -> flash target window gracefully instead of ugly hacks.
        FlashWindowNative(best.Hwnd, 3);
        return (false, Loc.F("focus.flashed", best.Title));
    }

    private static bool IsRealSessionId(string? id)
        => !string.IsNullOrWhiteSpace(id)
           && !id.StartsWith("demo-", StringComparison.OrdinalIgnoreCase)
           && !id.Equals("unknown-session", StringComparison.OrdinalIgnoreCase);

    private static string ShortId(string id)
        => id.Length <= 8 ? id : id[..8];

    private static bool TryWakeRunningAgentProcess(List<string>? processNames)
    {
        if (processNames is null || processNames.Count == 0) return false;
        foreach (var rawName in processNames)
        {
            var exeName = Path.GetFileName(rawName?.Trim() ?? string.Empty);
            if (string.IsNullOrWhiteSpace(exeName)) continue;
            if (exeName.Equals("WindowsTerminal.exe", StringComparison.OrdinalIgnoreCase)
                || exeName.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase)
                || exeName.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase)
                || exeName.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var procBase = Path.GetFileNameWithoutExtension(exeName);
            try
            {
                foreach (var proc in Process.GetProcessesByName(procBase))
                {
                    try
                    {
                        var fullPath = GetProcessExeFullPath((uint)proc.Id);
                        if (!string.IsNullOrWhiteSpace(fullPath) && File.Exists(fullPath))
                        {
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = fullPath,
                                UseShellExecute = true
                            });
                            return true;
                        }
                    }
                    finally
                    {
                        proc.Dispose();
                    }
                }
            }
            catch
            {
                // Continue trying remaining process name candidates.
            }
        }
        return false;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _coldLaunchCooldownMs =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Activates an already-running Agent window (or wakes it from tray), or cold-launches
    /// the Agent if it is not currently running. Uses custom path first, then automatic
    /// discovery (MSIX, Uninstall registry, PATH shim, exe_hints, wake_uri).
    /// </summary>
    public static (bool Ok, bool ColdStarted, string Message) LaunchOrFocusAgent(
        string agentKey, string? customExePath = null)
    {
        var comp = ComponentRegistry.GetAgent(agentKey);
        var displayName = comp?.DisplayName ?? ComponentRegistry.GetAgentDisplayName(agentKey);
        var wm = comp?.Manifest.WindowMatch;

        // 1. If already running with a visible window, focus it directly.
        var existingWindow = FindBestAgentWindow(agentKey, null);
        if (existingWindow is not null)
        {
            var (focused, msg) = FocusAgentWindow(agentKey, null, null);
            return (focused, false, msg);
        }

        // 2. If running in background / system tray, wake the running process cleanly.
        if (TryWakeRunningAgentProcess(wm?.ProcessNames))
        {
            return (true, false, Loc.F("focus.woke_generic", displayName));
        }

        // 3. Cold-start debounce (2.5s per agent) to avoid spawning duplicate instances on rapid clicks.
        var now = Environment.TickCount64;
        if (_coldLaunchCooldownMs.TryGetValue(agentKey, out var lastTick) && now - lastTick < 2500)
        {
            return (true, true, Loc.F("launch.starting", displayName));
        }
        _coldLaunchCooldownMs[agentKey] = now;

        // 3a. Manual custom executable path configured by user.
        if (!string.IsNullOrWhiteSpace(customExePath))
        {
            var expanded = Environment.ExpandEnvironmentVariables(customExePath.Trim());
            if (File.Exists(expanded) && TryStartDetachedExecutable(expanded))
            {
                return (true, true, Loc.F("launch.started", displayName));
            }
        }

        // 3b. MSIX / AppX packaged host (prefer wake_uri or package relative exe).
        if (!string.IsNullOrWhiteSpace(wm?.AppxFamilyPrefix))
        {
            if (!string.IsNullOrWhiteSpace(wm.WakeUri) && TryLaunchUri(wm.WakeUri))
            {
                return (true, true, Loc.F("launch.started", displayName));
            }
            if (!string.IsNullOrWhiteSpace(wm.AppxRelativeExe))
            {
                var pkgPath = GetInstalledPackagePath(wm.AppxFamilyPrefix);
                if (!string.IsNullOrWhiteSpace(pkgPath))
                {
                    var exe = Path.Combine(pkgPath, wm.AppxRelativeExe);
                    if (File.Exists(exe) && TryStartDetachedExecutable(exe))
                    {
                        return (true, true, Loc.F("launch.started", displayName));
                    }
                }
            }
        }

        // 3c. Auto-discover executable via Uninstall Registry, PATH shim, and manifest exe_hints.
        var discoveredExe = TryDiscoverAgentExecutable(comp);
        if (!string.IsNullOrWhiteSpace(discoveredExe) && TryStartDetachedExecutable(discoveredExe))
        {
            return (true, true, Loc.F("launch.started", displayName));
        }

        // 3d. URI protocol fallback (antigravity://, codex://, dsh://open).
        if (!string.IsNullOrWhiteSpace(wm?.WakeUri) && TryLaunchUri(wm.WakeUri))
        {
            return (true, true, Loc.F("launch.started", displayName));
        }

        _coldLaunchCooldownMs.TryRemove(agentKey, out _);
        return (false, false, Loc.F("launch.not_found", displayName));
    }

    private static bool TryStartDetachedExecutable(string exePath)
    {
        try
        {
            var workDir = Path.GetDirectoryName(exePath);
            if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
            {
                workDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = workDir,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? TryDiscoverAgentExecutable(InstalledAgentComponent? comp)
    {
        if (comp is null) return null;
        var wm = comp.Manifest.WindowMatch;
        var procNames = (wm?.IdentifyProcessNames is { Count: > 0 } ? wm.IdentifyProcessNames : wm?.ProcessNames)
            ?.Where(p => !string.IsNullOrWhiteSpace(p)
                && !p.Equals("WindowsTerminal.exe", StringComparison.OrdinalIgnoreCase)
                && !p.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase)
                && !p.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase)
                && !p.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase))
            .Select(p => Path.GetFileName(p.Trim()))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];

        // A. Manifest exe_hints (exact file, directory containing process exe, or wildcard parent)
        if (comp.Manifest.Detect?.ExeHints is { Count: > 0 })
        {
            foreach (var rawHint in comp.Manifest.Detect.ExeHints)
            {
                if (string.IsNullOrWhiteSpace(rawHint)) continue;
                var expanded = Environment.ExpandEnvironmentVariables(rawHint.Trim());
                if (expanded.Contains('*'))
                {
                    var parent = Path.GetDirectoryName(expanded);
                    var pattern = Path.GetFileName(expanded);
                    if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent) && !string.IsNullOrWhiteSpace(pattern))
                    {
                        try
                        {
                            foreach (var hit in Directory.EnumerateFileSystemEntries(parent, pattern))
                            {
                                if (File.Exists(hit) && hit.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                                    return hit;
                                if (Directory.Exists(hit))
                                {
                                    var found = FindExeInDirectory(hit, procNames);
                                    if (found is not null) return found;
                                }
                            }
                        }
                        catch { }
                    }
                    continue;
                }

                if (File.Exists(expanded)) return expanded;
                if (Directory.Exists(expanded))
                {
                    var found = FindExeInDirectory(expanded, procNames);
                    if (found is not null) return found;
                }
            }
        }

        // B. Windows Uninstall Registry (handles custom drives like D:\DeepSeek Harness)
        var regExe = TryFindExecutableViaUninstallRegistry(comp.DisplayName, procNames);
        if (regExe is not null) return regExe;

        // C. PATH lookup (e.g. dsh.cmd -> <root>\DeepSeek Harness.exe, or direct exe on PATH)
        var pathExe = TryFindExecutableFromPath(comp.Id, procNames);
        if (pathExe is not null) return pathExe;

        return null;
    }

    private static string? FindExeInDirectory(string dir, List<string> procNames)
    {
        foreach (var proc in procNames)
        {
            var direct = Path.Combine(dir, proc);
            if (File.Exists(direct)) return direct;
            var inApp = Path.Combine(dir, "app", proc);
            if (File.Exists(inApp)) return inApp;
        }
        return null;
    }

    private static string? TryFindExecutableViaUninstallRegistry(string displayName, List<string> procNames)
    {
        var roots = new (Microsoft.Win32.RegistryKey Hive, string SubKey)[]
        {
            (Microsoft.Win32.Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Microsoft.Win32.Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Microsoft.Win32.Registry.LocalMachine, @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
        };

        foreach (var (hive, subKeyPath) in roots)
        {
            try
            {
                using var root = hive.OpenSubKey(subKeyPath);
                if (root is null) continue;
                foreach (var name in root.GetSubKeyNames())
                {
                    try
                    {
                        using var appKey = root.OpenSubKey(name);
                        if (appKey is null) continue;
                        var regName = appKey.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(regName) ||
                            !regName.Contains(displayName, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var loc = (appKey.GetValue("InstallLocation") as string)?.Trim().Trim('"');
                        if (!string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc))
                        {
                            var found = FindExeInDirectory(loc, procNames);
                            if (found is not null) return found;
                        }

                        var dispIcon = (appKey.GetValue("DisplayIcon") as string)?.Trim();
                        if (!string.IsNullOrWhiteSpace(dispIcon))
                        {
                            var comma = dispIcon.LastIndexOf(',');
                            if (comma > 0) dispIcon = dispIcon[..comma];
                            dispIcon = dispIcon.Trim().Trim('"');
                            if (dispIcon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(dispIcon))
                            {
                                return dispIcon;
                            }
                            var iconDir = Path.GetDirectoryName(dispIcon);
                            if (!string.IsNullOrWhiteSpace(iconDir) && Directory.Exists(iconDir))
                            {
                                var found = FindExeInDirectory(iconDir, procNames);
                                if (found is not null) return found;
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }
        return null;
    }

    private static string? TryFindExecutableFromPath(string agentId, List<string> procNames)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var dirs = pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            foreach (var proc in procNames)
            {
                var direct = Path.Combine(dir, proc);
                if (File.Exists(direct)) return direct;
            }
            if (string.Equals(agentId, "deepseek_harness", StringComparison.OrdinalIgnoreCase))
            {
                var shim = Path.Combine(dir, "dsh.cmd");
                if (File.Exists(shim))
                {
                    var parent = Directory.GetParent(dir)?.FullName;
                    if (!string.IsNullOrWhiteSpace(parent))
                    {
                        var found = FindExeInDirectory(parent, procNames);
                        if (found is not null) return found;
                    }
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Reads the host application's native icon bytes (PNG/ICO) into memory with
    /// FILE_SHARE_DELETE so Traygent NEVER holds an OS file lock on external host folders.
    /// Falls back to the component's bundled icon if no host icon is found.
    /// </summary>
    public static byte[]? TryLoadHostAppIconBytes(string agentKey, bool isDark, string? customExePath = null)
    {
        var comp = ComponentRegistry.GetAgent(agentKey);
        var assets = comp?.Manifest.Assets;
        var wm = comp?.Manifest.WindowMatch;
        var candidates = new List<string>();

        // 1. User custom executable's neighboring resources/icon.png or icon.ico
        if (!string.IsNullOrWhiteSpace(customExePath))
        {
            var expanded = Environment.ExpandEnvironmentVariables(customExePath.Trim());
            var dir = Path.GetDirectoryName(expanded);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                candidates.Add(Path.Combine(dir, "resources", "icon.png"));
                candidates.Add(Path.Combine(dir, "resources", "app.asar.unpacked", "icon.ico"));
                candidates.Add(Path.Combine(dir, "icon.ico"));
            }
        }

        // 2. MSIX / AppX host icons (e.g. Codex Desktop)
        if (!string.IsNullOrWhiteSpace(wm?.AppxFamilyPrefix) && assets is not null)
        {
            var pkgPath = GetInstalledPackagePath(wm.AppxFamilyPrefix);
            if (!string.IsNullOrWhiteSpace(pkgPath))
            {
                if (isDark && !string.IsNullOrWhiteSpace(assets.AppxIconDarkRelative))
                    candidates.Add(Path.Combine(pkgPath, assets.AppxIconDarkRelative));
                if (!isDark && !string.IsNullOrWhiteSpace(assets.AppxIconLightRelative))
                    candidates.Add(Path.Combine(pkgPath, assets.AppxIconLightRelative));
                if (!string.IsNullOrWhiteSpace(assets.AppxIconFallbackRelative))
                    candidates.Add(Path.Combine(pkgPath, assets.AppxIconFallbackRelative));
            }
        }

        // 3. Declared host_icon_candidates (e.g. Antigravity icon.ico, DSH icon.png)
        if (assets?.HostIconCandidates is { Count: > 0 })
        {
            foreach (var raw in assets.HostIconCandidates)
            {
                if (!string.IsNullOrWhiteSpace(raw))
                    candidates.Add(ComponentRegistry.ExpandEnvPath(raw));
            }
        }

        // Do not enumerate registry/PATH/processes if a higher-priority asset already works.
        foreach (var path in candidates)
        {
            var bytes = TryReadFileBytesNoLock(path);
            if (bytes is not null) return bytes;
        }
        candidates.Clear();

        // 4. Auto-discovered host executable directory (Uninstall registry / PATH shim / exe_hints)
        var discoveredExe = TryDiscoverAgentExecutable(comp);
        if (!string.IsNullOrWhiteSpace(discoveredExe))
        {
            var dir = Path.GetDirectoryName(discoveredExe);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                candidates.Add(Path.Combine(dir, "resources", "icon.png"));
                candidates.Add(Path.Combine(dir, "resources", "app.asar.unpacked", "icon.ico"));
                candidates.Add(Path.Combine(dir, "icon.ico"));
            }
        }

        // 5. Fallback to component's own bundled icon
        if (comp is not null && assets is not null)
        {
            if (isDark && !string.IsNullOrWhiteSpace(assets.IconDark))
                candidates.Add(Path.Combine(comp.RootDir, assets.IconDark));
            if (!string.IsNullOrWhiteSpace(assets.Icon))
                candidates.Add(Path.Combine(comp.RootDir, assets.Icon));
            if (!isDark && !string.IsNullOrWhiteSpace(assets.IconDark))
                candidates.Add(Path.Combine(comp.RootDir, assets.IconDark));
        }

        foreach (var path in candidates)
        {
            var bytes = TryReadFileBytesNoLock(path);
            if (bytes is not null) return bytes;
        }
        return null;
    }

    private static byte[]? TryReadFileBytesNoLock(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length <= 0 || fs.Length > 4 * 1024 * 1024) return null;
            var buf = new byte[fs.Length];
            var total = 0;
            while (total < buf.Length)
            {
                var n = fs.Read(buf, total, buf.Length - total);
                if (n <= 0) break;
                total += n;
            }
            if (total <= 0) return null;
            if (total != buf.Length) Array.Resize(ref buf, total);
            return buf;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryLaunchUri(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = uri, UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryLaunchDeepLink(string uri, string? appxFamilyPrefix, string? appxRelativeExe)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(appxFamilyPrefix) && !string.IsNullOrWhiteSpace(appxRelativeExe))
            {
                var pkgPath = GetInstalledPackagePath(appxFamilyPrefix);
                if (!string.IsNullOrEmpty(pkgPath))
                {
                    var exe = Path.Combine(pkgPath, appxRelativeExe);
                    if (File.Exists(exe))
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = exe,
                            Arguments = $"\"{uri}\"",
                            UseShellExecute = false
                        });
                        return true;
                    }
                }
            }
            Process.Start(new ProcessStartInfo { FileName = uri, UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? GetProcessExeFullPath(uint pid)
    {
        var hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == 0) return null;
        try
        {
            var sb = new StringBuilder(1024);
            var size = (uint)sb.Capacity;
            if (QueryFullProcessImageNameW(hProc, 0, sb, ref size))
            {
                return sb.ToString();
            }
            return null;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }
}
