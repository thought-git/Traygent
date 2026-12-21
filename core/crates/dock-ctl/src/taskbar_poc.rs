use std::ptr::null_mut;

use serde::Serialize;
use windows_sys::Win32::Foundation::{BOOL, HWND, LPARAM, RECT};
use windows_sys::Win32::Graphics::Gdi::{
    EnumDisplayMonitors, GetMonitorInfoW, HDC, HMONITOR, MONITORINFO,
};
use windows_sys::Win32::UI::HiDpi::GetDpiForWindow;
use windows_sys::Win32::UI::Shell::{
    ABM_GETSTATE, ABM_GETTASKBARPOS, ABS_ALWAYSONTOP, ABS_AUTOHIDE, APPBARDATA, SHAppBarMessage,
    SHQueryUserNotificationState,
};
use windows_sys::Win32::UI::WindowsAndMessaging::{
    EnumWindows, FindWindowW, GetWindowRect, GetWindowTextLengthW, GetWindowTextW,
    GetWindowThreadProcessId, IsIconic, IsWindowVisible,
};

#[derive(Debug, Clone, Serialize)]
pub struct RectDto {
    pub left: i32,
    pub top: i32,
    pub right: i32,
    pub bottom: i32,
    pub width: i32,
    pub height: i32,
}

impl From<RECT> for RectDto {
    fn from(r: RECT) -> Self {
        Self {
            left: r.left,
            top: r.top,
            right: r.right,
            bottom: r.bottom,
            width: r.right - r.left,
            height: r.bottom - r.top,
        }
    }
}

#[derive(Debug, Clone, Serialize)]
pub struct MonitorDto {
    pub is_primary: bool,
    pub monitor: RectDto,
    pub work_area: RectDto,
}

#[derive(Debug, Clone, Serialize)]
pub struct WindowDto {
    pub hwnd: usize,
    pub pid: u32,
    pub minimized: bool,
    pub title: String,
    pub rect: RectDto,
}

#[derive(Debug, Clone, Serialize)]
pub struct TaskbarPocReport {
    pub monitors: Vec<MonitorDto>,
    pub auto_hide: bool,
    pub always_on_top: bool,
    pub appbar_edge: u32,
    pub appbar_rect: RectDto,
    pub shell_tray_found: bool,
    pub shell_tray_rect: Option<RectDto>,
    pub shell_tray_dpi: Option<u32>,
    pub notification_state: i32,
    pub notification_state_label: &'static str,
    pub matching_agent_windows: Vec<WindowDto>,
}

pub fn probe_taskbar() -> TaskbarPocReport {
    let monitors = enumerate_monitors();

    let mut abd: APPBARDATA = unsafe { std::mem::zeroed() };
    abd.cbSize = std::mem::size_of::<APPBARDATA>() as u32;
    let state = unsafe { SHAppBarMessage(ABM_GETSTATE, &mut abd) } as u32;
    let auto_hide = (state & ABS_AUTOHIDE) != 0;
    let always_on_top = (state & ABS_ALWAYSONTOP) != 0;

    let mut pos_abd: APPBARDATA = unsafe { std::mem::zeroed() };
    pos_abd.cbSize = std::mem::size_of::<APPBARDATA>() as u32;
    unsafe {
        SHAppBarMessage(ABM_GETTASKBARPOS, &mut pos_abd);
    }

    let tray_class: Vec<u16> = "Shell_TrayWnd\0".encode_utf16().collect();
    let tray_hwnd = unsafe { FindWindowW(tray_class.as_ptr(), null_mut()) };
    let (shell_tray_found, shell_tray_rect, shell_tray_dpi) = if !tray_hwnd.is_null() {
        let mut r: RECT = unsafe { std::mem::zeroed() };
        let ok = unsafe { GetWindowRect(tray_hwnd, &mut r) };
        let dpi = unsafe { GetDpiForWindow(tray_hwnd) };
        (
            true,
            if ok != 0 {
                Some(RectDto::from(r))
            } else {
                None
            },
            if dpi > 0 { Some(dpi) } else { None },
        )
    } else {
        (false, None, None)
    };

    let mut qns: i32 = 0;
    let _ = unsafe { SHQueryUserNotificationState(&mut qns) };
    let qns_label = match qns {
        1 => "QUNS_NOT_PRESENT",
        2 => "QUNS_BUSY (fullscreen/D3D)",
        3 => "QUNS_RUNNING_D3D_FULL_SCREEN",
        4 => "QUNS_PRESENTATION_MODE",
        5 => "QUNS_ACCEPTS_NOTIFICATIONS",
        6 => "QUNS_QUIET_TIME",
        7 => "QUNS_APP",
        _ => "UNKNOWN",
    };

    let matching_agent_windows = enumerate_agent_windows();

    TaskbarPocReport {
        monitors,
        auto_hide,
        always_on_top,
        appbar_edge: pos_abd.uEdge,
        appbar_rect: RectDto::from(pos_abd.rc),
        shell_tray_found,
        shell_tray_rect,
        shell_tray_dpi,
        notification_state: qns,
        notification_state_label: qns_label,
        matching_agent_windows,
    }
}

