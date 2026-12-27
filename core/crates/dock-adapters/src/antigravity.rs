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

pub struct AntigravityAdapter;

impl AntigravityAdapter {
    fn map_event_kind(name: Option<&str>) -> EventKind {
        match name.unwrap_or_default() {
            "SessionStart" => EventKind::SessionStart,
            "PreToolUse" => EventKind::PreToolUse,
            "PostToolUse" => EventKind::PostToolUse,
            "PreInvocation" => EventKind::PreInvocation,
            "PostInvocation" => EventKind::PostInvocation,
            "Stop" => EventKind::Stop,
            _ => EventKind::Unknown,
        }
    }

    fn caps_for_kind(kind: EventKind) -> Capabilities {
        match kind {
            EventKind::PreToolUse => Capabilities {
                can_approve_once: true,
                can_deny_once: true,
                can_require_native_prompt: true,
                can_require_fresh_native_prompt: true,
                approve_may_reprompt_natively: true,
                is_native_gate: false,
            },
            _ => Capabilities::default(),
        }
    }

    /// Build narrow, single-call temporary `permissionOverrides` grants per Antigravity's
    /// documented `PreToolUse` hook contract so user-confirmed actions proceed directly
    /// without triggering a redundant native confirmation prompt.
    fn build_permission_overrides(event: &NormalizedEvent) -> Vec<String> {
        let Some(tool) = &event.tool else {
            return Vec::new();
        };
        let mut overrides = Vec::new();
        let mut push_unique = |rule: String| {
            if !overrides.contains(&rule) {
                overrides.push(rule);
            }
        };

        match tool.category {
            ToolCategory::Command => {
                if let Some(cmd) = tool.command.as_deref().map(str::trim)
                    && !cmd.is_empty()
                    && cmd.len() <= 2048
                    && !cmd.contains('\n')
                    && !cmd.contains('\r')
                    && !cmd.contains("[REDACTED]")
                {
                    push_unique(format!("command({cmd})"));
                    if tool.bypass_sandbox {
                        push_unique(format!("unsandboxed({cmd})"));
                    }
                }
            }
            ToolCategory::Read => {
                for p in tool.target_paths.iter().take(8) {
                    let trimmed = p.trim();
                    if !trimmed.is_empty() && !trimmed.contains('\n') && !trimmed.contains('\r') {
                        push_unique(format!("read_file({trimmed})"));
                    }
                }
            }
            ToolCategory::FileWrite | ToolCategory::FileDelete => {
                for p in tool.target_paths.iter().take(8) {
                    let trimmed = p.trim();
                    if !trimmed.is_empty() && !trimmed.contains('\n') && !trimmed.contains('\r') {
                        push_unique(format!("write_file({trimmed})"));
                    }
                }
            }
            ToolCategory::Mcp => {
                let trimmed = tool.name.trim();
                if !trimmed.is_empty() && !trimmed.contains('\n') && !trimmed.contains('\r') {
                    push_unique(format!("mcp({trimmed})"));
                }
            }
            _ => {}
        }
        overrides
    }
}

impl AgentAdapter for AntigravityAdapter {
    fn kind(&self) -> AdapterKind {
        AdapterKind::AntigravityV1
    }

