use std::collections::BTreeMap;
use std::fs;
use std::io::Write;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{Duration, Instant, UNIX_EPOCH};

use dock_protocol::{ComponentKind, ComponentManifest, resolve_data_root};
use serde::Serialize;

use crate::component_mgr::{
    install_component, list_installed_components, validate_package,
};

#[derive(Debug, Serialize)]
pub struct InitResult {
    pub ok: bool,
    pub kind: ComponentKind,
    pub id: String,
    pub output_dir: String,
    pub files: Vec<String>,
}

#[derive(Debug, Serialize)]
pub struct TestRunResult {
    pub ok: bool,
    pub kind: Option<ComponentKind>,
    pub id: Option<String>,
    pub event: String,
    pub validation_ok: bool,
    pub validation_errors: Vec<String>,
    pub executed_entry: Option<String>,
    pub exit_code: Option<i32>,
    pub elapsed_ms: u128,
    pub stdout: String,
    pub stderr: String,
    pub notes: Vec<String>,
}

#[derive(Debug, Serialize)]
pub struct DoctorEntry {
    pub kind: ComponentKind,
    pub id: String,
    pub version: String,
    pub ok: bool,
    pub errors: Vec<String>,
}

#[derive(Debug, Serialize)]
pub struct DoctorReport {
    pub ok: bool,
    pub data_root: String,
    pub total: usize,
    pub healthy: usize,
    pub issues: usize,
    pub components: Vec<DoctorEntry>,
}

