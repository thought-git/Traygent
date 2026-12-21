use std::env;
use std::path::{Path, PathBuf};

use serde::Serialize;

#[derive(Debug, Clone, Serialize)]
pub struct AgentProbeResult {
    pub agent: &'static str,
    pub installed: bool,
    pub install_hints: Vec<String>,
    pub config_dir: Option<String>,
    pub hook_config_path: Option<String>,
    pub hook_installed: bool,
    pub notes: Vec<String>,
}

pub fn user_home() -> Option<PathBuf> {
    env::var_os("USERPROFILE").map(PathBuf::from)
}

pub fn probe_all() -> Vec<AgentProbeResult> {
    vec![probe_antigravity(), probe_codex(), probe_deepseek_harness()]
}

fn probe_antigravity() -> AgentProbeResult {
    let mut hints = Vec::new();
    if let Some(local) = env::var_os("LOCALAPPDATA").map(PathBuf::from) {
        let p = local.join("Programs").join("antigravity");
        if p.exists() {
            hints.push(p.display().to_string());
        }
    }
    let home = user_home();
    let cfg_dir = home.as_ref().map(|h| h.join(".gemini").join("config"));
    let plugin_hooks = cfg_dir
        .as_ref()
        .map(|d| d.join("plugins").join("traygent").join("hooks.json"));
    let hook_installed = plugin_hooks.as_ref().is_some_and(|p| p.exists());

    AgentProbeResult {
        agent: "Antigravity",
        installed: !hints.is_empty() || cfg_dir.as_ref().is_some_and(|d| d.exists()),
        install_hints: hints,
        config_dir: cfg_dir.map(|d| d.display().to_string()),
        hook_config_path: plugin_hooks.map(|p| p.display().to_string()),
        hook_installed,
        notes: vec![
            "Supports PreToolUse (allow/deny/ask/force_ask) + Stop (fullyIdle).".into(),
            "Recommended install via standalone plugin ~/.gemini/config/plugins/traygent/."
                .into(),
        ],
    }
}

fn probe_codex() -> AgentProbeResult {
    let mut hints = Vec::new();
    if let Some(local) = env::var_os("LOCALAPPDATA").map(PathBuf::from) {
        let win_apps = local.join("Microsoft").join("WindowsApps");
        if let Ok(entries) = std::fs::read_dir(&win_apps) {
            for e in entries.flatten() {
                let name = e.file_name();
                let s = name.to_string_lossy();
                if s.starts_with("OpenAI.Codex") || s.eq_ignore_ascii_case("codex.exe") {
                    hints.push(e.path().display().to_string());
                }
            }
        }
    }
    let home = user_home();
    let cfg_dir = home.as_ref().map(|h| h.join(".codex"));
    let hooks_path = cfg_dir.as_ref().map(|d| d.join("hooks.json"));
    let hook_installed = hooks_path
        .as_ref()
        .is_some_and(|p| file_contains_marker(p, "dock-hook"));

    AgentProbeResult {
        agent: "Codex",
        installed: !hints.is_empty() || cfg_dir.as_ref().is_some_and(|d| d.exists()),
        install_hints: hints,
        config_dir: cfg_dir.map(|d| d.display().to_string()),
        hook_config_path: hooks_path.map(|p| p.display().to_string()),
        hook_installed,
        notes: vec![
            "Preferred first approval loop via PermissionRequest.".into(),
            "After installing hooks.json, trust once in Codex via /hooks.".into(),
        ],
    }
}

pub fn resolve_dsh_cmd() -> Option<PathBuf> {
    if let Ok(dir) = env::var("DEEPSEEK_HARNESS_DIR") {
        let p = PathBuf::from(dir)
            .join("resources")
            .join("runtime")
            .join("cli")
            .join("bin")
            .join("dsh.cmd");
        if p.exists() {
            return Some(p);
        }
    }
    if let Some(path_os) = env::var_os("PATH") {
        for entry in env::split_paths(&path_os) {
            let candidate = entry.join("dsh.cmd");
            if candidate.is_file() {
                return Some(candidate);
            }
        }
    }
    if let Some(dir) = resolve_dsh_install_dir_from_registry() {
        let p = dir
            .join("resources")
            .join("runtime")
            .join("cli")
            .join("bin")
            .join("dsh.cmd");
        if p.exists() {
            return Some(p);
        }
    }
    for base in default_dsh_install_dirs() {
        let p = base
            .join("resources")
            .join("runtime")
            .join("cli")
            .join("bin")
            .join("dsh.cmd");
        if p.exists() {
            return Some(p);
        }
    }
    None
}