fn enumerate_monitors() -> Vec<MonitorDto> {
    unsafe extern "system" fn callback(
        hmon: HMONITOR,
        _hdc: HDC,
        _lprc: *mut RECT,
        data: LPARAM,
    ) -> BOOL {
        let out = unsafe { &mut *(data as *mut Vec<MonitorDto>) };
        let mut mi: MONITORINFO = unsafe { std::mem::zeroed() };
        mi.cbSize = std::mem::size_of::<MONITORINFO>() as u32;
        if unsafe { GetMonitorInfoW(hmon, &mut mi) } != 0 {
            out.push(MonitorDto {
                is_primary: (mi.dwFlags & 1) != 0,
                monitor: RectDto::from(mi.rcMonitor),
                work_area: RectDto::from(mi.rcWork),
            });
        }
        1
    }

    let mut list: Vec<MonitorDto> = Vec::new();
    unsafe {
        EnumDisplayMonitors(
            null_mut(),
            null_mut(),
            Some(callback),
            (&mut list as *mut Vec<MonitorDto>) as LPARAM,
        );
    }
    list
}

fn enumerate_agent_windows() -> Vec<WindowDto> {
    unsafe extern "system" fn callback(hwnd: HWND, data: LPARAM) -> BOOL {
        if unsafe { IsWindowVisible(hwnd) } == 0 {
            return 1;
        }
        let len = unsafe { GetWindowTextLengthW(hwnd) };
        if len <= 0 {
            return 1;
        }
        let mut buf = vec![0u16; (len as usize) + 1];
        let copied = unsafe { GetWindowTextW(hwnd, buf.as_mut_ptr(), buf.len() as i32) };
        if copied <= 0 {
            return 1;
        }
        let title = String::from_utf16_lossy(&buf[..copied as usize]);
        let lower = title.to_ascii_lowercase();
        let interesting = lower.contains("antigravity")
            || lower.contains("codex")
            || lower.contains("deepseek")
            || lower.contains("harness")
            || lower.contains("windows powershell")
            || lower.contains("terminal");
        if !interesting {
            return 1;
        }

        let mut pid: u32 = 0;
        unsafe {
            GetWindowThreadProcessId(hwnd, &mut pid);
        }
        let mut rect: RECT = unsafe { std::mem::zeroed() };
        unsafe {
            GetWindowRect(hwnd, &mut rect);
        }
        let minimized = unsafe { IsIconic(hwnd) } != 0;

        let out = unsafe { &mut *(data as *mut Vec<WindowDto>) };
        out.push(WindowDto {
            hwnd: hwnd as usize,
            pid,
            minimized,
            title,
            rect: RectDto::from(rect),
        });
        1
    }

    let mut list: Vec<WindowDto> = Vec::new();
    unsafe {
        EnumWindows(Some(callback), (&mut list as *mut Vec<WindowDto>) as LPARAM);
    }
    list
}
