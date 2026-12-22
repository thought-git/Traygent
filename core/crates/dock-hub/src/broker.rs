use std::collections::{HashMap, HashSet};
use std::path::PathBuf;
use std::time::Duration;

use dock_ipc::monotonic_tick_ms;
use dock_policy::{
    OfflineFallbackCause, PolicyEvaluation, PolicySnapshot, Route, evaluate, fallback_decision,
};
use dock_protocol::{
    ApprovalAction, ApprovalCreatedPayload, ApprovalDecidePayload, ApprovalDisplay, ApprovalOrigin,
    ApprovalResolvedPayload, ApprovalReviewBeginPayload, ApprovalReviewChallengePayload,
    ApprovalState, ApprovalUpdatedPayload, ApprovalView, Decision, DeliveryState, Envelope,
    ErrorCode, ErrorPayload, EventKind, HistoryClearPayload, HistoryListPayload, HistoryOutcome,
    HistoryQueryPayload, HistoryRecord, HookAcceptedPayload, HookResultPayload, HookSubmitPayload, MessageBody,
    NormalizedEvent, RiskCode, RiskInfo, RiskLevel, SessionUpdatedPayload, ToolCategory,
    UiMarkReadPayload, UiSnapshotPayload,
};
use tokio::sync::{mpsc, oneshot, watch};
use uuid::Uuid;

use crate::history::{HistoryStore, now_unix_ms, redact_session_tag};
use crate::session::SessionReducer;

pub struct BrokerConfig {
    pub policy: PolicySnapshot,
    pub ui_offline_grace_ms: u64,
    pub review_challenge_ttl_ms: u64,
    pub max_pending: usize,
    pub history_dir: Option<PathBuf>,
    pub history_retention_days: u64,
}

pub enum HookSubmissionReply {
    Immediate(HookResultPayload),
    Pending {
        accepted: HookAcceptedPayload,
        result_rx: oneshot::Receiver<HookResultPayload>,
    },
}

pub enum BrokerCmd {
    SubmitHook {
        submit: HookSubmitPayload,
        reply: oneshot::Sender<HookSubmissionReply>,
    },
    CancelHook {
        request_id: String,
        reason_code: String,
    },
    UiConnect {
        conn_id: u64,
        tx: mpsc::Sender<Envelope>,
        reply: oneshot::Sender<UiSnapshotPayload>,
    },
    UiDisconnect {
        conn_id: u64,
    },
    ReviewBegin {
        conn_id: u64,
        req: ApprovalReviewBeginPayload,
        reply: oneshot::Sender<Result<ApprovalReviewChallengePayload, ErrorPayload>>,
    },
    Decide {
        conn_id: u64,
        req: ApprovalDecidePayload,
        reply: oneshot::Sender<Result<ApprovalResolvedPayload, ErrorPayload>>,
    },
    UpdatePolicy {
        policy: PolicySnapshot,
        reply: oneshot::Sender<u64>,
    },
    MarkRead {
        req: UiMarkReadPayload,
        reply: oneshot::Sender<Result<usize, ErrorPayload>>,
    },
    QueryHistory {
        req: HistoryQueryPayload,
        reply: oneshot::Sender<HistoryListPayload>,
    },
    ClearHistory {
        req: HistoryClearPayload,
        reply: oneshot::Sender<Result<(), ErrorPayload>>,
    },
}

struct ReviewChallenge {
    nonce: String,
    conn_id: u64,
    expires_tick_ms: u64,
    required_risks: Vec<RiskCode>,
}

struct PendingEntry {
    request_id: String,
    event_id: String,
    revision: u64,
    policy_revision: u64,
    event: NormalizedEvent,
    eval: PolicyEvaluation,
    state: ApprovalState,
    created_tick_ms: u64,
    deadline_tick_ms: u64,
    ui_grace_deadline_tick_ms: Option<u64>,
    review: Option<ReviewChallenge>,
    result_tx: Option<oneshot::Sender<HookResultPayload>>,
}

struct ResolvedRecord {
    resolved_payload: ApprovalResolvedPayload,
    decision_id: Option<String>,
    recorded_tick_ms: u64,
}

pub struct ApprovalBroker {
    hub_epoch: String,
    seq: u64,
    cfg: BrokerConfig,
    rx: mpsc::Receiver<BrokerCmd>,
    shutdown_rx: watch::Receiver<bool>,
    pending: HashMap<String, PendingEntry>,
    resolved_cache: HashMap<String, ResolvedRecord>,
    ui_clients: HashMap<u64, mpsc::Sender<Envelope>>,
    sessions: SessionReducer,
    history: HistoryStore,
    prefs_path: Option<PathBuf>,
    last_prefs_mtime: Option<std::time::SystemTime>,
}