pub fn resolve_dsh_install_dir() -> Option<PathBuf> {
    if let Ok(dir) = env::var("DEEPSEEK_HARNESS_DIR") {
        let p = PathBuf::from(dir);
        if p.exists() {
            return Some(p);
        }
    }
    if let Some(cmd) = resolve_dsh_cmd() {
        // <root>\resources\runtime\cli\bin\dsh.cmd -> 5 ancestors up
        if let Some(root) = cmd
            .parent()
            .and_then(|p| p.parent())
            .and_then(|p| p.parent())
            .and_then(|p| p.parent())
            .and_then(|p| p.parent())
            && root.join("DeepSeek Harness.exe").exists()
        {
            return Some(root.to_path_buf());
        }
    }
    if let Some(dir) = resolve_dsh_install_dir_from_registry() {
        return Some(dir);
    }
    for base in default_dsh_install_dirs() {
        if base.join("DeepSeek Harness.exe").exists() {
            return Some(base);
        }
    }
    None
}

fn default_dsh_install_dirs() -> Vec<PathBuf> {
    let mut dirs = Vec::new();
    if let Some(local) = env::var_os("LOCALAPPDATA").map(PathBuf::from) {
        dirs.push(local.join("Programs").join("DeepSeek Harness"));
    }
    if let Some(pf) = env::var_os("ProgramFiles").map(PathBuf::from) {
        dirs.push(pf.join("DeepSeek Harness"));
    }
    if let Some(pf86) = env::var_os("ProgramFiles(x86)").map(PathBuf::from) {
        dirs.push(pf86.join("DeepSeek Harness"));
    }
    dirs
}

#[cfg(windows)]
fn resolve_dsh_install_dir_from_registry() -> Option<PathBuf> {
    use std::os::windows::process::CommandExt;
    use std::process::Command;
    const CREATE_NO_WINDOW: u32 = 0x0800_0000;

    let script = r#"
$roots = @(
  'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*',
  'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*',
  'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
)
$item = Get-ItemProperty $roots -ErrorAction SilentlyContinue |
  Where-Object { $_.DisplayName -like '*DeepSeek Harness*' } |
  Select-Object -First 1
if ($item -and $item.InstallLocation) { Write-Output $item.InstallLocation }
"#;
    let out = Command::new("powershell.exe")
        .args(["-NoProfile", "-NonInteractive", "-Command", script])
        .creation_flags(CREATE_NO_WINDOW)
        .output()
        .ok()?;
    if !out.status.success() {
        return None;
    }
    let raw = String::from_utf8_lossy(&out.stdout).trim().to_string();
    if raw.is_empty() {
        return None;
    }
    let p = PathBuf::from(raw);
    p.exists().then_some(p)
}

#[cfg(not(windows))]
fn resolve_dsh_install_dir_from_registry() -> Option<PathBuf> {
    None
}

fn probe_deepseek_harness() -> AgentProbeResult {
    let mut hints = Vec::new();
    if let Some(dir) = resolve_dsh_install_dir() {
        let exe = dir.join("DeepSeek Harness.exe");
        if exe.exists() {
            hints.push(exe.display().to_string());
        }
    }
    if let Some(cmd) = resolve_dsh_cmd() {
        let s = cmd.display().to_string();
        if !hints.contains(&s) {
            hints.push(s);
        }
    }
    let home = user_home();
    let cfg_dir = home.as_ref().map(|h| h.join(".dsh"));
    let cordis_pkg = cfg_dir
        .as_ref()
        .map(|d| d.join("profiles").join("desktop").join("package.json"));
    let cordis_installed = cordis_pkg
        .as_ref()
        .is_some_and(|p| file_contains_marker(p, "dsh-traygent"));
    let legacy_hooks = cfg_dir.as_ref().map(|d| d.join("traygent-hooks.json"));
    let legacy_installed = legacy_hooks
        .as_ref()
        .is_some_and(|p| file_contains_marker(p, "dock-hook"));

    let hook_installed = cordis_installed || legacy_installed;
    let hook_config_path = if cordis_installed {
        cordis_pkg.map(|p| p.display().to_string())
    } else {
        legacy_hooks.map(|p| p.display().to_string())
    };

    AgentProbeResult {
        agent: "DeepSeek Harness",
        installed: !hints.is_empty() || cfg_dir.as_ref().is_some_and(|d| d.exists()),
        install_hints: hints,
        config_dir: cfg_dir.map(|d| d.display().to_string()),
        hook_config_path,
        hook_installed,
        notes: vec![
            "Native Cordis plugin dsh-traygent bridges approval/request, user-questions/request, and session/event.".into(),
            "Installed into ~/.dsh/profiles/desktop/package.json via `dsh plugin --profile desktop add link:...`."
                .into(),
        ],
    }
}

fn file_contains_marker(path: &Path, marker: &str) -> bool {
    std::fs::read_to_string(path)
        .map(|s| s.contains(marker))
        .unwrap_or(false)
}
