pub mod classify;
pub mod fallback;
pub mod route;

pub use fallback::{OfflineFallbackCause, fallback_decision};

use dock_protocol::{
    ApprovalAction, ApprovalOrigin, Decision, NormalizedEvent, RiskInfo, ToolCategory,
};
use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct PolicySnapshot {
    pub revision: u64,
    #[serde(default)]
    pub explicit_review_tools: Vec<String>,
    #[serde(default)]
    pub explicit_review_categories: Vec<ToolCategory>,
    #[serde(default)]
    pub review_unknown_tools: bool,
    #[serde(default)]
    pub antigravity_strict_review: bool,
}

impl Default for PolicySnapshot {
    fn default() -> Self {
        Self {
            revision: 1,
            explicit_review_tools: Vec::new(),
            explicit_review_categories: Vec::new(),
            review_unknown_tools: false,
            antigravity_strict_review: false,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Route {
    /// Immediate transparent delegation (0 cards, no user wait).
    Delegate,
    /// Observe status/telemetry only (no approval card, no user wait).
    Observe,
    /// Hard policy block (immediate deny, never offers approve button).
    PolicyDeny,
    /// Standard approval card.
    Review,
    /// High-risk approval requiring Hub two-phase review challenge.
    SensitiveReview,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PolicyEvaluation {
    pub risk: RiskInfo,
    pub route: Route,
    pub origin: Option<ApprovalOrigin>,
    pub allowed_actions: Vec<ApprovalAction>,
    pub default_fallback: Decision,
    pub policy_revision: u64,
}

pub fn evaluate(event: &NormalizedEvent, policy: &PolicySnapshot) -> PolicyEvaluation {
    let risk = classify::classify_risk(event);
    route::decide_route(event, policy, risk)
}

#[cfg(test)]
mod tests {
    use super::*;
    use dock_protocol::{
        AdapterKind, AgentKind, Capabilities, EventKind, NormalizedTool, RiskCode, RiskLevel,
    };

    fn make_ag_event(tool: NormalizedTool) -> NormalizedEvent {
        NormalizedEvent {
            event_id: "evt-1".into(),
            agent: AgentKind::Antigravity,
            adapter: AdapterKind::AntigravityV1,
            event_kind: EventKind::PreToolUse,
            session_id: "sess-1".into(),
            turn_id: None,
            native_call_id: Some("call-1".into()),
            workspace_root: Some(r"E:\Projects\Demo".into()),
            cwd: Some(r"E:\Projects\Demo".into()),
            project_label: Some("Demo".into()),
            tool: Some(tool),
            termination_reason: None,
            fully_idle: None,
            quota: None,
            session_origin: None,
            capabilities: Capabilities {
                can_approve_once: true,
                can_deny_once: true,
                can_require_native_prompt: true,
                can_require_fresh_native_prompt: true,
                approve_may_reprompt_natively: true,
                is_native_gate: false,
            },
        }
    }

    #[test]
    fn a01_a02_a12_low_risk_reads_and_searches_never_create_cards() {
        let policy = PolicySnapshot::default();
        let read_evt = make_ag_event(NormalizedTool {
            name: "read_file".into(),
            category: ToolCategory::Read,
            command: None,
            target_paths: vec![r"E:\Projects\Demo\src\main.rs".into()],
            questions: vec![],
            summary: Some(r"E:\Projects\Demo\src\main.rs".into()),
            is_mcp: false,
            bypass_sandbox: false,
            oversized: false,
            args_valid: true,
        });
        let search_evt = make_ag_event(NormalizedTool {
            name: "grep_search".into(),
            category: ToolCategory::Search,
            command: None,
            target_paths: vec![r"E:\Projects\Demo\src".into()],
            questions: vec![],
            summary: Some("TODO".into()),
            is_mcp: false,
            bypass_sandbox: false,
            oversized: false,
            args_valid: true,
        });

        let mut cards_created = 0;
        for _ in 0..1000 {
            let r1 = evaluate(&read_evt, &policy);
            assert_eq!(r1.route, Route::Delegate);
            assert_eq!(r1.risk.level, RiskLevel::Low);
            if matches!(r1.route, Route::Review | Route::SensitiveReview) {
                cards_created += 1;
            }
        }
        assert_eq!(cards_created, 0);

        let r2 = evaluate(&search_evt, &policy);
        assert_eq!(r2.route, Route::Delegate);
    }

    #[test]
    fn a03_a11_high_risk_overrides_read_whitelist() {
        let policy = PolicySnapshot::default();
        // Even read_file targeting sensitive path / outside workspace must escalate.
        let secret_read = make_ag_event(NormalizedTool {
            name: "read_file".into(),
            category: ToolCategory::Read,
            command: None,
            target_paths: vec![r"C:\Users\User\.ssh\id_rsa".into()],
            questions: vec![],
            summary: Some(r"C:\Users\User\.ssh\id_rsa".into()),
            is_mcp: false,
            bypass_sandbox: false,
            oversized: false,
            args_valid: true,
        });
        let eval = evaluate(&secret_read, &policy);
        assert_eq!(eval.risk.level, RiskLevel::High);
        assert!(eval.risk.requires_review);
        assert!(eval.risk.codes.contains(&RiskCode::SensitivePath));
        assert!(eval.risk.codes.contains(&RiskCode::OutsideWorkspace));
        assert_eq!(eval.route, Route::SensitiveReview);
    }

    #[test]
    fn hard_deny_blocks_system_wipe_even_on_native_gate() {
        let policy = PolicySnapshot::default();
        let mut evt = make_ag_event(NormalizedTool {
            name: "shell".into(),
            category: ToolCategory::Command,
            command: Some("rm -rf /".into()),
            target_paths: vec![],
            questions: vec![],
            summary: Some("rm -rf /".into()),
            is_mcp: false,
            bypass_sandbox: false,
            oversized: false,
            args_valid: true,
        });
        evt.capabilities.is_native_gate = true;
        let eval = evaluate(&evt, &policy);
        assert_eq!(eval.risk.level, RiskLevel::HardDeny);
        assert_eq!(eval.route, Route::PolicyDeny);
        assert!(!eval.allowed_actions.contains(&ApprovalAction::ApproveOnce));
    }

    #[test]
    fn a08_unknown_tool_does_not_auto_approve_or_spam() {
        let policy = PolicySnapshot::default();
        let evt = make_ag_event(NormalizedTool {
            name: "custom_mystery_tool".into(),
            category: ToolCategory::Unknown,
            command: None,
            target_paths: vec![],
            questions: vec![],
            summary: Some("custom_mystery_tool".into()),
            is_mcp: false,
            bypass_sandbox: false,
            oversized: false,
            args_valid: true,
        });
        let eval = evaluate(&evt, &policy);
        assert_eq!(eval.route, Route::Observe);
        assert_eq!(eval.default_fallback, Decision::Delegate);
    }

    #[test]
    fn antigravity_command_enters_review_and_question_stays_observe() {
        let policy = PolicySnapshot::default();
        let cmd_evt = make_ag_event(NormalizedTool {
            name: "run_command".into(),
            category: ToolCategory::Command,
            command: Some("cargo build".into()),
            target_paths: vec![],
            questions: vec![],
            summary: Some("cargo build".into()),
            is_mcp: false,
            bypass_sandbox: false,
            oversized: false,
            args_valid: true,
        });
        let eval = evaluate(&cmd_evt, &policy);
        assert_eq!(eval.route, Route::Review);
        assert_eq!(eval.default_fallback, Decision::RequireNativePrompt);
        assert!(eval.allowed_actions.contains(&ApprovalAction::ApproveOnce));
        assert!(eval.allowed_actions.contains(&ApprovalAction::DenyOnce));

        let q_evt = make_ag_event(NormalizedTool {
            name: "ask_question".into(),
            category: ToolCategory::Question,
            command: None,
            target_paths: vec![],
            questions: vec![],
            summary: Some("Choose option".into()),
            is_mcp: false,
            bypass_sandbox: false,
            oversized: false,
            args_valid: true,
        });
        let q_eval = evaluate(&q_evt, &policy);
        assert_eq!(q_eval.route, Route::Review);
        assert_eq!(q_eval.default_fallback, Decision::Delegate);
    }

    #[test]
    fn unc_path_and_oversized_payload_are_high_risk() {
        let policy = PolicySnapshot::default();
        let unc_evt = make_ag_event(NormalizedTool {
            name: "read_file".into(),
            category: ToolCategory::Read,
            command: None,
            target_paths: vec![r"\\fileserver\secret\doc.txt".into()],
            questions: vec![],
            summary: None,
            is_mcp: false,
            bypass_sandbox: false,
            oversized: false,
            args_valid: true,
        });
        let eval = evaluate(&unc_evt, &policy);
        assert_eq!(eval.risk.level, RiskLevel::High);
        assert!(eval.risk.codes.contains(&RiskCode::UncNetworkPath));

        let big_evt = make_ag_event(NormalizedTool {
            name: "write_file".into(),
            category: ToolCategory::FileWrite,
            command: None,
            target_paths: vec![r"E:\Projects\Demo\big.txt".into()],
            questions: vec![],
            summary: None,
            is_mcp: false,
            bypass_sandbox: false,
            oversized: true,
            args_valid: true,
        });
        let big_eval = evaluate(&big_evt, &policy);
        assert_eq!(big_eval.risk.level, RiskLevel::High);
        assert!(big_eval.risk.codes.contains(&RiskCode::OversizedPayload));
    }

    #[test]
    fn codex_passive_pre_tool_use_does_not_create_unsolicited_approvals() {
        let policy = PolicySnapshot::default();
        let codex_caps = Capabilities {
            can_approve_once: false,
            can_deny_once: true,
            can_require_native_prompt: false,
            can_require_fresh_native_prompt: false,
            approve_may_reprompt_natively: false,
            is_native_gate: false,
        };
        let outside_exec = NormalizedEvent {
            event_id: "evt-cx-1".into(),
            agent: AgentKind::Codex,
            adapter: AdapterKind::CodexV1,
            event_kind: EventKind::PreToolUse,
            session_id: "sess-cx".into(),
            turn_id: None,
            native_call_id: Some("call-cx-1".into()),
            workspace_root: Some(r"E:\Projects\Demo".into()),
            cwd: Some(r"E:\Projects\Demo".into()),
            project_label: Some("Demo".into()),
            tool: Some(NormalizedTool {
                name: "exec".into(),
                category: ToolCategory::Command,
                command: Some("cat ../other/file.txt".into()),
                target_paths: vec![r"C:\Temp\file.txt".into()],
                questions: vec![],
                summary: Some("cat ../other/file.txt".into()),
                is_mcp: false,
                bypass_sandbox: false,
                oversized: false,
                args_valid: false,
            }),
            termination_reason: None,
            fully_idle: None,
            quota: None,
            session_origin: None,
            capabilities: codex_caps,
        };
        let eval = evaluate(&outside_exec, &policy);
        assert_eq!(eval.route, Route::Observe);

        // Codex interactive questions on PreToolUse still enter Review.
        let mut question_evt = outside_exec.clone();
        question_evt.tool = Some(NormalizedTool {
            name: "request_user_input_async".into(),
            category: ToolCategory::Question,
            command: None,
            target_paths: vec![],
            questions: vec![],
            summary: Some("Choose option".into()),
            is_mcp: false,
            bypass_sandbox: false,
            oversized: false,
            args_valid: true,
        });
        assert_eq!(evaluate(&question_evt, &policy).route, Route::Review);

        // Codex PermissionRequest (native gate) still enters SensitiveReview for high-risk.
        let mut perm_evt = outside_exec;
        perm_evt.event_kind = EventKind::PermissionRequest;
        perm_evt.capabilities.is_native_gate = true;
        perm_evt.capabilities.can_approve_once = true;
        assert_eq!(evaluate(&perm_evt, &policy).route, Route::SensitiveReview);
    }

    #[test]
    fn antigravity_strict_review_intercepts_mcp_and_file_writes_but_keeps_reads_silent() {
        let mut policy = PolicySnapshot::default();
        let mcp_evt = make_ag_event(NormalizedTool {
            name: "mcp_custom_tool".into(),
            category: ToolCategory::Mcp,
            command: None,
            target_paths: vec![],
            questions: vec![],
            summary: Some("mcp_custom_tool".into()),
            is_mcp: true,
            bypass_sandbox: false,
            oversized: false,
            args_valid: true,
        });
        let write_evt = make_ag_event(NormalizedTool {
            name: "edit_file".into(),
            category: ToolCategory::FileWrite,
            command: None,
            target_paths: vec![r"E:\Projects\Demo\src\app.ts".into()],
            questions: vec![],
            summary: Some("edit src/app.ts".into()),
            is_mcp: false,
            bypass_sandbox: false,
            oversized: false,
            args_valid: true,
        });
        let read_evt = make_ag_event(NormalizedTool {
            name: "read_file".into(),
            category: ToolCategory::Read,
            command: None,
            target_paths: vec![r"E:\Projects\Demo\src\app.ts".into()],
            questions: vec![],
            summary: Some("read src/app.ts".into()),
            is_mcp: false,
            bypass_sandbox: false,
            oversized: false,
            args_valid: true,
        });

        assert_eq!(evaluate(&mcp_evt, &policy).route, Route::Observe);
        assert_eq!(evaluate(&write_evt, &policy).route, Route::Observe);

        policy.antigravity_strict_review = true;
        assert_eq!(evaluate(&mcp_evt, &policy).route, Route::Review);
        assert_eq!(evaluate(&write_evt, &policy).route, Route::Review);
        assert_eq!(evaluate(&read_evt, &policy).route, Route::Delegate);
    }
}