impl ApprovalBroker {
    pub fn new(
        cfg: BrokerConfig,
        rx: mpsc::Receiver<BrokerCmd>,
        shutdown_rx: watch::Receiver<bool>,
    ) -> Self {
        let prefs_path = cfg
            .history_dir
            .as_ref()
            .and_then(|d| d.parent().map(|p| p.join("ui-prefs.json")));
        let history = HistoryStore::open(cfg.history_dir.clone(), cfg.history_retention_days);
        let mut broker = Self {
            hub_epoch: Uuid::new_v4().to_string(),
            seq: 0,
            cfg,
            rx,
            shutdown_rx,
            pending: HashMap::new(),
            resolved_cache: HashMap::new(),
            ui_clients: HashMap::new(),
            sessions: SessionReducer::default(),
            history,
            prefs_path,
            last_prefs_mtime: None,
        };
        broker.sync_policy_from_prefs();
        broker
    }

    pub fn hub_epoch(&self) -> &str {
        &self.hub_epoch
    }

    pub async fn run(mut self) {
        let mut ticker = tokio::time::interval(Duration::from_millis(25));
        ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);

        loop {
            tokio::select! {
                cmd = self.rx.recv() => {
                    match cmd {
                        Some(c) => self.handle_cmd(c),
                        None => break,
                    }
                }
                _ = ticker.tick() => {
                    self.sweep_deadlines();
                }
                changed = self.shutdown_rx.changed() => {
                    if changed.is_err() || *self.shutdown_rx.borrow() {
                        break;
                    }
                }
            }
        }

