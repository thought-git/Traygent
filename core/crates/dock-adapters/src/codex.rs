use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};

use dock_protocol::{
    AdapterKind, AgentKind, Capabilities, Decision, EventKind, NormalizedEvent, QuotaKind,
    QuotaSnapshot, RiskLevel,
};
use serde_json::{Value, json};
use uuid::Uuid;

use crate::{
    AdapterError, AgentAdapter, FallbackContext, FallbackReason, HookOutput,
    sanitize::{extract_tool, parse_bounded_json, project_label_from_path},
};

pub struct CodexAdapter;

impl CodexAdapter {
    fn map_event_kind(name: Option<&str>) -> EventKind {
        match name.unwrap_or_default() {
            "SessionStart" | "session_start" | "UserPromptSubmit" | "user_prompt_submit" => {
                EventKind::SessionStart
            }
            "PreToolUse" | "pre_tool_use" => EventKind::PreToolUse,
            "PermissionRequest" | "permission_request" | "approval-requested" => {
                EventKind::PermissionRequest
            }
            "PostToolUse" | "post_tool_use" => EventKind::PostToolUse,
            "Stop" | "stop" | "SessionEnd" | "session_end" | "agent-turn-complete" => {
                EventKind::Stop
            }
            _ => EventKind::Unknown,
        }
    }

    fn caps_for_kind(kind: EventKind) -> Capabilities {
        match kind {
            EventKind::PermissionRequest => Capabilities {
                can_approve_once: true,
                can_deny_once: true,
                can_require_native_prompt: true,
                can_require_fresh_native_prompt: false,
                approve_may_reprompt_natively: false,
                is_native_gate: true,
            },
            EventKind::PreToolUse => Capabilities {
                can_approve_once: false,
                can_deny_once: true,
                can_require_native_prompt: false,
                can_require_fresh_native_prompt: false,
                approve_may_reprompt_natively: false,
                is_native_gate: false,
            },
            _ => Capabilities::default(),
        }
    }
}

impl AgentAdapter for CodexAdapter {
    fn kind(&self) -> AdapterKind {
        AdapterKind::CodexV1
    }

    fn parse(&self, input: &[u8]) -> Result<NormalizedEvent, AdapterError> {
        let val = parse_bounded_json(input)?;
        let obj = val.as_object().ok_or(AdapterError::InvalidJson)?;

        let event_kind = Self::map_event_kind(
            obj.get("hook_event_name")
                .or_else(|| obj.get("hookEventName"))
                .or_else(|| obj.get("event"))
                .and_then(Value::as_str),
        );

        let session_id = obj
            .get("session_id")
            .or_else(|| obj.get("sessionId"))
            .or_else(|| obj.get("thread_id"))
            .or_else(|| obj.get("threadId"))
            .and_then(Value::as_str)
            .filter(|s| !s.is_empty())
            .unwrap_or("unknown-session")
            .to_string();

        let cwd = obj
            .get("cwd")
            .and_then(Value::as_str)
            .map(ToString::to_string);
        let workspace_root = obj
            .get("workspace")
            .or_else(|| obj.get("workspace_root"))
            .or_else(|| obj.get("workspace_cwd"))
            .and_then(Value::as_str)
            .map(ToString::to_string)
            .or_else(|| {
                obj.get("workspace_roots")
                    .and_then(Value::as_array)
                    .and_then(|arr| arr.first())
                    .and_then(Value::as_str)
                    .map(ToString::to_string)
            })
            .or_else(|| cwd.clone());

        let project_label = workspace_root
            .as_deref()
            .or(cwd.as_deref())
            .and_then(project_label_from_path);

        let native_call_id = obj
            .get("call_id")
            .or_else(|| obj.get("tool_use_id"))
            .and_then(Value::as_str)
            .map(ToString::to_string);

        let tool_name = obj
            .get("tool_name")
            .or_else(|| obj.get("tool"))
            .and_then(Value::as_str);

        let tool = tool_name.map(|name| {
            let args = obj
                .get("tool_input")
                .or_else(|| obj.get("args"))
                .or_else(|| obj.get("input"));
            extract_tool(name, args)
        });

        let capabilities = Self::caps_for_kind(event_kind);
        let quota = obj
            .get("quota")
            .and_then(|q| serde_json::from_value::<QuotaSnapshot>(q.clone()).ok())
            .or_else(|| {
                if event_kind == EventKind::Stop {
                    read_codex_local_quota(&session_id)
                } else {
                    None
                }
            });

        Ok(NormalizedEvent {
            event_id: Uuid::new_v4().to_string(),
            agent: AgentKind::Codex,
            adapter: AdapterKind::CodexV1,
            event_kind,
            session_id,
            turn_id: obj
                .get("turn_id")
                .or_else(|| obj.get("turnId"))
                .and_then(Value::as_str)
                .map(ToString::to_string),
            native_call_id,
            workspace_root,
            cwd,
            project_label,
            tool,
            termination_reason: obj
                .get("stop_reason")
                .or_else(|| obj.get("reason"))
                .and_then(Value::as_str)
                .map(ToString::to_string),
            fully_idle: obj.get("fully_idle").and_then(Value::as_bool),
            quota,
            capabilities,
        })
    }