/// Generate a ready-to-validate, ready-to-pack starter template for any of the 4 component kinds.
pub fn init_component_scaffold(
    kind: ComponentKind,
    id: &str,
    out_dir: &Path,
) -> Result<InitResult, String> {
    let clean_id = id.trim();
    if clean_id.is_empty()
        || !clean_id
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || c == '_' || c == '-')
    {
        return Err(format!("invalid component id: '{id}'"));
    }

    fs::create_dir_all(out_dir).map_err(|e| format!("create output dir failed: {e}"))?;
    let mut created = Vec::new();

    match kind {
        ComponentKind::ThemePack => {
            fs::create_dir_all(out_dir.join("assets"))
                .map_err(|e| format!("create assets dir failed: {e}"))?;
            let manifest = serde_json::json!({
                "schema_version": 1,
                "kind": "theme-pack",
                "id": clean_id,
                "display_name": format!("{clean_id} Theme"),
                "version": "1.0.0",
                "author": "YourName",
                "trust_tier": "community",
                "description": "Custom Traygent appearance pack (supports colors and background images)",
                "min_core_version": "1.0.2",
                "accent_color": "#38BDF8",
                "theme": {
                    "theme_file": "theme.json",
                    "base_mode": "dark",
                    "preview_accent": "#38BDF8"
                }
            });
            let theme = serde_json::json!({
                "name": format!("{clean_id} Theme"),
                "flyout_background": "#FF0B1324",
                "card_background": "#FF121E36",
                "card_border": "#FF253A63",
                "accent": "#FF38BDF8",
                "background_image": "",
                "background_image_opacity": 0.25,
                "background_image_stretch": "UniformToFill"
            });
            write_json(&out_dir.join("manifest.json"), &manifest, &mut created)?;
            write_json(&out_dir.join("theme.json"), &theme, &mut created)?;
        }
        ComponentKind::ExtensionPack => {
            fs::create_dir_all(out_dir.join("payload"))
                .map_err(|e| format!("create payload dir failed: {e}"))?;
            let manifest = serde_json::json!({
                "schema_version": 1,
                "kind": "extension-pack",
                "id": clean_id,
                "display_name": format!("{clean_id} Extension"),
                "version": "1.0.0",
                "author": "YourName",
                "trust_tier": "community",
                "description": "Custom Traygent functional extension",
                "min_core_version": "1.0.2",
                "protocol_version": 1,
                "extension": {
                    "capabilities": ["on_turn_complete", "on_turn_error"],
                    "entry": "payload/handler.ps1",
                    "config_file": "config.json"
                }
            });
            let config = serde_json::json!({
                "format": "markdown",
                "relative_log_path": format!("logs/{clean_id}.md")
            });
            let script = r#"# Traygent Extension Pack Handler (receives JSON event via STDIN)
$raw = [Console]::In.ReadToEnd()
if ([string]::IsNullOrWhiteSpace($raw)) { exit 0 }
$evt = $raw | ConvertFrom-Json
$out = @{
    ok = $true
    handled_event = $evt.event
    agent = $evt.agent
    session_id = $evt.session_id
} | ConvertTo-Json -Compress
Write-Output $out
"#;
            write_json(&out_dir.join("manifest.json"), &manifest, &mut created)?;
            write_json(&out_dir.join("config.json"), &config, &mut created)?;
            let script_path = out_dir.join("payload").join("handler.ps1");
            fs::write(&script_path, script)
                .map_err(|e| format!("write handler.ps1 failed: {e}"))?;
            created.push(script_path.display().to_string());
        }
        ComponentKind::LocalePack => {
            let manifest = serde_json::json!({
                "schema_version": 1,
                "kind": "locale-pack",
                "id": clean_id,
                "display_name": clean_id,
                "version": "1.0.0",
                "author": "YourName",
                "trust_tier": "community",
                "min_core_version": "1.0.2",
                "locale": {
                    "code": clean_id,
                    "native_name": clean_id,
                    "fallback": "en-US",
                    "strings_file": "strings.json"
                }
            });
            let strings = serde_json::json!({
                "status.online": "Online",
                "status.offline": "Offline"
            });
            write_json(&out_dir.join("manifest.json"), &manifest, &mut created)?;
            write_json(&out_dir.join("strings.json"), &strings, &mut created)?;
        }
        ComponentKind::AgentAdapter => {
            fs::create_dir_all(out_dir.join("payload"))
                .map_err(|e| format!("create payload dir failed: {e}"))?;
            let manifest = serde_json::json!({
                "schema_version": 1,
                "kind": "agent-adapter",
                "id": clean_id,
                "display_name": clean_id,
                "version": "1.0.0",
                "author": "YourName",
                "trust_tier": "community",
                "min_core_version": "1.0.2",
                "protocol_version": 1,
                "accent_color": "#60A5FA",
                "detect": {
                    "exe_hints": [],
                    "installed_markers": []
                },
                "window_match": {
                    "process_names": [],
                    "supports_thread_deeplink": false
                },
                "bridge": {
                    "mode": "hook-adapter",
                    "adapter_id": format!("{clean_id}-v1"),
                    "entry": "payload/adapter.cmd"
                }
            });
            write_json(&out_dir.join("manifest.json"), &manifest, &mut created)?;
            let adapter_path = out_dir.join("payload").join("adapter.cmd");
            fs::write(&adapter_path, "@echo off\r\necho {}\r\n")
                .map_err(|e| format!("write adapter.cmd failed: {e}"))?;
            created.push(adapter_path.display().to_string());
        }
    }

    Ok(InitResult {
        ok: true,
        kind,
        id: clean_id.to_string(),
        output_dir: out_dir.display().to_string(),
        files: created,
    })
}

fn write_json(path: &Path, val: &serde_json::Value, out: &mut Vec<String>) -> Result<(), String> {
    let text = serde_json::to_string_pretty(val).map_err(|e| e.to_string())?;
    fs::write(path, text).map_err(|e| format!("write {} failed: {e}", path.display()))?;
    out.push(path.display().to_string());
    Ok(())
}

