use serde::{Deserialize, Serialize};

use crate::{AdapterKind, AgentKind, Capabilities, EventKind, ToolCategory};

/// Structured interactive question prompt extracted from ask_question / ask_user tools.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct QuestionItem {
    pub question: String,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub options: Vec<String>,
    #[serde(default)]
    pub is_multi_select: bool,
}

/// Whitelisted, sanitized tool metadata passed from dock-hook to dock-hub.
/// Never carries raw environment variables, credentials, or unbounded stdin blobs.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct NormalizedTool {
    pub name: String,
    pub category: ToolCategory,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub command: Option<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub target_paths: Vec<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub questions: Vec<QuestionItem>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub summary: Option<String>,
    #[serde(default)]
    pub is_mcp: bool,
    #[serde(default)]
    pub bypass_sandbox: bool,
    #[serde(default)]
    pub oversized: bool,
    #[serde(default)]
    pub args_valid: bool,
}

/// Normalized lifecycle event across all supported agents.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct NormalizedEvent {
    pub event_id: String,
    pub agent: AgentKind,
    pub adapter: AdapterKind,
    pub event_kind: EventKind,
    pub session_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub turn_id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub native_call_id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub workspace_root: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub cwd: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub project_label: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub tool: Option<NormalizedTool>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub termination_reason: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub fully_idle: Option<bool>,
    #[serde(default)]
    pub capabilities: Capabilities,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum SessionRunState {
    Idle,
    Running,
    Waiting,
    Error,
    Unknown,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct SessionView {
    pub agent: AgentKind,
    pub session_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub project_label: Option<String>,
    pub state: SessionRunState,
    pub pending_count: usize,
    #[serde(default)]
    pub unread_completed: usize,
    #[serde(default)]
    pub unread_errors: usize,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub last_activity_summary: Option<String>,
    pub updated_tick_ms: u64,
}
