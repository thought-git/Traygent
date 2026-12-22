use dock_protocol::{ApprovalOrigin, Decision, EventKind, NormalizedEvent, RiskInfo, RiskLevel};

use crate::{PolicyEvaluation, PolicySnapshot, Route};

pub fn decide_route(
    event: &NormalizedEvent,
    policy: &PolicySnapshot,
    risk: RiskInfo,
) -> PolicyEvaluation {
    let is_tool_gate_event = matches!(
        event.event_kind,
        EventKind::PreToolUse | EventKind::PermissionRequest
    );

    if !is_tool_gate_event {
        return PolicyEvaluation {
            risk,
            route: Route::Observe,
            origin: None,
            allowed_actions: Vec::new(),
            default_fallback: Decision::Delegate,
            policy_revision: policy.revision,
        };
    }

    // Hard deny always wins, even on NativeGate or whitelisted tool names.
    if risk.level == RiskLevel::HardDeny {
        return PolicyEvaluation {
            risk,
            route: Route::PolicyDeny,
            origin: Some(if event.capabilities.is_native_gate {
                ApprovalOrigin::NativeGate
            } else {
                ApprovalOrigin::ExtraGate
            }),
            allowed_actions: Vec::new(),
            default_fallback: if event.capabilities.can_deny_once {
                Decision::DenyOnce
            } else {
                Decision::Delegate
            },
            policy_revision: policy.revision,
        };
    }

    // High-risk operations take precedence over read whitelists and NativeGate normal routing,
    // EXCEPT on passive observe-only PreToolUse hooks (like Codex PreToolUse, where is_native_gate=false
    // and can_approve_once=false): those hosts decide approvals via PermissionRequest, so intercepting
    // normal/auto-approved PreToolUse calls here would create unsolicited confirmations that the host
    // itself never asked for.
    let is_passive_pre_tool_hook = event.event_kind == EventKind::PreToolUse
        && !event.capabilities.is_native_gate
        && !event.capabilities.can_approve_once;
    let is_question_tool = event
        .tool
        .as_ref()
        .is_some_and(|t| t.category == dock_protocol::ToolCategory::Question);

    if risk.level == RiskLevel::High && (!is_passive_pre_tool_hook || is_question_tool) {
        let origin = if event.capabilities.is_native_gate {
            ApprovalOrigin::NativeGate
        } else {
            ApprovalOrigin::ExtraGate
        };
        let fallback = high_risk_fallback_decision(event);
        let allowed_actions = event.capabilities.allowed_actions(true);
        return PolicyEvaluation {
            risk,
            route: Route::SensitiveReview,
            origin: Some(origin),
            allowed_actions,
            default_fallback: fallback,
            policy_revision: policy.revision,
        };
    }

    // NativeGate (e.g., Codex PermissionRequest) always enters approval queue.
    if event.capabilities.is_native_gate {
        return PolicyEvaluation {
            risk,
            route: Route::Review,
            origin: Some(ApprovalOrigin::NativeGate),
            allowed_actions: event.capabilities.allowed_actions(true),
            default_fallback: Decision::Delegate,
            policy_revision: policy.revision,
        };
    }

    // Explicit user-configured extra review rules.
    if matches_explicit_review(event, policy) {
        return PolicyEvaluation {
            risk,
            route: Route::Review,
            origin: Some(ApprovalOrigin::ExtraGate),
            allowed_actions: event.capabilities.allowed_actions(true),
            default_fallback: extra_gate_fallback_decision(event),
            policy_revision: policy.revision,
        };
    }

    // Verified low-risk in-workspace read/search -> silent immediate delegation (0 cards).
    if risk.level == RiskLevel::Low {
        return PolicyEvaluation {
            risk,
            route: Route::Delegate,
            origin: None,
            allowed_actions: Vec::new(),
            default_fallback: Decision::Delegate,
            policy_revision: policy.revision,
        };
    }

    // Interactive Question tools enter the Review queue whenever the adapter can
    // reply via DenyOnce (carrying the user's answer in custom_reason) and delegate
    // cleanly to native UI on offline/timeout/skip (Antigravity PreToolUse, Codex
    // PreToolUse request_user_input*, DSH Claude).
    if event.capabilities.can_deny_once
        && event
            .tool
            .as_ref()
            .is_some_and(|t| t.category == dock_protocol::ToolCategory::Question)
    {
        return PolicyEvaluation {
            risk,
            route: Route::Review,
            origin: Some(ApprovalOrigin::ExtraGate),
            allowed_actions: event.capabilities.allowed_actions(true),
            default_fallback: Decision::Delegate,
            policy_revision: policy.revision,
        };
    }

    // Shell commands enter the standard approval card queue while in-workspace file edits
    // and unknown tools remain Observe unless high-risk.
    if event.capabilities.can_approve_once
        && event
            .tool
            .as_ref()
            .is_some_and(|t| t.category == dock_protocol::ToolCategory::Command)
    {
        return PolicyEvaluation {
            risk,
            route: Route::Review,
            origin: Some(ApprovalOrigin::ExtraGate),
            allowed_actions: event.capabilities.allowed_actions(true),
            default_fallback: extra_gate_fallback_decision(event),
            policy_revision: policy.revision,
        };
    }

    // Optional Antigravity strict interception: route in-workspace FileWrite / FileDelete / MCP / Unknown
    // calls to the flyout (keeping low-risk Read/Search silent) so Auto-permission reviews don't bypass Traygent.
    if policy.antigravity_strict_review
        && event.agent == dock_protocol::AgentKind::Antigravity
        && event.capabilities.can_approve_once
        && event.tool.as_ref().is_some_and(|t| {
            t.is_mcp
                || matches!(
                    t.category,
                    dock_protocol::ToolCategory::FileWrite
                        | dock_protocol::ToolCategory::FileDelete
                        | dock_protocol::ToolCategory::Mcp
                        | dock_protocol::ToolCategory::Unknown
                )
        })
    {
        return PolicyEvaluation {
            risk,
            route: Route::Review,
            origin: Some(ApprovalOrigin::ExtraGate),
            allowed_actions: event.capabilities.allowed_actions(true),
            default_fallback: extra_gate_fallback_decision(event),
            policy_revision: policy.revision,
        };
    }

    // Unknown/normal PreToolUse: do not auto-spam or auto-grant extra authority unless opted in.
    if policy.review_unknown_tools
        && event
            .tool
            .as_ref()
            .is_some_and(|t| t.category == dock_protocol::ToolCategory::Unknown || t.is_mcp)
    {
        return PolicyEvaluation {
            risk,
            route: Route::Review,
            origin: Some(ApprovalOrigin::ExtraGate),
            allowed_actions: event.capabilities.allowed_actions(true),
            default_fallback: Decision::Delegate,
            policy_revision: policy.revision,
        };
    }

    PolicyEvaluation {
        risk,
        route: Route::Observe,
        origin: None,
        allowed_actions: Vec::new(),
        default_fallback: Decision::Delegate,
        policy_revision: policy.revision,
    }
}

fn matches_explicit_review(event: &NormalizedEvent, policy: &PolicySnapshot) -> bool {
    let Some(tool) = &event.tool else {
        return false;
    };
    if policy.explicit_review_categories.contains(&tool.category) {
        return true;
    }
    let name_lower = tool.name.to_ascii_lowercase();
    policy
        .explicit_review_tools
        .iter()
        .any(|t| t.to_ascii_lowercase() == name_lower)
}

fn extra_gate_fallback_decision(event: &NormalizedEvent) -> Decision {
    if event.capabilities.can_require_native_prompt {
        Decision::RequireNativePrompt
    } else {
        Decision::Delegate
    }
}

fn high_risk_fallback_decision(event: &NormalizedEvent) -> Decision {
    if event.capabilities.can_require_fresh_native_prompt {
        Decision::RequireFreshNativePrompt
    } else if event.capabilities.can_require_native_prompt {
        Decision::RequireNativePrompt
    } else if event.capabilities.can_deny_once {
        Decision::DenyOnce
    } else {
        Decision::Delegate
    }
}