/// Validate and simulate an event against a local component directory.
pub fn test_component_dir(dir: &Path, event_name: &str) -> TestRunResult {
    let val = validate_package(dir, None);
    let mut notes = Vec::new();
    if !val.ok {
        return TestRunResult {
            ok: false,
            kind: val.kind,
            id: val.id,
            event: event_name.to_string(),
            validation_ok: false,
            validation_errors: val.errors,
            executed_entry: None,
            exit_code: None,
            elapsed_ms: 0,
            stdout: String::new(),
            stderr: String::new(),
            notes,
        };
    }

    let manifest_raw = fs::read_to_string(dir.join("manifest.json")).unwrap_or_default();
    let Ok(manifest) = serde_json::from_str::<ComponentManifest>(&manifest_raw) else {
        return TestRunResult {
            ok: false,
            kind: val.kind,
            id: val.id,
            event: event_name.to_string(),
            validation_ok: false,
            validation_errors: vec!["failed to parse manifest.json".into()],
            executed_entry: None,
            exit_code: None,
            elapsed_ms: 0,
            stdout: String::new(),
            stderr: String::new(),
            notes,
        };
    };

    let entry_rel = match manifest.kind {
        ComponentKind::AgentAdapter => manifest.bridge.as_ref().and_then(|b| b.entry.clone()),
        ComponentKind::ExtensionPack => manifest.extension.as_ref().and_then(|e| e.entry.clone()),
        ComponentKind::ThemePack => {
            notes.push("theme-pack is pure declarative JSON + optional images; validation passed.".into());
            None
        }
        ComponentKind::LocalePack => {
            notes.push("locale-pack is pure declarative JSON; validation passed.".into());
            None
        }
    };

    let Some(entry_rel) = entry_rel else {
        if manifest.kind == ComponentKind::ExtensionPack {
            notes.push("Declarative extension-pack (config_file only, no executable entry); validation passed.".into());
        }
        return TestRunResult {
            ok: true,
            kind: Some(manifest.kind),
            id: Some(manifest.id),
            event: event_name.to_string(),
            validation_ok: true,
            validation_errors: vec![],
            executed_entry: None,
            exit_code: Some(0),
            elapsed_ms: 0,
            stdout: String::new(),
            stderr: String::new(),
            notes,
        };
    };

    let entry_path = dir.join(&entry_rel);
    let sample_payload = build_sample_event_payload(event_name, &manifest.id);
    let started = Instant::now();
    let run = invoke_entry(&entry_path, &sample_payload);
    let elapsed_ms = started.elapsed().as_millis();

    match run {
        Ok((code, stdout, stderr)) => {
            if !stdout.trim().is_empty() && serde_json::from_str::<serde_json::Value>(stdout.trim()).is_err() {
                notes.push("stdout is not valid JSON (recommended for structured hook output)".into());
            }
            TestRunResult {
                ok: code == 0,
                kind: Some(manifest.kind),
                id: Some(manifest.id),
                event: event_name.to_string(),
                validation_ok: true,
                validation_errors: vec![],
                executed_entry: Some(entry_path.display().to_string()),
                exit_code: Some(code),
                elapsed_ms,
                stdout,
                stderr,
                notes,
            }
        }
        Err(err) => TestRunResult {
            ok: false,
            kind: Some(manifest.kind),
            id: Some(manifest.id),
            event: event_name.to_string(),
            validation_ok: true,
            validation_errors: vec![],
            executed_entry: Some(entry_path.display().to_string()),
            exit_code: None,
            elapsed_ms,
            stdout: String::new(),
            stderr: err,
            notes,
        },
    }
}

fn build_sample_event_payload(event_name: &str, component_id: &str) -> String {
    let val = match event_name.to_ascii_lowercase().as_str() {
        "approval" | "pre_tool_use" => serde_json::json!({
            "event": "on_pre_approval",
            "hook_event_name": "PreToolUse",
            "agent": component_id,
            "session_id": "debug-session-001",
            "project_label": "TraygentDemo",
            "tool_name": "run_command",
            "tool_input": { "command": "git status" }
        }),
        "error" | "turn_error" => serde_json::json!({
            "event": "on_turn_error",
            "hook_event_name": "Stop",
            "agent": component_id,
            "session_id": "debug-session-001",
            "project_label": "TraygentDemo",
            "reason": "ERROR"
        }),
        "start" | "session_start" => serde_json::json!({
            "event": "on_session_start",
            "hook_event_name": "SessionStart",
            "agent": component_id,
            "session_id": "debug-session-001",
            "project_label": "TraygentDemo"
        }),
        _ => serde_json::json!({
            "event": "on_turn_complete",
            "hook_event_name": "Stop",
            "agent": component_id,
            "session_id": "debug-session-001",
            "project_label": "TraygentDemo",
            "reason": "NO_TOOL_CALL",
            "quota": {
                "kind": "subscription",
                "five_hour_remaining_pct": 72,
                "weekly_remaining_pct": 91,
                "turn_input_tokens": 12400,
                "turn_output_tokens": 680,
                "turn_total_tokens": 13080
            }
        }),
    };
    serde_json::to_string(&val).unwrap_or_else(|_| "{}".into())
}

