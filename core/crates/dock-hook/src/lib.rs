pub mod input;
mod task_control;
pub mod output;
pub mod transport;
pub mod watchdog;

use dock_adapters::{AdapterError, FallbackContext, FallbackReason, HookOutput, adapter_for};
use dock_ipc::{Deadline, PipeRole, pipe_path};
use dock_policy::{OfflineFallbackCause, PolicySnapshot, evaluate, fallback_decision};
use dock_protocol::{AdapterKind, Capabilities, EventKind, HookSubmitPayload};

#[derive(Debug, Clone)]
pub struct HookRunConfig {
    pub adapter: AdapterKind,
    pub pipe_scope: String,
    pub host_timeout_ms: u64,
    pub connect_timeout_ms: u64,
    pub ack_timeout_ms: u64,
    pub stdin_timeout_ms: u64,
}

impl HookRunConfig {
    pub fn for_adapter(adapter: AdapterKind) -> Self {
        Self {
            adapter,
            pipe_scope: dock_ipc::default_logon_scope(),
            host_timeout_ms: 30_000,
            connect_timeout_ms: 100,
            ack_timeout_ms: 200,
            stdin_timeout_ms: 1_500,
        }
    }

    pub fn compute_deadlines(&self) -> (Deadline, Deadline) {
        let reserve = if self.host_timeout_ms >= 5_000 {
            2_000
        } else {
            (self.host_timeout_ms / 5).max(50)
        };
        let hard_ms = self.host_timeout_ms.saturating_sub(reserve).max(50);
        let return_margin = if hard_ms >= 3_000 { 1_000 } else { hard_ms / 4 };
        let hub_ms = hard_ms.saturating_sub(return_margin).max(30);
        (Deadline::after_ms(hard_ms), Deadline::after_ms(hub_ms))
    }
}

/// Core pure execution pipeline (can be tested in-process or via CLI main with watchdog).
pub fn execute_hook_bytes(
    cfg: &HookRunConfig,
    raw_input: Result<Vec<u8>, input::StdinReadError>,
    hard_deadline: Deadline,
    hub_deadline: Deadline,
    watchdog_slot: Option<&watchdog::WatchdogHandle>,
) -> HookOutput {
    let adapter = adapter_for(cfg.adapter.clone());

    let bytes = match raw_input {
        Ok(b) => b,
        Err(input::StdinReadError::TooLarge) => {
            return adapter.fallback(FallbackContext {
                event_kind: EventKind::PreToolUse,
                risk_level: None,
                capabilities: Capabilities::default(),
                reason: FallbackReason::OversizedInput,
            });
        }
        Err(input::StdinReadError::Timeout) => {
            return adapter.fallback(FallbackContext {
                event_kind: EventKind::PreToolUse,
                risk_level: None,
                capabilities: Capabilities::default(),
                reason: FallbackReason::HookDeadlineExceeded,
            });
        }
        Err(input::StdinReadError::Io) => {
            return adapter.fallback(FallbackContext {
                event_kind: EventKind::PreToolUse,
                risk_level: None,
                capabilities: Capabilities::default(),
                reason: FallbackReason::MalformedInput,
            });
        }
    };

    let mut event = match adapter.parse(&bytes) {
        Ok(ev) => ev,
        Err(AdapterError::InputTooLarge) => {
            return adapter.fallback(FallbackContext {
                event_kind: EventKind::PreToolUse,
                risk_level: None,
                capabilities: Capabilities::default(),
                reason: FallbackReason::OversizedInput,
            });
        }
        Err(_) => {
            return adapter.fallback(FallbackContext {
                event_kind: EventKind::PreToolUse,
                risk_level: None,
                capabilities: Capabilities::default(),
                reason: FallbackReason::MalformedInput,
            });
        }
    };

    if event.agent == dock_protocol::AgentKind::Antigravity && task_control::observe(&mut event) {
        return HookOutput::json_ok(serde_json::json!({"terminationBehavior":"terminate"}));
    }

    // Evaluate deterministic baseline policy using shared dock-policy crate so offline / watchdog
    // fallbacks stay strictly consistent with Hub risk classification.
    let policy = PolicySnapshot::default();
    let eval = evaluate(&event, &policy);
    let offline_decision = fallback_decision(&event, &eval, OfflineFallbackCause::HubUnavailable);
    let safe_fallback = adapter
        .encode_decision(&event, offline_decision)
        .unwrap_or_else(|_| {
            adapter.fallback(FallbackContext {
                event_kind: event.event_kind,
                risk_level: Some(eval.risk.level),
                capabilities: event.capabilities,
                reason: FallbackReason::HubUnavailable,
            })
        });

    if let Some(wd) = watchdog_slot {
        wd.set_fallback(safe_fallback.clone());
    }

    if hard_deadline.is_expired() {
        return safe_fallback;
    }

    let hook_pipe = pipe_path(&cfg.pipe_scope, PipeRole::Hook);
    let submit = HookSubmitPayload {
        event: event.clone(),
        deadline_tick_ms: hub_deadline.tick_ms(),
        remaining_ms: hub_deadline.remaining_ms(),
    };

    match transport::submit_to_hub(
        &hook_pipe,
        submit,
        cfg.connect_timeout_ms,
        cfg.ack_timeout_ms,
        hard_deadline,
    ) {
        Ok(result) => adapter
            .encode_decision_with_reason(&event, result.decision, result.custom_reason.as_deref())
            .unwrap_or(safe_fallback),
        Err(reason) => {
            let cause = match reason {
                FallbackReason::HubUnavailable => OfflineFallbackCause::HubUnavailable,
                FallbackReason::UiUnavailable => OfflineFallbackCause::UiUnavailable,
                FallbackReason::Overloaded => OfflineFallbackCause::Overloaded,
                _ => OfflineFallbackCause::Timeout,
            };
            let decision = fallback_decision(&event, &eval, cause);
            adapter
                .encode_decision(&event, decision)
                .unwrap_or_else(|_| {
                    adapter.fallback(FallbackContext {
                        event_kind: event.event_kind,
                        risk_level: Some(eval.risk.level),
                        capabilities: event.capabilities,
                        reason,
                    })
                })
        }
    }
}