    fn parse(&self, input: &[u8]) -> Result<NormalizedEvent, AdapterError> {
        let val = parse_bounded_json(input)?;
        let obj = val.as_object().ok_or(AdapterError::InvalidJson)?;

        let event_kind = Self::map_event_kind(obj.get("hookEventName").and_then(Value::as_str));
        let session_id = obj
            .get("conversationId")
            .and_then(Value::as_str)
            .filter(|s| !s.is_empty())
            .unwrap_or("unknown-session")
            .to_string();

        let workspace_root = obj
            .get("workspacePaths")
            .and_then(Value::as_array)
            .and_then(|arr| arr.first())
            .and_then(Value::as_str)
            .map(ToString::to_string);

        let cwd = obj
            .get("cwd")
            .and_then(Value::as_str)
            .map(ToString::to_string);
        let project_label = workspace_root
            .as_deref()
            .or(cwd.as_deref())
            .and_then(project_label_from_path);

        let (native_call_id, tool) =
            if let Some(tc) = obj.get("toolCall").and_then(Value::as_object) {
                let call_id = tc
                    .get("id")
                    .and_then(Value::as_str)
                    .map(ToString::to_string);
                let name = tc.get("name").and_then(Value::as_str).unwrap_or("unknown");
                let extracted = extract_tool(name, tc.get("args"));
                (call_id, Some(extracted))
            } else {
                (None, None)
            };

        let termination_reason = obj
            .get("terminationReason")
            .and_then(Value::as_str)
            .map(ToString::to_string);
        let fully_idle = obj.get("fullyIdle").and_then(Value::as_bool);

        let capabilities = Self::caps_for_kind(event_kind);

        Ok(NormalizedEvent {
            event_id: Uuid::new_v4().to_string(),
            agent: AgentKind::Antigravity,
            adapter: AdapterKind::AntigravityV1,
            event_kind,
            session_id,
            turn_id: obj
                .get("stepIdx")
                .and_then(Value::as_u64)
                .map(|n| n.to_string()),
            native_call_id,
            workspace_root,
            cwd,
            project_label,
            tool,
            termination_reason,
            fully_idle,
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
        if event.event_kind != EventKind::PreToolUse {
            if decision == Decision::Delegate {
                return Ok(HookOutput::empty_ok());
            }
            return Err(AdapterError::UnsupportedDecision {
                adapter: AdapterKind::AntigravityV1,
                event: event.event_kind,
                decision,
            });
        }

        // Strict protojson schema for Antigravity PreToolUse hooks: only known camelCase keys.
        let out = match decision {
            Decision::Delegate => HookOutput::empty_ok(),
            Decision::ApproveOnce => {
                let overrides = Self::build_permission_overrides(event);
                if overrides.is_empty() {
                    HookOutput::json_ok(json!({ "decision": "allow" }))
                } else {
                    HookOutput::json_ok(json!({
                        "decision": "allow",
                        "permissionOverrides": overrides
                    }))
                }
            }
            Decision::DenyOnce => {
                let reason = custom_reason
                    .map(str::trim)
                    .filter(|s| !s.is_empty())
                    .unwrap_or("Blocked by Traygent");
                HookOutput::json_ok(json!({
                    "decision": "deny",
                    "reason": reason
                }))
            }
            Decision::RequireNativePrompt => HookOutput::json_ok(json!({
                "decision": "ask",
                "reason": "Confirmation delegated to Antigravity"
            })),
            Decision::RequireFreshNativePrompt => HookOutput::json_ok(json!({
                "decision": "force_ask",
                "reason": "High-risk operation requires explicit confirmation"
            })),
        };
        Ok(out)
    }

    fn fallback(&self, ctx: FallbackContext) -> HookOutput {
        if ctx.event_kind != EventKind::PreToolUse {
            return HookOutput::empty_ok();
        }
        match ctx.reason {
            FallbackReason::PolicyDenied => HookOutput::json_ok(json!({
                "decision": "deny",
                "reason": "Blocked by Traygent safety policy"
            })),
            FallbackReason::MalformedInput => HookOutput::empty_ok(),
            FallbackReason::OversizedInput => HookOutput::json_ok(json!({
                "decision": "force_ask",
                "reason": "Payload too large for Traygent quick review"
            })),
            _ => match ctx.risk_level {
                Some(RiskLevel::HardDeny) => HookOutput::json_ok(json!({
                    "decision": "deny",
                    "reason": "High-risk command denied by Traygent policy"
                })),
                Some(RiskLevel::High) => HookOutput::json_ok(json!({
                    "decision": "force_ask",
                    "reason": "High-risk operation requires explicit confirmation"
                })),
                _ => HookOutput::empty_ok(),
            },
        }
    }
}