    fn capabilities(&self, event: &NormalizedEvent) -> Capabilities {
        Self::caps_for_kind(event.event_kind)
    }

    fn encode_decision(
        &self,
        event: &NormalizedEvent,
        decision: Decision,
    ) -> Result<HookOutput, AdapterError> {
        self.encode_decision_with_reason(event, decision, None)
    }

    fn encode_decision_with_reason(
        &self,
        event: &NormalizedEvent,
        decision: Decision,
        custom_reason: Option<&str>,
    ) -> Result<HookOutput, AdapterError> {
        let deny_msg = custom_reason
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .unwrap_or("Denied by Traygent");

        match event.event_kind {
            EventKind::PermissionRequest => match decision {
                Decision::Delegate | Decision::RequireNativePrompt => Ok(HookOutput::empty_ok()),
                Decision::ApproveOnce => Ok(HookOutput::json_ok(json!({
                    "hookSpecificOutput": {
                        "hookEventName": "PermissionRequest",
                        "decision": { "behavior": "allow" }
                    }
                }))),
                Decision::DenyOnce => Ok(HookOutput::json_ok(json!({
                    "hookSpecificOutput": {
                        "hookEventName": "PermissionRequest",
                        "decision": {
                            "behavior": "deny",
                            "message": deny_msg
                        }
                    }
                }))),
                Decision::RequireFreshNativePrompt => Err(AdapterError::UnsupportedDecision {
                    adapter: AdapterKind::CodexV1,
                    event: event.event_kind,
                    decision,
                }),
            },
            EventKind::PreToolUse => match decision {
                Decision::Delegate => Ok(HookOutput::empty_ok()),
                Decision::DenyOnce => Ok(HookOutput::json_ok(json!({
                    "hookSpecificOutput": {
                        "hookEventName": "PreToolUse",
                        "permissionDecision": "deny",
                        "permissionDecisionReason": deny_msg
                    }
                }))),
                _ => Err(AdapterError::UnsupportedDecision {
                    adapter: AdapterKind::CodexV1,
                    event: event.event_kind,
                    decision,
                }),
            },
            _ => {
                if decision == Decision::Delegate {
                    Ok(HookOutput::empty_ok())
                } else {
                    Err(AdapterError::UnsupportedDecision {
                        adapter: AdapterKind::CodexV1,
                        event: event.event_kind,
                        decision,
                    })
                }
            }
        }
    }

    fn fallback(&self, ctx: FallbackContext) -> HookOutput {
        match ctx.event_kind {
            EventKind::PermissionRequest => {
                if matches!(ctx.reason, FallbackReason::PolicyDenied)
                    || matches!(ctx.risk_level, Some(RiskLevel::HardDeny))
                {
                    HookOutput::json_ok(json!({
                        "hookSpecificOutput": {
                            "hookEventName": "PermissionRequest",
                            "decision": {
                                "behavior": "deny",
                                "message": "Blocked by Traygent safety policy"
                            }
                        }
                    }))
                } else {
                    // Delegate cleanly back to Codex's own native permission prompt.
                    HookOutput::empty_ok()
                }
            }
            EventKind::PreToolUse => {
                if matches!(ctx.reason, FallbackReason::PolicyDenied)
                    || matches!(ctx.risk_level, Some(RiskLevel::HardDeny))
                {
                    HookOutput::json_ok(json!({
                        "hookSpecificOutput": {
                            "hookEventName": "PreToolUse",
                            "permissionDecision": "deny",
                            "permissionDecisionReason": "Blocked by Traygent safety policy"
                        }
                    }))
                } else {
                    HookOutput::empty_ok()
                }
            }
            _ => HookOutput::empty_ok(),
        }
    }
}

