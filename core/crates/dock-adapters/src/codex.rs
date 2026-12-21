use dock_protocol::{
    AdapterKind, AgentKind, Capabilities, Decision, EventKind, NormalizedEvent, RiskLevel,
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