        // Shutdown: gracefully fallback all pending hooks so none hang.
        let ids: Vec<String> = self.pending.keys().cloned().collect();
        for id in ids {
            self.finish_pending(
                &id,
                ApprovalState::Cancelled,
                OfflineFallbackCause::HubUnavailable,
                "HUB_SHUTDOWN",
                None,
                None,
                None,
            );
        }
    }

    fn next_seq(&mut self) -> u64 {
        self.seq += 1;
        self.seq
    }

    fn broadcast_ui(&mut self, body: MessageBody) {
        if self.ui_clients.is_empty() {
            return;
        }
        let env = Envelope::new(body);
        let mut dead = Vec::new();
        for (&conn_id, tx) in &self.ui_clients {
            if tx.try_send(env.clone()).is_err() {
                dead.push(conn_id);
            }
        }
        for conn_id in dead {
            self.ui_clients.remove(&conn_id);
        }
    }

    fn handle_cmd(&mut self, cmd: BrokerCmd) {
        match cmd {
            BrokerCmd::SubmitHook { submit, reply } => self.on_submit_hook(submit, reply),
            BrokerCmd::CancelHook {
                request_id,
                reason_code,
            } => {
                if self.pending.contains_key(&request_id) {
                    self.finish_pending(
                        &request_id,
                        ApprovalState::Cancelled,
                        OfflineFallbackCause::Timeout,
                        &reason_code,
                        None,
                        None,
                        None,
                    );
                }
            }
            BrokerCmd::UiConnect { conn_id, tx, reply } => {
                self.ui_clients.insert(conn_id, tx);
                // Any pending request waiting on UI grace now has an active UI.
                for entry in self.pending.values_mut() {
                    entry.ui_grace_deadline_tick_ms = None;
                }
                let snap = self.build_snapshot();
                let _ = reply.send(snap);
            }
            BrokerCmd::UiDisconnect { conn_id } => {
                self.ui_clients.remove(&conn_id);
                // Invalidate any armed review challenges tied to this disconnected UI.
                let now = monotonic_tick_ms();
                let mut changed_views = Vec::new();
                for entry in self.pending.values_mut() {
                    if entry.review.as_ref().is_some_and(|r| r.conn_id == conn_id) {
                        entry.review = None;
                        if entry.state == ApprovalState::ReviewArmed {
                            entry.state = ApprovalState::ReviewRequired;
                            entry.revision += 1;
                            changed_views.push(entry.to_view(now));
                        }
                    }
                }
                for view in changed_views {
                    let seq = self.next_seq();
                    self.broadcast_ui(MessageBody::ApprovalUpdated(ApprovalUpdatedPayload {
                        hub_epoch: self.hub_epoch.clone(),
                        seq,
                        approval: view,
                    }));
                }
            }
            BrokerCmd::ReviewBegin {
                conn_id,
                req,
                reply,
            } => {
                let res = self.on_review_begin(conn_id, req);
                let _ = reply.send(res);
            }
            BrokerCmd::Decide {
                conn_id,
                req,
                reply,
            } => {
                let res = self.on_decide(conn_id, req);
                let _ = reply.send(res);
            }
            BrokerCmd::UpdatePolicy { policy, reply } => {
                self.cfg.policy = policy;
                let rev = self.cfg.policy.revision;
                let _ = reply.send(rev);
            }
            BrokerCmd::MarkRead { req, reply } => {
                if req.hub_epoch != self.hub_epoch {
                    let _ = reply.send(Err(ErrorPayload {
                        code: ErrorCode::RequestExpired,
                        request_id: None,
                        detail_code: Some("HUB_EPOCH_MISMATCH".into()),
                    }));
                    return;
                }
                let updated = self
                    .sessions
                    .mark_read(req.agent, req.session_id.as_deref());
                let count = updated.len();
                for sess in updated {
                    let seq = self.next_seq();
                    self.broadcast_ui(MessageBody::SessionUpdated(SessionUpdatedPayload {
                        hub_epoch: self.hub_epoch.clone(),
                        seq,
                        session: sess,
                    }));
                }
                let _ = reply.send(Ok(count));
            }
            BrokerCmd::QueryHistory { req, reply } => {
                let records = self.history.query(req.limit, req.agent);
                let _ = reply.send(HistoryListPayload {
                    hub_epoch: self.hub_epoch.clone(),
                    records,
                });
            }
            BrokerCmd::ClearHistory { req, reply } => {
                if req.hub_epoch != self.hub_epoch {
                    let _ = reply.send(Err(ErrorPayload {
                        code: ErrorCode::RequestExpired,
                        request_id: None,
                        detail_code: Some("HUB_EPOCH_MISMATCH".into()),
                    }));
                    return;
                }
                self.history.clear();
                let _ = reply.send(Ok(()));
            }
        }
    }

    fn sync_policy_from_prefs(&mut self) {
        let Some(path) = &self.prefs_path else {
            return;
        };
        let Ok(meta) = std::fs::metadata(path) else {
            return;
        };
        let Ok(mtime) = meta.modified() else {
            return;
        };
        if self.last_prefs_mtime == Some(mtime) {
            return;
        }
        self.last_prefs_mtime = Some(mtime);
        let Ok(raw) = std::fs::read_to_string(path) else {
            return;
        };
        let Ok(val) = serde_json::from_str::<serde_json::Value>(&raw) else {
            return;
        };
        if let Some(strict) = val
            .get("AntigravityStrictReview")
            .or_else(|| val.get("antigravity_strict_review"))
            .and_then(|v| v.as_bool())
            && self.cfg.policy.antigravity_strict_review != strict
        {
            self.cfg.policy.antigravity_strict_review = strict;
            self.cfg.policy.revision += 1;
        }
    }

    fn on_submit_hook(
        &mut self,
        submit: HookSubmitPayload,
        reply: oneshot::Sender<HookSubmissionReply>,
    ) {
        self.sync_policy_from_prefs();
        let now = monotonic_tick_ms();
        let eval = evaluate(&submit.event, &self.cfg.policy);

        // Compute authoritative monotonic deadline capped by both hook tick and relative remaining_ms.
        let rel_deadline = now.saturating_add(submit.remaining_ms);
        let effective_deadline = submit.deadline_tick_ms.min(rel_deadline);

        match eval.route {
            Route::Delegate => {
                let _ = reply.send(HookSubmissionReply::Immediate(HookResultPayload {
                    event_id: submit.event.event_id,
                    request_id: None,
                    decision: Decision::Delegate,
                    reason_code: "LOW_RISK_DELEGATED".into(),
                    custom_reason: None,
                }));
                return;
            }
            Route::Observe => {
                let sess = self.sessions.apply_event(&submit.event, 0);
                if submit.event.event_kind == EventKind::Stop
                    && submit.event.fully_idle != Some(false)
                {
                    let is_err = submit
                        .event
                        .termination_reason
                        .as_deref()
                        .is_some_and(|r| r.eq_ignore_ascii_case("ERROR"));
                    self.history.record(HistoryRecord {
                        record_id: Uuid::new_v4().to_string(),
                        timestamp_unix_ms: now_unix_ms(),
                        agent: submit.event.agent.clone(),
                        session_tag: redact_session_tag(&submit.event.session_id),
                        project_label: submit.event.project_label.clone(),
                        category: ToolCategory::Unknown,
                        risk_level: RiskLevel::Low,
                        outcome: if is_err {
                            HistoryOutcome::TaskInterrupted
                        } else {
                            HistoryOutcome::TaskCompleted
                        },
                        duration_ms: 0,
                        reason_code: if is_err {
                            "STOP_ERROR".into()
                        } else {
                            "STOP_COMPLETED".into()
                        },
                    });
                }
                let seq = self.next_seq();
                self.broadcast_ui(MessageBody::SessionUpdated(SessionUpdatedPayload {
                    hub_epoch: self.hub_epoch.clone(),
                    seq,
                    session: sess,
                }));
                let _ = reply.send(HookSubmissionReply::Immediate(HookResultPayload {
                    event_id: submit.event.event_id,
                    request_id: None,
                    decision: Decision::Delegate,
                    reason_code: "OBSERVED".into(),
                    custom_reason: None,
                }));
                return;
            }
            Route::PolicyDeny => {
                let decision =
                    fallback_decision(&submit.event, &eval, OfflineFallbackCause::Timeout);
                self.history.record(HistoryRecord {
                    record_id: Uuid::new_v4().to_string(),
                    timestamp_unix_ms: now_unix_ms(),
                    agent: submit.event.agent.clone(),
                    session_tag: redact_session_tag(&submit.event.session_id),
                    project_label: submit.event.project_label.clone(),
                    category: submit
                        .event
                        .tool
                        .as_ref()
                        .map(|t| t.category)
                        .unwrap_or(ToolCategory::Unknown),
                    risk_level: eval.risk.level,
                    outcome: HistoryOutcome::PolicyDenied,
                    duration_ms: 0,
                    reason_code: "POLICY_DENIED".into(),
                });
                let _ = reply.send(HookSubmissionReply::Immediate(HookResultPayload {
                    event_id: submit.event.event_id,
                    request_id: None,
                    decision,
                    reason_code: "POLICY_DENIED".into(),
                    custom_reason: None,
                }));
                return;
            }
            Route::Review | Route::SensitiveReview => {}
        }

        // Check expiration immediately.
        if now >= effective_deadline {
            let decision = fallback_decision(&submit.event, &eval, OfflineFallbackCause::Timeout);
            let _ = reply.send(HookSubmissionReply::Immediate(HookResultPayload {
                event_id: submit.event.event_id,
                request_id: None,
                decision,
                reason_code: "REQUEST_EXPIRED".into(),
                custom_reason: None,
            }));
            return;
        }

        // Bounded capacity check (D10).
        if self.pending.len() >= self.cfg.max_pending {
            let decision =
                fallback_decision(&submit.event, &eval, OfflineFallbackCause::Overloaded);
            let _ = reply.send(HookSubmissionReply::Immediate(HookResultPayload {
                event_id: submit.event.event_id,
                request_id: None,
                decision,
                reason_code: "OVERLOADED".into(),
                custom_reason: None,
            }));
            return;
        }

        // Fast fallback when UI is known offline and grace period is 0 (D04).
        if self.ui_clients.is_empty() && self.cfg.ui_offline_grace_ms == 0 {
            let decision =
                fallback_decision(&submit.event, &eval, OfflineFallbackCause::UiUnavailable);
            let _ = reply.send(HookSubmissionReply::Immediate(HookResultPayload {
                event_id: submit.event.event_id,
                request_id: None,
                decision,
                reason_code: "UI_UNAVAILABLE".into(),
                custom_reason: None,
            }));
            return;
        }

        // Deduplicate active pending requests for the exact same (agent, session_id, native_call_id)
        // so one tool call can never spawn two actionable approval cards.
        if let Some(call_id) = submit.event.native_call_id.as_deref() {
            let duplicate = self.pending.values().any(|p| {
                p.event.agent == submit.event.agent
                    && p.event.session_id == submit.event.session_id
                    && p.event.native_call_id.as_deref() == Some(call_id)
            });
            if duplicate {
                let _ = reply.send(HookSubmissionReply::Immediate(HookResultPayload {
                    event_id: submit.event.event_id,
                    request_id: None,
                    decision: Decision::Delegate,
                    reason_code: "DUPLICATE_CALL_DELEGATED".into(),
                    custom_reason: None,
                }));
                return;
            }
        }

        let request_id = Uuid::new_v4().to_string();
        let initial_state = if eval.route == Route::SensitiveReview {
            ApprovalState::ReviewRequired
        } else {
            ApprovalState::Pending
        };

        let ui_grace_deadline_tick_ms = if self.ui_clients.is_empty() {
            Some(
                now.saturating_add(self.cfg.ui_offline_grace_ms)
                    .min(effective_deadline),
            )
        } else {
            None
        };

        let (result_tx, result_rx) = oneshot::channel();
        let sess = self.sessions.apply_event(&submit.event, 1);

        let entry = PendingEntry {
            request_id: request_id.clone(),
            event_id: submit.event.event_id.clone(),
            revision: 1,
            policy_revision: eval.policy_revision,
            event: submit.event,
            eval,
            state: initial_state,
            created_tick_ms: now,
            deadline_tick_ms: effective_deadline,
            ui_grace_deadline_tick_ms,
            review: None,
            result_tx: Some(result_tx),
        };

        let view = entry.to_view(now);
        let remaining_ms = entry.deadline_tick_ms.saturating_sub(now);
        let accepted = HookAcceptedPayload {
            event_id: entry.event_id.clone(),
            hub_epoch: self.hub_epoch.clone(),
            request_id: request_id.clone(),
            state: initial_state,
            remaining_ms,
        };

        self.pending.insert(request_id, entry);

        let seq1 = self.next_seq();
        self.broadcast_ui(MessageBody::ApprovalCreated(ApprovalCreatedPayload {
            hub_epoch: self.hub_epoch.clone(),
            seq: seq1,
            approval: view,
        }));
        let seq2 = self.next_seq();
        self.broadcast_ui(MessageBody::SessionUpdated(SessionUpdatedPayload {
            hub_epoch: self.hub_epoch.clone(),
            seq: seq2,
            session: sess,
        }));

        let _ = reply.send(HookSubmissionReply::Pending {
            accepted,
            result_rx,
        });
    }

    fn on_review_begin(
        &mut self,
        conn_id: u64,
        req: ApprovalReviewBeginPayload,
    ) -> Result<ApprovalReviewChallengePayload, ErrorPayload> {
        let now = monotonic_tick_ms();
        if req.hub_epoch != self.hub_epoch {
            return Err(ErrorPayload {
                code: ErrorCode::RequestExpired,
                request_id: Some(req.request_id),
                detail_code: Some("HUB_EPOCH_MISMATCH".into()),
            });
        }

        let Some(entry) = self.pending.get_mut(&req.request_id) else {
            return Err(self.missing_request_error(&req.request_id));
        };

        if now >= entry.deadline_tick_ms {
            let id = req.request_id.clone();
            self.finish_pending(
                &id,
                ApprovalState::Expired,
                OfflineFallbackCause::Timeout,
                "REQUEST_EXPIRED",
                None,
                None,
                None,
            );
            return Err(ErrorPayload {
                code: ErrorCode::RequestExpired,
                request_id: Some(id),
                detail_code: None,
            });
        }

        if entry.revision != req.revision {
            return Err(ErrorPayload {
                code: ErrorCode::RevisionMismatch,
                request_id: Some(req.request_id),
                detail_code: None,
            });
        }

        if !entry.eval.risk.requires_review {
            return Err(ErrorPayload {
                code: ErrorCode::InvalidPayload,
                request_id: Some(req.request_id),
                detail_code: Some("REVIEW_NOT_REQUIRED".into()),
            });
        }

        entry.revision += 1;
        entry.state = ApprovalState::ReviewArmed;
        let ttl = self
            .cfg
            .review_challenge_ttl_ms
            .min(entry.deadline_tick_ms.saturating_sub(now));
        let nonce = Uuid::new_v4().to_string();
        let risk_codes = entry.eval.risk.codes.clone();

        entry.review = Some(ReviewChallenge {
            nonce: nonce.clone(),
            conn_id,
            expires_tick_ms: now.saturating_add(ttl),
            required_risks: risk_codes.clone(),
        });

        let view = entry.to_view(now);
        let challenge = ApprovalReviewChallengePayload {
            hub_epoch: self.hub_epoch.clone(),
            request_id: entry.request_id.clone(),
            revision: entry.revision,
            review_nonce: nonce,
            risk_codes,
            expires_in_ms: ttl,
        };

        let seq = self.next_seq();
        self.broadcast_ui(MessageBody::ApprovalUpdated(ApprovalUpdatedPayload {
            hub_epoch: self.hub_epoch.clone(),
            seq,
            approval: view,
        }));

        Ok(challenge)
    }

    fn on_decide(
        &mut self,
        conn_id: u64,
        req: ApprovalDecidePayload,
    ) -> Result<ApprovalResolvedPayload, ErrorPayload> {
        let now = monotonic_tick_ms();

        // Check hub_epoch first to block cross-restart replays (B08, C09).
        if req.hub_epoch != self.hub_epoch {
            return Err(ErrorPayload {
                code: ErrorCode::RequestExpired,
                request_id: Some(req.request_id),
                detail_code: Some("HUB_EPOCH_MISMATCH".into()),
            });
        }

        // Check idempotency / AlreadyResolved cache (B04, B05).
        if let Some(record) = self.resolved_cache.get(&req.request_id) {
            if record.decision_id.as_deref() == Some(req.decision_id.as_str()) {
                return Ok(record.resolved_payload.clone());
            }
            return Err(ErrorPayload {
                code: ErrorCode::AlreadyResolved,
                request_id: Some(req.request_id),
                detail_code: None,
            });
        }

        let Some(entry) = self.pending.get(&req.request_id) else {
            return Err(ErrorPayload {
                code: ErrorCode::RequestNotFound,
                request_id: Some(req.request_id),
                detail_code: None,
            });
        };

        // Strict monotonic deadline race check (B06, B10, D12, D14).
        if now >= entry.deadline_tick_ms {
            let id = req.request_id.clone();
            self.finish_pending(
                &id,
                ApprovalState::Expired,
                OfflineFallbackCause::Timeout,
                "REQUEST_EXPIRED",
                None,
                None,
                None,
            );
            return Err(ErrorPayload {
                code: ErrorCode::RequestExpired,
                request_id: Some(id),
                detail_code: None,
            });
        }

        // Revision check (B11).
        if entry.revision != req.revision {
            return Err(ErrorPayload {
                code: ErrorCode::RevisionMismatch,
                request_id: Some(req.request_id),
                detail_code: None,
            });
        }

        // Policy revision staleness check (C10).
        if entry.policy_revision != self.cfg.policy.revision
            || req
                .policy_revision
                .is_some_and(|pr| pr != self.cfg.policy.revision)
        {
            return Err(ErrorPayload {
                code: ErrorCode::RevisionMismatch,
                request_id: Some(req.request_id),
                detail_code: Some("POLICY_REVISION_STALE".into()),
            });
        }

        let decision = req.action.into_decision();
        if !entry.event.capabilities.supports(decision) {
            return Err(ErrorPayload {
                code: ErrorCode::UnsupportedAction,
                request_id: Some(req.request_id),
                detail_code: None,
            });
        }

        // Two-phase high-risk review enforcement (C04, C06, C07, C08).
        if entry.eval.risk.requires_review && matches!(req.action, ApprovalAction::ApproveOnce) {
            if entry.state != ApprovalState::ReviewArmed {
                return Err(ErrorPayload {
                    code: ErrorCode::ReviewRequired,
                    request_id: Some(req.request_id),
                    detail_code: None,
                });
            }
            let Some(challenge) = &entry.review else {
                return Err(ErrorPayload {
                    code: ErrorCode::ReviewRequired,
                    request_id: Some(req.request_id),
                    detail_code: None,
                });
            };
            if challenge.conn_id != conn_id {
                return Err(ErrorPayload {
                    code: ErrorCode::ReviewTokenInvalid,
                    request_id: Some(req.request_id),
                    detail_code: Some("CONN_MISMATCH".into()),
                });
            }
            if now >= challenge.expires_tick_ms {
                return Err(ErrorPayload {
                    code: ErrorCode::ReviewTokenInvalid,
                    request_id: Some(req.request_id),
                    detail_code: Some("CHALLENGE_EXPIRED".into()),
                });
            }
            if req.review_nonce.as_deref() != Some(challenge.nonce.as_str()) {
                return Err(ErrorPayload {
                    code: ErrorCode::ReviewTokenInvalid,
                    request_id: Some(req.request_id),
                    detail_code: Some("NONCE_MISMATCH".into()),
                });
            }
            let acked: HashSet<RiskCode> = req.acknowledged_risks.iter().copied().collect();
            if !challenge.required_risks.iter().all(|r| acked.contains(r)) {
                return Err(ErrorPayload {
                    code: ErrorCode::ReviewTokenInvalid,
                    request_id: Some(req.request_id),
                    detail_code: Some("RISKS_NOT_ACKNOWLEDGED".into()),
                });
            }
        }

        let final_state = match req.action {
            ApprovalAction::ApproveOnce => ApprovalState::Approved,
            ApprovalAction::DenyOnce => ApprovalState::Denied,
            ApprovalAction::Delegate
            | ApprovalAction::RequireNativePrompt
            | ApprovalAction::RequireFreshNativePrompt => ApprovalState::Delegated,
        };
        let reason_code = match req.action {
            ApprovalAction::ApproveOnce => "USER_APPROVED",
            ApprovalAction::DenyOnce => "USER_DENIED",
            ApprovalAction::Delegate => "USER_DELEGATED",
            ApprovalAction::RequireNativePrompt => "USER_REQUESTED_NATIVE_PROMPT",
            ApprovalAction::RequireFreshNativePrompt => "USER_REQUESTED_FRESH_PROMPT",
        };

        let sanitized_reason = req.custom_reason.and_then(|r| {
            let trimmed = r.trim();
            if trimmed.is_empty() {
                None
            } else {
                let mut end = trimmed.len().min(4096);
                while end > 0 && !trimmed.is_char_boundary(end) {
                    end -= 1;
                }
                Some(trimmed[..end].to_string())
            }
        });

        let resolved = self
            .finish_pending(
                &req.request_id,
                final_state,
                OfflineFallbackCause::Timeout,
                reason_code,
                Some(decision),
                Some(req.decision_id),
                sanitized_reason,
            )
            .expect("entry existed");
        Ok(resolved)
    }

    fn sweep_deadlines(&mut self) {
        let now = monotonic_tick_ms();
        let mut expired = Vec::new();
        let mut ui_offline = Vec::new();

        for (id, entry) in &self.pending {
            if now >= entry.deadline_tick_ms {
                expired.push(id.clone());
            } else if self.ui_clients.is_empty()
                && entry.ui_grace_deadline_tick_ms.is_some_and(|gd| now >= gd)
            {
                ui_offline.push(id.clone());
            }
        }

        for id in expired {
            self.finish_pending(
                &id,
                ApprovalState::Expired,
                OfflineFallbackCause::Timeout,
                "REQUEST_EXPIRED",
                None,
                None,
                None,
            );
        }
        for id in ui_offline {
            self.finish_pending(
                &id,
                ApprovalState::Delegated,
                OfflineFallbackCause::UiUnavailable,
                "UI_UNAVAILABLE",
                None,
                None,
                None,
            );
        }

        // Prune old resolved cache entries (> 60s) to keep memory bounded.
        self.resolved_cache
            .retain(|_, rec| now.saturating_sub(rec.recorded_tick_ms) < 60_000);
    }

    #[allow(clippy::too_many_arguments)]
    fn finish_pending(
        &mut self,
        request_id: &str,
        state: ApprovalState,
        fallback_cause: OfflineFallbackCause,
        reason_code: &str,
        explicit_decision: Option<Decision>,
        decision_id: Option<String>,
        custom_reason: Option<String>,
    ) -> Option<ApprovalResolvedPayload> {
        let mut entry = self.pending.remove(request_id)?;
        // One-time challenge nonce is immediately destroyed upon resolution.
        entry.review = None;
        entry.revision += 1;

        let decision = explicit_decision
            .unwrap_or_else(|| fallback_decision(&entry.event, &entry.eval, fallback_cause));

        let delivery = if let Some(tx) = entry.result_tx.take() {
            let payload = HookResultPayload {
                event_id: entry.event_id.clone(),
                request_id: Some(entry.request_id.clone()),
                decision,
                reason_code: reason_code.to_string(),
                custom_reason,
            };
            if tx.send(payload).is_ok() {
                DeliveryState::SentToHook
            } else {
                DeliveryState::HookDisconnected
            }
        } else {
            DeliveryState::NotDelivered
        };

        let seq = self.next_seq();
        let resolved = ApprovalResolvedPayload {
            hub_epoch: self.hub_epoch.clone(),
            seq,
            request_id: entry.request_id.clone(),
            revision: entry.revision,
            state,
            delivery,
            reason_code: reason_code.to_string(),
        };

        let now_tick = monotonic_tick_ms();
        let duration_ms = now_tick.saturating_sub(entry.created_tick_ms);
        let outcome = match state {
            ApprovalState::Approved => HistoryOutcome::Approved,
            ApprovalState::Denied => HistoryOutcome::Denied,
            ApprovalState::Expired => HistoryOutcome::Expired,
            ApprovalState::Cancelled => HistoryOutcome::Cancelled,
            _ => HistoryOutcome::Delegated,
        };
        self.history.record(HistoryRecord {
            record_id: Uuid::new_v4().to_string(),
            timestamp_unix_ms: now_unix_ms(),
            agent: entry.event.agent.clone(),
            session_tag: redact_session_tag(&entry.event.session_id),
            project_label: entry.event.project_label.clone(),
            category: entry
                .event
                .tool
                .as_ref()
                .map(|t| t.category)
                .unwrap_or(ToolCategory::Unknown),
            risk_level: entry.eval.risk.level,
            outcome,
            duration_ms,
            reason_code: reason_code.to_string(),
        });

        self.resolved_cache.insert(
            entry.request_id.clone(),
            ResolvedRecord {
                resolved_payload: resolved.clone(),
                decision_id,
                recorded_tick_ms: now_tick,
            },
        );

        self.broadcast_ui(MessageBody::ApprovalResolved(resolved.clone()));

        let is_delegated_question = entry
            .event
            .tool
            .as_ref()
            .is_some_and(|t| t.category == ToolCategory::Question)
            && matches!(decision, Decision::Delegate | Decision::ApproveOnce);
        let waiting_summary = is_delegated_question.then_some("i18n:status.waiting_in_app");

        if let Some(sess) = self.sessions.decrement_pending(
            entry.event.agent.clone(),
            &entry.event.session_id,
            waiting_summary,
        ) {
            let sseq = self.next_seq();
            self.broadcast_ui(MessageBody::SessionUpdated(SessionUpdatedPayload {
                hub_epoch: self.hub_epoch.clone(),
                seq: sseq,
                session: sess,
            }));
        }

        Some(resolved)
    }

    fn build_snapshot(&self) -> UiSnapshotPayload {
        let now = monotonic_tick_ms();
        let approvals = self.pending.values().map(|e| e.to_view(now)).collect();
        UiSnapshotPayload {
            hub_epoch: self.hub_epoch.clone(),
            seq: self.seq,
            policy_revision: self.cfg.policy.revision,
            approvals,
            sessions: self.sessions.snapshot(),
        }
    }

    fn missing_request_error(&self, request_id: &str) -> ErrorPayload {
        if self.resolved_cache.contains_key(request_id) {
            ErrorPayload {
                code: ErrorCode::AlreadyResolved,
                request_id: Some(request_id.to_string()),
                detail_code: None,
            }
        } else {
            ErrorPayload {
                code: ErrorCode::RequestNotFound,
                request_id: Some(request_id.to_string()),
                detail_code: None,
            }
        }
    }
}