fn invoke_entry(entry: &Path, stdin_json: &str) -> Result<(i32, String, String), String> {
    let ext = entry
        .extension()
        .and_then(|e| e.to_str())
        .unwrap_or_default()
        .to_ascii_lowercase();

    let mut cmd = match ext.as_str() {
        "ps1" => {
            let mut c = Command::new("powershell.exe");
            c.args(["-NoProfile", "-ExecutionPolicy", "Bypass", "-File"])
                .arg(entry);
            c
        }
        "js" | "mjs" => {
            let mut c = Command::new("node");
            c.arg(entry);
            c
        }
        "cmd" | "bat" => {
            let mut c = Command::new("cmd.exe");
            c.arg("/C").arg(entry);
            c
        }
        _ => Command::new(entry),
    };

    let mut child = cmd
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .map_err(|e| format!("failed to spawn {}: {e}", entry.display()))?;

    if let Some(mut stdin) = child.stdin.take() {
        let _ = stdin.write_all(stdin_json.as_bytes());
    }

    let out = child
        .wait_with_output()
        .map_err(|e| format!("failed waiting for process: {e}"))?;
    Ok((
        out.status.code().unwrap_or(-1),
        String::from_utf8_lossy(&out.stdout).to_string(),
        String::from_utf8_lossy(&out.stderr).to_string(),
    ))
}

/// Hot-reload watch loop: monitors a component directory and auto-validates + installs on changes.
pub fn watch_component_dir(dir: &Path, data_root: Option<&Path>) -> Result<(), String> {
    if !dir.is_dir() {
        return Err(format!("watch target is not a directory: {}", dir.display()));
    }
    eprintln!(
        "[traygent-debug] Watching {} (Ctrl+C to stop)...",
        dir.display()
    );
    let mut last_fp = BTreeMap::new();
    loop {
        let fp = snapshot_dir_mtimes(dir);
        if fp != last_fp {
            last_fp = fp;
            let report = validate_package(dir, data_root);
            if !report.ok {
                eprintln!(
                    "[traygent-debug] VALIDATION FAILED: {}",
                    report.errors.join("; ")
                );
            } else {
                match install_component(dir, None, data_root, true) {
                    Ok(res) => eprintln!(
                        "[traygent-debug] Hot-synced {:?}/{}@{} -> {}",
                        res.kind, res.id, res.active_version, res.install_dir
                    ),
                    Err(e) => eprintln!("[traygent-debug] Hot-sync failed: {e}"),
                }
            }
        }
        std::thread::sleep(Duration::from_millis(700));
    }
}

fn snapshot_dir_mtimes(dir: &Path) -> BTreeMap<PathBuf, (u64, u128)> {
    let mut map = BTreeMap::new();
    collect_mtimes(dir, &mut map);
    map
}

fn collect_mtimes(dir: &Path, out: &mut BTreeMap<PathBuf, (u64, u128)>) {
    let Ok(entries) = fs::read_dir(dir) else {
        return;
    };
    for entry in entries.flatten() {
        let p = entry.path();
        if p.is_dir() {
            collect_mtimes(&p, out);
        } else if let Ok(meta) = entry.metadata() {
            let mtime = meta
                .modified()
                .ok()
                .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
                .map(|d| d.as_millis())
                .unwrap_or(0);
            out.insert(p, (meta.len(), mtime));
        }
    }
}

/// Audit all installed components across all 4 kinds.
pub fn doctor_components(data_root: Option<&Path>) -> DoctorReport {
    let root = data_root
        .map(PathBuf::from)
        .unwrap_or_else(resolve_data_root);
    let installed = list_installed_components(Some(&root));
    let mut entries = Vec::new();
    let mut healthy = 0;

    for item in installed {
        let val = validate_package(Path::new(&item.install_dir), Some(&root));
        if val.ok {
            healthy += 1;
        }
        entries.push(DoctorEntry {
            kind: item.kind,
            id: item.id,
            version: item.active_version,
            ok: val.ok,
            errors: val.errors,
        });
    }

    let total = entries.len();
    let issues = total.saturating_sub(healthy);
    DoctorReport {
        ok: issues == 0,
        data_root: root.display().to_string(),
        total,
        healthy,
        issues,
        components: entries,
    }
}
