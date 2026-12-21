use serde::{Deserialize, Serialize};

use crate::{AgentKind, RiskLevel, ToolCategory};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum HistoryOutcome {
    Approved,
    Denied,
    Delegated,
    Expired,
    Cancelled,
    PolicyDenied,
    TaskCompleted,
    TaskInterrupted,
}

/// Strictly redacted history entry persisted on disk.
/// Never stores raw stdin JSON, full commands, file diffs, paths, or credentials.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct HistoryRecord {
    pub record_id: String,
    /// Wall-clock UTC epoch milliseconds for human timeline display.
    pub timestamp_unix_ms: u64,
    pub agent: AgentKind,
    /// Opaque redacted session token (short hash prefix, never raw directory paths).
    pub session_tag: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub project_label: Option<String>,
    pub category: ToolCategory,
    pub risk_level: RiskLevel,
    pub outcome: HistoryOutcome,
    pub duration_ms: u64,
    pub reason_code: String,
}
