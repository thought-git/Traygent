pub mod antigravity;
pub mod codex;
pub mod dsh_claude;
pub mod dsh_codex;
pub mod sanitize;

use dock_protocol::{AdapterKind, Capabilities, Decision, EventKind, NormalizedEvent, RiskLevel};
use thiserror::Error;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct HookOutput {
    pub exit_code: i32,
    pub stdout: Vec<u8>,
    pub stderr: Vec<u8>,
}

impl HookOutput {
    pub fn empty_ok() -> Self {
        Self {
            exit_code: 0,
            stdout: b"{}".to_vec(),
            stderr: Vec::new(),
        }
    }

    pub fn json_ok(json: serde_json::Value) -> Self {
        let bytes = serde_json::to_vec(&json).unwrap_or_else(|_| b"{}".to_vec());
        Self {
            exit_code: 0,
            stdout: bytes,
            stderr: Vec::new(),
        }
    }

    pub fn block_exit2(reason: &str) -> Self {
        Self {
            exit_code: 2,
            stdout: Vec::new(),
            stderr: reason.as_bytes().to_vec(),
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum FallbackReason {
    HubUnavailable,
    UiUnavailable,
    TransportTimeout,
    HookDeadlineExceeded,
    MalformedInput,
    OversizedInput,
    PolicyDenied,
    Overloaded,
}

#[derive(Debug, Clone, Copy)]
pub struct FallbackContext {
    pub event_kind: EventKind,
    pub risk_level: Option<RiskLevel>,
    pub capabilities: Capabilities,
    pub reason: FallbackReason,
}

#[derive(Debug, Error)]
pub enum AdapterError {
    #[error("input exceeds maximum allowed bytes")]
    InputTooLarge,

    #[error("invalid utf-8 input")]
    InvalidUtf8,

    #[error("invalid json payload")]
    InvalidJson,

    #[error("json nesting depth exceeded")]
    JsonTooDeep,

    #[error("unsupported decision {decision:?} for adapter {adapter:?} event {event:?}")]
    UnsupportedDecision {
        adapter: AdapterKind,
        event: EventKind,
        decision: Decision,
    },
}

pub trait AgentAdapter: Send + Sync {
    fn kind(&self) -> AdapterKind;

    fn parse(&self, input: &[u8]) -> Result<NormalizedEvent, AdapterError>;

    fn capabilities(&self, event: &NormalizedEvent) -> Capabilities;

    fn encode_decision(
        &self,
        event: &NormalizedEvent,
        decision: Decision,
    ) -> Result<HookOutput, AdapterError>;

    fn encode_decision_with_reason(
        &self,
        event: &NormalizedEvent,
        decision: Decision,
        custom_reason: Option<&str>,
    ) -> Result<HookOutput, AdapterError> {
        let _ = custom_reason;
        self.encode_decision(event, decision)
    }

    fn fallback(&self, ctx: FallbackContext) -> HookOutput;
}

pub fn adapter_for(kind: AdapterKind) -> Box<dyn AgentAdapter> {
    try_adapter_for(&kind).unwrap_or_else(|| Box::new(codex::CodexAdapter))
}

pub fn try_adapter_for(kind: &AdapterKind) -> Option<Box<dyn AgentAdapter>> {
    match kind {
        AdapterKind::AntigravityV1 => Some(Box::new(antigravity::AntigravityAdapter)),
        AdapterKind::CodexV1 => Some(Box::new(codex::CodexAdapter)),
        AdapterKind::DshClaudeV1 => Some(Box::new(dsh_claude::DshClaudeAdapter)),
        AdapterKind::DshCodexV1 => Some(Box::new(dsh_codex::DshCodexAdapter)),
        AdapterKind::Custom(_) => None,
    }
}

pub fn parse_adapter_cli_name(name: &str) -> Option<AdapterKind> {
    match name.trim().to_ascii_lowercase().as_str() {
        "antigravity" | "antigravity-v1" | "agy" => Some(AdapterKind::AntigravityV1),
        "codex" | "codex-v1" => Some(AdapterKind::CodexV1),
        "dsh-claude" | "dsh-claude-v1" | "deepseek-claude" => Some(AdapterKind::DshClaudeV1),
        "dsh-codex" | "dsh-codex-v1" | "deepseek-codex" => Some(AdapterKind::DshCodexV1),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use dock_protocol::{Decision, EventKind, RiskLevel, ToolCategory};

    #[test]
    fn a04_antigravity_outputs_strict_protojson() {
        let adapter = adapter_for(AdapterKind::AntigravityV1);
        let raw = br#"{
            "conversationId": "conv-1",
            "workspacePaths": ["E:\\Projects\\Demo"],
            "cwd": "E:\\Projects\\Demo",
            "hookEventName": "PreToolUse",
            "toolCall": {
                "id": "call-1",
                "name": "run_command",
                "args": { "CommandLine": "cargo test" }
            }
        }"#;
        let evt = adapter.parse(raw).unwrap();
        assert_eq!(evt.event_kind, EventKind::PreToolUse);
        assert_eq!(evt.tool.as_ref().unwrap().category, ToolCategory::Command);
        assert!(evt.capabilities.approve_may_reprompt_natively);

        let allow = adapter
            .encode_decision(&evt, Decision::ApproveOnce)
            .unwrap();
        let val: serde_json::Value = serde_json::from_slice(&allow.stdout).unwrap();
        assert_eq!(
            val,
            serde_json::json!({
                "decision": "allow",
                "permissionOverrides": ["command(cargo test)"]
            })
        );

        let ask = adapter
            .encode_decision(&evt, Decision::RequireNativePrompt)
            .unwrap();
        let ask_val: serde_json::Value = serde_json::from_slice(&ask.stdout).unwrap();
        assert_eq!(ask_val["decision"], "ask");

        let force = adapter
            .encode_decision(&evt, Decision::RequireFreshNativePrompt)
            .unwrap();
        let force_val: serde_json::Value = serde_json::from_slice(&force.stdout).unwrap();
        assert_eq!(force_val["decision"], "force_ask");
    }

    #[test]
    fn a05_codex_pre_tool_use_never_emits_ask() {
        let adapter = adapter_for(AdapterKind::CodexV1);
        let raw = br#"{
            "session_id": "sess-1",
            "hook_event_name": "PreToolUse",
            "cwd": "E:\\Projects\\Demo",
            "tool_name": "shell",
            "tool_input": { "command": "cargo test" }
        }"#;
        let evt = adapter.parse(raw).unwrap();
        assert_eq!(evt.event_kind, EventKind::PreToolUse);
        assert!(!evt.capabilities.can_require_native_prompt);
        assert!(!evt.capabilities.can_approve_once);
        assert!(evt.capabilities.can_deny_once);

        assert!(
            adapter
                .encode_decision(&evt, Decision::RequireNativePrompt)
                .is_err()
        );
        assert!(
            adapter
                .encode_decision(&evt, Decision::ApproveOnce)
                .is_err()
        );

        let deny = adapter.encode_decision(&evt, Decision::DenyOnce).unwrap();
        let val: serde_json::Value = serde_json::from_slice(&deny.stdout).unwrap();
        assert_eq!(val["hookSpecificOutput"]["hookEventName"], "PreToolUse");
        assert_eq!(val["hookSpecificOutput"]["permissionDecision"], "deny");
        assert!(
            !val["hookSpecificOutput"]["permissionDecisionReason"]
                .as_str()
                .unwrap_or_default()
                .is_empty()
        );
    }

    #[test]
    fn a06_codex_permission_request_supports_allow_deny_delegate() {
        let adapter = adapter_for(AdapterKind::CodexV1);
        let raw = br#"{
            "session_id": "sess-2",
            "hook_event_name": "PermissionRequest",
            "cwd": "E:\\Projects\\Demo",
            "tool_name": "shell",
            "tool_input": { "command": "npm run build" }
        }"#;
        let evt = adapter.parse(raw).unwrap();
        assert_eq!(evt.event_kind, EventKind::PermissionRequest);
        assert!(evt.capabilities.is_native_gate);
        assert!(evt.capabilities.can_approve_once);
        assert!(evt.capabilities.can_deny_once);

        let allow = adapter
            .encode_decision(&evt, Decision::ApproveOnce)
            .unwrap();
        let allow_val: serde_json::Value = serde_json::from_slice(&allow.stdout).unwrap();
        assert_eq!(
            allow_val["hookSpecificOutput"]["hookEventName"],
            "PermissionRequest"
        );
        assert_eq!(
            allow_val["hookSpecificOutput"]["decision"]["behavior"],
            "allow"
        );

        let deny = adapter
            .encode_decision_with_reason(&evt, Decision::DenyOnce, Some("Stop right there"))
            .unwrap();
        let deny_val: serde_json::Value = serde_json::from_slice(&deny.stdout).unwrap();
        assert_eq!(
            deny_val["hookSpecificOutput"]["decision"]["behavior"],
            "deny"
        );
        assert_eq!(
            deny_val["hookSpecificOutput"]["decision"]["message"],
            "Stop right there"
        );

        let delegate = adapter.encode_decision(&evt, Decision::Delegate).unwrap();
        assert_eq!(delegate.stdout, b"{}");
    }

    #[test]
    fn codex_user_prompt_submit_and_thread_id_fallback() {
        let adapter = adapter_for(AdapterKind::CodexV1);
        let raw = br#"{
            "thread_id": "thr-123",
            "hook_event_name": "UserPromptSubmit",
            "cwd": "E:\\Projects\\Demo",
            "workspace_roots": ["E:\\Projects\\Traygent"]
        }"#;
        let evt = adapter.parse(raw).unwrap();
        assert_eq!(evt.event_kind, EventKind::SessionStart);
        assert_eq!(evt.session_id, "thr-123");
        assert_eq!(evt.project_label.as_deref(), Some("Traygent"));
    }

