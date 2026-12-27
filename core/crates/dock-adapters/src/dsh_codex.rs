use dock_protocol::{
    AdapterKind, AgentKind, Capabilities, Decision, EventKind, NormalizedEvent, RiskLevel,
};
use serde_json::Value;
use uuid::Uuid;

use crate::{
    AdapterError, AgentAdapter, FallbackContext, FallbackReason, HookOutput,
    sanitize::{extract_tool, parse_bounded_json, project_label_from_path},
};

/// DeepSeek Harness adapter using Codex hook bridge dialect.
/// Explicitly distinguishes lack of `ask` capability from `dsh-claude-v1`.
pub struct DshCodexAdapter;

impl DshCodexAdapter {
    fn map_event_kind(name: Option<&str>) -> EventKind {
        match name.unwrap_or_default() {
            "SessionStart" => EventKind::SessionStart,
            "PreToolUse" => EventKind::PreToolUse,
            "PostToolUse" => EventKind::PostToolUse,
            "Stop" => EventKind::Stop,
            _ => EventKind::Unknown,
        }
    }

    fn caps_for_kind(kind: EventKind) -> Capabilities {
        match kind {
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

impl AgentAdapter for DshCodexAdapter {
    fn kind(&self) -> AdapterKind {
        AdapterKind::DshCodexV1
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
            .get("workspace")
            .and_then(Value::as_str)
            .map(ToString::to_string)
            .or_else(|| cwd.clone());
        let project_label = workspace_root
            .as_deref()
            .or(cwd.as_deref())
            .and_then(project_label_from_path);

        let tool = obj
            .get("tool_name")
            .and_then(Value::as_str)
            .map(|name| extract_tool(name, obj.get("tool_input")));

        let capabilities = Self::caps_for_kind(event_kind);

        Ok(NormalizedEvent {
            event_id: Uuid::new_v4().to_string(),
            agent: AgentKind::DeepseekHarness,
            adapter: AdapterKind::DshCodexV1,
            event_kind,
            session_id,
            turn_id: None,
            native_call_id: obj
                .get("call_id")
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
        if event.event_kind != EventKind::PreToolUse {
            if decision == Decision::Delegate {
                return Ok(HookOutput::empty_ok());
            }
            return Err(AdapterError::UnsupportedDecision {
                adapter: AdapterKind::DshCodexV1,
                event: event.event_kind,
                decision,
            });
        }

        match decision {
            Decision::Delegate => Ok(HookOutput::empty_ok()),
            Decision::DenyOnce => Ok(HookOutput::block_exit2("Denied by Traygent")),
            _ => Err(AdapterError::UnsupportedDecision {
                adapter: AdapterKind::DshCodexV1,
                event: event.event_kind,
                decision,
            }),
        }
    }

    fn fallback(&self, ctx: FallbackContext) -> HookOutput {
        if ctx.event_kind != EventKind::PreToolUse {
            return HookOutput::empty_ok();
        }
        if matches!(ctx.reason, FallbackReason::PolicyDenied)
            || matches!(ctx.risk_level, Some(RiskLevel::HardDeny | RiskLevel::High))
        {
            return HookOutput::block_exit2(
                "Blocked by Traygent: high-risk operation on non-ask bridge",
            );
        }
        HookOutput::empty_ok()
    }
}
