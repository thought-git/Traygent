use serde::{Deserialize, Serialize};

use crate::{AgentKind, ApprovalAction, QuestionItem, ToolCategory};

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum RiskLevel {
    Low,
    Normal,
    High,
    HardDeny,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "SCREAMING_SNAKE_CASE")]
pub enum RiskCode {
    DestructiveOperation,
    OutsideWorkspace,
    SensitivePath,
    UncNetworkPath,
    OversizedPayload,
    HardDeniedCommand,
    UnknownMcpTool,
    MalformedArgs,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ApprovalOrigin {
    NativeGate,
    ExtraGate,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ApprovalState {
    Pending,
    ReviewRequired,
    ReviewArmed,
    Approved,
    Denied,
    Expired,
    Cancelled,
    Delegated,
}

impl ApprovalState {
    pub fn is_terminal(self) -> bool {
        matches!(
            self,
            ApprovalState::Approved
                | ApprovalState::Denied
                | ApprovalState::Expired
                | ApprovalState::Cancelled
                | ApprovalState::Delegated
        )
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum DeliveryState {
    SentToHook,
    HookDisconnected,
    NotDelivered,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct RiskInfo {
    pub level: RiskLevel,
    #[serde(default)]
    pub codes: Vec<RiskCode>,
    pub requires_review: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ApprovalDisplay {
    pub title: String,
    pub summary: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub project_label: Option<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub target_paths: Vec<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub questions: Vec<QuestionItem>,
    pub approve_may_reprompt_natively: bool,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ApprovalView {
    pub request_id: String,
    pub revision: u64,
    pub policy_revision: u64,
    pub agent: AgentKind,
    pub session_id: String,
    pub category: ToolCategory,
    pub origin: ApprovalOrigin,
    pub state: ApprovalState,
    pub risk: RiskInfo,
    pub allowed_actions: Vec<ApprovalAction>,
    pub display: ApprovalDisplay,
    pub remaining_ms: u64,
}