impl PendingEntry {
    fn to_view(&self, now_tick_ms: u64) -> ApprovalView {
        let tool = self.event.tool.as_ref();
        let category = tool.map(|t| t.category).unwrap_or(ToolCategory::Unknown);
        let title = match category {
            ToolCategory::Command => "i18n:title.run_command".to_string(),
            ToolCategory::FileWrite => "i18n:title.file_write".to_string(),
            ToolCategory::FileDelete => "i18n:title.file_delete".to_string(),
            ToolCategory::Question => "i18n:title.question".to_string(),
            _ => format!(
                "i18n:title.invoke_tool:{}",
                tool.map(|t| t.name.as_str()).unwrap_or("tool")
            ),
        };
        let summary = tool
            .and_then(|t| t.command.clone().or_else(|| t.summary.clone()))
            .unwrap_or_else(|| title.clone());
        let target_paths = tool.map(|t| t.target_paths.clone()).unwrap_or_default();
        let questions = tool.map(|t| t.questions.clone()).unwrap_or_default();

        ApprovalView {
            request_id: self.request_id.clone(),
            revision: self.revision,
            policy_revision: self.policy_revision,
            agent: self.event.agent.clone(),
            session_id: self.event.session_id.clone(),
            category,
            origin: self.eval.origin.unwrap_or(ApprovalOrigin::ExtraGate),
            state: self.state,
            risk: RiskInfo {
                level: self.eval.risk.level,
                codes: self.eval.risk.codes.clone(),
                requires_review: self.eval.risk.requires_review,
            },
            allowed_actions: self.eval.allowed_actions.clone(),
            display: ApprovalDisplay {
                title,
                summary,
                project_label: self.event.project_label.clone(),
                target_paths,
                questions,
                approve_may_reprompt_natively: self
                    .event
                    .capabilities
                    .approve_may_reprompt_natively,
            },
            remaining_ms: self.deadline_tick_ms.saturating_sub(now_tick_ms),
        }
    }
}
