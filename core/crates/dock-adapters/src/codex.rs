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

        let hook_event_raw = obj
            .get("hook_event_name")
            .or_else(|| obj.get("hookEventName"))
            .or_else(|| obj.get("event"))
            .and_then(Value::as_str);
        let event_kind = Self::map_event_kind(hook_event_raw);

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

        let turn_id = obj
            .get("turn_id")
            .or_else(|| obj.get("turnId"))
            .and_then(Value::as_str)
            .filter(|s| !s.is_empty())
            .map(ToString::to_string);

        let capabilities = Self::caps_for_kind(event_kind);
        let quota = obj
            .get("quota")
            .and_then(|q| serde_json::from_value::<QuotaSnapshot>(q.clone()).ok())
            .or_else(|| {
                if matches!(event_kind, EventKind::PreToolUse | EventKind::PostToolUse
                    | EventKind::PermissionRequest | EventKind::Stop) {
                    let transcript = obj.get("transcript_path").and_then(Value::as_str);
                    read_codex_local_quota(&session_id, transcript, turn_id.as_deref(), event_kind)
                } else {
                    None
                }
            });

        let session_origin = classify_codex_session_origin(
            obj,
            hook_event_raw,
            &session_id,
            turn_id.as_deref(),
            cwd.as_deref(),
            workspace_root.as_deref(),
        );

        Ok(NormalizedEvent {
            event_id: Uuid::new_v4().to_string(),
            agent: AgentKind::Codex,
            adapter: AdapterKind::CodexV1,
            event_kind,
            session_id,
            turn_id,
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
            session_origin,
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

fn resolve_codex_home_dir() -> Option<PathBuf> {
    std::env::var_os("CODEX_HOME")
        .filter(|v| !v.is_empty())
        .map(PathBuf::from)
        .or_else(|| {
            std::env::var_os("USERPROFILE")
                .or_else(|| std::env::var_os("HOME"))
                .map(|p| PathBuf::from(p).join(".codex"))
        })
}

fn is_path_under_codex_memories(path_str: &str, codex_home: &Path) -> bool {
    let norm = |p: &Path| {
        p.canonicalize()
            .unwrap_or_else(|_| p.to_path_buf())
            .to_string_lossy()
            .replace('/', "\\")
            .trim_end_matches('\\')
            .to_ascii_lowercase()
    };
    let target = norm(Path::new(path_str));
    for sub in ["memories", "memories_v2"] {
        let base = norm(&codex_home.join(sub));
        if target == base || target.starts_with(&format!("{base}\\")) {
            return true;
        }
    }
    false
}

/// Client kind and UserPromptSubmit are not proof of interactive use.
fn classify_codex_session_origin(
    obj: &serde_json::Map<String, Value>,
    hook_event_raw: Option<&str>,
    session_id: &str,
    turn_id: Option<&str>,
    cwd: Option<&str>,
    workspace_root: Option<&str>,
) -> Option<String> {
    let is_user_prompt = matches!(
        hook_event_raw.unwrap_or_default(),
        "UserPromptSubmit" | "user_prompt_submit"
    );

    let mut interactive = false;
    let mut client = false;
    for key in ["source", "session_source", "thread_source", "origin", "initiator"] {
        let Some(raw) = obj.get(key).and_then(Value::as_str) else { continue };
        match raw.trim().to_ascii_lowercase().as_str() {
            "memory" | "memories" | "memory_consolidation" | "internal_maintenance"
            | "maintenance" | "background_maintenance" | "system_maintenance" => {
                return Some("internal_maintenance".into());
            }
            "user" | "interactive" => interactive = true,
            "cli" | "desktop" => client = true,
            _ => {}
        }
    }
    if interactive { return Some("user".into()); }
    if let Some(home) = resolve_codex_home_dir() {
        let root = workspace_root.or(cwd);
        if root.is_some_and(|p| is_path_under_codex_memories(p, &home))
            || cwd.is_some_and(|p| is_path_under_codex_memories(p, &home))
        {
            // Only infer maintenance at the exact reserved root for ephemeral turns.
            // Recheck every event: a delayed rollout restores an interactive session.
            let reserved = home.join("memories_v2").canonicalize().ok();
            let same_root = |path: &str| reserved.is_some() &&
                Path::new(path).canonicalize().ok() == reserved;
            if root.is_some_and(same_root) && cwd.is_none_or(same_root)
                && let Ok(id) = Uuid::parse_str(session_id)
            {
                let sessions = home.join("sessions");
                let hint = obj.get("transcript_path").or_else(|| obj.get("transcriptPath"))
                    .and_then(Value::as_str).filter(|p| !p.is_empty()).map(Path::new);
                if sessions.read_dir().is_ok() {
                    if find_rollout(&sessions, &id.to_string(), hint).is_some() {
                        return Some("user".into());
                    }
                    // The Hub keeps confirmed user sessions sticky. Do not promote
                    // a generic startup event before the first identified turn.
                    if turn_id.is_none_or(|t| t.trim().is_empty()) {
                        return Some("unverified_memories".into());
                    }
                    if hint.is_none_or(|path| matches!(path.try_exists(), Ok(false))) {
                        return Some("internal_maintenance".into());
                    }
                }
            }
            if !is_user_prompt && !client { return Some("unverified_memories".into()); }
        }
    }
    if is_user_prompt || client { return Some("user".into()); }
    None
}

/// Read the latest Codex subscription rate-limit snapshot (5h + 7d windows) from
/// Codex's local session rollout JSONL under `~/.codex/sessions/`.
/// Reads only the tail (96 KiB -> 512 KiB) of the matching session rollout file — zero network calls.
fn read_codex_local_quota(
    session_id: &str,
    transcript: Option<&str>,
    expected_turn_id: Option<&str>,
    event_kind: EventKind,
) -> Option<QuotaSnapshot> {
    let id = Uuid::parse_str(session_id).ok()?.to_string();
    let root = resolve_codex_home_dir()?.join("sessions");
    let path = find_rollout(&root, &id, transcript.map(Path::new))?;
    parse_codex_quota_from_rollout(&path, expected_turn_id, event_kind == EventKind::Stop)
}

// Never substitute another conversation's latest quota. Prefer the hook path, then
// look in recent date directories without sorting or stat-ing unrelated files.
fn find_rollout(root: &Path, id: &str, hint: Option<&Path>) -> Option<PathBuf> {
    let suffix = format!("-{id}.jsonl");
    let matches = |p: &Path| p.file_name().and_then(|n| n.to_str())
        .is_some_and(|n| n.starts_with("rollout-") && n.ends_with(&suffix));
    if let Some(path) = hint.filter(|p| p.starts_with(root) && matches(p)) {
        if let (Ok(base), Ok(real)) = (root.canonicalize(), path.canonicalize()) {
            if real.starts_with(base) && matches(&real) && real.is_file() {
                return Some(real);
            }
        }
    }
    fn dates(root: &Path, limit: usize) -> Vec<PathBuf> {
        let mut dirs: Vec<_> = std::fs::read_dir(root).into_iter().flatten().flatten()
            .filter(|e| e.file_name().to_string_lossy().bytes().all(|b| b.is_ascii_digit())
                && e.file_type().is_ok_and(|t| t.is_dir()))
            .map(|e| e.path()).collect();
        dirs.sort_unstable_by(|a,b| b.cmp(a));
        dirs.truncate(limit);
        dirs
    }
    // Check up to 2 recent years, 3 recent months per year, and all days (<=31) in each month
    // so resumed conversations from earlier days/weeks are always found by exact session_id.
    for day in dates(root, 2)
        .iter()
        .flat_map(|y| dates(y, 3))
        .flat_map(|m| dates(&m, 31))
    {
        if let Ok(entries) = std::fs::read_dir(day) {
            for entry in entries.flatten() {
                let path = entry.path();
                if matches(&path) && entry.file_type().is_ok_and(|t| t.is_file()) {
                    return Some(path);
                }
            }
        }
    }
    None
}

enum TurnQuotaScan {
    Found(QuotaSnapshot),
    TurnBoundaryNoQuota,
    NotFoundInWindow,
}

fn parse_codex_quota_from_rollout(
    path: &Path,
    expected_turn_id: Option<&str>,
    is_stop: bool,
) -> Option<QuotaSnapshot> {
    let mut file = File::open(path).ok()?;
    let len = file.metadata().ok()?.len();
    for window in [96 * 1024u64, 512 * 1024u64] {
        let start = len.saturating_sub(window);
        file.seek(SeekFrom::Start(start)).ok()?;
        let mut buf = Vec::with_capacity((len - start) as usize);
        (&file).take(window).read_to_end(&mut buf).ok()?;
        let text = String::from_utf8_lossy(&buf);
        match scan_latest_turn_quota(&text, expected_turn_id, is_stop) {
            TurnQuotaScan::Found(q) => return Some(q),
            TurnQuotaScan::TurnBoundaryNoQuota => return None,
            TurnQuotaScan::NotFoundInWindow if start == 0 => return None,
            TurnQuotaScan::NotFoundInWindow => continue,
        }
    }
    None
}

#[cfg(test)]
fn latest_turn_quota(text: &str) -> Option<QuotaSnapshot> {
    match scan_latest_turn_quota(text, None, true) {
        TurnQuotaScan::Found(q) => Some(q),
        _ => None,
    }
}

fn scan_latest_turn_quota(
    text: &str,
    expected_turn_id: Option<&str>,
    is_stop: bool,
) -> TurnQuotaScan {
    let mut candidate: Option<QuotaSnapshot> = None;
    let mut seen_user_message_for_candidate = false;

    for line in text.lines().rev() {
        let maybe_boundary = line.contains("\"task_started\"")
            || line.contains("\"user_message\"")
            || line.contains("\"task_complete\"")
            || line.contains("\"turn_aborted\"");

        if maybe_boundary {
            if let Ok(v) = serde_json::from_str::<Value>(line) {
                let ptype = v.pointer("/payload/type").and_then(Value::as_str);
                let line_turn_id = v
                    .pointer("/payload/turn_id")
                    .or_else(|| v.pointer("/payload/turnId"))
                    .or_else(|| v.get("turn_id"))
                    .and_then(Value::as_str)
                    .filter(|s| !s.is_empty());

                match ptype {
                    Some("task_complete" | "turn_aborted") => {
                        // During an active non-Stop turn, any completed turn above us is an earlier turn:
                        // never cross a task_complete boundary to backfill an old quota.
                        if !is_stop {
                            return match candidate {
                                // Only return a candidate found AFTER this task_complete if turn_id wasn't required to be proven.
                                Some(q) if expected_turn_id.is_none() => TurnQuotaScan::Found(q),
                                _ => TurnQuotaScan::TurnBoundaryNoQuota,
                            };
                        }
                        // On Stop: if we already have a candidate found AFTER an earlier task_complete,
                        // or if this task_complete explicitly belongs to a different turn, stop here.
                        if let (Some(exp), Some(tid)) = (expected_turn_id, line_turn_id) {
                            if tid != exp {
                                return match candidate {
                                    Some(q) => TurnQuotaScan::Found(q),
                                    None => TurnQuotaScan::TurnBoundaryNoQuota,
                                };
                            }
                        } else if candidate.is_some() {
                            // A candidate already appeared after an earlier turn's task_complete.
                            return if expected_turn_id.is_none() {
                                TurnQuotaScan::Found(candidate.unwrap())
                            } else {
                                TurnQuotaScan::TurnBoundaryNoQuota
                            };
                        }
                    }
                    Some("task_started") => {
                        if let Some(q) = candidate {
                            return match (expected_turn_id, line_turn_id) {
                                (Some(exp), Some(tid)) if tid == exp => TurnQuotaScan::Found(q),
                                // When an expected turn_id is present, never accept a sample whose
                                // enclosing task_started has a different or missing turn_id.
                                (Some(_), _) => TurnQuotaScan::TurnBoundaryNoQuota,
                                // Legacy rollout & hook without turn_id: accept candidate.
                                (None, _) => TurnQuotaScan::Found(q),
                            };
                        }
                        return TurnQuotaScan::TurnBoundaryNoQuota;
                    }
                    Some("user_message") => {
                        if let Some(q) = candidate.as_ref() {
                            if expected_turn_id.is_none() {
                                return TurnQuotaScan::Found(q.clone());
                            }
                            if seen_user_message_for_candidate {
                                // Crossed a second user_message without finding matching task_started.
                                return TurnQuotaScan::TurnBoundaryNoQuota;
                            }
                            // Candidate appeared AFTER this user_message; keep scanning back to
                            // confirm the enclosing task_started belongs to expected_turn_id.
                            seen_user_message_for_candidate = true;
                            continue;
                        }
                        // Message boundary preserved: no sample exists after this user_message.
                        return TurnQuotaScan::TurnBoundaryNoQuota;
                    }
                    _ => {}
                }
            }
        }

        if candidate.is_none() && line.contains("\"rate_limits\"") {
            if let Some(q) = parse_codex_rate_limits_line(line) {
                if expected_turn_id.is_none() {
                    return TurnQuotaScan::Found(q);
                }
                // Hold candidate until we verify its enclosing task_started turn_id.
                candidate = Some(q);
            }
        }
    }

    // Reached start of window without finding a turn boundary.
    // If expected_turn_id was specified and we couldn't verify ownership, let the caller widen the window (NotFoundInWindow).
    if candidate.is_some() && expected_turn_id.is_none() {
        return TurnQuotaScan::Found(candidate.unwrap());
    }
    TurnQuotaScan::NotFoundInWindow
}

fn parse_codex_rate_limits_line(line: &str) -> Option<QuotaSnapshot> {
    let v: Value = serde_json::from_str(line).ok()?;
    let payload = v.get("payload");
    let rl = payload
        .and_then(|p| p.get("rate_limits"))
        .or_else(|| v.get("rate_limits"))?;

    if rl.get("limit_id").and_then(Value::as_str).is_some_and(|id| id != "codex") {
        return None;
    }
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
            sampled_at: v.get("timestamp").and_then(Value::as_str)
                .filter(|value| value.len() <= 40).map(str::to_owned),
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
                        sampled_at: None,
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
    fn live_quota_stops_at_turn_boundary_and_ignores_other_pools() {
        let old = r#"{"rate_limits":{"primary":{"used_percent":12}}}"#;
        let start = r#"{"payload":{"type":"task_started"}}"#;
        let fresh = r#"{"payload":{"rate_limits":{"limit_id":"codex","primary":{"used_percent":47}}}}"#;
        let other = r#"{"rate_limits":{"limit_id":"review","primary":{"used_percent":99}}}"#;
        assert!(latest_turn_quota(&format!("{old}\n{start}\n{other}")).is_none());
        let q = latest_turn_quota(&format!("{old}\n{start}\n{fresh}\n{other}")).unwrap();
        assert_eq!(q.five_hour_remaining_pct, Some(53));
    }

    #[test]
    fn rollout_is_scoped_to_session_even_with_wrong_hint() {
        let root = std::env::temp_dir().join(Uuid::new_v4().to_string());
        let day = root.join("2026/12/22");
        std::fs::create_dir_all(&day).unwrap();
        let id = Uuid::new_v4().to_string();
        let file = day.join(format!("rollout-date-{id}.jsonl"));
        std::fs::write(&file, "").unwrap();
        assert!(find_rollout(&root, "other", Some(&file)).is_none());
        assert_eq!(find_rollout(&root, &id, None), Some(file.clone()));
        std::fs::remove_file(file).unwrap();
        for dir in [day, root.join("2026/12"), root.join("2026"), root] {
            std::fs::remove_dir(dir).unwrap();
        }
    }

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
