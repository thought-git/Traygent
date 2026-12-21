use serde::{Deserialize, Serialize};
use uuid::Uuid;

use crate::{
    AgentKind, ApprovalAction, ApprovalState, ApprovalView, Decision, DeliveryState, ErrorCode,
    HistoryRecord, NormalizedEvent, PROTOCOL_VERSION, RiskCode, SessionView,
};

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Envelope {
    pub v: u16,
    #[serde(flatten)]
    pub body: MessageBody,
    pub message_id: String,
}

impl Envelope {
    pub fn new(body: MessageBody) -> Self {
        Self {
            v: PROTOCOL_VERSION,
            body,
            message_id: Uuid::new_v4().to_string(),
        }
    }

    pub fn with_id(message_id: impl Into<String>, body: MessageBody) -> Self {
        Self {
            v: PROTOCOL_VERSION,
            body,
            message_id: message_id.into(),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "type", content = "payload")]
pub enum MessageBody {
    #[serde(rename = "hook.submit")]
    HookSubmit(HookSubmitPayload),
    #[serde(rename = "hook.cancel")]
    HookCancel(HookCancelPayload),
    #[serde(rename = "hook.accepted")]
    HookAccepted(HookAcceptedPayload),
    #[serde(rename = "hook.result")]
    HookResult(HookResultPayload),

    #[serde(rename = "ui.hello")]
    UiHello(UiHelloPayload),
    #[serde(rename = "ui.snapshot")]
    UiSnapshot(UiSnapshotPayload),

    #[serde(rename = "approval.created")]
    ApprovalCreated(ApprovalCreatedPayload),
    #[serde(rename = "approval.updated")]
    ApprovalUpdated(ApprovalUpdatedPayload),
    #[serde(rename = "approval.review_begin")]
    ApprovalReviewBegin(ApprovalReviewBeginPayload),
    #[serde(rename = "approval.review_challenge")]
    ApprovalReviewChallenge(ApprovalReviewChallengePayload),
    #[serde(rename = "approval.decide")]
    ApprovalDecide(ApprovalDecidePayload),
    #[serde(rename = "approval.resolved")]
    ApprovalResolved(ApprovalResolvedPayload),

    #[serde(rename = "session.updated")]
    SessionUpdated(SessionUpdatedPayload),

    #[serde(rename = "ui.mark_read")]
    UiMarkRead(UiMarkReadPayload),
    #[serde(rename = "history.query")]
    HistoryQuery(HistoryQueryPayload),
    #[serde(rename = "history.list")]
    HistoryList(HistoryListPayload),
    #[serde(rename = "history.clear")]
    HistoryClear(HistoryClearPayload),

    #[serde(rename = "ping")]
    Ping(PingPayload),
    #[serde(rename = "pong")]
    Pong(PingPayload),
    #[serde(rename = "error")]
    Error(ErrorPayload),
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct HookSubmitPayload {
    pub event: NormalizedEvent,
    /// Monotonic GetTickCount64() deadline in milliseconds computed by hook.
    pub deadline_tick_ms: u64,
    /// Remaining budget relative to submission instant (helps cross-check).
    pub remaining_ms: u64,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct HookCancelPayload {
    pub event_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub request_id: Option<String>,
    pub reason_code: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct HookAcceptedPayload {
    pub event_id: String,
    pub hub_epoch: String,
    pub request_id: String,
    pub state: ApprovalState,
    pub remaining_ms: u64,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct HookResultPayload {
    pub event_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub request_id: Option<String>,
    pub decision: Decision,
    pub reason_code: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub custom_reason: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct UiHelloPayload {
    pub client_name: String,
    pub client_version: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct UiSnapshotPayload {
    pub hub_epoch: String,
    pub seq: u64,
    pub policy_revision: u64,
    pub approvals: Vec<ApprovalView>,
    pub sessions: Vec<SessionView>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ApprovalCreatedPayload {
    pub hub_epoch: String,
    pub seq: u64,
    pub approval: ApprovalView,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ApprovalUpdatedPayload {
    pub hub_epoch: String,
    pub seq: u64,
    pub approval: ApprovalView,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ApprovalReviewBeginPayload {
    pub hub_epoch: String,
    pub request_id: String,
    pub revision: u64,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ApprovalReviewChallengePayload {
    pub hub_epoch: String,
    pub request_id: String,
    pub revision: u64,
    pub review_nonce: String,
    pub risk_codes: Vec<RiskCode>,
    pub expires_in_ms: u64,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ApprovalDecidePayload {
    pub hub_epoch: String,
    pub request_id: String,
    pub revision: u64,
    pub decision_id: String,
    pub action: ApprovalAction,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub policy_revision: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub review_nonce: Option<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub acknowledged_risks: Vec<RiskCode>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub custom_reason: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ApprovalResolvedPayload {
    pub hub_epoch: String,
    pub seq: u64,
    pub request_id: String,
    pub revision: u64,
    pub state: ApprovalState,
    pub delivery: DeliveryState,
    pub reason_code: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct SessionUpdatedPayload {
    pub hub_epoch: String,
    pub seq: u64,
    pub session: SessionView,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct UiMarkReadPayload {
    pub hub_epoch: String,
    /// Optional agent filter; None marks all completed/error unread markers as read.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub agent: Option<AgentKind>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub session_id: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct HistoryQueryPayload {
    #[serde(default = "default_history_limit")]
    pub limit: usize,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub agent: Option<AgentKind>,
}

fn default_history_limit() -> usize {
    50
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct HistoryListPayload {
    pub hub_epoch: String,
    pub records: Vec<HistoryRecord>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct HistoryClearPayload {
    pub hub_epoch: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct PingPayload {
    pub tick_ms: u64,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct ErrorPayload {
    pub code: ErrorCode,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub request_id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub detail_code: Option<String>,
}
