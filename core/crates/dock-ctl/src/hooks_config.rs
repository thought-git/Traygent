use std::fs;
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};

use serde_json::{Value, json};

pub const TRAYGENT_HOOK_KEY: &str = "traygent";

pub fn render_antigravity_plugin_json() -> Value {
    json!({
        "name": "traygent",
        "version": "1.0.2",
        "description": "Traygent Windows 11 taskbar status and quick approval bridge"
    })
}

fn format_exe_arg(hook_exe: &Path) -> String {
    let exe = hook_exe.display().to_string();
    if exe.contains(' ') {
        format!("\"{exe}\"")
    } else {
        exe
    }
}

pub fn render_antigravity_hooks_json(hook_exe: &Path) -> Value {
    let exe = format_exe_arg(hook_exe);
    let pre_cmd = format!("{exe} --agent antigravity --timeout-ms 60000");
    let obs_cmd = format!("{exe} --agent antigravity --timeout-ms 5000");

    json!({
        TRAYGENT_HOOK_KEY: {
            "enabled": true,
            "SessionStart": [
                { "type": "command", "command": obs_cmd, "timeout": 5 }
            ],
            "PreInvocation": [
                { "type": "command", "command": obs_cmd, "timeout": 5 }
            ],
            "PostInvocation": [
                { "type": "command", "command": obs_cmd, "timeout": 5 }
            ],
            "PreToolUse": [
                {
                    "matcher": "*",
                    "hooks": [
                        { "type": "command", "command": pre_cmd, "timeout": 60 }
                    ]
                }
            ],
            "PostToolUse": [
                {
                    "matcher": "*",
                    "hooks": [
                        { "type": "command", "command": obs_cmd, "timeout": 5 }
                    ]
                }
            ],
            "Stop": [
                { "type": "command", "command": obs_cmd, "timeout": 5 }
            ]
        }
    })
}

pub fn render_codex_hooks_entries(hook_exe: &Path) -> Value {
    let exe = format_exe_arg(hook_exe);
    let perm_cmd = format!("{exe} --agent codex --timeout-ms 60000");
    let obs_cmd = format!("{exe} --agent codex --timeout-ms 5000");

    json!({
        "hooks": {
            "SessionStart": [
                {
                    "hooks": [
                        { "type": "command", "command": obs_cmd, "timeout": 10 }
                    ]
                }
            ],
            "UserPromptSubmit": [
                {
                    "hooks": [
                        { "type": "command", "command": obs_cmd, "timeout": 10 }
                    ]
                }
            ],
            "PermissionRequest": [
                {
                    "matcher": ".*",
                    "hooks": [
                        {
                            "type": "command",
                            "command": perm_cmd,
                            "timeout": 60,
                            "statusMessage": "Traygent waiting for confirmation"
                        }
                    ]
                }
            ],
            "PreToolUse": [
                {
                    "matcher": "^(request_user_input|request_user_input_async)$",
                    "hooks": [
                        { "type": "command", "command": perm_cmd, "timeout": 60 }
                    ]
                }
            ],
            "PostToolUse": [
                {
                    "matcher": ".*",
                    "hooks": [
                        { "type": "command", "command": obs_cmd, "timeout": 10 }
                    ]
                }
            ],
            "Stop": [
                {
                    "hooks": [
                        { "type": "command", "command": obs_cmd, "timeout": 10 }
                    ]
                }
            ]
        }
    })
}

pub fn render_dsh_claude_hooks_json(hook_exe: &Path) -> Value {
    let exe = hook_exe.display().to_string();
    let gate_cmd = format!("\"{exe}\" --agent dsh-claude --timeout-ms 60000");
    let obs_cmd = format!("\"{exe}\" --agent dsh-claude --timeout-ms 5000");

    json!({
        "hooks": {
            "PermissionRequest": [
                {
                    "hooks": [
                        { "type": "command", "command": gate_cmd, "timeout": 60 }
                    ]
                }
            ],
            "PreToolUse": [
                {
                    "hooks": [
                        { "type": "command", "command": gate_cmd, "timeout": 60 }
                    ]
                }
            ],
            "Stop": [
                {
                    "hooks": [
                        { "type": "command", "command": obs_cmd, "timeout": 5 }
                    ]
                }
            ]
        }
    })
}

/// Safely merge Traygent entries into an existing Codex-style hooks.json without clobbering user hooks.
pub fn merge_codex_hooks(existing: Option<&Value>, hook_exe: &Path) -> Value {
    let mut root = existing
        .and_then(Value::as_object)
        .cloned()
        .unwrap_or_default();
    let hooks_obj = root
        .entry("hooks")
        .or_insert_with(|| json!({}))
        .as_object_mut();

    let desired = render_codex_hooks_entries(hook_exe);
    if let (Some(target), Some(src)) = (hooks_obj, desired["hooks"].as_object()) {
        for (event_name, entries) in src {
            let list = target
                .entry(event_name.clone())
                .or_insert_with(|| json!([]))
                .as_array_mut();
            if let Some(arr) = list {
                // Remove prior traygent command entries before appending fresh ones.
                arr.retain(|item| !entry_mentions_dock_hook(item));
                if let Some(new_items) = entries.as_array() {
                    arr.extend(new_items.iter().cloned());
                }
            }
        }
    }
    Value::Object(root)
}

/// Remove only Traygent entries from a Codex-style hooks.json, preserving all other user hooks.
pub fn remove_codex_hooks(existing: &Value) -> Value {
    let mut root = existing.as_object().cloned().unwrap_or_default();
    if let Some(hooks_obj) = root.get_mut("hooks").and_then(Value::as_object_mut) {
        let mut empty_keys = Vec::new();
        for (k, v) in hooks_obj.iter_mut() {
            if let Some(arr) = v.as_array_mut() {
                arr.retain(|item| !entry_mentions_dock_hook(item));
                if arr.is_empty() {
                    empty_keys.push(k.clone());
                }
            }
        }
        for k in empty_keys {
            hooks_obj.remove(&k);
        }
    }
    Value::Object(root)
}

fn entry_mentions_dock_hook(v: &Value) -> bool {
    let s = v.to_string();
    s.contains("dock-hook") || s.contains("adapter-codex") || s.contains("adapter-antigravity")
}

/// Backup an existing file before writing a new version atomically via a sibling temp file.
pub fn write_with_backup(path: &Path, content: &str) -> std::io::Result<Option<PathBuf>> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent)?;
    }
    let backup = if path.exists() {
        let ts = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_secs())
            .unwrap_or(0);
        let bak_name = format!(
            "{}.traygent-{}.bak",
            path.file_name().unwrap_or_default().to_string_lossy(),
            ts
        );
        let bak_path = path.with_file_name(bak_name);
        fs::copy(path, &bak_path)?;
        Some(bak_path)
    } else {
        None
    };

    let tmp_path = path.with_extension("traygent.tmp");
    fs::write(&tmp_path, content)?;
    fs::rename(&tmp_path, path)?;
    Ok(backup)
}