/// Read the latest Codex subscription rate-limit snapshot (5h + 7d windows) from
/// Codex's local session rollout JSONL under `~/.codex/sessions/`.
/// Reads only the tail (<= 96 KiB) of the matching/newest rollout file — zero network calls.
fn read_codex_local_quota(session_id: &str) -> Option<QuotaSnapshot> {
    let home = std::env::var_os("USERPROFILE")
        .or_else(|| std::env::var_os("HOME"))
        .map(PathBuf::from)?;
    let sessions_root = home.join(".codex").join("sessions");
    if !sessions_root.is_dir() {
        return None;
    }

    let mut candidates: Vec<(std::time::SystemTime, PathBuf)> = Vec::new();
    collect_recent_rollout_files(&sessions_root, 0, &mut candidates);
    if candidates.is_empty() {
        return None;
    }

    // Prefer a file whose name contains the current session_id, then newest mtime first.
    let sid_clean = session_id.trim();
    let has_real_sid = !sid_clean.is_empty() && sid_clean != "unknown-session";
    candidates.sort_by(|a, b| {
        let a_match = has_real_sid
            && a.1
                .file_name()
                .and_then(|n| n.to_str())
                .is_some_and(|n| n.contains(sid_clean));
        let b_match = has_real_sid
            && b.1
                .file_name()
                .and_then(|n| n.to_str())
                .is_some_and(|n| n.contains(sid_clean));
        b_match.cmp(&a_match).then_with(|| b.0.cmp(&a.0))
    });

    for (_, path) in candidates.into_iter().take(6) {
        if let Some(q) = parse_codex_quota_from_rollout(&path) {
            return Some(q);
        }
    }
    None
}

fn collect_recent_rollout_files(
    dir: &Path,
    depth: usize,
    out: &mut Vec<(std::time::SystemTime, PathBuf)>,
) {
    if depth > 4 {
        return;
    }
    let Ok(entries) = std::fs::read_dir(dir) else {
        return;
    };
    let mut subdirs: Vec<(String, PathBuf)> = Vec::new();
    for entry in entries.flatten() {
        let path = entry.path();
        if path.is_dir() {
            if let Some(name) = path.file_name().and_then(|n| n.to_str()) {
                subdirs.push((name.to_string(), path));
            }
        } else if path
            .file_name()
            .and_then(|n| n.to_str())
            .is_some_and(|n| n.starts_with("rollout-") && n.ends_with(".jsonl"))
        {
            if let Ok(meta) = entry.metadata() {
                if let Ok(mtime) = meta.modified() {
                    out.push((mtime, path));
                }
            }
        }
    }
    // Descend newest YYYY/MM/DD directories first (at most 3 per level) to stay <2ms.
    subdirs.sort_by(|a, b| b.0.cmp(&a.0));
    for (_, sub) in subdirs.into_iter().take(3) {
        collect_recent_rollout_files(&sub, depth + 1, out);
    }
}

fn parse_codex_quota_from_rollout(path: &Path) -> Option<QuotaSnapshot> {
    let mut file = File::open(path).ok()?;
    let len = file.metadata().ok()?.len();
    let max_tail: u64 = 96 * 1024;
    let start = len.saturating_sub(max_tail);
    file.seek(SeekFrom::Start(start)).ok()?;
    let mut buf = Vec::with_capacity((len - start) as usize);
    file.read_to_end(&mut buf).ok()?;
    let text = String::from_utf8_lossy(&buf);

    for line in text.lines().rev() {
        if !line.contains("\"rate_limits\"") {
            continue;
        }
        if let Some(q) = parse_codex_rate_limits_line(line) {
            return Some(q);
        }
    }
    None
}

