use dock_protocol::{
    AdapterKind, AgentKind, Capabilities, Decision, EventKind, NormalizedEvent, RiskLevel,
    ToolCategory,
};
use serde_json::{Value, json};
use uuid::Uuid;

use crate::{
    AdapterError, AgentAdapter, FallbackContext, FallbackReason, HookOutput,
    sanitize::{extract_tool, parse_bounded_json, project_label_from_path},
};

/// DeepSeek Harness adapter using Claude Code hook bridge dialect.
pub struct DshClaudeAdapter;

impl DshClaudeAdapter {
    fn map_event_kind(name: Option<&str>) -> EventKind {
        match name.unwrap_or_default() {
            "SessionStart" => EventKind::SessionStart,
            "PreToolUse" => EventKind::PreToolUse,
            "PermissionRequest" => EventKind::PermissionRequest,
            "PostToolUse" => EventKind::PostToolUse,
            "Stop" => EventKind::Stop,
            _ => EventKind::Unknown,
        }
    }

    fn caps_for_kind(kind: EventKind) -> Capabilities {
        match kind {
            EventKind::PreToolUse | EventKind::PermissionRequest => Capabilities {
                can_approve_once: true,
                can_deny_once: true,
                can_require_native_prompt: true,
                can_require_fresh_native_prompt: false,
                approve_may_reprompt_natively: kind == EventKind::PreToolUse,
                is_native_gate: kind == EventKind::PermissionRequest,
            },
            _ => Capabilities::default(),
        }
    }
}

impl AgentAdapter for DshClaudeAdapter {
    fn kind(&self) -> AdapterKind {
        AdapterKind::DshClaudeV1
    }

    fn parse(&self, input: &[u8]) -> Result<NormalizedEvent, AdapterError> {
        let val = parse_bounded_json(input)?;
        let obj = val.as_object().ok_or(AdapterError::InvalidJson)?;

        let event_kind = Self::map_event_kind(
            obj.get("hook_event_name")
                .or_else(|| obj.get("event"))
                .and_then(Value::as_str),
        );
        let session_id = obj
            .get("session_id")
            .and_then(Value::as_str)
            .filter(|s| !s.is_empty())
            .unwrap_or("unknown-session")
            .to_string();
        let cwd = obj
            .get("cwd")
            .and_then(Value::as_str)
            .map(ToString::to_string);
        let workspace_root = obj
            .get("project_dir")
            .and_then(Value::as_str)
            .map(ToString::to_string)
            .or_else(|| cwd.clone());
        let project_label = obj
            .get("project_label")
            .and_then(Value::as_str)
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(|s| crate::sanitize::truncate_safe(s, 80))
            .or_else(|| {
                workspace_root
                    .as_deref()
                    .or(cwd.as_deref())
                    .and_then(project_label_from_path)
            });

        let tool = obj
            .get("tool_name")
            .and_then(Value::as_str)
            .map(|name| extract_tool(name, obj.get("tool_input")));

        let capabilities = Self::caps_for_kind(event_kind);

        Ok(NormalizedEvent {
            event_id: Uuid::new_v4().to_string(),
            agent: AgentKind::DeepseekHarness,
            adapter: AdapterKind::DshClaudeV1,
            event_kind,
            session_id,
            turn_id: obj.get("traygent_turn").and_then(Value::as_str)
                .and_then(|t| Uuid::parse_str(t).ok()).map(|id| id.to_string()),
            native_call_id: obj
                .get("tool_use_id")
                .and_then(Value::as_str)
                .map(ToString::to_string),
            workspace_root,
            cwd,
            project_label,
            tool,
            termination_reason: obj
                .get("reason")
                .and_then(Value::as_str)
                .map(ToString::to_string),
            fully_idle: None,
            quota: obj
                .get("quota")
                .and_then(|q| serde_json::from_value(q.clone()).ok()),
            session_origin: None,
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
        if !matches!(
            event.event_kind,
            EventKind::PreToolUse | EventKind::PermissionRequest
        ) {
            if decision == Decision::Delegate {
                return Ok(HookOutput::empty_ok());
            }
            return Err(AdapterError::UnsupportedDecision {
                adapter: AdapterKind::DshClaudeV1,
                event: event.event_kind,
                decision,
            });
        }

        match decision {
            Decision::Delegate => Ok(HookOutput::empty_ok()),
            Decision::ApproveOnce => Ok(HookOutput::json_ok(json!({ "decision": "allow" }))),
            Decision::DenyOnce => {
                if let Some(reason) = custom_reason.map(str::trim).filter(|s| !s.is_empty())
                    && event
                        .tool
                        .as_ref()
                        .is_some_and(|t| t.category == ToolCategory::Question)
                {
                    Ok(HookOutput::json_ok(json!({
                        "decision": "deny",
                        "reason": reason
                    })))
                } else {
                    Ok(HookOutput::block_exit2(
                        custom_reason
                            .map(str::trim)
                            .filter(|s| !s.is_empty())
                            .unwrap_or("Denied by Traygent"),
                    ))
                }
            }
            Decision::RequireNativePrompt => Ok(HookOutput::json_ok(json!({
                "decision": "ask",
                "reason": "Confirmation delegated to DeepSeek Harness"
            }))),
            Decision::RequireFreshNativePrompt => Err(AdapterError::UnsupportedDecision {
                adapter: AdapterKind::DshClaudeV1,
                event: event.event_kind,
                decision,
            }),
        }
    }

    fn fallback(&self, ctx: FallbackContext) -> HookOutput {
        if !matches!(
            ctx.event_kind,
            EventKind::PreToolUse | EventKind::PermissionRequest
        ) {
            return HookOutput::empty_ok();
        }
        if matches!(ctx.reason, FallbackReason::PolicyDenied)
            || matches!(ctx.risk_level, Some(RiskLevel::HardDeny))
        {
            return HookOutput::block_exit2("Blocked by Traygent safety policy");
        }
        if matches!(ctx.risk_level, Some(RiskLevel::High))
            || matches!(ctx.reason, FallbackReason::OversizedInput)
        {
            return HookOutput::json_ok(json!({
                "decision": "ask",
                "reason": "High-risk fallback to DeepSeek Harness"
            }));
        }
        HookOutput::empty_ok()
    }
}
