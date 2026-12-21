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

fn probe_deepseek_harness() -> AgentProbeResult {
    let mut hints = Vec::new();
    let mut candidates: Vec<PathBuf> = Vec::new();
    if let Ok(dir) = env::var("DEEPSEEK_HARNESS_DIR") {
        let base = PathBuf::from(dir);
        candidates.push(base.join("DeepSeek Harness.exe"));
        candidates.push(base.join("resources").join("runtime").join("cli").join("bin").join("dsh.cmd"));
    }
    if let Some(local) = env::var_os("LOCALAPPDATA").map(PathBuf::from) {
        let base = local.join("Programs").join("DeepSeek Harness");
        candidates.push(base.join("DeepSeek Harness.exe"));
        candidates.push(base.join("resources").join("runtime").join("cli").join("bin").join("dsh.cmd"));
    }
    for candidate in candidates {
        if candidate.exists() {
            hints.push(candidate.display().to_string());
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