fn parse_codex_rate_limits_line(line: &str) -> Option<QuotaSnapshot> {
    let v: Value = serde_json::from_str(line).ok()?;
    let payload = v.get("payload");
    let rl = payload
        .and_then(|p| p.get("rate_limits"))
        .or_else(|| v.get("rate_limits"))?;

    let last_usage = payload
        .and_then(|p| p.get("info"))
        .and_then(|i| i.get("last_token_usage"));
    let turn_input_tokens = last_usage
        .and_then(|u| u.get("input_tokens"))
        .and_then(Value::as_u64);
    let turn_output_tokens = last_usage
        .and_then(|u| u.get("output_tokens"))
        .and_then(Value::as_u64);
    let turn_total_tokens = last_usage
        .and_then(|u| u.get("total_tokens"))
        .and_then(Value::as_u64)
        .or_else(|| match (turn_input_tokens, turn_output_tokens) {
            (Some(i), Some(o)) => Some(i.saturating_add(o)),
            _ => None,
        });

    let primary = rl.get("primary");
    let secondary = rl.get("secondary");

    let mut five_h_pct: Option<u8> = None;
    let mut five_h_reset: Option<u64> = None;
    let mut weekly_pct: Option<u8> = None;
    let mut weekly_reset: Option<u64> = None;

    for slot in [primary, secondary].into_iter().flatten() {
        let Some(used) = slot.get("used_percent").and_then(Value::as_f64) else {
            continue;
        };
        let rem = (100.0 - used).round().clamp(0.0, 100.0) as u8;
        let resets_at = slot.get("resets_at").and_then(Value::as_u64);
        let win_min = slot.get("window_minutes").and_then(Value::as_u64);
        match win_min {
            Some(m) if m <= 600 => {
                five_h_pct = Some(rem);
                five_h_reset = resets_at;
            }
            Some(m) if m >= 1440 => {
                weekly_pct = Some(rem);
                weekly_reset = resets_at;
            }
            _ => {
                if five_h_pct.is_none() {
                    five_h_pct = Some(rem);
                    five_h_reset = resets_at;
                } else if weekly_pct.is_none() {
                    weekly_pct = Some(rem);
                    weekly_reset = resets_at;
                }
            }
        }
    }

    let plan_type = rl
        .get("plan_type")
        .and_then(Value::as_str)
        .filter(|s| !s.is_empty())
        .map(ToString::to_string);

    if five_h_pct.is_some() || weekly_pct.is_some() {
        return Some(QuotaSnapshot {
            kind: QuotaKind::Subscription,
            five_hour_remaining_pct: five_h_pct,
            five_hour_resets_at: five_h_reset,
            weekly_remaining_pct: weekly_pct,
            weekly_resets_at: weekly_reset,
            currency: None,
            balance: None,
            plan_type,
            turn_input_tokens,
            turn_output_tokens,
            turn_total_tokens,
            turn_cost: None,
        });
    }

    if let Some(credits) = rl.get("credits") {
        if credits.get("has_credits").and_then(Value::as_bool) == Some(true) {
            if let Some(bal) = credits.get("balance").and_then(Value::as_str) {
                let trimmed = bal.trim();
                if !trimmed.is_empty() {
                    return Some(QuotaSnapshot {
                        kind: QuotaKind::ApiBalance,
                        five_hour_remaining_pct: None,
                        five_hour_resets_at: None,
                        weekly_remaining_pct: None,
                        weekly_resets_at: None,
                        currency: Some("USD".into()),
                        balance: Some(trimmed.to_string()),
                        plan_type,
                        turn_input_tokens,
                        turn_output_tokens,
                        turn_total_tokens,
                        turn_cost: None,
                    });
                }
            }
        }
    }

    None
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_codex_subscription_rate_limits() {
        let sample = r#"{"type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":107014,"output_tokens":715,"total_tokens":107729}},"rate_limits":{"primary":{"used_percent":33.0,"window_minutes":300,"resets_at":1797529671},"secondary":{"used_percent":6.0,"window_minutes":10080,"resets_at":1798078263},"plan_type":"plus"}}}"#;
        let q = parse_codex_rate_limits_line(sample).expect("quota parsed");
        assert_eq!(q.kind, QuotaKind::Subscription);
        assert_eq!(q.five_hour_remaining_pct, Some(67));
        assert_eq!(q.weekly_remaining_pct, Some(94));
        assert_eq!(q.plan_type.as_deref(), Some("plus"));
        assert_eq!(q.turn_input_tokens, Some(107014));
        assert_eq!(q.turn_output_tokens, Some(715));
        assert_eq!(q.turn_total_tokens, Some(107729));
    }
}
