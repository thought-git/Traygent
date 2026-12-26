use std::collections::HashMap;

use dock_ipc::monotonic_tick_ms;
use dock_protocol::{AgentKind, EventKind, NormalizedEvent, SessionRunState, SessionView};

#[derive(Debug, Default)]
pub struct SessionReducer {
    sessions: HashMap<(AgentKind, String), SessionView>,
}

impl SessionReducer {
    pub fn apply_event(&mut self, event: &NormalizedEvent, pending_delta: isize) -> SessionView {
        let key = (event.agent.clone(), event.session_id.clone());
        let now = monotonic_tick_ms();
        let entry = self.sessions.entry(key).or_insert_with(|| SessionView {
            agent: event.agent.clone(),
            session_id: event.session_id.clone(),
            turn_id: None,
            project_label: event.project_label.clone(),
            state: SessionRunState::Running,
            pending_count: 0,
            unread_completed: 0,
            unread_errors: 0,
            last_activity_summary: None,
            quota: None,
            updated_tick_ms: now,
        });

        // A missing or completed turn must never fall back to an earlier target.
        match (&event.agent, event.event_kind) {
            (_, EventKind::Stop) => entry.turn_id = None,
            (AgentKind::Antigravity, EventKind::PreInvocation) |
            (AgentKind::DeepseekHarness, EventKind::SessionStart) |
            (AgentKind::Codex, _) => entry.turn_id = event.turn_id.clone(),
            (AgentKind::Antigravity, EventKind::PostInvocation | EventKind::SessionStart) => entry.turn_id = None,
            _ => {}
        }
        if event.project_label.is_some() {
            entry.project_label = event.project_label.clone();
        }
        if event.quota.is_some() {
            entry.quota = event.quota.clone();
        }
        entry.updated_tick_ms = now;

        if pending_delta > 0 {
            entry.pending_count = entry.pending_count.saturating_add(pending_delta as usize);
        } else if pending_delta < 0 {
            entry.pending_count = entry
                .pending_count
                .saturating_sub(pending_delta.unsigned_abs());
        }

        entry.state = if entry.pending_count > 0 {
            let is_question = event
                .tool
                .as_ref()
                .is_some_and(|t| t.category == dock_protocol::ToolCategory::Question);
            entry.last_activity_summary = Some(
                if is_question {
                    "i18n:status.waiting_input"
                } else {
                    "i18n:status.waiting_approval"
                }
                .into(),
            );
            SessionRunState::Waiting
        } else {
            match event.event_kind {
                EventKind::SessionStart => {
                    entry.last_activity_summary = Some("i18n:status.session_started".into());
                    SessionRunState::Running
                }
                EventKind::PreToolUse
                | EventKind::PermissionRequest
                | EventKind::PostToolUse
                | EventKind::PreInvocation
                | EventKind::PostInvocation => {
                    entry.last_activity_summary = Some("i18n:status.running".into());
                    SessionRunState::Running
                }
                EventKind::Stop => {
                    if event.fully_idle == Some(false) {
                        // Antigravity background tasks still running -> do not mark fully idle.
                        entry.last_activity_summary = Some("i18n:status.bg_running".into());
                        SessionRunState::Running
                    } else if event
                        .termination_reason
                        .as_deref()
                        .is_some_and(|r| r.eq_ignore_ascii_case("ERROR"))
                    {
                        entry.unread_errors = entry.unread_errors.saturating_add(1);
                        entry.last_activity_summary = Some("i18n:status.error".into());
                        SessionRunState::Error
                    } else {
                        entry.unread_completed = entry.unread_completed.saturating_add(1);
                        entry.last_activity_summary = Some("i18n:status.completed".into());
                        SessionRunState::Idle
                    }
                }
                EventKind::Unknown => SessionRunState::Unknown,
            }
        };

        entry.clone()
    }

    /// Clear unread completion/error markers without touching pending approvals.
    pub fn mark_read(
        &mut self,
        agent: Option<AgentKind>,
        session_id: Option<&str>,
    ) -> Vec<SessionView> {
        let mut updated = Vec::new();
        let now = monotonic_tick_ms();
        for ((a, sid), entry) in &mut self.sessions {
            if agent.as_ref().is_some_and(|target| target != a) {
                continue;
            }
            if session_id.is_some_and(|target| target != sid.as_str()) {
                continue;
            }
            if entry.unread_completed > 0 || entry.unread_errors > 0 {
                entry.unread_completed = 0;
                entry.unread_errors = 0;
                entry.updated_tick_ms = now;
                updated.push(entry.clone());
            }
        }
        updated
    }

    pub fn decrement_pending(
        &mut self,
        agent: AgentKind,
        session_id: &str,
        keep_waiting_summary: Option<&str>,
    ) -> Option<SessionView> {
        let entry = self.sessions.get_mut(&(agent, session_id.to_string()))?;
        entry.pending_count = entry.pending_count.saturating_sub(1);
        entry.updated_tick_ms = monotonic_tick_ms();
        if entry.pending_count == 0 && entry.state == SessionRunState::Waiting {
            if let Some(summary) = keep_waiting_summary {
                entry.state = SessionRunState::Waiting;
                entry.last_activity_summary = Some(summary.into());
            } else {
                entry.state = SessionRunState::Running;
                entry.last_activity_summary = Some("i18n:status.running".into());
            }
        }
        Some(entry.clone())
    }

    pub fn snapshot(&self) -> Vec<SessionView> {
        self.sessions.values().cloned().collect()
    }
}
