use dock_protocol::{Decision, NormalizedEvent, RiskLevel};

use crate::{PolicyEvaluation, Route};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum OfflineFallbackCause {
    HubUnavailable,
    UiUnavailable,
    Timeout,
    Overloaded,
}

/// Unified deterministic fallback decision shared by dock-hub and dock-hook.
pub fn fallback_decision(
    event: &NormalizedEvent,
    eval: &PolicyEvaluation,
    _cause: OfflineFallbackCause,
) -> Decision {
    match eval.route {
        Route::Delegate | Route::Observe => Decision::Delegate,
        Route::PolicyDeny => {
            if event.capabilities.can_deny_once {
                Decision::DenyOnce
            } else {
                Decision::Delegate
            }
        }
        Route::Review => {
            if event.capabilities.is_native_gate {
                // Delegate cleanly back to host's native prompt.
                Decision::Delegate
            } else {
                eval.default_fallback
            }
        }
        Route::SensitiveReview => match eval.risk.level {
            RiskLevel::HardDeny if event.capabilities.can_deny_once => Decision::DenyOnce,
            RiskLevel::High => eval.default_fallback,
            _ => Decision::Delegate,
        },
    }
}