    #[test]
    fn codex_request_user_input_async_parses_questions_and_encodes_reply() {
        let adapter = adapter_for(AdapterKind::CodexV1);
        let raw = r#"{
            "session_id": "01a29824-7c74-7e00-8bc6-a57d459594f4",
            "hook_event_name": "PreToolUse",
            "cwd": "C:\\Projects\\DemoWorkspace",
            "tool_name": "request_user_input_async",
            "tool_use_id": "call_123",
            "tool_input": {
                "questions": [
                    { "title": "选择默认视图？", "options": ["列表", "看板", "日历"] },
                    { "title": "起个名字", "options": null }
                ]
            }
        }"#
        .as_bytes();
        let evt = adapter.parse(raw).unwrap();
        let tool = evt.tool.as_ref().unwrap();
        assert_eq!(tool.category, ToolCategory::Question);
        assert_eq!(tool.questions.len(), 2);
        assert_eq!(tool.questions[0].question, "选择默认视图？");
        assert_eq!(tool.questions[0].options, vec!["列表", "看板", "日历"]);
        assert_eq!(tool.questions[1].question, "起个名字");
        assert!(tool.questions[1].options.is_empty());

        let reply = adapter
            .encode_decision_with_reason(&evt, Decision::DenyOnce, Some("A1: 列表\nA2: test"))
            .unwrap();
        let val: serde_json::Value = serde_json::from_slice(&reply.stdout).unwrap();
        assert_eq!(val["hookSpecificOutput"]["hookEventName"], "PreToolUse");
        assert_eq!(val["hookSpecificOutput"]["permissionDecision"], "deny");
        assert_eq!(
            val["hookSpecificOutput"]["permissionDecisionReason"],
            "A1: 列表\nA2: test"
        );
    }

    #[test]
    fn a07_dsh_claude_and_dsh_codex_differ_explicitly() {
        let claude = adapter_for(AdapterKind::DshClaudeV1);
        let codex = adapter_for(AdapterKind::DshCodexV1);
        let raw = br#"{
            "session_id": "dsh-1",
            "hook_event_name": "PreToolUse",
            "cwd": "E:\\Projects\\Demo",
            "tool_name": "bash",
            "tool_input": { "command": "pytest" }
        }"#;

        let e_claude = claude.parse(raw).unwrap();
        let e_codex = codex.parse(raw).unwrap();

        assert!(e_claude.capabilities.can_require_native_prompt);
        assert!(!e_codex.capabilities.can_require_native_prompt);
        assert!(
            claude
                .encode_decision(&e_claude, Decision::RequireNativePrompt)
                .is_ok()
        );
        assert!(
            codex
                .encode_decision(&e_codex, Decision::RequireNativePrompt)
                .is_err()
        );

        let deny = codex.encode_decision(&e_codex, Decision::DenyOnce).unwrap();
        assert_eq!(deny.exit_code, 2);
    }

    #[test]
    fn a09_malformed_json_never_panics_or_approves() {
        for kind in [
            AdapterKind::AntigravityV1,
            AdapterKind::CodexV1,
            AdapterKind::DshClaudeV1,
            AdapterKind::DshCodexV1,
        ] {
            let adapter = adapter_for(kind);
            assert!(adapter.parse(b"{not-valid-json").is_err());
            let fb = adapter.fallback(FallbackContext {
                event_kind: EventKind::PreToolUse,
                risk_level: None,
                capabilities: Capabilities::default(),
                reason: FallbackReason::MalformedInput,
            });
            let text = String::from_utf8_lossy(&fb.stdout);
            assert!(!text.contains("\"allow\""));
        }
    }

    #[test]
    fn antigravity_high_risk_fallback_requests_fresh_prompt() {
        let adapter = adapter_for(AdapterKind::AntigravityV1);
        let fb = adapter.fallback(FallbackContext {
            event_kind: EventKind::PreToolUse,
            risk_level: Some(RiskLevel::High),
            capabilities: Capabilities {
                can_require_fresh_native_prompt: true,
                ..Default::default()
            },
            reason: FallbackReason::HubUnavailable,
        });
        let val: serde_json::Value = serde_json::from_slice(&fb.stdout).unwrap();
        assert_eq!(val["decision"], "force_ask");
    }

    #[test]
    fn antigravity_bypass_sandbox_emits_unsandboxed_override() {
        let adapter = adapter_for(AdapterKind::AntigravityV1);
        let raw = br#"{
            "conversationId": "conv-2",
            "workspacePaths": ["E:\\Projects\\Demo"],
            "cwd": "E:\\Projects\\Demo",
            "hookEventName": "PreToolUse",
            "toolCall": {
                "id": "call-2",
                "name": "run_command",
                "args": { "CommandLine": "git status", "BypassSandbox": true }
            }
        }"#;
        let evt = adapter.parse(raw).unwrap();
        assert!(evt.tool.as_ref().unwrap().bypass_sandbox);

        let allow = adapter
            .encode_decision(&evt, Decision::ApproveOnce)
            .unwrap();
        let val: serde_json::Value = serde_json::from_slice(&allow.stdout).unwrap();
        assert_eq!(
            val,
            serde_json::json!({
                "decision": "allow",
                "permissionOverrides": ["command(git status)", "unsandboxed(git status)"]
            })
        );

        let deny = adapter.encode_decision(&evt, Decision::DenyOnce).unwrap();
        let deny_val: serde_json::Value = serde_json::from_slice(&deny.stdout).unwrap();
        assert!(deny_val.get("permissionOverrides").is_none());
    }

    #[test]
    fn antigravity_ask_question_parses_stringified_questions_and_encodes_custom_reply() {
        let adapter = adapter_for(AdapterKind::AntigravityV1);
        let raw = br#"{
            "conversationId": "conv-q1",
            "workspacePaths": ["E:\\Projects\\Demo"],
            "cwd": "E:\\Projects\\Demo",
            "hookEventName": "PreToolUse",
            "toolCall": {
                "id": "call-q1",
                "name": "ask_question",
                "args": {
                    "questions": "[{\"is_multi_select\":false,\"options\":[\"(Recommended) Option A\",\"Option B\"],\"question\":\"Choose one?\"}]"
                }
            }
        }"#;
        let evt = adapter.parse(raw).unwrap();
        let tool = evt.tool.as_ref().unwrap();
        assert_eq!(tool.category, ToolCategory::Question);
        assert_eq!(tool.questions.len(), 1);
        assert_eq!(tool.questions[0].question, "Choose one?");
        assert_eq!(tool.questions[0].options, vec!["(Recommended) Option A", "Option B"]);
        assert!(!tool.questions[0].is_multi_select);

        let reply = adapter
            .encode_decision_with_reason(&evt, Decision::DenyOnce, Some("A1: Option B"))
            .unwrap();
        let val: serde_json::Value = serde_json::from_slice(&reply.stdout).unwrap();
        assert_eq!(val["decision"], "deny");
        assert_eq!(val["reason"], "A1: Option B");
    }

    #[test]
    fn dsh_claude_ask_user_question_encodes_json_reply_and_project_label() {
        let adapter = adapter_for(AdapterKind::DshClaudeV1);
        let raw = br#"{
            "session_id": "dsh-sess-1",
            "project_label": "My DSH Chat",
            "hook_event_name": "PreToolUse",
            "tool_name": "ask_user_question",
            "tool_input": {
                "questions": [{
                    "question": "Pick backend?",
                    "options": [{"label": "Rust"}, {"label": "Go"}],
                    "multi_select": false
                }]
            }
        }"#;
        let evt = adapter.parse(raw).unwrap();
        assert_eq!(evt.project_label.as_deref(), Some("My DSH Chat"));
        let tool = evt.tool.as_ref().unwrap();
        assert_eq!(tool.category, ToolCategory::Question);
        assert_eq!(tool.questions.len(), 1);
        assert_eq!(tool.questions[0].options, vec!["Rust", "Go"]);

        let reply = adapter
            .encode_decision_with_reason(
                &evt,
                Decision::DenyOnce,
                Some(r#"{"dsh_answers":[{"index":0,"selected":["Rust"],"custom":""}]}"#),
            )
            .unwrap();
        assert_eq!(reply.exit_code, 0);
        let val: serde_json::Value = serde_json::from_slice(&reply.stdout).unwrap();
        assert_eq!(val["decision"], "deny");
        assert!(val["reason"].as_str().unwrap().contains("dsh_answers"));
    }
}
