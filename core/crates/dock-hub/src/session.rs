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
            session_origin: event.session_origin.clone(),
            updated_tick_ms: now,
        });

        // The same Codex thread can be reused across many turns.
        if event.agent == AgentKind::Codex
            && (event.event_kind == EventKind::SessionStart
                || (matches!(entry.state, SessionRunState::Idle | SessionRunState::Error)
                    && event.event_kind != EventKind::Stop)
                || (event.turn_id.is_some() && event.turn_id != entry.turn_id))
        {
            entry.quota = None;
        }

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
        match event.session_origin.as_deref() {
            Some("user") => entry.session_origin = Some("user".to_string()),
            Some("internal_maintenance") if entry.session_origin.as_deref() != Some("user") => {
                entry.session_origin = Some("internal_maintenance".to_string());
            }
            Some("unverified_memories") if entry.session_origin.is_none() => {
                entry.session_origin = Some("unverified_memories".to_string());
            }
            _ => {}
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
                EventKind::PreToolUse | EventKind::PostToolUse => {
                    use dock_protocol::ToolCategory;
                    // Only emit a fixed category. Commands, paths and user text stay out of activity labels.
                    let key = match event.tool.as_ref().map(|tool| &tool.category) {
                        Some(ToolCategory::Read) => "activity.read",
                        Some(ToolCategory::Search) => "activity.search",
                        Some(ToolCategory::Command) => "activity.command",
                        Some(ToolCategory::FileWrite) => "activity.write",
                        Some(ToolCategory::FileDelete) => "activity.delete",
                        Some(ToolCategory::Mcp) => "activity.mcp",
                        _ => "status.running",
                    };
                    entry.last_activity_summary = Some(format!("i18n:{key}"));
                    SessionRunState::Running
                }
                EventKind::PermissionRequest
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

#[cfg(test)]
mod quota_tests {
    use super::*;
    use dock_protocol::{AdapterKind, QuotaSnapshot};

    #[test]
    fn activity_labels_only_expose_categories() {
        let mut event = NormalizedEvent {
            event_id: "1".into(), agent: AgentKind::Codex, adapter: AdapterKind::CodexV1,
            event_kind: EventKind::PreToolUse, session_id: "session".into(), turn_id: None,
            native_call_id: None, workspace_root: None, cwd: None, project_label: None,
            tool: None, termination_reason: None, fully_idle: None,
            quota: None, session_origin: None, capabilities: Default::default(),
        };
        let mut reducer = SessionReducer::default();
        event.tool = Some(serde_json::from_str(
            r#"{"name":"shell","category":"command","command":"private text","target_paths":["private path"]}"#
        ).unwrap());
        for kind in [EventKind::PreToolUse, EventKind::PostToolUse] {
            event.event_kind = kind;
            assert_eq!(reducer.apply_event(&event, 0).last_activity_summary.as_deref(), Some("i18n:activity.command"));
        }
        event.tool = None;
        assert_eq!(reducer.apply_event(&event, 0).last_activity_summary.as_deref(), Some("i18n:status.running"));
    }

    #[test]
    fn codex_clears_old_quota_and_applies_live_updates() {
        let quota: QuotaSnapshot = serde_json::from_str(
            r#"{"kind":"subscription","five_hour_remaining_pct":70}"#
        ).unwrap();
        let mut event = NormalizedEvent {
            event_id: "1".into(), agent: AgentKind::Codex, adapter: AdapterKind::CodexV1,
            event_kind: EventKind::Stop, session_id: "session".into(), turn_id: None,
            native_call_id: None, workspace_root: None, cwd: None, project_label: None,
            tool: None, termination_reason: None, fully_idle: None,
            quota: Some(quota.clone()), session_origin: None, capabilities: Default::default(),
        };
        let mut reducer = SessionReducer::default();
        assert!(reducer.apply_event(&event, 0).quota.is_some());
        event.event_kind = EventKind::SessionStart;
        event.quota = None;
        assert!(reducer.apply_event(&event, 0).quota.is_none());
        event.event_kind = EventKind::PreToolUse;
        event.turn_id = Some("new".into());
        event.quota = Some(quota);
        assert!(reducer.apply_event(&event, 0).quota.is_some());
        event.turn_id = Some("next".into());
        event.quota = None;
        assert!(reducer.apply_event(&event, 0).quota.is_none());
    }

    #[test]
    fn codex_continuous_turn_a_to_delayed_turn_b_sequence() {
        let q63: QuotaSnapshot = serde_json::from_str(
            r#"{"kind":"subscription","five_hour_remaining_pct":63}"#
        ).unwrap();
        let q80: QuotaSnapshot = serde_json::from_str(
            r#"{"kind":"subscription","five_hour_remaining_pct":80}"#
        ).unwrap();
        let make = |kind: EventKind, turn: Option<&str>, quota: Option<QuotaSnapshot>| NormalizedEvent {
            event_id: "e".into(), agent: AgentKind::Codex, adapter: AdapterKind::CodexV1,
            event_kind: kind, session_id: "sess-1".into(), turn_id: turn.map(str::to_string),
            native_call_id: None, workspace_root: None, cwd: None, project_label: None,
            tool: None, termination_reason: None, fully_idle: None,
            quota, session_origin: None, capabilities: Default::default(),
        };

        let mut reducer = SessionReducer::default();
        // Turn A completes with 63% remaining
        let s = reducer.apply_event(&make(EventKind::Stop, Some("A"), Some(q63)), 0);
        assert_eq!(s.quota.as_ref().and_then(|q| q.five_hour_remaining_pct), Some(63));

        // Turn B starts (SessionStart + PreToolUse before rollout flush -> quota None)
        let s = reducer.apply_event(&make(EventKind::SessionStart, Some("B"), None), 0);
        assert_eq!(s.quota, None);
        let s = reducer.apply_event(&make(EventKind::PreToolUse, Some("B"), None), 0);
        assert_eq!(s.quota, None);

        // Turn B emits fresh 80% remaining on PostToolUse -> updated live before Stop
        let s = reducer.apply_event(&make(EventKind::PostToolUse, Some("B"), Some(q80)), 0);
        assert_eq!(s.quota.as_ref().and_then(|q| q.five_hour_remaining_pct), Some(80));

        // Subsequent tool event without new quota keeps confirmed 80% within Turn B
        let s = reducer.apply_event(&make(EventKind::PreToolUse, Some("B"), None), 0);
        assert_eq!(s.quota.as_ref().and_then(|q| q.five_hour_remaining_pct), Some(80));

        // Stop for Turn B keeps confirmed 80%
        let s = reducer.apply_event(&make(EventKind::Stop, Some("B"), None), 0);
        assert_eq!(s.quota.as_ref().and_then(|q| q.five_hour_remaining_pct), Some(80));
    }

    #[test]
    fn session_origin_preserves_internal_and_upgrades_on_user_prompt() {
        let mut reducer = SessionReducer::default();
        let mut evt = NormalizedEvent {
            event_id: "bg-1".into(), agent: AgentKind::Codex, adapter: AdapterKind::CodexV1,
            event_kind: EventKind::PreToolUse, session_id: "mem-sess".into(), turn_id: None,
            native_call_id: None, workspace_root: None, cwd: None, project_label: Some("memories_v2".into()),
            tool: None, termination_reason: None, fully_idle: None,
            quota: None, session_origin: Some("unverified_memories".into()), capabilities: Default::default(),
        };
        // Path-only clue keeps session visible as unverified_memories
        let s = reducer.apply_event(&evt, 0);
        assert_eq!(s.session_origin.as_deref(), Some("unverified_memories"));

        // Explicit internal source upgrades unverified_memories -> internal_maintenance
        evt.session_origin = Some("internal_maintenance".into());
        let s = reducer.apply_event(&evt, 0);
        assert_eq!(s.session_origin.as_deref(), Some("internal_maintenance"));

        // Human user explicitly sends a prompt in the same session -> upgrades to "user"
        evt.event_kind = EventKind::SessionStart;
        evt.session_origin = Some("user".into());
        let s = reducer.apply_event(&evt, 0);
        assert_eq!(s.session_origin.as_deref(), Some("user"));
    }
}
